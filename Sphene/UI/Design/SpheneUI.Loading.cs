using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;

namespace Sphene.UI.Design;

public static partial class SpheneUI
{
    /// <summary>
    /// Themed procedural loading primitives: compact orbital rows for ordinary async content and larger
    /// constellation panels for blocking page loads. All motion is draw-list based and does not affect layout after loading finishes.
    /// </summary>
    public static class Loading
    {
        private sealed record ThemeSpec(Vector4 Accent, Vector4 Secondary, FontAwesomeIcon Icon, string[] Lines);

        /// <summary>Returns the deterministic rotating flavor line for a loading theme.</summary>
        public static string FlavorLine(SpheneLoadingTheme theme, double elapsedSeconds, string? seed = null)
            => SpheneLoadingCopy.FlavorLine(theme, elapsedSeconds, seed);

        /// <summary>Draws just the compact animated orbital mark - for in-content pending states that carry their own chip/chrome.</summary>
        public static void Spinner(ImDrawListPtr drawList, Vector2 center, float radius,
            SpheneLoadingTheme theme = SpheneLoadingTheme.Media, float opacity = 1f, Vector4? accent = null)
        {
            var spec = Spec(theme, accent);
            DrawOrbitalMark(drawList, center, radius, spec.Accent, spec.Secondary,
                (float)ImGui.GetTime(), opacity, compact: true);
        }

        /// <summary>Draws a compact animated loading row with theme iconography and one witty flavor line.</summary>
        public static void Inline(SpheneLoadingTheme theme, string status, string? seed = null, Vector4? accent = null)
        {
            var scale = Scale;
            var lineH = ImGui.GetTextLineHeight();
            var height = MathF.Max(lineH + 6f * scale, 20f * scale);
            var width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
            var min = ImGui.GetCursorScreenPos();
            ImGui.Dummy(new Vector2(width, height));
            var drawList = ImGui.GetWindowDrawList();
            var spec = Spec(theme, accent);
            var time = (float)ImGui.GetTime();
            var box = height - 3f * scale;
            var center = new Vector2(min.X + box * 0.5f, min.Y + height * 0.5f);
            DrawOrbitalMark(drawList, center, box * 0.42f, spec.Accent, spec.Secondary,
                time, 1f, compact: true);

            var flavor = FlavorLine(theme, time, seed);
            var text = $"{status} - {flavor}...";
            var textX = min.X + box + 7f * scale;
            var textW = MathF.Max(10f, min.X + width - textX);
            drawList.AddText(new Vector2(textX, min.Y + (height - lineH) * 0.5f),
                ColorUtils.ToU32(Colors.TextMuted), Text.Ellipsize(text, textW));
        }

        /// <summary>Reserves and draws a themed loading panel at the current cursor.</summary>
        public static void Panel(SpheneLoadingTheme theme, string status, float unscaledHeight = 220f,
            string? detail = null, string? seed = null, Vector4? accent = null, float opacity = 1f,
            bool drawBackdrop = true, IDalamudTextureWrap? centerTexture = null, bool centerTextureExpected = false)
            => Panel(theme, status, out _, out _, unscaledHeight, detail, seed, accent, opacity, drawBackdrop, centerTexture, centerTextureExpected);

        /// <summary>Reserves and draws a themed loading panel at the current cursor and reports its screen-space bounds.</summary>
        public static void Panel(SpheneLoadingTheme theme, string status,
            out Vector2 rectMin, out Vector2 rectMax, float unscaledHeight = 220f,
            string? detail = null, string? seed = null, Vector4? accent = null, float opacity = 1f,
            bool drawBackdrop = true, IDalamudTextureWrap? centerTexture = null, bool centerTextureExpected = false)
        {
            var scale = Scale;
            var width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
            var height = MathF.Max(96f * scale, unscaledHeight * scale);
            rectMin = ImGui.GetCursorScreenPos();
            rectMax = rectMin + new Vector2(width, height);
            ImGui.Dummy(new Vector2(width, height));
            var elapsed = ImGui.GetTime();
            var flavor = detail ?? FlavorLine(theme, elapsed, seed) + "...";
            DrawInRect(ImGui.GetWindowDrawList(), rectMin, rectMax, theme, elapsed, status,
                flavor, accent, opacity, drawBackdrop, centerTexture, centerTextureExpected);
        }

