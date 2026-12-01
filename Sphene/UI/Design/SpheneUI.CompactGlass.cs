using System.Numerics;
using Dalamud.Bindings.ImGui;
using Sphene.UI.Design;

namespace Sphene.UI.Design;

/// <summary>
/// Procedural dark-fantasy glass drawing primitives for the Compact UI
/// (Arcane Glass Overdrive experiment). Every color derives from the active
/// theme tokens at call time — nothing is hardcoded — so user-configured
/// themes keep ownership of the base palette while the glass treatment
/// adds depth, highlights and luminous edges on top.
/// </summary>
public static partial class SpheneUI
{
    /// <inheritdoc cref="SpheneUI"/>
    public static class CompactGlass
{
    // ------------------------------------------------------------------
    // color derivation
    // ------------------------------------------------------------------

    public static Vector4 Deepen(Vector4 c, float t)
        => SpheneUI.ColorUtils.LerpColor(c, new Vector4(0.04f, 0.04f, 0.10f, c.W), t);

    public static Vector4 Brighten(Vector4 c, float t)
        => SpheneUI.ColorUtils.LerpColor(c, new Vector4(0.85f, 0.80f, 1.0f, c.W), t);

    /// Biases a color toward the violet end of the accent spectrum.
    public static Vector4 VioletShift(Vector4 c, float t)
        => SpheneUI.ColorUtils.LerpColor(c, new Vector4(0.57f, 0.40f, 0.93f, c.W), t);

    /// Biases a color toward the electric-blue end — used to distinguish
    /// nested syncshell children from their violet parent shells.
    public static Vector4 BlueShift(Vector4 c, float t)
        => SpheneUI.ColorUtils.LerpColor(c, new Vector4(0.42f, 0.60f, 1.0f, c.W), t);

    public static uint U32(Vector4 c) => SpheneUI.ColorUtils.ToU32(c);

    // ------------------------------------------------------------------
    // geometry helpers
    // ------------------------------------------------------------------

    /// Segmented circular arc with free sweep direction — 0 = +x, positive
    /// angles rotate clockwise in y-down screen space. The caller must have
    /// the path positioned at the arc start; the first emitted point is the
    /// first interpolated step.
    public static void PathArcSegs(ImDrawListPtr dl, Vector2 center, float radius, float a0, float a1)
    {
        var sweep = a1 - a0;
        var segs = Math.Clamp((int)MathF.Ceiling(MathF.Abs(sweep) / (MathF.PI / 10f)), 2, 16);
        for (var i = 1; i <= segs; i++)
        {
            var a = a0 + sweep * i / segs;
            dl.PathLineTo(new Vector2(center.X + radius * MathF.Cos(a), center.Y + radius * MathF.Sin(a)));
        }
    }

    // ------------------------------------------------------------------
    // glass primitives
    // ------------------------------------------------------------------

    /// <summary>
    /// Vertical gradient inside a rounded rectangle. Drawn per pixel-row so
    /// the silhouette follows the exact corner-circle geometry — no corner
    /// artifacts, no rectangular clipping seams.
    /// </summary>
    public static void FillRoundedVerticalGradient(ImDrawListPtr dl, Vector2 min, Vector2 max,
        float rounding, Vector4 top, Vector4 bottom,
        float topLeftRounding = -1f, float topRightRounding = -1f,
        float bottomLeftRounding = -1f, float bottomRightRounding = -1f,
        float exponent = 1f)
    {
        var height = max.Y - min.Y;
        if (height < 2f) return;
        var rowStep = MathF.Max(1f, MathF.Round(2f * SpheneUI.Scale));
        var r = MathF.Min(rounding, height * 0.5f);
        var rtl = topLeftRounding < 0f ? r : topLeftRounding;
        var rtr = topRightRounding < 0f ? r : topRightRounding;
        var rbl = bottomLeftRounding < 0f ? r : bottomLeftRounding;
        var rbr = bottomRightRounding < 0f ? r : bottomRightRounding;
        for (var y = min.Y; y < max.Y - 0.5f; y += rowStep)
        {
            var rowMid = y + rowStep * 0.5f;
            var t = Math.Clamp((rowMid - min.Y) / height, 0f, 1f);
            // exponent > 1 keeps the color near the top stop longer and then
            // falls off fast — reads as a harder transition into the body
            if (MathF.Abs(exponent - 1f) > 0.001f) t = MathF.Pow(t, exponent);
            var rowColor = U32(SpheneUI.ColorUtils.LerpColor(top, bottom, t));
            var insetL = CornerInset(rowMid, min.Y, max.Y, rtl, rbl);
            var insetR = CornerInset(rowMid, min.Y, max.Y, rtr, rbr);
            var y1 = MathF.Min(y + rowStep, max.Y);
            dl.AddRectFilled(new Vector2(min.X + insetL, y), new Vector2(max.X - insetR, y1), rowColor);
        }
    }

