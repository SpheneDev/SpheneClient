using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Sphene.PlayerData.Pairs;
using Sphene.UI.Handlers;
using System.Collections.Immutable;
using System.Numerics;
using Sphene.UI.Design;

namespace Sphene.UI.Components;

public abstract class DrawFolderBase : IDrawFolder
{
    public IImmutableList<DrawUserPair> DrawPairs { get; init; }
    internal string FolderId => _id;
    protected readonly string _id;
    protected readonly IImmutableList<Pair> _allPairs;
    protected readonly TagHandler _tagHandler;
    protected readonly UiSharedService _uiSharedService;
    protected readonly float _widthOffset;
    protected readonly bool _isSyncshellFolder;
    private float _menuWidth = -1;
    public virtual int OnlinePairs => DrawPairs.Count(u => u.Pair.IsOnline);
    public virtual int TotalPairs => _allPairs.Count;

    protected DrawFolderBase(string id, IImmutableList<DrawUserPair> drawPairs,
        IImmutableList<Pair> allPairs, TagHandler tagHandler, UiSharedService uiSharedService, float widthOffset = 0f, bool isSyncshellFolder = false)
    {
        _id = id;
        DrawPairs = drawPairs;
        _allPairs = allPairs;
        _tagHandler = tagHandler;
        _uiSharedService = uiSharedService;
        _widthOffset = widthOffset;
        _isSyncshellFolder = isSyncshellFolder;
    }

    protected abstract bool RenderIfEmpty { get; }
    protected abstract bool RenderMenu { get; }

    protected float FolderWidth => _isSyncshellFolder ? UiSharedService.GetSyncshellFolderWidth(_widthOffset) : UiSharedService.GetBaseFolderWidth(_widthOffset);

    /// <summary>Whether the header shows the online/total count pill.</summary>
    protected virtual bool ShowCountBadge => true;

    /// <summary>Accent tinting the header zone inside the shared surface -
    /// per-folder semantics (offline reads warm, the rest stays accent).</summary>
    protected virtual Vector4 SurfaceHeaderAccent => SpheneTheme.Current.CompactAccent;

    /// <summary>Whether the folder is currently expanded.</summary>
    internal bool IsOpen => _tagHandler.IsTagOpen(_id);

    /// <summary>Whether the folder has visible rows to show when expanded.</summary>
    internal bool HasVisiblePairs => DrawPairs.Any();

    /// <summary>Body indent shared by the folder body - the consistent inner
    /// group margin the rows keep from their parent surface.</summary>
    internal static float BodyIndent => 10f * SpheneUI.Scale;

    /// <summary>Right inset folder bodies keep from their parent surface -
    /// mirrors <see cref="BodyIndent"/> so rows sit symmetric inside it.</summary>
    private static float RowBodyRightInset => 10f * SpheneUI.Scale;

    public virtual void Draw()
    {
        if (!RenderIfEmpty && !DrawPairs.Any()) return;

        using var id = ImRaii.PushId("folder_" + _id);
        var open = _tagHandler.IsTagOpen(_id);
        if (!open)
        {
            // collapsed: the shared surface contracts to just the header band
            DrawFolderHeader();
            return;
        }

        // Expanded: the header stays the exact same standalone glass pill as
        // in the collapsed state - full border all around, nothing about it
        // changes. The group body grows out from underneath it: a border-only
        // outline in the uniform group color whose top edge hides behind the
        // opaque pill, so the sides read as continuous edges emerging from
        // the header. The body interior stays transparent - rows rest on the
        // window backdrop.
        var theme = SpheneTheme.Current;
        var dl = ImGui.GetWindowDrawList();
        var width = MathF.Max(1f, SpheneUI.Controls.BoundedAvailX());
        var surfMin = ImGui.GetCursorScreenPos();
        var headerH = ImGui.GetFrameHeight() + 3f * SpheneUI.Scale;

        dl.ChannelsSplit(2);
        dl.ChannelsSetCurrent(1);
        DrawFolderHeader();
        DrawSharedBody();
        ImGui.Dummy(new Vector2(1f, SpheneUI.Spacing.X4.Scaled));

        var surfMax = new Vector2(surfMin.X + width,
            ImGui.GetCursorScreenPos().Y - ImGui.GetStyle().ItemSpacing.Y);
        dl.ChannelsSetCurrent(0);
        var rounding = MathF.Min(MathF.Min(theme.CompactChildRounding, 6f * SpheneUI.Scale),
            (surfMax.Y - surfMin.Y) * 0.5f);
        var borderTone = SpheneUI.CompactGlass.UniformGroupBorder(theme.CompactAccent);
        var bodyMin = new Vector2(surfMin.X, surfMin.Y + headerH * 0.5f);
        SpheneUI.CompactGlass.GlowBorder(dl, bodyMin, surfMax, rounding, borderTone, 0.14f);
        SpheneUI.CompactGlass.VerticalGradientBorder(dl, bodyMin, surfMax, rounding,
            SpheneUI.ColorUtils.LerpColor(borderTone, SpheneUI.CompactGlass.Brighten(borderTone, 0.3f), 0.35f),
            0.55f, 0.55f * 0.30f);
        dl.ChannelsMerge();

        // resume the layout flow just below the surface
        ImGui.SetCursorScreenPos(new Vector2(surfMin.X,
            surfMax.Y + ImGui.GetStyle().ItemSpacing.Y));
    }