        /// <summary>Reserves the full remaining content region as a blocking loading surface.</summary>
        public static void PanelFill(SpheneLoadingTheme theme, string status,
            string? detail = null, string? seed = null, Vector4? accent = null, float opacity = 1f,
            bool drawBackdrop = true, IDalamudTextureWrap? centerTexture = null, bool centerTextureExpected = false)
            => PanelFill(theme, status, out _, out _, detail, seed, accent, opacity, drawBackdrop, centerTexture, centerTextureExpected);

        /// <summary>
        /// Reserves the full remaining content region as a blocking loading surface. Use this for page-level loads;
        /// fixed-height Panel remains appropriate for bounded previews or component proofs.
        /// </summary>
        public static void PanelFill(SpheneLoadingTheme theme, string status,
            out Vector2 rectMin, out Vector2 rectMax, string? detail = null, string? seed = null,
            Vector4? accent = null, float opacity = 1f, bool drawBackdrop = true,
            IDalamudTextureWrap? centerTexture = null, bool centerTextureExpected = false)
        {
            var scale = Scale;
            var width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
            var height = MathF.Max(96f * scale,
                ImGui.GetContentRegionAvail().Y - MathF.Max(1f, scale));
            rectMin = ImGui.GetCursorScreenPos();
            rectMax = rectMin + new Vector2(width, height);
            ImGui.Dummy(new Vector2(width, height));
            var elapsed = ImGui.GetTime();
            var flavor = detail ?? FlavorLine(theme, elapsed, seed) + "...";
            DrawInRect(ImGui.GetWindowDrawList(), rectMin, rectMax, theme, elapsed, status,
                flavor, accent, opacity, drawBackdrop, centerTexture, centerTextureExpected);
        }

        /// <summary>Draws a themed loading panel into an explicit screen-space rectangle.</summary>
        public static void DrawInRect(ImDrawListPtr drawList, Vector2 min, Vector2 max,
            SpheneLoadingTheme theme, double elapsedSeconds, string status, string? detail = null,
            Vector4? accent = null, float opacity = 1f, bool drawBackdrop = true,
            IDalamudTextureWrap? centerTexture = null, bool centerTextureExpected = false)
        {
            opacity = Math.Clamp(opacity, 0f, 1f);
            var width = max.X - min.X;
            var height = max.Y - min.Y;
            if (width <= 1f || height <= 1f || opacity <= 0f)
            {
                return;
            }

            var scale = Scale;
            var spec = Spec(theme, accent);
            var time = (float)elapsedSeconds;
            var rounding = MathF.Min(12f * scale, height * 0.08f);
            drawList.PushClipRect(min, max, true);
            if (drawBackdrop)
            {
                var alpha = 0.88f * opacity;
                Media.FillRoundedGradient(drawList, min, max,
                    new Vector4(0.012f, 0.010f, 0.038f, alpha),
                    ColorUtils.WithAlpha(ColorUtils.LerpColor(spec.Accent, new Vector4(0.025f, 0.016f, 0.075f, 1f), 0.78f), alpha * 0.96f),
                    new Vector4(0.006f, 0.025f, 0.058f, alpha),
                    new Vector4(0.020f, 0.010f, 0.060f, alpha),
                    rounding);
                DrawEdgeVignette(drawList, min, max, spec.Accent, spec.Secondary, opacity);
                drawList.AddRect(min, max,
                    ColorUtils.ToU32(ColorUtils.WithAlpha(spec.Accent, 0.18f * opacity)),
                    rounding, ImDrawFlags.RoundCornersAll, MathF.Max(1f, scale));
            }

            var textReserve = 76f * scale;
            var visualMinY = min.Y + 18f * scale;
            var visualMaxY = MathF.Max(visualMinY + 40f * scale, max.Y - textReserve);
            var visualHeight = visualMaxY - visualMinY;
            var center = new Vector2(min.X + width * 0.5f,
                visualMinY + visualHeight * (height > 320f * scale ? 0.50f : 0.46f));
            var radius = MathF.Min(width * 0.20f, visualHeight * 0.34f);
            radius = MathF.Min(radius, MathF.Max(24f * scale, center.Y - min.Y - 18f * scale));
            radius = Math.Clamp(radius, 28f * scale, 124f * scale);

            DrawAetherColumn(drawList, min, max, center, radius, spec.Accent, spec.Secondary, time, opacity);
            DrawPanelMotes(drawList, min, max, spec.Accent, spec.Secondary, time, opacity);
            DrawConstellationWeb(drawList, center, radius, spec.Accent, spec.Secondary, time, opacity);
            DrawLoadingResonance(drawList, center, radius, spec.Accent, spec.Secondary, time, opacity);
            DrawCenterEmblem(drawList, center, radius, spec, time, opacity, centerTexture, centerTextureExpected);
            DrawStatusBlock(drawList, min, max, status, detail, spec.Secondary, time, opacity);
            drawList.PopClipRect();
        }

