using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Sphene.API.Dto.Group;
using Sphene.SpheneConfiguration;
using Sphene.PlayerData.Pairs;
using Sphene.Services.Mediator;
using Sphene.Services.ServerConfiguration;
using Sphene.UI.Design;



namespace Sphene.UI.Handlers;

public class IdDisplayHandler
{
    private readonly SpheneConfigService _SpheneConfigService;
    private readonly SpheneMediator _mediator;
    private readonly ServerConfigurationManager _serverManager;
    private readonly Dictionary<string, bool> _showIdForEntry = new(StringComparer.Ordinal);
    private string _editComment = string.Empty;
    private string _editEntry = string.Empty;
    private readonly Dictionary<string, bool> _hideNicknameForEntry = new(StringComparer.Ordinal);
    private string _editPairUid = string.Empty;
    private string _editPairNickname = string.Empty;

    public IdDisplayHandler(SpheneMediator mediator, ServerConfigurationManager serverManager, SpheneConfigService SpheneConfigService)
    {
        _mediator = mediator;
        _serverManager = serverManager;
        _SpheneConfigService = SpheneConfigService;
    }

#if SPHENE_DEV_BRIDGE
    /// DevBridge snapshot of the name-display toggles (group id -> show gid).
    /// Only entries toggled on transport visual meaning; off entries equal
    /// the absent default and are filtered by the provider.</summary>
    internal IReadOnlyDictionary<string, bool> DevShowGidForEntries => _showIdForEntry;
    internal string DevEditEntry => _editEntry;
#endif

#if SPHENE_UI_WORKBENCH
    // Workbench mirror: streamed production state is authoritative when set;
    // a null mirror falls back to local preview interactions.
    private HashSet<string>? _devShowGidMirror;
    private string? _devEditEntryMirror;

    internal void DevApplyNameModeMirror(IReadOnlyCollection<string>? showGidIds, string? noteEditId)
    {
        if (showGidIds == null)
        {
            _devShowGidMirror = null;
            _devEditEntryMirror = null;
            return;
        }
        _devShowGidMirror = new HashSet<string>(showGidIds, StringComparer.Ordinal);
        _devEditEntryMirror = noteEditId ?? string.Empty;
        if (!string.IsNullOrEmpty(_devEditEntryMirror))
            _editComment = _serverManager.GetNoteForGid(_devEditEntryMirror) ?? string.Empty;
    }

    private string EffectiveEditEntry => _devEditEntryMirror ?? _editEntry;
#endif