    /// Horizontal inset of a rounded corner circle at a scanline — zero
    /// outside the corner zones, following the exact circle geometry inside.
    private static float CornerInset(float rowMid, float minY, float maxY, float rTop, float rBottom)
    {
        if (rTop > 0.5f && rowMid < minY + rTop)
        {
            var dy = rTop - (rowMid - minY);
            return rTop - MathF.Sqrt(MathF.Max(0f, rTop * rTop - dy * dy));
        }
        if (rBottom > 0.5f && rowMid > maxY - rBottom)
        {
            var dy = rBottom - (maxY - rowMid);
            return rBottom - MathF.Sqrt(MathF.Max(0f, rBottom * rBottom - dy * dy));
        }
        return 0f;
    }

    /// <summary>
    /// Simulated outer glow — a few expanding translucent rounded strokes.
    /// intensity scales the alpha of every layer.
    /// </summary>
    public static void GlowBorder(ImDrawListPtr dl, Vector2 min, Vector2 max,
        float rounding, Vector4 color, float intensity)
    {
        for (var i = 3; i >= 1; i--)
        {
            var alpha = intensity * (0.34f / i);
            if (alpha < 0.01f) continue;
            var expand = i * MathF.Max(1f, SpheneUI.Scale);
            dl.AddRect(min - new Vector2(expand), max + new Vector2(expand),
                U32(SpheneUI.ColorUtils.WithAlpha(color, alpha)),
                rounding + expand, ImDrawFlags.None, MathF.Max(1f, SpheneUI.Scale));
        }
    }

    /// <summary>
    /// Bright inner edge along the top of a rounded surface — the glass
    /// reflection line. Fades toward the sides.
    /// </summary>
    public static void InnerTopHighlight(ImDrawListPtr dl, Vector2 min, Vector2 max,
        float rounding, Vector4 color, float alpha)
    {
        var y = min.Y + 1f;
        var halfPi = MathF.PI / 2f;
        var col = U32(SpheneUI.ColorUtils.WithAlpha(color, alpha));
        dl.PathClear();
        dl.PathLineTo(new Vector2(min.X + rounding, y));
        dl.PathLineTo(new Vector2(max.X - rounding, y));
        dl.PathStroke(col, ImDrawFlags.None, 1f);
        if (rounding > 1f)
        {
            dl.PathClear();
            dl.PathLineTo(new Vector2(min.X + rounding, y));
            PathArcSegs(dl, new Vector2(min.X + rounding, min.Y + rounding), rounding - 0.5f, MathF.PI * 1.5f, MathF.PI);
            dl.PathStroke(col, ImDrawFlags.None, 1f);
            dl.PathClear();
            dl.PathLineTo(new Vector2(max.X - rounding, y));
            PathArcSegs(dl, new Vector2(max.X - rounding, min.Y + rounding), rounding - 0.5f, -halfPi, 0f);
            dl.PathStroke(col, ImDrawFlags.None, 1f);
        }
        // side fade-down — short vertical bright wisps at both upper corners
        var wispCol = U32(SpheneUI.ColorUtils.WithAlpha(color, alpha * 0.45f));
        dl.AddLine(new Vector2(min.X + 1f, min.Y + rounding), new Vector2(min.X + 1f, min.Y + rounding + 3f * SpheneUI.Scale), wispCol);
        dl.AddLine(new Vector2(max.X - 1f, min.Y + rounding), new Vector2(max.X - 1f, min.Y + rounding + 3f * SpheneUI.Scale), wispCol);
    }

