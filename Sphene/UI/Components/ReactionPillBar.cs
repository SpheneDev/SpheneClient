using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Sphene.UI.Design;

namespace Sphene.UI.Components;

/// <summary>
/// The reactions capsule - pill of emoji chips (sprite+count, own accent-lit) with a trailing ghost add button.
/// Drawlist-based: hit zones return as rects; hidden chips collapse into an overflow count.
/// </summary>
internal static class ReactionPillBar
{
    /// <summary>Vertical air inside the capsule, scaled - total height is lineH + 2x pad.</summary>
    public static float PadY(float scale) => 3.5f * scale;

    public static float Height(float lineH, float scale)
        => lineH + 2f * PadY(scale);

    /// <summary>
    /// Noto Sans cap-height ratio - digit ink spans baseline-capH to baseline, so optical centering needs the cap geometry,
    /// not the line box.
    /// </summary>
    private const float CapHeightRatio = 0.71f;

    /// <summary>AddText y position so digit/capital ink lands optically centered on centerY - line-box centering floats digits high.</summary>
    public static float OpticalTextY(float centerY, float lineH)
    {
        var ascent = ImGui.GetFont().Ascent;
        var capH = lineH * CapHeightRatio;
        return centerY - (ascent - capH * 0.5f);
    }

    /// <summary>Width of a FontAwesome icon rendered at pill glyph height - measure and draw share this ratio so capsules wrap exactly.</summary>
    public static float CenteredIconWidth(FontAwesomeIcon icon, float lineH)
        => IconGlyphH(lineH) * IconWidthRatio(icon);

    /// <summary>Glyph height for icons inside pills - slightly under the line height for air to the capsule edge.</summary>
    public static float IconGlyphH(float lineH) => lineH * 0.90f;

    private static float IconWidthRatio(FontAwesomeIcon icon)
    {
        using (SpheneUI.Icons.PushFont())
        {
            return ImGui.CalcTextSize(icon.ToIconString()).X
                / MathF.Max(1f, ImGui.GetTextLineHeight());
        }
    }

    /// <summary>
    /// Draws a FontAwesome icon with its em box centered on centerY at x; returns consumed width -
    /// every icon shares the same treatment so per-glyph shapes stay aligned.
    /// </summary>
    public static float DrawCenteredIcon(ImDrawListPtr drawList, FontAwesomeIcon icon,
        float x, float centerY, float lineH, uint col)
    {
        var glyphH = IconGlyphH(lineH);
        var w = glyphH * IconWidthRatio(icon);
        drawList.AddText(UiBuilder.IconFont, glyphH,
            new Vector2(x, centerY - glyphH * 0.5f), col, icon.ToIconString());
        return w;
    }

    internal readonly record struct ChipHit(string Emoji, bool ByMe, Vector4 Rect);

    internal static bool Contains(Vector4 rect, Vector2 point) => rect != Vector4.Zero
        && point.X >= rect.X && point.X < rect.Z && point.Y >= rect.Y && point.Y < rect.W;

    /// <summary>
    /// Chip tooltip shows the emoji glyph itself, not the catalog name -
    /// the names carry an "E0.6"-style version tag and raw-glyph tofu;
    /// AttachTooltip renders the sequence as an inline sprite.
    /// </summary>
    internal static string ChipTooltip(ChipHit chip)
        => chip.ByMe ? $"Remove your {chip.Emoji} reaction" : $"React with {chip.Emoji}";

    private static float ChipWidth(int count, float lineH, float scale)
        => lineH + 4f * scale + ImGui.CalcTextSize(count.ToString()).X;

    /// <summary>Width the capsule occupies for these chips within maxWidth - runs the same drop pass as Draw so overlay hit zones match exactly.</summary>
    public static float MeasureWidth(float lineH, float scale,
        IReadOnlyList<(string Emoji, int Count, bool ByMe)> chips, bool clickable,
        float maxWidth)
        => Measure(lineH, scale, chips, clickable, maxWidth).Width;

    /// <summary>Capsule width plus the leading-chip count surviving the clamp - the single layout computation both Draw and overlay sizing use.</summary>
    private static (float Width, int Visible) Measure(float lineH, float scale,
        IReadOnlyList<(string Emoji, int Count, bool ByMe)> chips, bool clickable,
        float maxWidth)
    {
        var segGap = 6f * scale;
        var padX = 8f * scale;
        var addW = clickable ? AddWidth(lineH, scale) : 0f;
        var widths = new List<float>(chips.Count);
        foreach (var chip in chips)
        {
            widths.Add(ChipWidth(chip.Count, lineH, scale));
        }
        float chipsW = 0f;
        for (var i = 0; i < widths.Count; i++)
        {
            chipsW += widths[i] + (i > 0 ? segGap : 0f);
        }
        float PillWidth()
        {
            var hidden = chips.Count - widths.Count;
            var inner = chipsW;
            if (hidden > 0) inner += (inner > 0f ? segGap : 0f) + ImGui.CalcTextSize(hidden + "...").X;
            if (addW > 0f) inner += (inner > 0f ? segGap : 0f) + addW;
            return padX * 2f + inner;
        }
        while (widths.Count > 0 && PillWidth() > maxWidth)
        {
            chipsW -= widths[^1] + (widths.Count > 1 ? segGap : 0f);
            widths.RemoveAt(widths.Count - 1);
        }
        var width = PillWidth();
        if (width <= maxWidth && (chips.Count > 0 || clickable)) return (width, widths.Count);
        var addOnly = 2f * padX + addW;
        return (clickable && addOnly <= maxWidth ? addOnly : 0f, 0);
    }