    public void DrawGroupText(string id, GroupFullInfoDto group, float textPosX, Func<float> editBoxWidth)
    {
        ImGui.SameLine(textPosX);
        (bool textIsUid, string playerText) = GetGroupText(group);
#if SPHENE_UI_WORKBENCH
        var editEntry = EffectiveEditEntry;
#else
        var editEntry = _editEntry;
#endif
        if (!string.Equals(editEntry, group.GID, StringComparison.Ordinal))
        {
            ImGui.AlignTextToFramePadding();

            SpheneUI.Text.Plain(playerText);

            if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            {
                var prevState = textIsUid;
                if (_showIdForEntry.ContainsKey(group.GID))
                {
                    prevState = _showIdForEntry[group.GID];
                }
                _showIdForEntry[group.GID] = !prevState;
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                if (!string.IsNullOrEmpty(_editEntry))
                {
                    _serverManager.SetNoteForGid(_editEntry, _editComment, save: true);
                }

                _editComment = _serverManager.GetNoteForGid(group.GID) ?? string.Empty;
                _editEntry = group.GID;
            }
        }
        else
        {
            ImGui.AlignTextToFramePadding();

            ImGui.SetNextItemWidth(editBoxWidth.Invoke());
            if (SpheneUI.Controls.InputTextWithHint("", "Name/Notes", ref _editComment, 255, ImGuiInputTextFlags.EnterReturnsTrue))
            {
                _serverManager.SetNoteForGid(group.GID, _editComment, save: true);
                _editEntry = string.Empty;
            }

            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _editEntry = string.Empty;
            }
            SpheneUI.AttachTooltip("Hit ENTER to save\nRight click to cancel");
        }
    }

    public void DrawPairText(string id, Pair pair, float textPosX, System.Numerics.Vector4? hoverAccent = null)
    {
        ImGui.SameLine(textPosX);
        ImGui.AlignTextToFramePadding();

        // names render slightly larger — the rows have the headroom — and on
        // hover they light up with a quiet glyph-centric glow in the pair's
        // own accent color. The invisible layout item keeps metrics, hover
        // and middle-click while the visible glyphs draw manually.
        const float nameScale = 1.1f;
        var uid = pair.UserData.UID;
        if (string.Equals(_editPairUid, uid, StringComparison.Ordinal))
        {
            // inline nickname editing — enter saves, escape/right-click cancels
            ImGui.SetNextItemWidth(SpheneUI.Controls.BoundedAvailX() - 4f * SpheneUI.Scale);
            using (ImRaii.PushColor(ImGuiCol.Text, SpheneTheme.Current.CompactPairsText))
            {
                if (SpheneUI.Controls.InputTextWithHint("##pairnick", "Nickname", ref _editPairNickname, 255,
                        ImGuiInputTextFlags.EnterReturnsTrue))
                {
                    _serverManager.SetNoteForUid(uid, _editPairNickname, save: true);
                    _editPairUid = string.Empty;
                }
            }
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right)
                || (ImGui.IsItemFocused() && ImGui.IsKeyPressed(ImGuiKey.Escape)))
            {
                _editPairUid = string.Empty;
            }
            SpheneUI.AttachTooltip("Hit ENTER to save\nRight click to cancel");
            return;
        }

        var nickname = pair.GetNote();
        var hasNickname = !string.IsNullOrEmpty(nickname);
        var hidden = _hideNicknameForEntry.TryGetValue(uid, out var h) && h;
        var text = hasNickname && !hidden ? nickname! : GetPlayerText(pair);
        var dl = ImGui.GetWindowDrawList();
        var pos = ImGui.GetCursorScreenPos();
        ImGui.SetWindowFontScale(nameScale);
        // vertical alignment — AlignTextToFramePadding centers the font line
        // box, but the visible glyph mass of cap/lowercase text sits in the
        // upper part of that box; at 1.1x scale the bias is noticeable.
        // Empirically calibrated against frame-centered row buttons: shift
        // the draw origin down so the visible glyph center lands on the row
        // center. Proportional to the scaled line height so it tracks scale.
        var scaledSize = ImGui.CalcTextSize(text);
        pos += new System.Numerics.Vector2(0f, scaledSize.Y * 0.15f);
        using (ImRaii.PushColor(ImGuiCol.Text, new System.Numerics.Vector4(0f, 0f, 0f, 0f)))
        {
            SpheneUI.Text.Plain(text);
        }
        var hovered = ImGui.IsItemHovered() && hoverAccent.HasValue;
        var nameColor = SpheneTheme.Current.CompactPairsText;
        if (hovered)
        {
            var accent = hoverAccent!.Value;
            // quiet glow — deliberately weaker than the button glow: a single
            // ring of offset copies at low alpha in the pair's accent color
            var glowU32 = SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(accent, 0.22f));
            for (var d = 0; d < 8; d++)
            {
                var a = d * MathF.PI / 4f;
                dl.AddText(pos + new System.Numerics.Vector2(MathF.Cos(a), MathF.Sin(a)) * SpheneUI.Scale, glowU32, text);
            }
            nameColor = SpheneUI.ColorUtils.LerpColor(accent, System.Numerics.Vector4.One, 0.25f);
        }
        dl.AddText(pos, SpheneUI.ColorUtils.ToU32(nameColor), text);
        ImGui.SetWindowFontScale(1f);

        if (ImGui.IsItemHovered())
        {
            var note = pair.GetNote();
            var noteLine = string.IsNullOrEmpty(note)
                ? string.Empty
                : $"Note: {note}{Environment.NewLine}";
            SpheneUI.AttachTooltip(noteLine
                + "Left click to switch nickname/name\n"
                + "Double click to edit nickname\n"
                + "Middle Mouse Button to open their profile in the hub");
        }

        if (hasNickname && ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            // single clicks flip the display — the second click of a double
            // click flips back, so editing never leaves the toggle inverted
            _hideNicknameForEntry[uid] = !hidden;
        }

        if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
        {
            _editPairNickname = _serverManager.GetNoteForUid(uid) ?? string.Empty;
            _editPairUid = uid;
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Middle))
        {
            _mediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.Friends, Friend: pair));
        }
    }

    /// <summary>
    /// Row-level activation for the profile popout: a right-click anywhere on the
    /// pair row opens it (the name text alone is too small a target, so
    /// DrawUserPair reports the row click here). The preload warms the profile
    /// fetch and texture decode in the same frame the toggle opens the strip.
    /// Avatar areas are excluded by the caller · those keep the pair tooltip.
    /// </summary>
    public void PairRowActivated(Pair pair)
    {
        if (pair == null || !_SpheneConfigService.Current.ProfilesShow
            || string.Equals(_editEntry, pair.UserData.UID, StringComparison.Ordinal))
        {
            return;
        }

        _mediator.Publish(new ProfilePopoutPreload(pair));
        _mediator.Publish(new ProfilePopoutToggle(pair));
    }

    public (bool isGid, string text) GetGroupText(GroupFullInfoDto group)
    {
        bool showUidInsteadOfName = ShowGidInsteadOfName(group);
        string? groupText = _serverManager.GetNoteForGid(group.GID);
        if (!showUidInsteadOfName && groupText != null)
        {
            if (string.IsNullOrEmpty(groupText))
            {
                groupText = group.GroupAliasOrGID;
            }

        }
        else
        {
            groupText = group.GroupAliasOrGID;
        }

        // mono is reserved for the raw identifier — aliases and notes are
        // human names and render in the default font like every other
        // group header; the mono font also has a taller line box, which
        // inflated syncshell header bands beyond the standard height
        return (string.Equals(groupText, group.GID, StringComparison.Ordinal), groupText!);
    }

    public static string GetPlayerText(Pair pair)
    {
        // the row name is always the display name · notes and character
        // names never take over, and the raw UID is not a user-facing
        // identity anymore (handle/display name are)
        return pair.UserData.PreferredName;
    }

    internal void Clear()
    {
        _editEntry = string.Empty;
        _editComment = string.Empty;
    }

    internal void OpenProfile(Pair entry)
    {
        _mediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.Friends, Friend: entry));
    }

    private bool ShowGidInsteadOfName(GroupFullInfoDto group)
    {
#if SPHENE_UI_WORKBENCH
        if (_devShowGidMirror != null) return _devShowGidMirror.Contains(group.GID);
#endif
        _showIdForEntry.TryGetValue(group.GID, out var showidInsteadOfName);

        return showidInsteadOfName;
    }
}