    /// <summary>
    /// Rounded border whose alpha fades vertically — bright at the top edge,
    /// quiet at the bottom, so the contour follows the surface gradient
    /// instead of ringing the shape with uniform light. Drawn as clipped
    /// horizontal bands of the same rounded path, so corners and arcs stay
    /// geometrically exact.
    /// </summary>
    public static void VerticalGradientBorder(ImDrawListPtr dl, Vector2 min, Vector2 max,
        float rounding, Vector4 color, float alphaTop, float alphaBottom)
    {
        var height = max.Y - min.Y;
        if (height < 2f) return;
        var band = MathF.Max(1f, MathF.Round(2f * SpheneUI.Scale));
        for (var y = min.Y; y < max.Y - 0.5f; y += band)
        {
            var t = Math.Clamp((y + band * 0.5f - min.Y) / height, 0f, 1f);
            var alpha = alphaTop + (alphaBottom - alphaTop) * t;
            if (alpha < 0.01f) continue;
            dl.PushClipRect(new Vector2(min.X - 1f, y), new Vector2(max.X + 1f, MathF.Min(y + band, max.Y)), true);
            dl.AddRect(min, max, U32(SpheneUI.ColorUtils.WithAlpha(color, alpha)), rounding);
            dl.PopClipRect();
        }
    }

    /// <summary>
    /// Flat header band with a soft dissolve into the body: the band itself
    /// carries no gradient — one even luminous tone edge to edge — and only
    /// below the band edge a gentle fade runs from the band color out into
    /// the body over <paramref name="fadeH"/>.
    /// </summary>
    public static void FlatBandThenFade(ImDrawListPtr dl, Vector2 min, Vector2 max, float rounding,
        float bandH, float fadeH, Vector4 tone, float bandAlpha, float fadeStartAlpha)
    {
        var bandMax = new Vector2(max.X, min.Y + bandH);
        var flat = SpheneUI.ColorUtils.WithAlpha(tone, bandAlpha);
        FillRoundedVerticalGradient(dl, min, bandMax, rounding, flat, flat,
            bottomLeftRounding: 0f, bottomRightRounding: 0f);
        if (fadeH > 1f && fadeStartAlpha > 0.01f)
        {
            FillRoundedVerticalGradient(dl,
                new Vector2(min.X, bandMax.Y), new Vector2(max.X, bandMax.Y + fadeH), 0f,
                SpheneUI.ColorUtils.WithAlpha(tone, fadeStartAlpha),
                SpheneUI.ColorUtils.WithAlpha(tone, 0f));
        }
    }

    /// <summary>The uniform group border tone — one derivation shared by every
    /// group container, so all collapse bodies read as the same family while
    /// only their header bands carry per-type color.</summary>
    public static Vector4 UniformGroupBorder(Vector4 accent) => VioletShift(accent, 0.35f);

    /// <summary>
    /// Composite glass surface: deep base, luminous vertical gradient, inner
    /// top highlight, luminous border and optional outer glow. baseTone and
    /// accentTone come from the active theme; this routine only derives.
    /// </summary>
    public static void GlassSurface(ImDrawListPtr dl, Vector2 min, Vector2 max, float rounding,
        Vector4 baseTone, Vector4 accentTone, float glowStrength = 0f, float borderAlpha = 0.55f)
    {
        var deep = Deepen(baseTone, 0.72f);
        dl.AddRectFilled(min, max, U32(SpheneUI.ColorUtils.WithAlpha(deep, 0.94f)), rounding);
        var gradTop = SpheneUI.ColorUtils.LerpColor(Brighten(baseTone, 0.10f), accentTone, 0.18f);
        var gradBottom = Deepen(baseTone, 0.45f);
        FillRoundedVerticalGradient(dl, min, max, rounding,
            SpheneUI.ColorUtils.WithAlpha(gradTop, 0.34f),
            SpheneUI.ColorUtils.WithAlpha(gradBottom, 0.24f));
        if (glowStrength > 0.01f)
            GlowBorder(dl, min, max, rounding, accentTone, glowStrength);
        var borderTone = SpheneUI.ColorUtils.LerpColor(accentTone, Brighten(accentTone, 0.3f), 0.35f);
        VerticalGradientBorder(dl, min, max, rounding, borderTone, borderAlpha, borderAlpha * 0.30f);
        InnerTopHighlight(dl, min, max, rounding, Brighten(accentTone, 0.45f), 0.45f);
    }