    /// <summary>Add-affordance width - the smiley+plus composite plus margins, shared by measure and draw.</summary>
    private static float AddWidth(float lineH, float scale)
    {
        var smileyH = lineH * 0.80f;
        var smileyW = smileyH * IconWidthRatio(FontAwesomeIcon.Smile);
        var plusH = smileyH * 0.72f;
        var plusW = plusH * (ImGui.CalcTextSize("+").X
            / MathF.Max(1f, ImGui.GetTextLineHeight()));
        return smileyW + plusW * 0.75f + 5f * scale * 2f;
    }

    /// <summary>Draws the capsule at pos and reports the add-button hit rect plus one rect per visible chip; returns the used width.</summary>
    public static float Draw(ImDrawListPtr drawList, Vector2 pos, float maxWidth,
        float lineH, float scale, Vector4 accent,
        IReadOnlyList<(string Emoji, int Count, bool ByMe)> chips, bool clickable,
        out Vector4 addRect, List<ChipHit>? chipRects)
    {
        var mutedU = SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted);
        var accentU = SpheneUI.ColorUtils.ToU32(accent);
        var surfaceU = SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.Surface);
        var borderU = SpheneUI.ColorUtils.ToU32(new Vector4(
            SpheneUI.Colors.Border.X, SpheneUI.Colors.Border.Y,
            SpheneUI.Colors.Border.Z, 0.35f));
        var padY = PadY(scale);
        var pillH = lineH + 2f * padY;
        var contentY = pos.Y + padY;
        var centerY = pos.Y + pillH * 0.5f;
        var iconGap = 4f * scale;
        var segGap = 6f * scale;
        var padX = 8f * scale;
        var chipH = lineH;
        addRect = Vector4.Zero;

        var smileyGlyph = FontAwesomeIcon.Smile.ToIconString();
        var smileyH = chipH * 0.80f;
        // Measure in the icon font itself - ambient measurement yields the fallback width and the plus badge lands off the smiley.
        var smileyW = smileyH * IconWidthRatio(FontAwesomeIcon.Smile);
        var plusH = smileyH * 0.72f;
        var plusW = plusH * (ImGui.CalcTextSize("+").X
            / MathF.Max(1f, ImGui.GetTextLineHeight()));
        var addMargin = 5f * scale;
        var addW = clickable ? smileyW + plusW * 0.75f + addMargin * 2f : 0f;
        var measured = Measure(lineH, scale, chips, clickable, maxWidth);
        var pillW = measured.Width;
        if (pillW <= 0f) return 0f;
        var widths = new List<float>(measured.Visible);
        for (var c = 0; c < measured.Visible; c++)
        {
            widths.Add(ChipWidth(chips[c].Count, chipH, scale));
        }

        drawList.AddRectFilled(pos, pos + new Vector2(pillW, pillH), surfaceU, pillH * 0.5f);
        drawList.AddRect(pos, pos + new Vector2(pillW, pillH), borderU,
            pillH * 0.5f, ImDrawFlags.None, 1f);

        var rx = pos.X + padX;
        for (var c = 0; c < widths.Count; c++)
        {
            var chip = chips[c];
            var cw = widths[c];
            var chipHovered = clickable && ImGui.IsMouseHoveringRect(
                new Vector2(rx, pos.Y), new Vector2(rx + cw, pos.Y + pillH));
            if (chipHovered || chip.ByMe)
            {
                drawList.AddRectFilled(new Vector2(rx - 2f * scale, pos.Y + 2f),
                    new Vector2(rx + cw + 2f * scale, pos.Y + pillH - 2f),
                    SpheneUI.ColorUtils.ToU32(new Vector4(accent.X, accent.Y,
                        accent.Z, accent.W * (chipHovered ? 0.28f : 0.14f))),
                    3f * scale);
            }
            if (chipHovered)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }
            SpheneUI.Emoji.SpriteAt(drawList, new Vector2(rx, contentY), chipH, chip.Emoji);
            drawList.AddText(new Vector2(rx + chipH + iconGap, OpticalTextY(centerY, lineH)),
                chipHovered || chip.ByMe ? accentU : mutedU, chip.Count.ToString());
            if (clickable)
            {
                chipRects?.Add(new(chip.Emoji, chip.ByMe, new Vector4(rx, pos.Y, rx + cw, pos.Y + pillH)));
            }
            rx += cw + segGap;
        }
        var hidden = chips.Count - widths.Count;
        if (hidden > 0 && (widths.Count > 0 || !clickable || pillW > 2f * padX + addW))
        {
            var more = hidden + "...";
            drawList.AddText(new Vector2(rx, OpticalTextY(centerY, lineH)), mutedU, more);
            rx += ImGui.CalcTextSize(more).X + segGap;
        }
        if (clickable)
        {
            // Ghost add-reaction button: muted at rest, tonal plate + accent glyphs on hover.
            var addX = rx;
            var addHovered = ImGui.IsMouseHoveringRect(
                new Vector2(addX, pos.Y + 1f), new Vector2(addX + addW, pos.Y + pillH - 1f));
            var glyphCol = addHovered ? accentU : mutedU;
            if (addHovered)
            {
                drawList.AddRectFilled(new Vector2(addX, pos.Y + 2f),
                    new Vector2(addX + addW, pos.Y + pillH - 2f),
                    SpheneUI.ColorUtils.ToU32(new Vector4(accent.X, accent.Y,
                        accent.Z, accent.W * 0.16f)), (pillH - 4f) * 0.5f);
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }
            var smileyX = addX + addMargin;
            var smileyY = centerY - smileyH * 0.5f;
            drawList.AddText(UiBuilder.IconFont, smileyH,
                new Vector2(smileyX, smileyY), glyphCol, smileyGlyph);
            drawList.AddText(ImGui.GetFont(), plusH,
                new Vector2(smileyX + smileyW - plusW * 0.55f,
                    smileyY + smileyH - plusH * 0.78f),
                glyphCol, "+");
            addRect = new Vector4(addX, pos.Y, addX + addW, pos.Y + pillH);
        }
        return pillW;
    }

    /// <summary>
    /// One stats-capsule segment: icon with optional count - active renders accent;
    /// clickable segments report a hit rect and tint on hover.
    /// </summary>
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Auto)]
    public readonly record struct StatsSegment(
        FontAwesomeIcon Icon, int? Count, bool Active, bool Clickable);

    /// <summary>Width the stats capsule will occupy - shared by measure and draw so hit zones match.</summary>
    public static float MeasureStatsWidth(float lineH, float scale,
        IReadOnlyList<StatsSegment> segments)
    {
        var iconGap = 4f * scale;
        var segGap = 10f * scale;
        var padX = 8f * scale;
        var w = padX * 2f;
        for (var i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            var num = s.Count is > 0 ? s.Count.Value.ToString() : null;
            w += CenteredIconWidth(s.Icon, lineH)
                + (num != null ? iconGap + ImGui.CalcTextSize(num).X : 0f)
                + (i > 0 ? segGap : 0f);
        }
        return w;
    }

    /// <summary>Stats capsule (like/comment/views) - clickable segments report (slot, rect); shares the reactions capsule's geometry.</summary>
    public static float DrawStats(ImDrawListPtr drawList, Vector2 pos,
        float lineH, float scale, Vector4 accent,
        IReadOnlyList<StatsSegment> segments,
        List<(int Slot, Vector4 Rect)>? hitRects)
    {
        var mutedU = SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted);
        var accentU = SpheneUI.ColorUtils.ToU32(accent);
        var surfaceU = SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.Surface);
        var borderU = SpheneUI.ColorUtils.ToU32(new Vector4(
            SpheneUI.Colors.Border.X, SpheneUI.Colors.Border.Y,
            SpheneUI.Colors.Border.Z, 0.35f));
        var iconGap = 4f * scale;
        var segGap = 10f * scale;
        var padX = 8f * scale;
        var pillH = Height(lineH, scale);
        var centerY = pos.Y + pillH * 0.5f;
        var pillW = MeasureStatsWidth(lineH, scale, segments);

        drawList.AddRectFilled(pos, pos + new Vector2(pillW, pillH),
            surfaceU, pillH * 0.5f);
        drawList.AddRect(pos, pos + new Vector2(pillW, pillH), borderU,
            pillH * 0.5f, ImDrawFlags.None, 1f);

        var cx = pos.X + padX;
        for (var i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            var num = s.Count is > 0 ? s.Count.Value.ToString() : null;
            var segW = CenteredIconWidth(s.Icon, lineH)
                + (num != null ? iconGap + ImGui.CalcTextSize(num).X : 0f);
            var hovered = s.Clickable && ImGui.IsMouseHoveringRect(
                new Vector2(cx, pos.Y), new Vector2(cx + segW, pos.Y + pillH));
            var col = hovered || s.Active ? accentU : mutedU;
            var gw = DrawCenteredIcon(drawList, s.Icon, cx, centerY, lineH, col);
            if (num != null)
            {
                drawList.AddText(new Vector2(cx + gw + iconGap,
                    OpticalTextY(centerY, lineH)), col, num);
            }
            if (hovered)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }
            if (s.Clickable)
            {
                hitRects?.Add((i, new Vector4(cx, pos.Y, cx + segW, pos.Y + pillH)));
            }
            cx += segW + segGap;
        }
        return pillW;
    }
}
