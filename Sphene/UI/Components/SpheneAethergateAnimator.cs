using Dalamud.Bindings.ImGui;
using Sphene.UI.Design;
using System.Numerics;

namespace Sphene.UI.Components;

/// <summary>
/// Draws the shared Living Memory aethergate sequence: memory motes converge into the Sphene logo while
/// crystalline resonance rings counter-rotate around it. All animation is procedural and texture loading stays async.
/// </summary>
public static class SpheneAethergateAnimator
{
    private const float TwoPi = MathF.PI * 2f;

    /// <summary>Reserves an inline rect at the cursor, draws the sequence into it and reports its screen-space bounds.</summary>
    public static void DrawInline(SpheneAethergateVariant variant, double elapsedSeconds,
        float unscaledHeight, string statusText, out Vector2 rectMin, out Vector2 rectMax,
        string? detailText = null, float? progress = null, float opacity = 1f, bool drawBackdrop = true)
    {
        var scale = SpheneUI.Scale;
        var height = unscaledHeight * scale;
        var width = ImGui.GetContentRegionAvail().X;
        var min = ImGui.GetCursorScreenPos();
        var size = new Vector2(width, height);
        rectMin = min;
        rectMax = min + size;
        ImGui.Dummy(size);
        if (width < 24f * scale || height < 24f * scale)
        {
            return;
        }
        DrawInRect(ImGui.GetWindowDrawList(), min, min + size, variant, elapsedSeconds,
            statusText, detailText, progress, opacity, drawBackdrop);
    }

    /// <summary>Draws the sequence into an explicit screen-space rect on the caller's current window.</summary>
    public static void DrawInRect(ImDrawListPtr drawList, Vector2 min, Vector2 max,
        SpheneAethergateVariant variant, double elapsedSeconds, string statusText,
        string? detailText = null, float? progress = null, float opacity = 1f, bool drawBackdrop = true)
    {
        var scale = SpheneUI.Scale;
        var width = max.X - min.X;
        var height = max.Y - min.Y;
        opacity = Math.Clamp(opacity, 0f, 1f);
        if (width <= 1f || height <= 1f || opacity <= 0f)
        {
            return;
        }

        var splash = variant == SpheneAethergateVariant.IntroSplash;
        var time = (float)elapsedSeconds;
        var centerX = min.X + width * 0.5f;
        var textReserve = splash
            ? 118f * scale
            : string.IsNullOrWhiteSpace(detailText) ? 28f * scale : 46f * scale;
        var animationHeight = MathF.Max(54f * scale, height - textReserve);
        var center = new Vector2(centerX, min.Y + animationHeight * (splash ? 0.48f : 0.52f));
        var ringRadius = MathF.Min(width * (splash ? 0.30f : 0.34f), animationHeight * (splash ? 0.36f : 0.44f));
        var topSafeRingRadius = MathF.Max(8f * scale, (center.Y - min.Y - 7f * scale) / 1.13f);
        ringRadius = MathF.Min(ringRadius, topSafeRingRadius);
        ringRadius = MathF.Max(24f * scale, ringRadius);

        drawList.PushClipRect(min, max, true);
        if (drawBackdrop)
        {
            DrawBackdrop(drawList, min, max, splash, scale, opacity);
        }
        DrawMemoryMotes(drawList, min, max, center, splash, time, scale, opacity);
        DrawFilaments(drawList, min, max, center, ringRadius, splash, time, scale, opacity);
        DrawCrystalShards(drawList, center, ringRadius, splash, time, scale, opacity);
        DrawResonanceRings(drawList, center, ringRadius, splash, time, scale, progress, opacity);
        DrawCenterpiece(drawList, center, ringRadius, splash, time, scale, opacity);
        DrawTexts(drawList, min, max, center, ringRadius, splash, statusText, detailText, progress, scale, opacity);
        drawList.PopClipRect();
    }