    // ------------------------------------------------------------------
    // ornaments
    // ------------------------------------------------------------------

    /// <summary>Four-point arcane star (sparkle) — two elongated diamonds.</summary>
    public static void OrnamentStar4(ImDrawListPtr dl, Vector2 center, float radius,
        Vector4 color, float alpha, float waist = 0.16f)
    {
        var w = radius * waist;
        var col = U32(SpheneUI.ColorUtils.WithAlpha(color, alpha));
        // vertical diamond
        dl.PathClear();
        dl.PathLineTo(new Vector2(center.X, center.Y - radius));
        dl.PathLineTo(new Vector2(center.X + w, center.Y));
        dl.PathLineTo(new Vector2(center.X, center.Y + radius));
        dl.PathLineTo(new Vector2(center.X - w, center.Y));
        dl.PathFillConvex(col);
        // horizontal diamond
        dl.PathClear();
        dl.PathLineTo(new Vector2(center.X - radius, center.Y));
        dl.PathLineTo(new Vector2(center.X, center.Y - w));
        dl.PathLineTo(new Vector2(center.X + radius, center.Y));
        dl.PathLineTo(new Vector2(center.X, center.Y + w));
        dl.PathFillConvex(col);
        // bright core
        dl.AddCircleFilled(center, MathF.Max(1f, radius * 0.14f),
            U32(SpheneUI.ColorUtils.WithAlpha(Brighten(color, 0.6f), alpha)));
    }

    /// <summary>Thin symmetric arc pair — a quiet magical flourish.</summary>
    public static void OrnamentArcPair(ImDrawListPtr dl, Vector2 center, float radius,
        Vector4 color, float alpha)
    {
        var col = U32(SpheneUI.ColorUtils.WithAlpha(color, alpha));
        dl.PathClear();
        PathArcSegs(dl, center, radius, MathF.PI * 1.15f, MathF.PI * 1.85f);
        dl.PathStroke(col, ImDrawFlags.None, 1f);
        dl.PathClear();
        PathArcSegs(dl, center, radius, MathF.PI * 0.15f, MathF.PI * 0.85f);
        dl.PathStroke(col, ImDrawFlags.None, 1f);
    }

    /// <summary>Elegant corner flourish — quarter arc plus a small dot.</summary>
    public static void OrnamentCorner(ImDrawListPtr dl, Vector2 corner, float radius,
        Vector4 color, float alpha, bool mirrorX = false, bool mirrorY = false)
    {
        var sx = mirrorX ? -1f : 1f;
        var sy = mirrorY ? -1f : 1f;
        var col = U32(SpheneUI.ColorUtils.WithAlpha(color, alpha));
        var center = corner + new Vector2(radius * sx, radius * sy);
        var a0 = mirrorX ? 0f : MathF.PI / 2f;
        var a1 = mirrorY ? MathF.PI * 1.5f : MathF.PI;
        if (mirrorX && !mirrorY) { a0 = MathF.PI / 2f; a1 = 0f; }
        if (!mirrorX && mirrorY) { a0 = MathF.PI; a1 = MathF.PI * 1.5f; }
        if (mirrorX && mirrorY) { a0 = 0f; a1 = -MathF.PI / 2f; }
        dl.PathClear();
        dl.PathLineTo(corner + new Vector2(0f, radius * sy));
        PathArcSegs(dl, center, radius, a0, a1);
        dl.PathStroke(col, ImDrawFlags.None, 1f);
        dl.AddCircleFilled(corner + new Vector2(radius * 1.6f * sx, radius * 1.6f * sy),
            MathF.Max(1f, SpheneUI.Scale), col);
    }
}
}
