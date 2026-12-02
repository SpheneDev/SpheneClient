using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Sphene.UI.Handlers;
using System.Collections.Immutable;
using System.Numerics;
using Sphene.UI.Design;

namespace Sphene.UI.Components;

public class DrawGroupedGroupFolder : IDrawFolder
{
    private readonly IEnumerable<IDrawFolder> _groups;
    private readonly TagHandler _tagHandler;
    public IImmutableList<DrawUserPair> DrawPairs => throw new NotSupportedException();
    public int OnlinePairs => _groups.SelectMany(g => g.DrawPairs).Where(g => !g.Pair.IsEffectivelyOffline).DistinctBy(g => g.Pair.UserData.UID).Count();
    public int TotalPairs => _groups.Sum(g => g.TotalPairs);

    public DrawGroupedGroupFolder(IEnumerable<IDrawFolder> groups, TagHandler tagHandler)
    {
        _groups = groups;
        _tagHandler = tagHandler;
    }

    public void Draw()
    {
        if (!_groups.Any()) return;

        const string id = "__folder_syncshells";
        using var pushId = ImRaii.PushId(id);
        var open = _tagHandler.IsTagOpen(id);
        if (!open)
        {
            // collapsed: the shared surface contracts to just the header band
            DrawParentHeader(id, inSurface: false);
            return;
        }

        // Expanded: the parent header and the nested group content share ONE
        // containing surface — the body grows out of the header with no gap
        // and no separating rules; each syncshell is a nested collapse
        // container with the same surface treatment as the parent.
        var theme = SpheneTheme.Current;
        var dl = ImGui.GetWindowDrawList();
        var width = MathF.Max(1f, SpheneUI.Controls.BoundedAvailX());
        var surfMin = ImGui.GetCursorScreenPos();
        var headerH = ImGui.GetFrameHeight() + 3f * SpheneUI.Scale;

        // Three channels: 0 = parent surface, 1 = nested group containers,
        // 2 = content. Nested surfaces must paint above the parent fill but
        // below their own header/body content.
        dl.ChannelsSplit(3);
        dl.ChannelsSetCurrent(2);
        DrawParentHeader(id, inSurface: false);
        foreach (var entry in _groups)
        {
            if (entry is DrawFolderBase group)
            {
                DrawNestedGroup(group, surfMin.X, width, dl);
            }
            else
            {
                entry.Draw();
            }
        }
        ImGui.Dummy(new Vector2(1f, SpheneUI.Spacing.X2.Scaled));

        var surfMax = new Vector2(surfMin.X + width,
            ImGui.GetCursorScreenPos().Y - ImGui.GetStyle().ItemSpacing.Y);
        dl.ChannelsSetCurrent(0);
        var rounding = MathF.Min(MathF.Min(theme.CompactChildRounding, 6f * SpheneUI.Scale),
            (surfMax.Y - surfMin.Y) * 0.5f);
        // open parent shell — the border-only outline grows out from
        // underneath the opaque parent pill, uniform color like every group
        var shellAccent = SpheneUI.CompactGlass.VioletShift(theme.CompactAccent, 0.55f);
        var borderTone = SpheneUI.CompactGlass.UniformGroupBorder(theme.CompactAccent);
        var bodyMin = new Vector2(surfMin.X, surfMin.Y + headerH * 0.5f);
        SpheneUI.CompactGlass.GlowBorder(dl, bodyMin, surfMax, rounding, borderTone, 0.12f);
        SpheneUI.CompactGlass.VerticalGradientBorder(dl, bodyMin, surfMax, rounding,
            SpheneUI.ColorUtils.LerpColor(borderTone, SpheneUI.CompactGlass.Brighten(borderTone, 0.3f), 0.35f),
            0.55f, 0.55f * 0.30f);
        // small arcane corner flourishes on the upper outer corners
        SpheneUI.CompactGlass.OrnamentStar4(dl,
            new Vector2(surfMin.X + rounding + 5f * SpheneUI.Scale, surfMin.Y + headerH + 4f * SpheneUI.Scale),
            3f * SpheneUI.Scale, shellAccent, 0.4f);
        dl.ChannelsMerge();

        // resume the layout flow just below the surface
        ImGui.SetCursorScreenPos(new Vector2(surfMin.X,
            surfMax.Y + ImGui.GetStyle().ItemSpacing.Y));
    }