    /// <summary>The expanded body inside the shared surface: indented rows or
    /// the empty message, with no separating rules between them. Rows keep the
    /// body margin on both sides - the right bound is pulled in from the
    /// active content bound so the row edge does not glue to the surface edge.
    /// <paramref name="applyIndent"/> is false inside nested containers where
    /// the caller already positioned the body; <paramref name="insetFromBound"/>
    /// is false when the caller already pushed the exact row bound.</summary>
    internal void DrawSharedBody(bool applyIndent = true, bool insetFromBound = true)
    {
        var bound = SpheneUI.Layout.ContentRightBound;
        var boundPushed = bound > 0f && insetFromBound;
        if (boundPushed)
        {
            SpheneUI.ContentBounds.Push(new Vector2(
                SpheneUI.Layout.ContentLeftBound > 0f
                    ? SpheneUI.Layout.ContentLeftBound
                    : ImGui.GetCursorScreenPos().X,
                bound - RowBodyRightInset));
        }
        try
        {
            if (applyIndent)
            {
                using var indent = ImRaii.PushIndent(BodyIndent, false);
                DrawBodyContent();
            }
            else
            {
                DrawBodyContent();
            }
        }
        finally
        {
            if (boundPushed)
            {
                SpheneUI.ContentBounds.Pop();
            }
        }
    }

    private void DrawBodyContent()
    {
        if (DrawPairs.Any())
        {
            foreach (var item in DrawPairs)
            {
                item.DrawPairedClient();
            }
        }
        else
        {
            DrawEmptyFolderMessage();
        }
    }

    /// <summary>The collapse header merged into a host container's top edge -
    /// the nested syncshell container shows the same header-zone treatment as
    /// the parent group surface, not an inset band.</summary>
    internal void DrawMergedHeader() => DrawFolderHeader();

    /// <summary>Header-zone accent tone for the hosting surface.</summary>
    internal Vector4 HeaderAccent => SurfaceHeaderAccent;

    /// <summary>
    /// A compact informational strip for an expanded folder with nothing to
    /// show - drawn INSIDE the owning container's surface (the nested group
    /// container or the shared folder surface), never floating on the
    /// backdrop. The border stays subtle but must be a visible stroke.
    /// </summary>
    internal void DrawStandaloneEmptyState()
    {
        var text = EmptyFolderMessage();
        if (string.IsNullOrEmpty(text)) return;

        // Just the muted line centered inside the container's body - no own
        // background or frame, the container surface carries it.
        var width = MathF.Max(1f, SpheneUI.Controls.BoundedAvailX());
        var min = ImGui.GetCursorScreenPos();
        var h = ImGui.GetTextLineHeight() + 6f * SpheneUI.Scale;
        var textSize = ImGui.CalcTextSize(text);
        ImGui.SetCursorScreenPos(new Vector2(
            min.X + MathF.Max(0f, (width - textSize.X) * 0.5f),
            min.Y + (h - textSize.Y) * 0.5f));
        SpheneUI.Text.Muted(text);
        ImGui.SetCursorScreenPos(new Vector2(min.X, min.Y + h));
    }

    /// <summary>Text of the expanded-but-empty message.</summary>
    protected virtual string EmptyFolderMessage() => "No users (online)";