        /// <summary>Draws the veil that covers loaded content while a themed loading panel fades away.</summary>
        public static void RevealVeil(ImDrawListPtr drawList, Vector2 min, Vector2 max,
            SpheneLoadingTheme theme, float rounding, float opacity, Vector4? accent = null)
        {
            opacity = Math.Clamp(opacity, 0f, 1f);
            if (opacity <= 0f || max.X <= min.X || max.Y <= min.Y)
            {
                return;
            }
            var spec = Spec(theme, accent);
            Media.FillRoundedGradient(drawList, min, max,
                new Vector4(0.012f, 0.010f, 0.038f, opacity),
                ColorUtils.WithAlpha(ColorUtils.LerpColor(spec.Accent, new Vector4(0.025f, 0.016f, 0.075f, 1f), 0.78f), opacity),
                new Vector4(0.006f, 0.025f, 0.058f, opacity),
                new Vector4(0.020f, 0.010f, 0.060f, opacity),
                rounding);
        }

        private static ThemeSpec Spec(SpheneLoadingTheme theme, Vector4? accent) => theme switch
        {
            SpheneLoadingTheme.Community => new(accent ?? Palette.CrystalBlue, Palette.SpheneGold, FontAwesomeIcon.Users, SpheneLoadingCopy.Lines(SpheneLoadingTheme.Community)),
            SpheneLoadingTheme.Directory => new(accent ?? Palette.SpheneGold, Palette.CrystalBlue, FontAwesomeIcon.Compass, SpheneLoadingCopy.Lines(SpheneLoadingTheme.Directory)),
            SpheneLoadingTheme.Events => new(accent ?? Palette.SpheneGold, Palette.CrystalBlue, FontAwesomeIcon.CalendarCheck, SpheneLoadingCopy.Lines(SpheneLoadingTheme.Events)),
            SpheneLoadingTheme.Comments => new(accent ?? Palette.CrystalBlue, Palette.EtherealPurple, FontAwesomeIcon.Comments, SpheneLoadingCopy.Lines(SpheneLoadingTheme.Comments)),
            SpheneLoadingTheme.People => new(accent ?? Palette.CrystalBlue, Palette.SpheneGold, FontAwesomeIcon.UserFriends, SpheneLoadingCopy.Lines(SpheneLoadingTheme.People)),
            SpheneLoadingTheme.Profile => new(accent ?? Palette.EtherealPurple, Palette.SpheneGold, FontAwesomeIcon.IdCard, SpheneLoadingCopy.Lines(SpheneLoadingTheme.Profile)),
            SpheneLoadingTheme.Character => new(accent ?? Palette.EtherealPurple, Palette.CrystalBlue, FontAwesomeIcon.UserAstronaut, SpheneLoadingCopy.Lines(SpheneLoadingTheme.Character)),
            SpheneLoadingTheme.Media => new(accent ?? Palette.SpheneGold, Palette.EtherealPurple, FontAwesomeIcon.Images, SpheneLoadingCopy.Lines(SpheneLoadingTheme.Media)),
            SpheneLoadingTheme.History => new(accent ?? Palette.EtherealPurple, Palette.SpheneGold, FontAwesomeIcon.History, SpheneLoadingCopy.Lines(SpheneLoadingTheme.History)),
            SpheneLoadingTheme.Release => new(accent ?? Palette.SpheneGold, Palette.CrystalBlue, FontAwesomeIcon.Scroll, SpheneLoadingCopy.Lines(SpheneLoadingTheme.Release)),
            SpheneLoadingTheme.Moderation => new(accent ?? Palette.Warning, Palette.SpheneGold, FontAwesomeIcon.ShieldAlt, SpheneLoadingCopy.Lines(SpheneLoadingTheme.Moderation)),
            SpheneLoadingTheme.Roles => new(accent ?? Palette.EtherealPurple, Palette.SpheneGold, FontAwesomeIcon.UsersCog, SpheneLoadingCopy.Lines(SpheneLoadingTheme.Roles)),
            _ => new(accent ?? Palette.EtherealPurple, Palette.CrystalBlue, FontAwesomeIcon.Gem, SpheneLoadingCopy.Lines(SpheneLoadingTheme.Generic)),
        };