    /// <summary>
    /// One syncshell inside the shared parent surface: a recessed container
    /// that owns BOTH the group's collapse header and its expanded body, so
    /// the body (rows or the empty-state strip) can never float detached on
    /// the window backdrop. Collapsed groups contract to header + padding.
    /// </summary>
    private static void DrawNestedGroup(DrawFolderBase group, float outerLeft, float outerWidth, ImDrawListPtr dl)
    {
        var theme = SpheneTheme.Current;
        var scale = SpheneUI.Scale;
        var contMin = new Vector2(outerLeft + 4f * scale, ImGui.GetCursorScreenPos().Y);
        var contMaxX = outerLeft + outerWidth - 4f * scale;
        var padX = 8f * scale;
        var padBottom = 7f * scale;

        // The nested container is a collapse container like the parent group:
        // its own surface with the group's header row merged into the top edge.
        ImGui.SetCursorScreenPos(contMin);
        SpheneUI.ContentBounds.Push(new Vector2(contMin.X, contMaxX));
        try
        {
            group.DrawMergedHeader();
        }
        finally
        {
            SpheneUI.ContentBounds.Pop();
        }
        var headerH = ImGui.GetItemRectMax().Y - contMin.Y;


        var contentBottom = ImGui.GetItemRectMax().Y;
        if (group.IsOpen)
        {
            var bodyX = contMin.X + padX;
            ImGui.SetCursorScreenPos(new Vector2(bodyX,
                contentBottom + ImGui.GetStyle().ItemSpacing.Y));
            SpheneUI.ContentBounds.Push(new Vector2(bodyX, contMaxX - padX));
            try
            {
                if (group.HasVisiblePairs)
                {
                    group.DrawSharedBody(applyIndent: false, insetFromBound: false);
                    contentBottom = ImGui.GetCursorScreenPos().Y
                        - ImGui.GetStyle().ItemSpacing.Y + padBottom;
                }
                else
                {
                    group.DrawStandaloneEmptyState();
                    contentBottom = ImGui.GetCursorScreenPos().Y + padBottom;
                }
            }
            finally
            {
                SpheneUI.ContentBounds.Pop();
            }
        }
        // collapsed: the container contracts to exactly the header band —
        // matching top-level collapsed folders. Any padding here reads as a
        // leftover body strip because the luminous border outlines it and the
        // header gradient ends in a tonal step right at the band edge.

        var contMax = new Vector2(contMaxX, contentBottom);
        dl.ChannelsSetCurrent(1);
        var rounding = MathF.Min(MathF.Min(theme.CompactChildRounding, 6f * scale),
            (contMax.Y - contMin.Y) * 0.5f);
        // nested child — glass inset slightly brighter than the outer body,
        // so the hierarchy reads as layered depth
        // the nested child speaks electric blue against the parent's violet —
        // same glass language, clearly different voice in the hierarchy
        var childBorder = SpheneUI.CompactGlass.UniformGroupBorder(theme.CompactAccent);
        // collapsed: the header pill already carries complete chrome — the
        // container frame exists only for the expanded state, where it grows
        // out from underneath the pill. Painting it collapsed doubled the
        // border and the glow overshoot read as extra height.
        if (group.IsOpen)
        {
            var childBodyMin = new Vector2(contMin.X, contMin.Y + headerH * 0.5f);
            SpheneUI.CompactGlass.GlowBorder(dl, childBodyMin, contMax, rounding, childBorder, 0.08f);
            SpheneUI.CompactGlass.VerticalGradientBorder(dl, childBodyMin, contMax, rounding,
                SpheneUI.ColorUtils.LerpColor(childBorder, SpheneUI.CompactGlass.Brighten(childBorder, 0.3f), 0.35f),
                0.45f, 0.45f * 0.30f);
        }
        dl.ChannelsSetCurrent(2);

        ImGui.SetCursorScreenPos(new Vector2(outerLeft,
            contMax.Y + ImGui.GetStyle().ItemSpacing.Y));
    }