    /// <summary>Draws the compact connection backdrop treatment across a larger window rect without a panel border.</summary>
    public static void DrawCompactWindowBackdrop(ImDrawListPtr drawList, Vector2 min, Vector2 max,
        float rounding, float opacity)
    {
        opacity = Math.Clamp(opacity, 0f, 1f);
        if (opacity <= 0f || max.X <= min.X || max.Y <= min.Y)
        {
            return;
        }

        var alpha = 0.42f * opacity;
        SpheneUI.Media.FillRoundedGradient(drawList, min, max,
            new Vector4(0.018f, 0.012f, 0.052f, alpha),
            new Vector4(0.040f, 0.018f, 0.090f, alpha),
            new Vector4(0.010f, 0.038f, 0.075f, alpha),
            new Vector4(0.022f, 0.012f, 0.070f, alpha),
            rounding);
    }

    /// <summary>Draws the opaque aether veil that gradually uncovers content during fade-out.</summary>
    public static void DrawContentRevealVeil(ImDrawListPtr drawList, Vector2 min, Vector2 max,
        float rounding, float opacity)
    {
        opacity = Math.Clamp(opacity, 0f, 1f);
        if (opacity <= 0f || max.X <= min.X || max.Y <= min.Y)
        {
            return;
        }

        SpheneUI.Media.FillRoundedGradient(drawList, min, max,
            new Vector4(0.018f, 0.012f, 0.052f, opacity),
            new Vector4(0.040f, 0.018f, 0.090f, opacity),
            new Vector4(0.010f, 0.038f, 0.075f, opacity),
            new Vector4(0.022f, 0.012f, 0.070f, opacity),
            rounding, ImDrawFlags.RoundCornersBottom);
    }

    /// <summary>Draws the opaque aether veil that gradually uncovers connected CompactUI content during fade-out.</summary>
    public static void DrawCompactContentRevealVeil(ImDrawListPtr drawList, Vector2 min, Vector2 max,
        float rounding, float opacity)
        => DrawContentRevealVeil(drawList, min, max, rounding, opacity);

