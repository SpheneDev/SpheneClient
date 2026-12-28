using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Microsoft.Extensions.Logging;
using Sphene.API.Data;
using Sphene.API.Data.Comparer;
using Sphene.FileCache;
using Sphene.PlayerData.Pairs;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration;
using Sphene.WebAPI.Files;
using Sphene.API.Dto.Files;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sphene.UI.Design;

namespace Sphene.UI.Panels;

public class PenumbraSendModUi : WindowMediatorSubscriberBase
{
    private const char WebsiteBacktick = '`';
    private static readonly byte[] _newLineUtf8 = [(byte)'\n'];

    private readonly UiSharedService _uiSharedService;
    private readonly PairManager _pairManager;
    private readonly SpheneConfigService _configService;
    private readonly ShrinkU.Services.PenumbraIpc _shrinkuPenumbraIpc;
    private readonly ShrinkU.Services.TextureBackupService _shrinkuBackupService;
    private readonly FileUploadManager _fileUploadManager;
    private readonly FileCacheManager _fileCacheManager;
    private readonly SpheneProfileManager _spheneProfileManager;

    private string _sendPenumbraModFilter = string.Empty;
    private string _recipientFilter = string.Empty;
    private string? _selectedPenumbraModFolder;
    private readonly List<(string ModFolderName, string DisplayName)> _penumbraMods = new();
    private readonly HashSet<string> _selectedPenumbraModFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedPenumbraRecipients = new(StringComparer.Ordinal);
    private string _sendPenumbraModStatusText = string.Empty;
    private bool _sendPenumbraModStatusIsError;
    private bool _isSendingPenumbraMod;
    private CancellationTokenSource? _sendPenumbraModCts;
    private DateTime? _uploadStartTime;
    private readonly HashSet<string> _currentUploadHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _uploadStateLock = new();
    private bool _sendCurrentModState;
    private int _reloadPenumbraModsRequested = 1;
    private DateTime _nextPenumbraModListValidationUtc = DateTime.MinValue;
    private readonly Dictionary<string, string> _lastKnownPenumbraModMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<ShrinkU.Services.PenumbraIpc.ModMetadata?>> _modMetaTasks
        = new(StringComparer.OrdinalIgnoreCase);
    private float _sendTailReserve = -1f;
    private float _debugHostScroll;
    private float _debugHostScrollMax = -1f;
    private int _sendPhase;
    private bool _pendingSelectionReset;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long? BackupBytes, long? FolderBytes)> _packageSizeCache
        = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _sizeEstimateCts;

    public PenumbraSendModUi(
        ILogger<PenumbraSendModUi> logger,
        SpheneMediator mediator,
        UiSharedService uiSharedService,
        PairManager pairManager,
        SpheneConfigService configService,
        ShrinkU.Services.PenumbraIpc shrinkuPenumbraIpc,
        ShrinkU.Services.TextureBackupService shrinkuBackupService,
        FileUploadManager fileUploadManager,
        FileCacheManager fileCacheManager,
        SpheneProfileManager spheneProfileManager,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Send Mods###SpheneSendMods", performanceCollectorService)
    {
        _uiSharedService = uiSharedService;
        _pairManager = pairManager;
        _configService = configService;
        _shrinkuPenumbraIpc = shrinkuPenumbraIpc;
        _shrinkuBackupService = shrinkuBackupService;
        _fileUploadManager = fileUploadManager;
        _fileCacheManager = fileCacheManager;
        _spheneProfileManager = spheneProfileManager;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(500f, 0f),
            MaximumSize = new Vector2(500f, 1000f),
        };
        Flags = ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize;
        IsOpen = false;

        Mediator.Subscribe<OpenSendPenumbraModWindow>(this, OnOpenMessage);
        _shrinkuPenumbraIpc.ModAdded += OnPenumbraModAdded;
        _shrinkuPenumbraIpc.ModDeleted += OnPenumbraModDeleted;
        _shrinkuPenumbraIpc.ModMoved += OnPenumbraModMoved;
        _shrinkuPenumbraIpc.ModPathChanged += OnPenumbraModPathChanged;
    }

    // AlwaysAutoResize fights the fold animation - the window would not shrink.
    protected override bool ChromeCollapsible => false;

    private void OnOpenMessage(OpenSendPenumbraModWindow message)
    {
        var initialRecipientUid = message.Pair?.UserData.UID;
        _sendPenumbraModFilter = string.Empty;
        _recipientFilter = string.Empty;
        _selectedPenumbraModFolder = message.PreselectedModFolderName;
        _sendCurrentModState = false;
        _penumbraMods.Clear();
        _selectedPenumbraModFolders.Clear();
        _selectedPenumbraRecipients.Clear();
        if (!string.IsNullOrWhiteSpace(initialRecipientUid))
        {
            _selectedPenumbraRecipients.Add(initialRecipientUid);
        }
        if (!string.IsNullOrWhiteSpace(_selectedPenumbraModFolder))
        {
            _selectedPenumbraModFolders.Add(_selectedPenumbraModFolder);
        }

        _sendPenumbraModStatusText = string.Empty;
        _sendPenumbraModStatusIsError = false;
        _isSendingPenumbraMod = false;
        _sendPhase = 0;
        lock (_uploadStateLock)
        {
            _uploadStartTime = null;
            _currentUploadHashes.Clear();
        }

        try { _sendPenumbraModCts?.Cancel(); }
        catch (Exception ex) { _logger.LogDebug(ex, "Failed to cancel SendPenumbraMod on open"); }
        try { _sendPenumbraModCts?.Dispose(); }
        catch (Exception ex) { _logger.LogDebug(ex, "Failed to dispose SendPenumbraModCTS on open"); }
        _sendPenumbraModCts = null;
        RequestPenumbraModReload();
    }

    protected override void DrawInternal()
    {
        DrawContent(isEmbedded: false);
    }

    internal void DrawEmbedded()
    {
        DrawContent(isEmbedded: true);
    }

    private void DrawContent(bool isEmbedded)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var idSuffix = isEmbedded ? "Embedded" : "Window";
        var accent = SpheneUI.Palette.EtherealPurple;

        var style = ImGui.GetStyle();
        var navAvail = ImGui.GetContentRegionAvail().Y - ImGui.GetScrollY();
        // Diagnostics: a nonzero host scroll range here is the residual scroll behind the wheel jitter - logged on change.
        var hostScroll = ImGui.GetScrollY();
        var hostMax = ImGui.GetScrollMaxY();
        if (MathF.Abs(hostScroll - _debugHostScroll) > 0.5f
            || MathF.Abs(hostMax - _debugHostScrollMax) > 0.5f)
        {
            _debugHostScroll = hostScroll;
            _debugHostScrollMax = hostMax;
            _logger.LogDebug("SendMods host scroll {Scroll:F1}/{Max:F1} navAvail {Avail:F1} tailReserve {Reserve:F1}",
                hostScroll, hostMax, navAvail, _sendTailReserve);
        }
        // The bottom reserve is measured, not estimated:
        // after the first frame _sendTailReserve holds the real footer chrome height plus the host's trailing inset,
        // so no residual scrollMax survives.
        var footerReserve = _sendTailReserve > 0f
            ? _sendTailReserve
            : ImGui.GetFrameHeightWithSpacing() * 2f
                + style.ItemSpacing.Y * 6f
                + SpheneUI.Layout.ScrollAreaContentInset * scale;
        var regionH = MathF.Max(ImGui.GetTextLineHeightWithSpacing() * 2f,
            navAvail - footerReserve);
        // The page is a fixed clip region, not a scroll area:
        // the cards fill it and their inner lists own the scrolling. NoScrollWithMouse keeps stray wheel deltas from jittering
        // the host.
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var regionBegun = ImGui.BeginChild("SendModsRegion" + idSuffix,
            new Vector2(0f, regionH), false,
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
                | ImGuiWindowFlags.AlwaysUseWindowPadding);
        ImGui.PopStyleVar();
        if (regionBegun)
        {
            var colBottom = ImGui.GetCursorScreenPos().Y + regionH - style.ItemSpacing.Y - scale;

            if (!isEmbedded)
            {
                SpheneUI.Layout.PageHeader("Send Mods", "sendmods", () =>
        {
            SpheneUI.Text.MutedWrapped("Pick the Penumbra mods to package, choose the recipients, then share.", ImGui.GetCursorPosX() + 320f * SpheneUI.Scale);
        });
            }
            else
            {
                SpheneUI.Text.PageIntro(
                    "Pick the Penumbra mods to package, choose the recipients, then share.");
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            }

            if (!_shrinkuPenumbraIpc.APIAvailable)
            {
                SpheneUI.Layout.Callout("Penumbra API not available.", FontAwesomeIcon.ExclamationCircle, SpheneUI.Colors.Danger);
            }
            else
            {
                DrawSendBody(idSuffix, accent, scale, colBottom);
            }
        }
        ImGui.EndChild();

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        SpheneUI.Layout.Separator();
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        DrawSendFooterBar(accent, idSuffix);

        // Self-calibrating reserve: the leftover under the last row must cover the host's trailing inset -
        // anything less leaves px of scrollMax that shows as scroll/snap jitter.
        var leftover = ImGui.GetContentRegionAvail().Y - ImGui.GetScrollY();
        var targetTail = style.ItemSpacing.Y
            + SpheneUI.Layout.ScrollAreaContentInset * scale + 2f * scale;
        _sendTailReserve = Math.Clamp(
            footerReserve + (targetTail - leftover), 0f, MathF.Max(0f, navAvail));
    }

    /// <summary>Library picker on the left, recipients + share panel stacked on the right.</summary>
    private void DrawSendBody(string idSuffix, Vector4 accent, float scale, float colBottom)
    {
        if (_pendingSelectionReset)
        {
            _pendingSelectionReset = false;
            _selectedPenumbraModFolders.Clear();
            _selectedPenumbraRecipients.Clear();
            _selectedPenumbraModFolder = null;
        }

        ValidatePenumbraModListSnapshot();

        if (ShouldReloadPenumbraMods() || _penumbraMods.Count == 0)
        {
            LoadPenumbraMods();
        }

        var existingModFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in _penumbraMods)
        {
            existingModFolderNames.Add(mod.ModFolderName);
        }

        if (_selectedPenumbraModFolder != null && !existingModFolderNames.Contains(_selectedPenumbraModFolder))
        {
            _selectedPenumbraModFolder = null;
        }

        if (_selectedPenumbraModFolder == null && _penumbraMods.Count > 0)
        {
            _selectedPenumbraModFolder = _penumbraMods[0].ModFolderName;
        }

        if (_selectedPenumbraModFolders.Count > 0)
        {
            var toRemove = new List<string>();
            foreach (var selected in _selectedPenumbraModFolders)
            {
                if (!existingModFolderNames.Contains(selected))
                {
                    toRemove.Add(selected);
                }
            }

            foreach (var remove in toRemove)
            {
                _selectedPenumbraModFolders.Remove(remove);
            }
        }

        var filtered = GetFilteredPenumbraMods();

        var candidatePairs = _pairManager.DirectPairs
            .Where(p => p.IndividualPairStatus == API.Data.Enum.IndividualPairStatus.Bidirectional)
            .Select(p =>
            {
                var uid = p.UserData.UID ?? string.Empty;
                var aliasOrUid = p.UserData.AliasOrUID;
                var displayName = _uiSharedService.GetPreferredUserDisplayName(p.UserData);
                return (Pair: p, Uid: uid, AliasOrUid: aliasOrUid, DisplayName: displayName);
            })
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        using var sendingDisabled = ImRaii.Disabled(_isSendingPenumbraMod);
        using var layoutTable = SpheneUI.Layout.BeginCardColumns("SendModLayout" + idSuffix,
            2, ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchProp);
        if (layoutTable.Success)
        {
            SpheneUI.Tables.Column("Library", ImGuiTableColumnFlags.WidthStretch, 0.55f);
            SpheneUI.Tables.Column("Send", ImGuiTableColumnFlags.WidthStretch, 0.45f);

            SpheneUI.Tables.Row();

            SpheneUI.Tables.SetColumn(0);
            SpheneUI.Layout.SectionCard(
                () => DrawModLibrary(filtered, accent, idSuffix, colBottom),
                title: "1 · Mod Library", icon: FontAwesomeIcon.Box, accentColor: accent);

            SpheneUI.Tables.SetColumn(1);
            var recipientsCardBottom = MathF.Max(ImGui.GetCursorScreenPos().Y + 170f * scale, colBottom);
            SpheneUI.Layout.SectionCard(
                () => DrawRecipientPicker(candidatePairs, recipientsCardBottom, accent, idSuffix),
                title: "2 · Recipients", icon: FontAwesomeIcon.Users, accentColor: accent);

            SpheneUI.Lint.CheckFillBottom(colBottom, "SendMods.Table");
        }
    }

    /// <summary>
    /// The user's Sphene profile picture as a cached texture - null while loading;
    /// evicts the cache entry when the profile data instance changes.
    /// </summary>
    private IDalamudTextureWrap? AvatarFor(UserData userData)
    {
        var uid = userData.UID;
        if (string.IsNullOrWhiteSpace(uid)) return null;
        var bytes = _spheneProfileManager.GetSpheneProfile(userData).ImageData.Value;
        return bytes.Length == 0 ? null : SpheneUI.Media.Texture($"modshare:avatar:{uid}", bytes);
    }

    /// <summary>Requests mod metadata once per folder; returns it once the task resolved.</summary>
    private ShrinkU.Services.PenumbraIpc.ModMetadata? MetaOf(string modFolderName)
    {
        var task = _modMetaTasks.GetOrAdd(modFolderName,
            f => Task.Run(() => _shrinkuPenumbraIpc.GetModMetadataAsync(f)));
        return task is { IsCompletedSuccessfully: true } ? task.Result : null;
    }

    /// <summary>Loads the mod's artwork bytes for the texture cache; null when absent/unreadable.</summary>
    private static byte[]? ReadModImage(string? path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Reserve below a list child so its card border closes flush on the bound.</summary>
    private static float FillReserve
        => SpheneUI.Spacing.CardPadding.Scaled + SpheneUI.Scale;

    /// <summary>The pickable mod library: filter, selection toolbar, scroll-faded rich rows.</summary>
    private void DrawModLibrary(List<(string ModFolderName, string DisplayName)> filtered,
        Vector4 accent, string idSuffix, float colBottom)
    {
        ImGui.SetNextItemWidth(-1);
        SpheneUI.Controls.InputTextWithHint("##penumbraModFilter" + idSuffix,
            "Filter mods...", ref _sendPenumbraModFilter, 128);
        DrawCardToolbar(
            $"{_selectedPenumbraModFolders.Count} selected · click a row to toggle · max {UiSharedService.ByteToString(FileUploadManager.MaxUploadSizeBytes)}/pkg",
            _selectedPenumbraModFolders.Count > 0 ? "Clear" : null,
            () => _selectedPenumbraModFolders.Clear());

        var listH = MathF.Max(80f * SpheneUI.Scale,
            colBottom - ImGui.GetCursorScreenPos().Y - FillReserve);
        if (SpheneUI.Layout.BeginScrollArea("ModList" + idSuffix, new Vector2(0f, listH)))
        {
            if (filtered.Count == 0)
            {
                SpheneUI.Text.Muted(_penumbraMods.Count == 0
                    ? "No Penumbra mods found."
                    : "No mods match the filter.");
            }
            else
            {
                foreach (var mod in filtered)
                {
                    var meta = MetaOf(mod.ModFolderName);
                    var metaText = meta == null
                        ? (string.Equals(mod.DisplayName, mod.ModFolderName, StringComparison.Ordinal) ? null : mod.ModFolderName)
                        : ModListRows.Meta(meta.Author,
                            string.IsNullOrWhiteSpace(meta.Version) ? null : $"v{meta.Version}");
                    var thumb = meta?.ImagePath is { } imgPath
                        ? SpheneUI.Media.Texture($"modthumb:{mod.ModFolderName}", () => ReadModImage(imgPath))
                        : null;

                    var isSelected = _selectedPenumbraModFolders.Contains(mod.ModFolderName);
                    var (sizeText, overLimit, sizeTooltip) = PackageSizePreview(mod.ModFolderName);
                    var row = ModListRows.Draw(mod.ModFolderName + idSuffix, mod.DisplayName, metaText,
                        thumb, FontAwesomeIcon.PuzzlePiece, isSelected, accent, checkIndicator: true,
                        enabled: !_isSendingPenumbraMod,
                        trailingText: sizeText,
                        trailingTextColor: overLimit ? SpheneUI.Colors.Danger : null,
                        trailingIcon: overLimit ? FontAwesomeIcon.ExclamationTriangle : null,
                        trailingTooltip: sizeTooltip);
                    if (row.Clicked)
                    {
                        _selectedPenumbraModFolder = mod.ModFolderName;
                        if (!_selectedPenumbraModFolders.Add(mod.ModFolderName))
                        {
                            _selectedPenumbraModFolders.Remove(mod.ModFolderName);
                        }
                    }
                }
            }
        }
        SpheneUI.Layout.EndScrollArea(SpheneUI.Layout.NavRailBandColor());
    }

    /// <summary>The recipient picker: filter, selection toolbar, scroll-faded rich rows.</summary>
    private void DrawRecipientPicker(
        List<(Pair Pair, string Uid, string AliasOrUid, string DisplayName)> candidatePairs,
        float colBottom, Vector4 accent, string idSuffix)
    {
        ImGui.SetNextItemWidth(-1);
        SpheneUI.Controls.InputTextWithHint("##recipientFilter" + idSuffix,
            "Filter recipients...", ref _recipientFilter, 64);
        DrawCardToolbar(
            $"{_selectedPenumbraRecipients.Count} selected · paired users only",
            _selectedPenumbraRecipients.Count > 0 ? "Clear" : null,
            () => _selectedPenumbraRecipients.Clear());

        var listH = MathF.Max(80f * SpheneUI.Scale,
            colBottom - ImGui.GetCursorScreenPos().Y - FillReserve);
        if (SpheneUI.Layout.BeginScrollArea("RecipientList" + idSuffix, new Vector2(0f, listH)))
        {
            if (candidatePairs.Count == 0)
            {
                SpheneUI.Layout.EmptyState(FontAwesomeIcon.Users, "No recipients",
                    "Pair with someone to send them mods.");
            }
            else
            {
                foreach (var entry in candidatePairs)
                {
                    var uid = entry.Uid;
                    if (string.IsNullOrWhiteSpace(uid))
                    {
                        continue;
                    }

                    var displayName = entry.DisplayName;
                    if (!string.IsNullOrWhiteSpace(_recipientFilter) &&
                        !displayName.Contains(_recipientFilter, StringComparison.OrdinalIgnoreCase) &&
                        !entry.AliasOrUid.Contains(_recipientFilter, StringComparison.OrdinalIgnoreCase) &&
                        !uid.Contains(_recipientFilter, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var allowsMods = entry.Pair.OtherAllowsReceivingPenumbraMods;
                    if (!allowsMods)
                    {
                        _selectedPenumbraRecipients.Remove(uid);
                    }

                    var isSelected = _selectedPenumbraRecipients.Contains(uid);
                    var metaText = allowsMods ? entry.AliasOrUid : "receiving disabled";
                    var row = ModListRows.Draw(uid + idSuffix, displayName, metaText,
                        thumb: AvatarFor(entry.Pair.UserData), placeholderIcon: FontAwesomeIcon.User,
                        selected: isSelected, accent,
                        checkIndicator: true, enabled: allowsMods && !_isSendingPenumbraMod);
                    if (row.Clicked && !_selectedPenumbraRecipients.Add(uid))
                    {
                        _selectedPenumbraRecipients.Remove(uid);
                    }
                }
            }
        }
        SpheneUI.Layout.EndScrollArea(SpheneUI.Layout.NavRailBandColor());
    }

    /// <summary>Label summarizing the current mod selection for the footer bar.</summary>
    private string SelectedModsLabel()
    {
        if (_selectedPenumbraModFolders.Count == 0)
        {
            return "None";
        }
        if (_selectedPenumbraModFolders.Count == 1)
        {
            var only = _selectedPenumbraModFolders.First();
            return _penumbraMods.FirstOrDefault(m => string.Equals(m.ModFolderName, only, StringComparison.OrdinalIgnoreCase)).DisplayName ?? only;
        }
        return $"{_selectedPenumbraModFolders.Count} selected";
    }

    /// <summary>Page-level status bar pinned to the bottom: share context, status/progress and actions.</summary>
    private void DrawSendFooterBar(Vector4 accent, string idSuffix)
    {
        var style = ImGui.GetStyle();
        const string sendStateLabel = "Send current mod state";
        var checkboxW = ImGui.CalcTextSize(sendStateLabel).X + ImGui.GetFrameHeight();
        var rowAvailW = ImGui.GetContentRegionAvail().X;
        var summaryFixedW = ImGui.CalcTextSize("Mods:").X
            + ImGui.CalcTextSize("· Recipients:").X
            + ImGui.CalcTextSize("999").X
            + ImGui.GetFrameHeight()
            + checkboxW
            + style.ItemSpacing.X * 6f;

        SpheneUI.Text.Muted("Mods:");
        ImGui.SameLine();
        SpheneUI.Text.Plain(SpheneUI.Text.Ellipsize(SelectedModsLabel(),
            MathF.Max(48f, rowAvailW - summaryFixedW)));
        ImGui.SameLine();
        SpheneUI.Text.Muted("· Recipients:");
        ImGui.SameLine();
        SpheneUI.Text.Plain(_selectedPenumbraRecipients.Count.ToString());
        ImGui.SameLine();
        SpheneUI.Icons.Icon(FontAwesomeIcon.InfoCircle, accent);
        SpheneUI.AttachTooltip($"Packages upload to the Sphene server network and are shared with the selected users. Max {UiSharedService.ByteToString(FileUploadManager.MaxUploadSizeBytes)} per package.");

        ImGui.SameLine();
        SpheneUI.Controls.DockToCardEdge(checkboxW);
        using (ImRaii.Disabled(_isSendingPenumbraMod))
        {
            var sendCurrent = _sendCurrentModState;
            if (SpheneUI.Controls.Checkbox(sendStateLabel + "##sendCurrent" + idSuffix, ref sendCurrent))
            {
                _sendCurrentModState = sendCurrent;
            }
        }
        SpheneUI.AttachTooltip("When enabled, Sphene packages the current Penumbra mod folder contents into a temporary .pmp, uploads it, then deletes the temporary file. When disabled, Sphene prefers existing ShrinkU backups.");

        var canShare = !_isSendingPenumbraMod && _selectedPenumbraModFolders.Count > 0 && _selectedPenumbraRecipients.Count > 0;
        var shareButtonText = _selectedPenumbraModFolders.Count <= 1
            ? "Share Mod"
            : $"Share {_selectedPenumbraModFolders.Count} Mods";

        var spacing = style.ItemSpacing.X;
        var cancelW = _isSendingPenumbraMod ? SpheneUI.Controls.SmallButtonWidth("Cancel") : 0f;
        var shareW = SpheneUI.Controls.SmallButtonWidth(shareButtonText);

        ImGui.AlignTextToFramePadding();
        if (_isSendingPenumbraMod)
        {
            DrawUploadProgress();
        }
        else if (!string.IsNullOrWhiteSpace(_sendPenumbraModStatusText))
        {
            var color = _sendPenumbraModStatusIsError ? ImGuiColors.DalamudRed : ImGuiColors.DalamudGrey;
            SpheneUI.Text.Colored(SpheneUI.Text.Ellipsize(_sendPenumbraModStatusText,
                ImGui.GetContentRegionAvail().X), color);
        }
        else
        {
            SpheneUI.Text.Muted("Select mods and recipients, then share.");
        }

        SpheneUI.Controls.DockToCardEdge(shareW + cancelW + (cancelW > 0f ? spacing : 0f));
        if (_isSendingPenumbraMod && _sendPenumbraModCts != null)
        {
            if (SpheneUI.Controls.SmallButton("Cancel"))
            {
                try { _sendPenumbraModCts.Cancel(); }
                catch (Exception ex) { _logger.LogDebug(ex, "Failed to cancel SendPenumbraMod"); }
            }
            ImGui.SameLine();
        }
        if (SpheneUI.Controls.SegmentButton(shareButtonText, FontAwesomeIcon.Share,
                accent: accent, enabled: canShare))
        {
            StartSendPenumbraMods(_selectedPenumbraModFolders.ToList(), _sendCurrentModState);
        }
    }

    /// <summary>Muted status line plus an optional right-aligned text action inside a card header.</summary>
    private static void DrawCardToolbar(string status, string? actionLabel, Action? onAction)
    {
        SpheneUI.Text.Muted(status);
        if (actionLabel != null && onAction != null)
        {
            ImGui.SameLine();
            SpheneUI.Controls.DockToCardEdge(
                SpheneUI.Controls.SmallButtonWidth(actionLabel));
            if (SpheneUI.Controls.SmallButton(actionLabel))
            {
                onAction();
            }
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
    }

    private void DrawUploadProgress()
    {
        var currentUploads = _fileUploadManager.CurrentUploads.ToList();
        HashSet<string>? uploadHashes = null;
        DateTime? uploadStartTime;
        lock (_uploadStateLock)
        {
            uploadStartTime = _uploadStartTime;
            if (_currentUploadHashes.Count > 0)
            {
                uploadHashes = new HashSet<string>(_currentUploadHashes, StringComparer.OrdinalIgnoreCase);
            }
        }

        if (uploadHashes != null && uploadHashes.Count > 0)
        {
            currentUploads = currentUploads
                .Where(c => uploadHashes.Contains(c.Hash))
                .ToList();
        }

        if (_sendPhase > 0)
        {
            var phaseText = _sendPhase switch
            {
                1 => "Prepare",
                2 => "Upload",
                _ => "Finish"
            };
            SpheneUI.Layout.Badge($"Step {_sendPhase}/3 · {phaseText}", SpheneUI.Palette.EtherealPurple);
        }

        if (!currentUploads.Any())
        {
            if (_sendPhase > 0)
            {
                ImGui.SameLine();
            }
            var spinnerD = ImGui.GetTextLineHeight();
            var spinnerCenter = ImGui.GetCursorScreenPos() + new Vector2(spinnerD * 0.5f);
            SpheneUI.Fx.RotatingSpinner(spinnerCenter, spinnerD * 0.38f,
                MathF.Max(1.5f * SpheneUI.Scale, spinnerD * 0.09f), SpheneUI.Palette.EtherealPurple);
            ImGui.Dummy(new Vector2(spinnerD, spinnerD));
            ImGui.SameLine();
            if (!string.IsNullOrWhiteSpace(_sendPenumbraModStatusText))
            {
                SpheneUI.Text.Colored(SpheneUI.Text.Ellipsize(_sendPenumbraModStatusText,
                        ImGui.GetContentRegionAvail().X),
                    _sendPenumbraModStatusIsError ? ImGuiColors.DalamudRed : ImGuiColors.DalamudGrey);
            }
            else
            {
                SpheneUI.Text.Muted("Preparing packages...");
            }
            return;
        }

        var totalUploaded = currentUploads.Sum(c => c.Transferred);
        var totalToUpload = currentUploads.Sum(c => c.Total);
        var uploadProgress = totalToUpload > 0 ? (float)totalUploaded / totalToUpload : 0f;
        var uploadText = $"{UiSharedService.ByteToString(totalUploaded)}/{UiSharedService.ByteToString(totalToUpload)}";

        if (uploadStartTime.HasValue)
        {
            var elapsed = DateTime.UtcNow - uploadStartTime.Value;
            if (elapsed.TotalSeconds > 0)
            {
                var bytesPerSecond = totalUploaded / elapsed.TotalSeconds;
                if (bytesPerSecond > 0)
                {
                    uploadText += $" ({UiSharedService.ByteToString((long)bytesPerSecond)}/s)";
                }
            }
        }

        var barW = ImGui.GetContentRegionAvail().X;
        SpheneUI.Controls.ProgressBar(uploadProgress,
            new Vector2(barW, ImGui.GetFrameHeight()),
            $"{uploadProgress * 100f:0}%");
        SpheneUI.Text.Muted(uploadText);
    }

    private void LoadPenumbraMods()
    {
        try
        {
            var dict = QueryNormalizedPenumbraModMap();
            ApplyPenumbraModMap(dict);
        }
        catch (Exception ex)
        {
            _penumbraMods.Clear();
            _sendPenumbraModStatusIsError = true;
            _sendPenumbraModStatusText = "Failed to query Penumbra mod list.";
            _logger.LogWarning(ex, "Failed to query Penumbra mod list");
        }
    }

    private void OnPenumbraModAdded(string _)
    {
        RequestPenumbraModReload();
    }

    private void OnPenumbraModDeleted(string _)
    {
        RequestPenumbraModReload();
    }

    private void OnPenumbraModMoved(string _, string __)
    {
        RequestPenumbraModReload();
    }

    private void OnPenumbraModPathChanged(string _, string __)
    {
        RequestPenumbraModReload();
    }

    private void ValidatePenumbraModListSnapshot()
    {
        if (DateTime.UtcNow < _nextPenumbraModListValidationUtc)
        {
            return;
        }

        _nextPenumbraModListValidationUtc = DateTime.UtcNow.AddSeconds(2);

        try
        {
            var current = QueryNormalizedPenumbraModMap();
            if (IsSamePenumbraModMap(current))
            {
                return;
            }

            ApplyPenumbraModMap(current);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to validate Penumbra mod list snapshot");
        }
    }

    private Dictionary<string, string> QueryNormalizedPenumbraModMap()
    {
        var raw = _shrinkuPenumbraIpc.GetModList();
        var normalized = new Dictionary<string, string>(raw.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in raw)
        {
            var key = kvp.Key ?? string.Empty;
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            normalized[key] = string.IsNullOrWhiteSpace(kvp.Value) ? key : kvp.Value!;
        }

        return normalized;
    }

    private bool IsSamePenumbraModMap(IReadOnlyDictionary<string, string> current)
    {
        if (current.Count != _lastKnownPenumbraModMap.Count)
        {
            return false;
        }

        foreach (var kvp in current)
        {
            if (!_lastKnownPenumbraModMap.TryGetValue(kvp.Key, out var existing))
            {
                return false;
            }

            if (!string.Equals(existing, kvp.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void ApplyPenumbraModMap(Dictionary<string, string> dict)
    {
        _lastKnownPenumbraModMap.Clear();
        foreach (var kvp in dict)
        {
            _lastKnownPenumbraModMap[kvp.Key] = kvp.Value;
        }

        _penumbraMods.Clear();
        _penumbraMods.AddRange(dict
            .Select(kvp => (ModFolderName: kvp.Key, DisplayName: kvp.Value))
            .OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase));
        SchedulePackageSizeEstimates();
    }

    /// <summary>Pre-computes per-mod package sizes: latest ShrinkU backup file size (exact) and a raw mod-folder estimate (upper bound).</summary>
    private void SchedulePackageSizeEstimates()
    {
        try { _sizeEstimateCts?.Cancel(); }
        catch (Exception ex) { _logger.LogDebug(ex, "Failed to cancel prior package-size estimate"); }
        try { _sizeEstimateCts?.Dispose(); }
        catch (Exception ex) { _logger.LogDebug(ex, "Failed to dispose prior package-size estimate cts"); }

        _sizeEstimateCts = new CancellationTokenSource();
        var token = _sizeEstimateCts.Token;
        var folders = _penumbraMods.Select(m => m.ModFolderName).ToList();
        var keep = new HashSet<string>(folders, StringComparer.OrdinalIgnoreCase);
        foreach (var key in _packageSizeCache.Keys)
        {
            if (!keep.Contains(key))
            {
                _packageSizeCache.TryRemove(key, out _);
            }
        }

        _ = Task.Run(async () =>
        {
            var pending = new List<string>();
            foreach (var folder in folders)
            {
                if (!_packageSizeCache.ContainsKey(folder)) pending.Add(folder);
            }
            if (pending.Count == 0) return;

            var parallel = new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = token,
            };

            var backups = new System.Collections.Concurrent.ConcurrentDictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
            await Parallel.ForEachAsync(pending, parallel, async (folder, _) =>
            {
                long? bytes = null;
                try
                {
                    var list = await _shrinkuBackupService.GetPmpBackupsForModAsync(folder).ConfigureAwait(false);
                    var latest = GetLatestExistingFile(list);
                    if (latest != null)
                    {
                        bytes = new FileInfo(latest).Length;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to query backups for {folder}", folder);
                }
                backups[folder] = bytes;
            }).ConfigureAwait(false);

            var dirMap = BuildModDirectoryMap(token);
            if (token.IsCancellationRequested) return;

            await Parallel.ForEachAsync(pending, parallel, (folder, _) =>
            {
                long? folderBytes = null;
                try
                {
                    var abs = ResolveModDirectory(dirMap, folder);
                    if (!string.IsNullOrWhiteSpace(abs) && Directory.Exists(abs))
                    {
                        folderBytes = 0L;
                        foreach (var file in Directory.EnumerateFiles(abs, "*", SearchOption.AllDirectories))
                        {
                            if (token.IsCancellationRequested) return ValueTask.CompletedTask;
                            try { folderBytes += new FileInfo(file).Length; }
                            catch (Exception ex) { _logger.LogDebug(ex, "Failed to stat mod file {file}", file); }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to estimate package size for {folder}", folder);
                }

                backups.TryGetValue(folder, out var backupBytes);
                _packageSizeCache[folder] = (backupBytes, folderBytes);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);
        }, token);
    }

    /// <summary>Single recursive scan of the Penumbra mod root keyed by leaf folder name - replaces a per-mod full-tree scan.</summary>
    private Dictionary<string, string>? BuildModDirectoryMap(CancellationToken token)
    {
        try
        {
            var root = _shrinkuPenumbraIpc.ModDirectory;
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                return null;
            }

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            {
                if (token.IsCancellationRequested) return null;
                var name = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!map.TryGetValue(name, out var existing) || IsDeeperModDirectory(dir, existing))
                {
                    map[name] = dir;
                }
            }
            return map;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to scan Penumbra mod root for size estimates");
            return null;
        }
    }

    /// <summary>Mirrors ShrinkU's candidate choice: deepest directory wins, then the longest path.</summary>
    private static bool IsDeeperModDirectory(string candidate, string existing)
    {
        var candDepth = candidate.Count(c => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar);
        var existDepth = existing.Count(c => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar);
        return candDepth > existDepth || (candDepth == existDepth && candidate.Length > existing.Length);
    }

    private string? ResolveModDirectory(Dictionary<string, string>? dirMap, string modFolderName)
    {
        if (dirMap != null && dirMap.TryGetValue(modFolderName, out var found))
        {
            return found;
        }
        var root = _shrinkuPenumbraIpc.ModDirectory;
        return string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, modFolderName);
    }

    /// <summary>Trailing label for the mod row: exact backup size, or "~" folder estimate; flags over-limit packages.</summary>
    private (string? Text, bool OverLimit, string Tooltip) PackageSizePreview(string modFolderName)
    {
        const string pendingTooltip = "Package size is still being estimated.";
        if (!_packageSizeCache.TryGetValue(modFolderName, out var sizes))
        {
            return ("...", false, pendingTooltip);
        }

        long? bytes;
        bool estimate;
        if (_sendCurrentModState)
        {
            bytes = sizes.FolderBytes;
            estimate = true;
        }
        else
        {
            bytes = sizes.BackupBytes;
            estimate = false;
            if (bytes == null)
            {
                bytes = sizes.FolderBytes;
                estimate = true;
            }
        }

        if (bytes == null)
        {
            return ("...", false, pendingTooltip);
        }

        var size = UiSharedService.ByteToString(bytes.Value);
        var limit = UiSharedService.ByteToString(FileUploadManager.MaxUploadSizeBytes);
        var overLimit = bytes.Value >= FileUploadManager.MaxUploadSizeBytes;
        var tooltip = estimate
            ? $"Estimated package size ~{size} - no ShrinkU .pmp backup exists for this mod. This is the unpacked folder size; the real package is usually smaller."
            : $"Package size {size} - exact size of the latest ShrinkU .pmp backup that would be sent.";
        if (overLimit)
        {
            tooltip += estimate
                ? $" Estimated over the {limit} per-package limit - the mod may be skipped when sending."
                : $" Over the {limit} per-package limit - the mod will be skipped when sending.";
        }
        return ((estimate ? "~ " : string.Empty) + size, overLimit, tooltip);
    }

    private void RequestPenumbraModReload()
    {
        Interlocked.Exchange(ref _reloadPenumbraModsRequested, 1);
    }

    private bool ShouldReloadPenumbraMods()
    {
        return Interlocked.Exchange(ref _reloadPenumbraModsRequested, 0) == 1;
    }

    private List<(string ModFolderName, string DisplayName)> GetFilteredPenumbraMods()
    {
        if (_penumbraMods.Count == 0) return new List<(string ModFolderName, string DisplayName)>();
        if (string.IsNullOrWhiteSpace(_sendPenumbraModFilter)) return _penumbraMods;

        var filter = _sendPenumbraModFilter.Trim();
        return _penumbraMods
            .Where(m => m.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) || m.ModFolderName.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private void StartSendPenumbraMods(IReadOnlyCollection<string> modFolderNames, bool sendCurrentModState)
    {
        if (_isSendingPenumbraMod) return;

        _sendPenumbraModStatusIsError = false;
        _sendPenumbraModStatusText = "Starting...";
        _isSendingPenumbraMod = true;

        try { _sendPenumbraModCts?.Cancel(); }
        catch (Exception ex) { _logger.LogDebug(ex, "Failed to cancel prior SendPenumbraMod"); }
        try { _sendPenumbraModCts?.Dispose(); }
        catch (Exception ex) { _logger.LogDebug(ex, "Failed to dispose prior SendPenumbraMod cancellation token source"); }

        _sendPenumbraModCts = new CancellationTokenSource();
        var token = _sendPenumbraModCts.Token;
        var recipients = _selectedPenumbraRecipients
            .Select(uid => _pairManager.GetPairByUID(uid)?.UserData)
            .Where(u => u != null && !string.IsNullOrWhiteSpace(u.UID))
            .Select(u => u!)
            .Distinct(UserDataComparer.Instance)
            .ToList();

        if (recipients.Count == 0)
        {
            _sendPenumbraModStatusIsError = true;
            _sendPenumbraModStatusText = "No recipients selected for upload.";
            _isSendingPenumbraMod = false;
            return;
        }
        
        var selectedMods = modFolderNames
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (selectedMods.Count == 0)
        {
            _sendPenumbraModStatusIsError = true;
            _sendPenumbraModStatusText = "No mods selected for upload.";
            _isSendingPenumbraMod = false;
            return;
        }

        var sendCurrentSnapshot = sendCurrentModState;
        var sendTask = Task.Run(async () =>
        {
            var createdCacheEntries = new List<Sphene.FileCache.FileCacheEntity>();
            var tooLargeMods = new List<string>();
            _sendPhase = 1;
            try
            {
                var hashesToUpload = new List<string>();
                var hashToModName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var modInfoByHash = new Dictionary<string, ModInfoDto>(StringComparer.OrdinalIgnoreCase);
                
                for (int i = 0; i < selectedMods.Count; i++)
                {
                    token.ThrowIfCancellationRequested();

                    var modFolderName = selectedMods[i];
                    _sendPenumbraModStatusIsError = false;
                    _sendPenumbraModStatusText = $"Preparing {i + 1}/{selectedMods.Count}: {modFolderName}";

                    string? tempPmpToDelete = null;
                    string? pmpPath;
                    try
                    {
                        if (sendCurrentSnapshot)
                        {
                            _sendPenumbraModStatusText = $"Creating temporary package {i + 1}/{selectedMods.Count}: {modFolderName}";
                            pmpPath = await CreateTemporaryPmpFromCurrentModStateAsync(modFolderName, token).ConfigureAwait(false);
                            tempPmpToDelete = pmpPath;
                        }
                        else
                        {
                            var pmpBackups = await _shrinkuBackupService.GetPmpBackupsForModAsync(modFolderName).ConfigureAwait(false);
                            pmpPath = GetLatestExistingFile(pmpBackups);
                            if (string.IsNullOrWhiteSpace(pmpPath))
                            {
                                _sendPenumbraModStatusText = $"No backup found, creating temporary package {i + 1}/{selectedMods.Count}: {modFolderName}";
                                pmpPath = await CreateTemporaryPmpFromCurrentModStateAsync(modFolderName, token).ConfigureAwait(false);
                                tempPmpToDelete = pmpPath;
                            }
                        }

                        token.ThrowIfCancellationRequested();

                        if (string.IsNullOrWhiteSpace(pmpPath))
                        {
                            _sendPenumbraModStatusIsError = true;
                            _sendPenumbraModStatusText = $"No .pmp file was found for '{modFolderName}'.";
                            return;
                        }

                        var pmpSizeBytes = new FileInfo(pmpPath).Length;
                        if (pmpSizeBytes >= FileUploadManager.MaxUploadSizeBytes)
                        {
                            tooLargeMods.Add($"{modFolderName} ({UiSharedService.ByteToString(pmpSizeBytes)})");
                            continue;
                        }

                        var hash = Sphene.Utils.Crypto.GetFileHash(pmpPath);
                        if (!hashesToUpload.Contains(hash, StringComparer.OrdinalIgnoreCase))
                        {
                            hashesToUpload.Add(hash);
                        }
                        if (!hashToModName.ContainsKey(hash))
                        {
                            hashToModName[hash] = modFolderName;
                        }

                        if (!modInfoByHash.ContainsKey(hash))
                        {
                            string? folderHash = null;
                            try
                            {
                                var modAbsolutePath = _shrinkuBackupService.GetModAbsolutePath(modFolderName);
                                if (!string.IsNullOrWhiteSpace(modAbsolutePath))
                                {
                                    folderHash = ComputeModFolderHash(modAbsolutePath, token);
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "Failed to compute folder hash for mod {modFolderName}", modFolderName);
                            }

                            var metadata = await _shrinkuPenumbraIpc.GetModMetadataAsync(modFolderName).ConfigureAwait(false);
                            if (metadata != null)
                            {
                                var normalizedName = NormalizeRequiredText(metadata.Name, modFolderName, removeBackticks: false);
                                modInfoByHash[hash] = new ModInfoDto(
                                    hash,
                                    normalizedName,
                                    NormalizeOptionalText(metadata.Author, removeBackticks: false),
                                    NormalizeOptionalText(metadata.Version, removeBackticks: false),
                                    NormalizeOptionalText(metadata.Description, removeBackticks: false),
                                    NormalizeOptionalText(metadata.Website, removeBackticks: true),
                                    folderHash);
                            }
                            else
                            {
                                modInfoByHash[hash] = new ModInfoDto(hash, NormalizeRequiredText(modFolderName, modFolderName, removeBackticks: false), null, null, null, null, folderHash);
                            }
                        }

                        if (_fileCacheManager.GetFileCacheByHash(hash) == null)
                        {
                            var cacheTarget = Path.Combine(_configService.Current.CacheFolder, hash + ".pmp");
                            Directory.CreateDirectory(_configService.Current.CacheFolder);
                            File.Copy(pmpPath, cacheTarget, overwrite: true);

                            token.ThrowIfCancellationRequested();

                            var entry = _fileCacheManager.CreateCacheEntry(cacheTarget);
                            if (entry == null)
                            {
                                _sendPenumbraModStatusIsError = true;
                                _sendPenumbraModStatusText = "Failed to register the backup in cache.";
                                return;
                            }

                            createdCacheEntries.Add(entry);
                        }
                    }
                    finally
                    {
                        if (!string.IsNullOrWhiteSpace(tempPmpToDelete))
                        {
                            try { File.Delete(tempPmpToDelete); }
                            catch (Exception ex) { _logger.LogDebug(ex, "Failed to delete temporary PMP {path}", tempPmpToDelete); }
                        }
                    }
                }

                token.ThrowIfCancellationRequested();

                if (hashesToUpload.Count == 0)
                {
                    _sendPenumbraModStatusIsError = true;
                    _sendPenumbraModStatusText = tooLargeMods.Count > 0
                        ? $"Nothing to send - every selected package exceeds the {UiSharedService.ByteToString(FileUploadManager.MaxUploadSizeBytes)} limit: " + string.Join(", ", tooLargeMods)
                        : "Nothing to send - no packages were prepared.";
                    return;
                }

                _sendPenumbraModStatusIsError = false;
                _sendPenumbraModStatusText = "Uploading...";
                _sendPhase = 2;

                var uploadProgress = new Progress<string>(s =>
                {
                    _sendPenumbraModStatusIsError = false;
                    _sendPenumbraModStatusText = s ?? string.Empty;
                });

                lock (_uploadStateLock)
                {
                    _currentUploadHashes.Clear();
                    _currentUploadHashes.UnionWith(hashesToUpload);
                    _uploadStartTime = DateTime.UtcNow;
                }

                var uploadResult = await _fileUploadManager.UploadFilesForUsers(
                    hashesToUpload,
                    recipients,
                    uploadProgress,
                    token,
                    hashToModName,
                    modInfoByHash.Values.ToList()).ConfigureAwait(false);

                if (uploadResult.LocallyMissingHashes.Count > 0 || uploadResult.ForbiddenHashes.Count > 0 || uploadResult.FailedHashes.Count > 0)
                {
                    var all = uploadResult.LocallyMissingHashes
                        .Concat(uploadResult.ForbiddenHashes)
                        .Concat(uploadResult.FailedHashes)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    _sendPenumbraModStatusIsError = true;
                    _sendPenumbraModStatusText = "Upload failed or forbidden for: " + string.Join(", ", all);
                    return;
                }

                if (uploadResult.SkippedTooLargeHashes.Count > 0)
                {
                    _sendPenumbraModStatusIsError = true;
                    _sendPenumbraModStatusText = "Some mod packages exceed 1GB and were skipped (cannot be uploaded): " + string.Join(", ", uploadResult.SkippedTooLargeHashes);
                    return;
                }

                _sendPenumbraModStatusIsError = false;
                _sendPenumbraModStatusText = "Upload finished. Recipients will be notified automatically."
                    + (tooLargeMods.Count > 0
                        ? $" Skipped over the {UiSharedService.ByteToString(FileUploadManager.MaxUploadSizeBytes)} limit: " + string.Join(", ", tooLargeMods)
                        : string.Empty);
                _sendPhase = 3;
                _pendingSelectionReset = true;
            }
            catch (OperationCanceledException)
            {
                _sendPenumbraModStatusIsError = false;
                _sendPenumbraModStatusText = "Cancelled.";
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("FilesSend failed", StringComparison.Ordinal))
            {
                _sendPenumbraModStatusIsError = true;
                _sendPenumbraModStatusText = "Upload request failed: " + ex.Message;
                _logger.LogWarning(ex, "FilesSend failed during Send Penumbra Mod");
            }
            catch (Exception ex)
            {
                _sendPenumbraModStatusIsError = true;
                _sendPenumbraModStatusText = "Unexpected error during send: " + ex.Message;
                _logger.LogWarning(ex, "Unexpected error during Send Penumbra Mod for multiple recipients");
            }
            finally
            {
                if (createdCacheEntries.Count > 0)
                {
                    foreach (var entry in createdCacheEntries)
                    {
                        if (entry == null || !entry.IsCacheEntry)
                        {
                            continue;
                        }

                        var resolvedPath = entry.ResolvedFilepath;
                        var safeToRemoveDb = false;

                        if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
                        {
                            safeToRemoveDb = true;
                        }
                        else
                        {
                            try
                            {
                                File.Delete(resolvedPath);
                                safeToRemoveDb = true;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "Failed to delete cached PMP {path}", resolvedPath);
                            }
                        }

                        if (safeToRemoveDb)
                        {
                            try
                            {
                                _fileCacheManager.RemoveHashedFile(entry.Hash, entry.PrefixedFilePath);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "Failed to remove cached PMP entry {hash}:{path}", entry.Hash, entry.PrefixedFilePath);
                            }
                        }
                    }

                    try
                    {
                        _fileCacheManager.WriteOutFullCsv();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Failed to persist cache database after cached PMP cleanup");
                    }
                }

                _isSendingPenumbraMod = false;
                lock (_uploadStateLock)
                {
                    _uploadStartTime = null;
                    _currentUploadHashes.Clear();
                }
                try { _sendPenumbraModCts?.Dispose(); }
                catch (Exception ex) { _logger.LogDebug(ex, "Failed to dispose SendPenumbraMod cancellation token source"); }
                _sendPenumbraModCts = null;
            }
        }, token);

        _ = sendTask.ContinueWith(t =>
        {
            _logger.LogError(t.Exception, "Unobserved exception in StartSendPenumbraMods task");
        }, TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task<string?> CreateTemporaryPmpFromCurrentModStateAsync(string modFolderName, CancellationToken token)
    {
        await Task.Yield();
        try
        {
            var root = _shrinkuPenumbraIpc.ModDirectory;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(modFolderName))
            {
                return null;
            }

            var modAbs = Path.Combine(root, modFolderName);
            if (!Directory.Exists(modAbs))
            {
                return null;
            }

            var cacheFolder = _configService.Current.CacheFolder;
            if (string.IsNullOrWhiteSpace(cacheFolder))
            {
                return null;
            }

            var tempDir = Path.Combine(cacheFolder, "temp_mod_send");
            Directory.CreateDirectory(tempDir);

            var tempPath = Path.Combine(tempDir, $"{Guid.NewGuid():N}.pmp");
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                CreateDeterministicZip(modAbs, tempPath, token);
            }, token).ConfigureAwait(false);

            return tempPath;
        }
        catch
        {
            return null;
        }
    }

    private static void CreateDeterministicZip(string sourceDirectory, string destinationArchive, CancellationToken token)
    {
        var files = Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.Ordinal);

        using var zipToOpen = new FileStream(destinationArchive, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(zipToOpen, ZipArchiveMode.Create);

        var sourceDirLen = sourceDirectory.Length;
        if (!sourceDirectory.EndsWith(Path.DirectorySeparatorChar) && !sourceDirectory.EndsWith(Path.AltDirectorySeparatorChar))
        {
            sourceDirLen++;
        }

        var fixedTime = new DateTimeOffset(2022, 1, 1, 0, 0, 0, TimeSpan.Zero);

        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var relPath = file.Length > sourceDirLen ? file.Substring(sourceDirLen) : Path.GetFileName(file);
            relPath = relPath.Replace('\\', '/');

            var entry = archive.CreateEntry(relPath, CompressionLevel.Fastest);
            entry.LastWriteTime = fixedTime;

            using var entryStream = entry.Open();
            using var fileStream = File.OpenRead(file);
            fileStream.CopyTo(entryStream);
        }
    }

    private static string? GetLatestExistingFile(IEnumerable<string> filePaths)
    {
        string? best = null;
        DateTime bestTime = DateTime.MinValue;

        foreach (var path in filePaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                continue;
            }

            var writeTime = File.GetLastWriteTimeUtc(path);
            if (best == null || writeTime > bestTime)
            {
                best = path;
                bestTime = writeTime;
            }
        }

        return best;
    }

    private static string? NormalizeOptionalText(string? value, bool removeBackticks)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim();
        if (removeBackticks && normalized.IndexOf(WebsiteBacktick, StringComparison.Ordinal) >= 0)
        {
            normalized = normalized.Replace(WebsiteBacktick.ToString(), string.Empty, StringComparison.Ordinal).Trim();
        }

        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static string NormalizeRequiredText(string? value, string fallback, bool removeBackticks)
    {
        var normalized = NormalizeOptionalText(value, removeBackticks);
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            return normalized;
        }

        normalized = NormalizeOptionalText(fallback, removeBackticks: false);
        return normalized ?? string.Empty;
    }

    private static string? ComputeModFolderHash(string modAbsolutePath, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(modAbsolutePath))
        {
            return null;
        }

        var root = Path.GetFullPath(modAbsolutePath);
        if (!Directory.Exists(root))
        {
            return null;
        }

        var files = new List<string>(4096);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            files.Add(file);
        }

        files.Sort(StringComparer.Ordinal);

        using var sha1 = SHA1.Create();
        for (int i = 0; i < files.Count; i++)
        {
            token.ThrowIfCancellationRequested();

            var file = files[i];
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');

            long length;
            try
            {
                length = new FileInfo(file).Length;
            }
            catch
            {
                length = 0;
            }

            var fileHash = ComputeFileSha1HexUpper(file, token);
            var line = $"{relative}|{length}|{fileHash}";
            var bytes = Encoding.UTF8.GetBytes(line);
            sha1.TransformBlock(bytes, 0, bytes.Length, null, 0);
            sha1.TransformBlock(_newLineUtf8, 0, _newLineUtf8.Length, null, 0);
        }

        sha1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha1.Hash ?? Array.Empty<byte>());
    }

    private static string ComputeFileSha1HexUpper(string filePath, CancellationToken token)
    {
        using var sha1 = SHA1.Create();
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            sha1.TransformBlock(buffer, 0, read, null, 0);
        }

        sha1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha1.Hash ?? Array.Empty<byte>());
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _shrinkuPenumbraIpc.ModAdded -= OnPenumbraModAdded;
            _shrinkuPenumbraIpc.ModDeleted -= OnPenumbraModDeleted;
            _shrinkuPenumbraIpc.ModMoved -= OnPenumbraModMoved;
            _shrinkuPenumbraIpc.ModPathChanged -= OnPenumbraModPathChanged;
            try { _sizeEstimateCts?.Cancel(); }
            catch (Exception ex) { _logger.LogDebug(ex, "Failed to cancel package-size estimate"); }
            try { _sizeEstimateCts?.Dispose(); }
            catch (Exception ex) { _logger.LogDebug(ex, "Failed to dispose package-size estimate cts"); }
            _sizeEstimateCts = null;
        }

        base.Dispose(disposing);
    }
}