    /// <summary>
    /// The "All Syncshells" collapse band: caret, count pill and title on a
    /// rounded band. With <paramref name="inSurface"/>, the band is the top
    /// edge of the shared parent+body surface — its own chrome is skipped so
    /// it merges into the container.
    /// </summary>
    private void DrawParentHeader(string id, bool inSurface)
    {
        var theme = SpheneTheme.Current;
        var scale = SpheneUI.Scale;
        var width = MathF.Max(1f, SpheneUI.Controls.BoundedAvailX());
        var headerH = ImGui.GetFrameHeight() + 3f * scale;
        var open = _tagHandler.IsTagOpen(id);

        using (ImRaii.Child("folder__" + id, new Vector2(width, headerH), false, ImGuiWindowFlags.NoScrollbar))
        {
            var dl = ImGui.GetWindowDrawList();
            var min = ImGui.GetCursorScreenPos();
            var rowHovered = ImGui.IsWindowHovered();

            var rounding = MathF.Min(MathF.Min(theme.CompactChildRounding, 6f * scale), headerH * 0.5f);
            if (!inSurface)
            {
                // collapsed parent band — violet shell glass matching the
                // expanded outer surface
                var shellAccent = SpheneUI.CompactGlass.VioletShift(theme.CompactAccent, 0.5f);
                SpheneUI.CompactGlass.GlassSurface(dl, min, min + new Vector2(width, headerH), rounding,
                    theme.CompactFrameBg, shellAccent,
                    glowStrength: rowHovered ? 0.28f : 0.12f,
                    borderAlpha: rowHovered ? 0.7f : 0.5f);
            }
            else if (rowHovered)
            {
                dl.AddRectFilled(min, min + new Vector2(width, headerH),
                    SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(theme.CompactHover, 0.20f)),
                    rounding, ImDrawFlags.RoundCornersTop);
            }

            var lineTop = min.Y + MathF.Max(0f, (headerH - ImGui.GetFrameHeight()) * 0.5f);
            var caretGlyph = open ? FontAwesomeIcon.CaretDown : FontAwesomeIcon.CaretRight;
            Vector2 caretSize;
            using (SpheneUI.Icons.PushFont())
            {
                caretSize = ImGui.CalcTextSize(caretGlyph.ToIconString());
            }
            // optical nudge: the caret glyph's visual mass sits high inside
            // its line box — shift it down by a quarter line height so it
            // centers on the text/icons beside it, not on the em box
            // caret-right sits lower inside its em box than caret-down —
            // it needs a slightly stronger upward correction to read centered
            var caretNudge = open ? 0.0f : -0.06f;
            var caretTop = min.Y + MathF.Max(0f, (headerH - caretSize.Y) * 0.5f)
                + caretSize.Y * caretNudge;
            // layout item stays on the normal line top — SameLine must align
            // the rest of the row there, not at the nudged caret position
            ImGui.SetCursorScreenPos(new Vector2(min.X + SpheneUI.Spacing.X8.Scaled, lineTop));
            ImGui.Dummy(new Vector2(caretSize.X, ImGui.GetFrameHeight()));
            // glyph drawn purely visually, optically centered in the band
            dl.AddText(UiBuilder.IconFont, ImGui.GetFontSize(),
                new Vector2(min.X + SpheneUI.Spacing.X8.Scaled, caretTop),
                SpheneUI.ColorUtils.ToU32(open ? theme.CompactAccent : theme.CompactTextSecondary),
                caretGlyph.ToIconString());

            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            SpheneUI.Icons.Icon(FontAwesomeIcon.UsersRectangle);
            ImGui.SameLine();

            ImGui.AlignTextToFramePadding();
            SpheneUI.Text.Colored("All Syncshells", theme.CompactAllSyncshellsText);

            // count pill right-aligned on the frame line, mirroring the
            // caret's left inset
            var countText = $"{OnlinePairs}/{TotalPairs}";
            var pillW = SpheneUI.Layout.BadgeWidth(countText);
            var pillH = SpheneUI.Layout.BadgeHeight;
            var padY = MathF.Max(0f, (ImGui.GetFrameHeight() - pillH) * 0.5f);
            var pillPos = new Vector2(
                min.X + width - SpheneUI.Spacing.X8.Scaled - pillW, lineTop + padY);
            ImGui.SetCursorScreenPos(pillPos);
            SpheneUI.Layout.Badge(countText, theme.CompactAccent);
            SpheneUI.AttachTooltip(OnlinePairs + " online in all of your joined syncshells" + Environment.NewLine +
                TotalPairs + " pairs combined in all of your joined syncshells");
            ImGui.SetCursorScreenPos(new Vector2(pillPos.X + pillW, lineTop));
            ImGui.Dummy(Vector2.Zero);

            if (rowHovered && !ImGui.IsAnyItemHovered()
                && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _tagHandler.SetTagOpen(id, !open);
            }
        }
    }

    public void RefreshIcons()
    {
        foreach (var group in _groups)
        {
            group.RefreshIcons();
        }
    }

    private bool _disposed;

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            foreach (var group in _groups)
            {
                group.Dispose();
            }
        }
        _disposed = true;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