    private static void DrawBackdrop(ImDrawListPtr drawList, Vector2 min, Vector2 max, bool splash, float scale, float opacity)
    {
        var alpha = (splash ? 0.88f : 0.42f) * opacity;
        SpheneUI.Media.FillRoundedGradient(drawList, min, max,
            new Vector4(0.018f, 0.012f, 0.052f, alpha),
            new Vector4(0.040f, 0.018f, 0.090f, alpha),
            new Vector4(0.010f, 0.038f, 0.075f, alpha),
            new Vector4(0.022f, 0.012f, 0.070f, alpha),
            10f * scale);
        drawList.AddRect(min, max,
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(SpheneUI.Palette.EtherealPurple,
                (splash ? 0.25f : 0.16f) * opacity)),
            10f * scale, ImDrawFlags.RoundCornersAll, MathF.Max(1f, scale));
    }

    private static void DrawMemoryMotes(ImDrawListPtr drawList, Vector2 min, Vector2 max,
        Vector2 center, bool splash, float time, float scale, float opacity)
    {
        var width = max.X - min.X;
        var height = max.Y - min.Y;
        var count = splash ? 68 : 30;
        var outerX = width * 0.47f;
        var outerY = height * 0.46f;
        for (var i = 0; i < count; i++)
        {
            var h0 = Hash01(i, 11);
            var h1 = Hash01(i, 23);
            var h2 = Hash01(i, 37);
            var h3 = Hash01(i, 53);
            var direction = (i & 1) == 0 ? 1f : -1f;
            var angle = h0 * TwoPi + direction * time * (0.035f + h1 * 0.075f);
            var inward = (h2 + time * (0.030f + h3 * 0.050f)) % 1f;
            var radial = 1f - inward * 0.58f;
            var pos = center + new Vector2(MathF.Cos(angle) * outerX * radial,
                MathF.Sin(angle) * outerY * radial);
            var brightness = 0.22f + 0.72f * inward;
            var alpha = (splash ? 0.34f : 0.25f) * brightness * opacity
                * EdgeFade(pos, min, max, 11f * scale);
            var color = i % 5 == 0
                ? SpheneUI.ColorUtils.WithAlpha(SpheneUI.Palette.LuminousGold, alpha)
                : SpheneUI.ColorUtils.WithAlpha(i % 3 == 0 ? SpheneUI.Palette.EtherealPurple : SpheneUI.Palette.CrystalBlue, alpha);
            var radius = (0.8f + h1 * 1.35f) * scale;
            if (i % 7 == 0)
            {
                var up = pos + new Vector2(0f, -radius * 1.8f);
                var right = pos + new Vector2(radius * 1.8f, 0f);
                var down = pos + new Vector2(0f, radius * 1.8f);
                var left = pos + new Vector2(-radius * 1.8f, 0f);
                drawList.AddQuadFilled(up, right, down, left, SpheneUI.ColorUtils.ToU32(color));
            }
            else
            {
                drawList.AddCircleFilled(pos, radius, SpheneUI.ColorUtils.ToU32(color), 10);
            }
        }
    }

    private static void DrawFilaments(ImDrawListPtr drawList, Vector2 min, Vector2 max,
        Vector2 center, float ringRadius, bool splash, float time, float scale, float opacity)
    {
        var width = max.X - min.X;
        var height = max.Y - min.Y;
        var count = splash ? 6 : 4;
        for (var i = 0; i < count; i++)
        {
            var side = (i & 1) == 0 ? -1f : 1f;
            var start = new Vector2(center.X + side * width * 0.48f,
                min.Y + height * (0.16f + 0.12f * i));
            var end = center + new Vector2(side * ringRadius * 0.32f,
                (i - count * 0.5f) * ringRadius * 0.11f);
            var control = new Vector2(center.X + side * width * (0.26f - i * 0.012f),
                min.Y + height * (0.10f + 0.09f * i));
            var filamentColor = SpheneUI.ColorUtils.WithAlpha(
                i % 2 == 0 ? SpheneUI.Palette.CrystalBlue : SpheneUI.Palette.EtherealPurple,
                (splash ? 0.13f : 0.10f) * opacity);
            StrokeBezier(drawList, start, control, end, filamentColor, MathF.Max(1f, 1.1f * scale), 18);

            var u = (time * (0.16f + i * 0.013f) + i * 0.19f) % 1f;
            var mote = QuadraticBezier(start, control, end, u);
            var moteAlpha = MathF.Sin(u * MathF.PI);
            var moteColor = SpheneUI.ColorUtils.WithAlpha(
                i % 2 == 0 ? SpheneUI.Palette.EtherGlow : SpheneUI.Palette.LuminousGold,
                (0.18f + 0.52f * moteAlpha) * opacity * EdgeFade(mote, min, max, 9f * scale));
            drawList.AddCircleFilled(mote, (1.6f + 1.2f * moteAlpha) * scale,
                SpheneUI.ColorUtils.ToU32(moteColor), 12);
        }
    }

    private static void DrawCrystalShards(ImDrawListPtr drawList, Vector2 center, float ringRadius,
        bool splash, float time, float scale, float opacity)
    {
        var count = splash ? 14 : 10;
        var rotation = time * 0.12f;
        for (var i = 0; i < count; i++)
        {
            var angle = rotation + i * TwoPi / count;
            var direction = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            var pulse = 0.5f + 0.5f * MathF.Sin(time * 1.7f + i * 0.91f);
            var inner = center + direction * ringRadius * (0.91f + pulse * 0.02f);
            var outer = center + direction * ringRadius * (1.02f + pulse * 0.06f);
            var color = i % 4 == 0
                ? SpheneUI.ColorUtils.WithAlpha(SpheneUI.Palette.SpheneGold, (0.28f + pulse * 0.30f) * opacity)
                : SpheneUI.ColorUtils.WithAlpha(i % 2 == 0 ? SpheneUI.Palette.CrystalBlue : SpheneUI.Palette.EtherealPurple,
                    (0.16f + pulse * 0.24f) * opacity);
            drawList.AddLine(inner, outer, SpheneUI.ColorUtils.ToU32(color),
                MathF.Max(1f, (i % 4 == 0 ? 1.7f : 1.15f) * scale));
        }
    }

    private static void DrawResonanceRings(ImDrawListPtr drawList, Vector2 center, float ringRadius,
        bool splash, float time, float scale, float? progress, float opacity)
    {
        var violet = SpheneUI.Palette.SpheneViolet;
        var blue = SpheneUI.Palette.CrystalBlue;
        var gold = SpheneUI.Palette.SpheneGold;
        drawList.AddCircle(center, ringRadius,
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(violet, (splash ? 0.22f : 0.17f) * opacity)),
            80, MathF.Max(1f, 1.2f * scale));
        drawList.AddCircle(center, ringRadius * 0.78f,
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(blue, (splash ? 0.16f : 0.13f) * opacity)),
            72, MathF.Max(1f, scale));

        for (var arc = 0; arc < 3; arc++)
        {
            var start = time * 0.72f + arc * TwoPi / 3f;
            StrokeArc(drawList, center, ringRadius, start, start + 1.12f,
                SpheneUI.ColorUtils.WithAlpha(violet, 0.46f * opacity), MathF.Max(1f, 2.0f * scale), 28);
            var innerStart = -time * 0.92f + arc * TwoPi / 3f + 0.5f;
            StrokeArc(drawList, center, ringRadius * 0.78f, innerStart, innerStart + 0.84f,
                SpheneUI.ColorUtils.WithAlpha(blue, 0.38f * opacity), MathF.Max(1f, 1.45f * scale), 24);
        }

        var sweep = time * 1.18f;
        for (var trail = 0; trail < 6; trail++)
        {
            var trailT = trail / 5f;
            var angle = sweep - trail * 0.105f;
            var direction = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            var motePosition = center + direction * ringRadius * 1.035f;
            var moteColor = trail < 2 ? gold : blue;
            var alpha = (1f - trailT) * (splash ? 0.42f : 0.32f) * opacity;
            drawList.AddCircleFilled(motePosition,
                MathF.Max(0.9f * scale, (3.0f - trail * 0.32f) * scale),
                SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(moteColor, alpha)), 12);
        }

        if (progress.HasValue)
        {
            var p = Math.Clamp(progress.Value, 0f, 1f);
            var start = -MathF.PI * 0.5f;
            StrokeArc(drawList, center, ringRadius * 1.10f, start, start + TwoPi * p,
                SpheneUI.ColorUtils.WithAlpha(gold, 0.74f * opacity), MathF.Max(1.2f, 2.3f * scale), 56);
        }
        else
        {
            var start = time * 1.45f - MathF.PI * 0.5f;
            StrokeArc(drawList, center, ringRadius * 1.10f, start, start + 1.38f,
                SpheneUI.ColorUtils.WithAlpha(gold, 0.64f * opacity), MathF.Max(1.2f, 2.2f * scale), 32);
            StrokeArc(drawList, center, ringRadius * 1.10f, start + MathF.PI, start + MathF.PI + 0.55f,
                SpheneUI.ColorUtils.WithAlpha(gold, 0.32f * opacity), MathF.Max(1f, 1.5f * scale), 20);
        }
    }

    private static void DrawCenterpiece(ImDrawListPtr drawList, Vector2 center, float ringRadius,
        bool splash, float time, float scale, float opacity)
    {
        var reveal = Math.Clamp(time / 0.85f, 0f, 1f);
        var eased = 1f - MathF.Pow(1f - reveal, 3f);
        var pulse = 1f + MathF.Sin(time * 2.25f) * 0.024f;
        var logoSize = ringRadius * (splash ? 0.96f : 0.88f) * (0.72f + 0.28f * eased) * pulse;
        var haloRadius = logoSize * 0.86f;
        for (var layer = 3; layer >= 1; layer--)
        {
            var t = layer / 3f;
            var color = SpheneUI.ColorUtils.WithAlpha(
                layer == 1 ? SpheneUI.Palette.LuminousGold : SpheneUI.Palette.EtherealPurple,
                (0.028f + 0.028f * t) * (0.5f + 0.5f * eased) * opacity);
            drawList.AddCircleFilled(center, haloRadius * (0.76f + 0.34f * layer),
                SpheneUI.ColorUtils.ToU32(color), 64);
        }

        drawList.AddCircle(center, logoSize * 0.67f,
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(SpheneUI.Palette.CrystalWhite,
                (0.10f + 0.16f * eased) * opacity)), 64, MathF.Max(1f, 1.25f * scale));

        var logo = SpheneBrandIcons.SpheneLogo();
        var half = new Vector2(logoSize * 0.5f, logoSize * 0.5f);
        if (logo != null)
        {
            var rotation = MathF.Sin(time * 0.68f) * 0.035f;
            var tint = new Vector4(1f, 1f, 1f, (0.22f + 0.78f * eased) * opacity);
            SpheneUI.Media.ImageQuadInRect(drawList, logo, center - half, center + half, rotation, tint);
        }
        else
        {
            DrawCrystalFallback(drawList, center, logoSize, eased, scale, opacity);
        }
    }

    private static void DrawCrystalFallback(ImDrawListPtr drawList, Vector2 center, float size,
        float alpha, float scale, float opacity)
    {
        var half = size * 0.5f;
        var top = center + new Vector2(0f, -half);
        var right = center + new Vector2(half * 0.78f, 0f);
        var bottom = center + new Vector2(0f, half);
        var left = center + new Vector2(-half * 0.78f, 0f);
        var fill = SpheneUI.ColorUtils.WithAlpha(SpheneUI.Palette.DeepCrystal, (0.18f + 0.32f * alpha) * opacity);
        var edge = SpheneUI.ColorUtils.WithAlpha(SpheneUI.Palette.CrystalBlue, (0.36f + 0.42f * alpha) * opacity);
        drawList.AddQuadFilled(top, right, bottom, left, SpheneUI.ColorUtils.ToU32(fill));
        var edgeU32 = SpheneUI.ColorUtils.ToU32(edge);
        drawList.AddLine(top, right, edgeU32, MathF.Max(1f, 1.5f * scale));
        drawList.AddLine(right, bottom, edgeU32, MathF.Max(1f, 1.5f * scale));
        drawList.AddLine(bottom, left, edgeU32, MathF.Max(1f, 1.5f * scale));
        drawList.AddLine(left, top, edgeU32, MathF.Max(1f, 1.5f * scale));
        drawList.AddLine(top, bottom, SpheneUI.ColorUtils.ToU32(
            SpheneUI.ColorUtils.WithAlpha(SpheneUI.Palette.LuminousGold, (0.28f + 0.36f * alpha) * opacity)),
            MathF.Max(1f, scale));
    }

    private static void DrawTexts(ImDrawListPtr drawList, Vector2 min, Vector2 max, Vector2 center,
        float ringRadius, bool splash, string statusText, string? detailText, float? progress, float scale, float opacity)
    {
        var centerX = min.X + (max.X - min.X) * 0.5f;
        if (splash)
        {
            var titleY = center.Y + ringRadius * 1.10f + 9f * scale;
            AddCenteredText(drawList, centerX, titleY, "SPHENE",
                SpheneUI.ColorUtils.WithAlpha(SpheneUI.Palette.CrystalWhite, 0.96f * opacity), true);
            var statusY = titleY + 34f * scale;
            AddCenteredText(drawList, centerX, statusY, statusText,
                SpheneUI.ColorUtils.WithAlpha(SpheneUI.Palette.LuminousGold, 0.88f * opacity), false);
            if (!string.IsNullOrWhiteSpace(detailText))
            {
                AddCenteredText(drawList, centerX, statusY + 20f * scale, detailText,
                    SpheneUI.ColorUtils.WithAlpha(SpheneUI.Colors.TextSecondary, 0.82f * opacity), false);
            }

            var p = Math.Clamp(progress ?? 0f, 0f, 1f);
            var barWidth = MathF.Min((max.X - min.X) * 0.46f, 286f * scale);
            var barHeight = 3f * scale;
            var barMin = new Vector2(centerX - barWidth * 0.5f, max.Y - 28f * scale);
            var barMax = barMin + new Vector2(barWidth, barHeight);
            drawList.AddRectFilled(barMin, barMax, SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(SpheneUI.Palette.CrystalWhite, 0.10f * opacity)), barHeight * 0.5f);
            if (p > 0f)
            {
                drawList.AddRectFilled(barMin, new Vector2(barMin.X + barWidth * p, barMax.Y),
                    SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(SpheneUI.Palette.SpheneGold, 0.78f * opacity)),
                    barHeight * 0.5f);
            }
            return;
        }

        var compactStatusY = center.Y + ringRadius * 1.10f + 5f * scale;
        AddCenteredText(drawList, centerX, compactStatusY, statusText,
            SpheneUI.ColorUtils.WithAlpha(SpheneUI.Palette.CrystalWhite, 0.92f * opacity), false);
        if (!string.IsNullOrWhiteSpace(detailText))
        {
            AddCenteredText(drawList, centerX, compactStatusY + 18f * scale, detailText,
                SpheneUI.ColorUtils.WithAlpha(SpheneUI.Colors.TextSecondary, 0.78f * opacity), false);
        }
    }

    private static void AddCenteredText(ImDrawListPtr drawList, float centerX, float y,
        string text, Vector4 color, bool displayFont)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var colorU32 = SpheneUI.ColorUtils.ToU32(color);
        if (displayFont)
        {
            using (SpheneUI.DisplayFont.Push())
            {
                var size = ImGui.CalcTextSize(text);
                drawList.AddText(new Vector2(centerX - size.X * 0.5f, y), colorU32, text);
            }
            return;
        }
        var regularSize = ImGui.CalcTextSize(text);
        drawList.AddText(new Vector2(centerX - regularSize.X * 0.5f, y), colorU32, text);
    }

    private static void StrokeArc(ImDrawListPtr drawList, Vector2 center, float radius,
        float startAngle, float endAngle, Vector4 color, float thickness, int segments)
    {
        drawList.PathClear();
        drawList.PathArcTo(center, radius, startAngle, endAngle, segments);
        drawList.PathStroke(SpheneUI.ColorUtils.ToU32(color), ImDrawFlags.None, thickness);
    }

    private static void StrokeBezier(ImDrawListPtr drawList, Vector2 start, Vector2 control,
        Vector2 end, Vector4 color, float thickness, int segments)
    {
        drawList.PathClear();
        for (var i = 0; i <= segments; i++)
        {
            drawList.PathLineTo(QuadraticBezier(start, control, end, i / (float)segments));
        }
        drawList.PathStroke(SpheneUI.ColorUtils.ToU32(color), ImDrawFlags.None, thickness);
    }

    private static Vector2 QuadraticBezier(Vector2 start, Vector2 control, Vector2 end, float t)
    {
        var u = 1f - t;
        return start * (u * u) + control * (2f * u * t) + end * (t * t);
    }

    private static float EdgeFade(Vector2 point, Vector2 min, Vector2 max, float feather)
    {
        var edgeDistance = MathF.Min(
            MathF.Min(point.X - min.X, max.X - point.X),
            MathF.Min(point.Y - min.Y, max.Y - point.Y));
        var t = Math.Clamp(edgeDistance / MathF.Max(1f, feather), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Hash01(int index, int salt)
    {
        var value = MathF.Sin(index * 127.1f + salt * 311.7f) * 43758.5453123f;
        return value - MathF.Floor(value);
    }
}