    /// <summary>Text rendered inside an expanded but empty folder.</summary>
    protected virtual void DrawEmptyFolderMessage()
    {
        SpheneUI.Text.Muted(EmptyFolderMessage());
    }

    /// <summary>
    /// Draws the collapsible folder header band: a rounded, hover-reactive
    /// surface spanning the padded content bound with the caret, folder
    /// icons, count pill, name and right-side buttons. Free areas of the
    /// band toggle the folder; real items keep their own interactions.
    /// With <paramref name="inSurface"/>, the band is the top edge of the
    /// caller's shared parent+body surface: its own chrome is skipped so it
    /// merges into the container instead of reading as a separate band.
    /// </summary>
    protected void DrawFolderHeader(bool inSurface = false)
    {
        var theme = SpheneTheme.Current;
        var scale = SpheneUI.Scale;
        var width = MathF.Max(1f, SpheneUI.Controls.BoundedAvailX());
        var headerH = ImGui.GetFrameHeight() + 3f * scale;


        using (ImRaii.Child("folder__" + _id, new Vector2(width, headerH), false, ImGuiWindowFlags.NoScrollbar))
        {
            var dl = ImGui.GetWindowDrawList();
            var min = ImGui.GetCursorScreenPos();
            var max = min + new Vector2(width, headerH);
            var rowHovered = ImGui.IsWindowHovered();
            var open = _tagHandler.IsTagOpen(_id);

            var rounding = MathF.Min(MathF.Min(theme.CompactChildRounding, 6f * scale), headerH * 0.5f);
            if (!inSurface)
            {
                // collapsed band - same arcane glass family as the expanded
                // surface, so the contracted state doesn't fall back to the
                // old flat look
                SpheneUI.CompactGlass.GlassSurface(dl, min, max, rounding,
                    theme.CompactFrameBg, SurfaceHeaderAccent,
                    glowStrength: rowHovered ? 0.28f : 0.12f,
                    borderAlpha: rowHovered ? 0.7f : (open ? 0.55f : 0.42f));
            }
            else if (rowHovered)
            {
                dl.AddRectFilled(min, max,
                    SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(theme.CompactHover, 0.20f)),
                    rounding, ImDrawFlags.RoundCornersTop);
            }

            var lineTop = min.Y + MathF.Max(0f, (headerH - ImGui.GetFrameHeight()) * 0.5f);
            // caret glyph optically centered in the band - the caret shape
            // sits high inside its line box, so it is positioned by its real
            // glyph size instead of the frame metrics
            var caretGlyph = open ? FontAwesomeIcon.CaretDown : FontAwesomeIcon.CaretRight;
            Vector2 caretSize;
            using (SpheneUI.Icons.PushFont())
            {
                caretSize = ImGui.CalcTextSize(caretGlyph.ToIconString());
            }
            // optical nudge: the caret glyph's visual mass sits high inside
            // its line box - shift it down by a quarter line height so it
            // centers on the text/icons beside it, not on the em box
            // caret-right sits lower inside its em box than caret-down -
            // it needs a slightly stronger upward correction to read centered
            var caretNudge = open ? 0.0f : -0.06f;
            var caretTop = min.Y + MathF.Max(0f, (headerH - caretSize.Y) * 0.5f)
                + caretSize.Y * caretNudge;
            // layout item stays on the normal line top - SameLine must align
            // the rest of the row there, not at the nudged caret position
            ImGui.SetCursorScreenPos(new Vector2(min.X + SpheneUI.Spacing.X8.Scaled, lineTop));
            ImGui.Dummy(new Vector2(caretSize.X, ImGui.GetFrameHeight()));
            // glyph drawn purely visually, optically centered in the band
            dl.AddText(UiBuilder.IconFont, ImGui.GetFontSize(),
                new Vector2(min.X + SpheneUI.Spacing.X8.Scaled, caretTop),
                SpheneUI.ColorUtils.ToU32(open ? theme.CompactAccent : theme.CompactTextSecondary),
                caretGlyph.ToIconString());

            ImGui.SameLine();
            var leftSideEnd = DrawIcon() + ImGui.GetStyle().ItemSpacing.X;

            ImGui.SameLine();
            var rightSideStart = DrawRightSideInternal();

            // draw name
            ImGui.SameLine(leftSideEnd);
            ImGui.AlignTextToFramePadding();
            DrawName(rightSideStart - leftSideEnd);
            var nameMin = ImGui.GetItemRectMin();
            var nameMax = ImGui.GetItemRectMax();

            // row-wide toggle on free header areas only · the name keeps its
            // own click (uid/alias toggle, note edit) and real buttons hover
            // via IsAnyItemHovered
            var mouse = ImGui.GetMousePos();
            var overName = mouse.X >= nameMin.X && mouse.X <= nameMax.X
                && mouse.Y >= nameMin.Y && mouse.Y <= nameMax.Y;
            if (rowHovered && !overName && !ImGui.IsAnyItemHovered()
                && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _tagHandler.SetTagOpen(_id, !open);
            }
        }
    }

    /// <summary>Count pill drawn immediately left of <paramref name="edgeX"/>
    /// (window-local), vertically centered on the header line; returns the
    /// pill's left edge for the name bound.</summary>
    private float DrawCountPillBefore(float edgeX)
    {
        var countText = $"{OnlinePairs}/{TotalPairs}";
        var pillW = SpheneUI.Layout.BadgeWidth(countText);
        var pillH = SpheneUI.Layout.BadgeHeight;
        var padY = MathF.Max(0f, (ImGui.GetFrameHeight() - pillH) * 0.5f);
        var pillLeft = edgeX - pillW;
        ImGui.SameLine(pillLeft);
        var pillPos = ImGui.GetCursorScreenPos() + new Vector2(0f, padY);
        ImGui.SetCursorScreenPos(pillPos);
        SpheneUI.Layout.Badge(countText, SpheneTheme.Current.CompactAccent);
        SpheneUI.AttachTooltip(OnlinePairs + " online" + Environment.NewLine + TotalPairs + " total");
        // the badge's repositioned item leaves CursorPosPrevLine anchored at
        // the pill's centered offset - re-anchor the line start to the row top
        ImGui.SetCursorScreenPos(new Vector2(pillPos.X + pillW, pillPos.Y - padY));
        ImGui.Dummy(Vector2.Zero);
        return pillLeft;
    }

    private bool _disposed;

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            foreach (var drawPair in DrawPairs)
            {
                drawPair.Dispose();
            }
        }
        _disposed = true;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected abstract float DrawIcon();

    protected abstract void DrawMenu(float menuWidth);

    protected abstract void DrawName(float width);

    protected abstract float DrawRightSide(float currentRightSideX);

    protected float DrawRightSideInternal()
    {
        var barButtonSize = SpheneUI.Icons.ButtonSize(FontAwesomeIcon.EllipsisV);
        // Use container-relative positioning for buttons · the rightmost
        // element keeps the same content inset the pair rows use
        var containerWidth = SpheneUI.Controls.BoundedAvailX();
        var actualWindowEndX = ImGui.GetCursorPosX() + containerWidth;
        // mirror the caret's left inset (Spacing.X8) so the header band keeps
        // the same distance on both sides
        var rightEdge = actualWindowEndX - SpheneUI.Spacing.X8.Scaled;
        var spacingX = ImGui.GetStyle().ItemSpacing.X;

        var rightSideStart = rightEdge - (RenderMenu ? barButtonSize.X + spacingX : 0f);

        if (RenderMenu)
        {
            ImGui.SameLine(rightEdge - barButtonSize.X);
            if (SpheneUI.Icons.Button(FontAwesomeIcon.EllipsisV))
            {
                ImGui.OpenPopup("User Flyout Menu");
            }
            using (SpheneUI.Theme.ContextMenuScope())
            {
                if (SpheneUI.Popups.BeginStyled("User Flyout Menu"))
                {
                    using (ImRaii.PushId($"buttons-{_id}")) DrawMenu(_menuWidth);
                    _menuWidth = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
                    SpheneUI.Popups.EndStyled();
                }
                else
                {
                    _menuWidth = 0;
                }
            }
        }

        var leftmost = DrawRightSide(rightSideStart);
        if (!ShowCountBadge) return leftmost;
        // count pill sits directly left of the action cluster
        return DrawCountPillBefore(leftmost - spacingX);
    }

    public void RefreshIcons()
    {
        // Refresh icons for all DrawUserPair instances without recreating them
        foreach (var drawPair in DrawPairs)
        {
            drawPair.RefreshIcon();
        }
    }
}