        private static void DrawOrbitalMark(ImDrawListPtr drawList, Vector2 center, float radius,
            Vector4 accent, Vector4 secondary, float time, float opacity, bool compact)
        {
            var scale = Scale;
            var ringAlpha = compact ? 0.22f : 0.18f;
            drawList.AddCircle(center, radius,
                ColorUtils.ToU32(ColorUtils.WithAlpha(accent, ringAlpha * opacity)), 48,
                MathF.Max(1f, scale));
            for (var arc = 0; arc < 2; arc++)
            {
                var direction = arc == 0 ? 1f : -1f;
                var baseAngle = time * (1.7f + arc * 0.45f) * direction + arc * MathF.PI;
                StrokeArc(drawList, center, radius, baseAngle, baseAngle + 1.35f + arc * 0.28f,
                    ColorUtils.WithAlpha(arc == 0 ? secondary : accent, (0.72f - arc * 0.18f) * opacity),
                    MathF.Max(1.1f, (compact ? 1.25f : 1.8f) * scale), 26);
            }

            var satelliteCount = compact ? 3 : 5;
            for (var i = 0; i < satelliteCount; i++)
            {
                var angle = time * (0.75f + i * 0.06f) + i * MathF.Tau / satelliteCount;
                var wobble = 1f + 0.06f * MathF.Sin(time * 1.3f + i);
                var pos = center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius * wobble;
                var nodeAccent = i % 2 == 0 ? secondary : accent;
                drawList.AddCircleFilled(pos, MathF.Max(1.4f, (compact ? 1.8f : 2.6f) * scale),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(nodeAccent, (0.62f + 0.25f * MathF.Sin(time + i)) * opacity)), 10);
            }
        }

        private static void DrawConstellationWeb(ImDrawListPtr drawList, Vector2 center, float radius,
            Vector4 accent, Vector4 secondary, float time, float opacity)
        {
            var scale = Scale;
            const int count = 9;
            Span<Vector2> nodes = stackalloc Vector2[count];
            for (var i = 0; i < count; i++)
            {
                var angle = -MathF.PI * 0.5f + i * MathF.Tau / count
                    + 0.055f * MathF.Sin(time * 0.62f + i * 1.7f);
                var ring = radius * (i % 3 == 0 ? 1.16f : i % 3 == 1 ? 0.90f : 0.66f);
                nodes[i] = center + new Vector2(MathF.Cos(angle), MathF.Sin(angle) * 0.78f) * ring;
            }

            for (var i = 0; i < count; i++)
            {
                var next = (i + 1) % count;
                var pulse = 0.5f + 0.5f * MathF.Sin(time * 1.2f + i);
                drawList.AddLine(nodes[i], nodes[next],
                    ColorUtils.ToU32(ColorUtils.WithAlpha(accent, (0.09f + 0.13f * pulse) * opacity)),
                    MathF.Max(1f, scale));

                var cross = (i + 4) % count;
                if (i % 2 == 0)
                {
                    drawList.AddLine(nodes[i], nodes[cross],
                        ColorUtils.ToU32(ColorUtils.WithAlpha(secondary, (0.045f + 0.055f * pulse) * opacity)),
                        MathF.Max(1f, scale));
                }

                if (i % 3 == 0)
                {
                    drawList.AddLine(center, nodes[i],
                        ColorUtils.ToU32(ColorUtils.WithAlpha(secondary, 0.09f * opacity)),
                        MathF.Max(1f, scale));
                    var u = (time * 0.32f + i * 0.19f) % 1f;
                    var pulsePos = Vector2.Lerp(center, nodes[i], u);
                    drawList.AddCircleFilled(pulsePos, MathF.Max(1.2f * scale, 1.6f * scale),
                        ColorUtils.ToU32(ColorUtils.WithAlpha(Palette.LuminousGold, 0.34f * MathF.Sin(u * MathF.PI) * opacity)), 10);
                }
            }

            for (var i = 0; i < count; i++)
            {
                var nodeColor = i % 2 == 0 ? secondary : accent;
                var r = (2.3f + 0.8f * MathF.Sin(time * 1.6f + i)) * scale;
                drawList.AddCircleFilled(nodes[i], MathF.Max(1.6f * scale, r),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(nodeColor, 0.76f * opacity)), 12);
                drawList.AddCircle(nodes[i], MathF.Max(3.6f * scale, r + 2.2f * scale),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(nodeColor, 0.22f * opacity)), 12,
                    MathF.Max(1f, scale));
                if (i % 3 == 0)
                {
                    DrawDiamond(drawList, nodes[i], MathF.Max(2.2f * scale, r * 0.72f),
                        ColorUtils.WithAlpha(Palette.CrystalWhite, 0.32f * opacity));
                }
            }
        }

        private static void DrawLoadingResonance(ImDrawListPtr drawList, Vector2 center, float radius,
            Vector4 accent, Vector4 secondary, float time, float opacity)
        {
            var scale = Scale;
            drawList.AddCircle(center, radius * 0.82f,
                ColorUtils.ToU32(ColorUtils.WithAlpha(accent, 0.12f * opacity)), 72,
                MathF.Max(1f, scale));
            drawList.AddCircle(center, radius,
                ColorUtils.ToU32(ColorUtils.WithAlpha(secondary, 0.12f * opacity)), 84,
                MathF.Max(1f, 1.15f * scale));

            for (var tick = 0; tick < 36; tick++)
            {
                var angle = tick * MathF.Tau / 36f + time * 0.08f;
                var major = tick % 6 == 0;
                var direction = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                var inner = center + direction * radius * (major ? 1.02f : 1.045f);
                var outer = center + direction * radius * (major ? 1.10f : 1.075f);
                drawList.AddLine(inner, outer,
                    ColorUtils.ToU32(ColorUtils.WithAlpha(major ? secondary : accent,
                        (major ? 0.22f : 0.10f) * opacity)),
                    MathF.Max(1f, (major ? 1.2f : 0.8f) * scale));
            }

            for (var arc = 0; arc < 3; arc++)
            {
                var outerStart = time * 0.70f + arc * MathF.Tau / 3f;
                StrokeArc(drawList, center, radius, outerStart, outerStart + 0.92f,
                    ColorUtils.WithAlpha(accent, 0.40f * opacity), MathF.Max(1f, 1.8f * scale), 26);
                var innerStart = -time * 0.92f + arc * MathF.Tau / 3f + 0.55f;
                StrokeArc(drawList, center, radius * 0.82f, innerStart, innerStart + 0.72f,
                    ColorUtils.WithAlpha(secondary, 0.34f * opacity), MathF.Max(1f, 1.3f * scale), 22);
            }

            var sweep = time * 1.42f - MathF.PI * 0.5f;
            for (var trail = 0; trail < 8; trail++)
            {
                var t = trail / 7f;
                var start = sweep - trail * 0.105f;
                StrokeArc(drawList, center, radius * 1.12f, start, start + 0.07f,
                    ColorUtils.WithAlpha(Palette.SpheneGold, (1f - t) * 0.52f * opacity),
                    MathF.Max(1f, (2.2f - t) * scale), 5);
            }
            var sweepDirection = new Vector2(MathF.Cos(sweep), MathF.Sin(sweep));
            var sweepEnd = center + sweepDirection * radius * 1.12f;
            drawList.AddCircleFilled(sweepEnd, MathF.Max(2.2f * scale, 3.2f * scale),
                ColorUtils.ToU32(ColorUtils.WithAlpha(Palette.LuminousGold, 0.78f * opacity)), 14);
            drawList.AddLine(center + sweepDirection * radius * 0.30f, sweepEnd,
                ColorUtils.ToU32(ColorUtils.WithAlpha(Palette.SpheneGold, 0.11f * opacity)),
                MathF.Max(1f, scale));
        }

        private static void DrawCenterEmblem(ImDrawListPtr drawList, Vector2 center, float radius,
            ThemeSpec spec, float time, float opacity, IDalamudTextureWrap? centerTexture, bool centerTextureExpected)
        {
            var scale = Scale;
            var medallionRadius = Math.Clamp(radius * 0.43f, 25f * scale, 54f * scale);
            var pulse = 0.5f + 0.5f * MathF.Sin(time * 2.05f);
            for (var layer = 3; layer >= 1; layer--)
            {
                var t = layer / 3f;
                drawList.AddCircleFilled(center, medallionRadius * (1.25f + layer * 0.30f),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(layer == 1 ? spec.Secondary : spec.Accent,
                        (0.035f + 0.025f * t + 0.018f * pulse) * opacity)), 48);
            }

            drawList.AddCircleFilled(center, medallionRadius * 1.10f,
                ColorUtils.ToU32(ColorUtils.WithAlpha(new Vector4(0.008f, 0.010f, 0.030f, 1f), 0.88f * opacity)), 48);
            drawList.AddCircle(center, medallionRadius * 1.10f,
                ColorUtils.ToU32(ColorUtils.WithAlpha(spec.Secondary, (0.38f + 0.16f * pulse) * opacity)), 48,
                MathF.Max(1f, 1.4f * scale));
            drawList.AddCircle(center, medallionRadius * 0.91f,
                ColorUtils.ToU32(ColorUtils.WithAlpha(Palette.CrystalWhite, 0.10f * opacity)), 48,
                MathF.Max(1f, scale));

            if (centerTexture != null)
            {
                var imageRadius = medallionRadius * 0.91f;
                var imageMin = center - new Vector2(imageRadius);
                var imageMax = center + new Vector2(imageRadius);
                Media.ImageInRect(drawList, centerTexture, imageMin, imageMax, ImageFit.Cover,
                    ColorUtils.WithAlpha(Vector4.One, opacity), imageRadius);
                drawList.AddCircle(center, imageRadius,
                    ColorUtils.ToU32(ColorUtils.WithAlpha(spec.Secondary, 0.30f * opacity)), 48,
                    MathF.Max(1f, scale));
            }
            else if (centerTextureExpected)
            {
                var crystalPulse = 0.82f + 0.18f * pulse;
                DrawDiamond(drawList, center, medallionRadius * 0.43f * crystalPulse,
                    ColorUtils.WithAlpha(spec.Secondary, 0.46f * opacity));
                DrawDiamond(drawList, center, medallionRadius * 0.25f * crystalPulse,
                    ColorUtils.WithAlpha(Palette.CrystalWhite, 0.30f * opacity));
            }
            else
            {
                var plate = medallionRadius * 1.36f;
                var min = center - new Vector2(plate * 0.5f);
                Layout.SlotIcon(drawList, min, plate, spec.Icon,
                    ColorUtils.WithAlpha(ColorUtils.LerpColor(Vector4.One, spec.Secondary, 0.20f), opacity));
            }

            var arcStart = time * 0.9f;
            StrokeArc(drawList, center, medallionRadius * 1.20f, arcStart, arcStart + 1.05f,
                ColorUtils.WithAlpha(Palette.SpheneGold, 0.52f * opacity), MathF.Max(1f, 1.5f * scale), 24);
            StrokeArc(drawList, center, medallionRadius * 1.20f, arcStart + MathF.PI, arcStart + MathF.PI + 0.42f,
                ColorUtils.WithAlpha(Palette.SpheneGold, 0.25f * opacity), MathF.Max(1f, scale), 16);
        }

        private static void DrawAetherColumn(ImDrawListPtr drawList, Vector2 min, Vector2 max,
            Vector2 center, float radius, Vector4 accent, Vector4 secondary, float time, float opacity)
        {
            var width = max.X - min.X;
            var baseHalf = MathF.Min(width * 0.34f, radius * 2.45f);
            var apex = center + new Vector2(0f, -radius * 0.72f);
            var baseLeft = new Vector2(center.X - baseHalf, max.Y);
            var baseRight = new Vector2(center.X + baseHalf, max.Y);
            drawList.AddTriangleFilled(apex, baseLeft, baseRight,
                ColorUtils.ToU32(ColorUtils.WithAlpha(accent, 0.012f * opacity)));
            var middleHalf = baseHalf * 0.70f;
            drawList.AddTriangleFilled(apex + new Vector2(0f, radius * 0.04f),
                new Vector2(center.X - middleHalf, max.Y), new Vector2(center.X + middleHalf, max.Y),
                ColorUtils.ToU32(ColorUtils.WithAlpha(accent, 0.016f * opacity)));
            var innerHalf = baseHalf * 0.42f;
            drawList.AddTriangleFilled(apex + new Vector2(0f, radius * 0.10f),
                new Vector2(center.X - innerHalf, max.Y), new Vector2(center.X + innerHalf, max.Y),
                ColorUtils.ToU32(ColorUtils.WithAlpha(secondary, 0.020f * opacity)));

            var scanY = min.Y + (max.Y - min.Y) * ((time * 0.11f) % 1f);
            drawList.AddLine(new Vector2(min.X + width * 0.12f, scanY),
                new Vector2(max.X - width * 0.12f, scanY),
                ColorUtils.ToU32(ColorUtils.WithAlpha(secondary, 0.026f * opacity)),
                MathF.Max(1f, Scale));
        }

        private static void DrawEdgeVignette(ImDrawListPtr drawList, Vector2 min, Vector2 max,
            Vector4 accent, Vector4 secondary, float opacity)
        {
            var width = max.X - min.X;
            var height = max.Y - min.Y;
            var radius = MathF.Min(width, height) * 0.38f;
            drawList.AddCircleFilled(min, radius,
                ColorUtils.ToU32(ColorUtils.WithAlpha(accent, 0.007f * opacity)), 32);
            drawList.AddCircleFilled(new Vector2(max.X, min.Y), radius,
                ColorUtils.ToU32(ColorUtils.WithAlpha(secondary, 0.006f * opacity)), 32);
            drawList.AddCircleFilled(max, radius,
                ColorUtils.ToU32(ColorUtils.WithAlpha(accent, 0.007f * opacity)), 32);
            drawList.AddCircleFilled(new Vector2(min.X, max.Y), radius,
                ColorUtils.ToU32(ColorUtils.WithAlpha(secondary, 0.006f * opacity)), 32);
        }

        private static void DrawStatusBlock(ImDrawListPtr drawList, Vector2 min, Vector2 max,
            string status, string? detail, Vector4 secondary, float time, float opacity)
        {
            var scale = Scale;
            var width = max.X - min.X;
            var centerX = min.X + width * 0.5f;
            var lineH = ImGui.GetTextLineHeight();
            var statusText = Text.Ellipsize(status, width - 34f * scale);
            var detailText = detail == null ? null : Text.Ellipsize(detail, width - 34f * scale);
            var statusY = max.Y - 58f * scale - (detailText == null ? lineH * 0.5f : 0f);

            var heading = HeadingFont;
            if (heading != null)
            {
                using (heading.Push())
                {
                    AddCenteredText(drawList, centerX, statusY, statusText,
                        ColorUtils.WithAlpha(Colors.TextPrimary, 0.96f * opacity));
                }
            }
            else
            {
                AddCenteredText(drawList, centerX, statusY, statusText,
                    ColorUtils.WithAlpha(Colors.TextPrimary, 0.96f * opacity));
            }

            if (detailText != null)
            {
                AddCenteredText(drawList, centerX, statusY + lineH + 6f * scale, detailText,
                    ColorUtils.WithAlpha(Colors.TextSecondary, 0.82f * opacity));
            }

            var barWidth = MathF.Min(width * 0.38f, 250f * scale);
            var barHeight = MathF.Max(2f, 2.4f * scale);
            var barMin = new Vector2(centerX - barWidth * 0.5f, max.Y - 16f * scale);
            var barMax = barMin + new Vector2(barWidth, barHeight);
            drawList.AddRectFilled(barMin, barMax,
                ColorUtils.ToU32(ColorUtils.WithAlpha(Palette.CrystalWhite, 0.09f * opacity)), barHeight * 0.5f);
            var phase = 0.5f + 0.5f * MathF.Sin(time * 1.75f);
            var segmentWidth = barWidth * 0.28f;
            var segmentX = barMin.X + phase * (barWidth - segmentWidth);
            drawList.AddRectFilled(new Vector2(segmentX, barMin.Y),
                new Vector2(segmentX + segmentWidth, barMax.Y),
                ColorUtils.ToU32(ColorUtils.WithAlpha(Palette.SpheneGold, 0.68f * opacity)), barHeight * 0.5f);
            var glintX = segmentX + segmentWidth * (0.25f + 0.5f * phase);
            drawList.AddCircleFilled(new Vector2(glintX, barMin.Y + barHeight * 0.5f),
                MathF.Max(1.2f * scale, barHeight),
                ColorUtils.ToU32(ColorUtils.WithAlpha(secondary, 0.36f * opacity)), 10);
        }

        private static void DrawPanelMotes(ImDrawListPtr drawList, Vector2 min, Vector2 max,
            Vector4 accent, Vector4 secondary, float time, float opacity)
        {
            var width = max.X - min.X;
            var height = max.Y - min.Y;
            for (var i = 0; i < 30; i++)
            {
                var h0 = Hash01(i, 13);
                var h1 = Hash01(i, 29);
                var h2 = Hash01(i, 47);
                var drift = (time * (0.014f + h2 * 0.030f) + h0) % 1f;
                var x = min.X + width * PositiveFraction(h0 + 0.022f * MathF.Sin(time * 0.6f + i));
                var y = max.Y - height * drift;
                var edgeFade = MathF.Min(1f, MathF.Min(y - min.Y, max.Y - y) / MathF.Max(1f, height * 0.14f));
                if (edgeFade <= 0f)
                {
                    continue;
                }
                var color = i % 4 == 0 ? Palette.LuminousGold : i % 3 == 0 ? secondary : accent;
                var radius = MathF.Max(0.8f, (0.8f + h1 * 1.7f) * Scale);
                drawList.AddCircleFilled(new Vector2(x, y), radius,
                    ColorUtils.ToU32(ColorUtils.WithAlpha(color, (0.08f + h1 * 0.17f) * edgeFade * opacity)), 8);
                if (i % 7 == 0)
                {
                    DrawDiamond(drawList, new Vector2(x, y), radius * 1.8f,
                        ColorUtils.WithAlpha(color, 0.10f * edgeFade * opacity));
                }
            }
        }

        private static void DrawDiamond(ImDrawListPtr drawList, Vector2 center, float radius, Vector4 color)
        {
            var up = center + new Vector2(0f, -radius);
            var right = center + new Vector2(radius, 0f);
            var down = center + new Vector2(0f, radius);
            var left = center + new Vector2(-radius, 0f);
            drawList.AddQuadFilled(up, right, down, left, ColorUtils.ToU32(color));
        }

        private static void AddCenteredText(ImDrawListPtr drawList, float centerX, float y,
            string text, Vector4 color)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var size = ImGui.CalcTextSize(text);
            drawList.AddText(new Vector2(centerX - size.X * 0.5f, y), ColorUtils.ToU32(color), text);
        }

        private static void StrokeArc(ImDrawListPtr drawList, Vector2 center, float radius,
            float startAngle, float endAngle, Vector4 color, float thickness, int segments)
        {
            drawList.PathClear();
            drawList.PathArcTo(center, radius, startAngle, endAngle, segments);
            drawList.PathStroke(ColorUtils.ToU32(color), ImDrawFlags.None, thickness);
        }

        private static float PositiveFraction(float value)
        {
            var fraction = value - MathF.Floor(value);
            return fraction < 0f ? fraction + 1f : fraction;
        }

        private static float Hash01(int index, int salt)
        {
            unchecked
            {
                var x = (uint)(index * 747796405 + salt * 2891336453 + 1013904223);
                x = (x ^ (x >> 16)) * 2246822519u;
                x = (x ^ (x >> 13)) * 3266489917u;
                x ^= x >> 16;
                return (x & 0x00FFFFFF) / 16777215f;
            }
        }
    }
}
