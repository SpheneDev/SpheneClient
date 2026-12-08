using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Sphene.Services.Mediator;
using Sphene.Utils;

namespace Sphene.UI.Design;

public static partial class SpheneUI
{
    /// <summary>
    /// FontAwesome icon primitives: glyph text, icon buttons and
    /// icon+label buttons · including the per-key style override system
    /// (<see cref="ThemeConfiguration.ButtonStyles"/>). All glyphs render
    /// through the shared icon font handle.
    /// </summary>
    public static class Icons
    {
        /// <summary>Measured size of an icon glyph.</summary>
        public static Vector2 Size(FontAwesomeIcon icon)
        {
            using var font = PushIconFont();
            return ImGui.CalcTextSize(icon.ToIconString());
        }

        /// <summary>Standard button size for an icon glyph.</summary>
        public static Vector2 ButtonSize(FontAwesomeIcon icon)
        {
            using var font = PushIconFont();
            return ImGuiHelpers.GetButtonSize(icon.ToIconString());
        }

        /// <summary>Natural width of an <see cref="TextButton"/> for the given content.</summary>
        public static float TextButtonWidth(FontAwesomeIcon icon, string text)
        {
            if (!SpheneUI.ThemeScopeTracker.InCompactScope)
            {
                return Controls.SegAutoWidth(text, icon, ImGui.GetFrameHeight());
            }
            Vector2 iconSize;
            using (PushIconFont())
            {
                iconSize = ImGui.CalcTextSize(icon.ToIconString());
            }
            var textSize = ImGui.CalcTextSize(text);
            var gap = 3f * SpheneUI.Scale;
            return iconSize.X + textSize.X + ImGui.GetStyle().FramePadding.X * 2f + gap;
        }

        /// <summary>Icon glyph as text, in the themed text color.</summary>
        public static void Icon(FontAwesomeIcon icon, Vector4? color = null)
            => Icon(icon, color.HasValue ? ColorUtils.ToU32(color.Value) : ImGui.GetColorU32(ImGuiCol.Text));

        /// <summary>Icon glyph as text in an explicit packed color.</summary>
        public static void Icon(FontAwesomeIcon icon, uint color)
        {
            if (IconFont is { } font)
            {
                Text.Font(font, icon.ToIconString(), color);
            }
            else
            {
                using var pushed = ImRaii.PushColor(ImGuiCol.Text, color);
                ImGui.TextUnformatted(icon.ToIconString());
            }
        }

        /// <summary>
        /// Glyph-centric glow — light emanating from the icon shape itself:
        /// offset copies of the glyph at growing radius and fading alpha,
        /// drawn beneath where the crisp original will follow. Must be called
        /// inside a pushed icon font.
        /// </summary>
        public static void AddGlyphGlow(ImDrawListPtr drawList, Vector2 glyphPos, string glyph,
            Vector4 tone, float intensity)
        {
            var near = ColorUtils.ToU32(ColorUtils.WithAlpha(tone, intensity));
            var far = ColorUtils.ToU32(ColorUtils.WithAlpha(tone, intensity * 0.45f));
            for (var d = 0; d < 8; d++)
            {
                var a = d * MathF.PI / 4f;
                drawList.AddText(glyphPos + new Vector2(MathF.Cos(a), MathF.Sin(a)) * SpheneUI.Scale, near, glyph);
            }
            for (var d = 0; d < 8; d++)
            {
                var a = d * MathF.PI / 4f + MathF.PI / 8f;
                drawList.AddText(glyphPos + new Vector2(MathF.Cos(a), MathF.Sin(a)) * 2f * SpheneUI.Scale, far, glyph);
            }
        }

        /// <summary>Checkmark/cross icon colored by the boolean state.</summary>
        public static void BoolIcon(bool value, bool inline = true)
        {
            using var green = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.HealerGreen, value);
            using var red = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed, !value);
            if (inline)
            {
                ImGui.SameLine();
            }
            Icon(value ? FontAwesomeIcon.Check : FontAwesomeIcon.Times);
        }

        /// <summary>Pushes the shared icon font. Shared across design modules.</summary>
        internal static IDisposable PushFont() => PushIconFont();

        private static IDisposable PushIconFont()
            => IconFont?.Push() ?? new EmptyScope();

        private sealed class EmptyScope : IDisposable
        {
            public void Dispose() { }
        }

        /// <summary>
        /// Icon-only button rendered as an empty ImGui button plus a centered
        /// glyph on the draw list. Honors <paramref name="styleKey"/> overrides
        /// (size deltas, colors, icon offset) from the theme configuration.
        /// </summary>
        public static bool Button(FontAwesomeIcon icon, float? height = null, float? iconScale = null,
            float? iconPixelSize = null, float? width = null, string? styleKey = null,
            bool enabled = true, bool forceGhost = false, float? iconCenterY = null,
            bool alignIconRight = false)
        {
            // SegCore dims its draw-list colors explicitly; the legacy frame
            // path relies on BeginDisabled's style-alpha for its widgets.
            using var disabledScope = ImRaii.Disabled(!enabled);
            var glyph = icon.ToIconString();
            var fontScale = iconPixelSize.HasValue
                ? MathF.Max(1f, MathF.Round(iconPixelSize.Value / ImGui.GetFontSize()))
                : (iconScale ?? 1f);

            ImGui.PushID(glyph);
            Vector2 glyphSize;
            using (PushIconFont())
            {
                if (MathF.Abs(fontScale - 1f) > 0.0001f)
                {
                    ImGui.SetWindowFontScale(fontScale);
                }
                glyphSize = ImGui.CalcTextSize(glyph);
                if (MathF.Abs(fontScale - 1f) > 0.0001f)
                {
                    ImGui.SetWindowFontScale(1f);
                }
            }
            var drawList = ImGui.GetWindowDrawList();
            var cursorPos = ImGui.GetCursorScreenPos();
            var buttonWidth = width ?? (glyphSize.X + ImGui.GetStyle().FramePadding.X * 2f);
            var buttonHeight = height ?? ImGui.GetFrameHeight();

            var buttonPos = cursorPos;
            bool result;
            var theme = Theme.Current;
            ButtonStyleOverride? overrideStyle = null;
            if (!string.IsNullOrEmpty(styleKey))
            {
                theme.ButtonStyles.TryGetValue(styleKey, out overrideStyle);
            }
            // Outside compact scopes · and when no style override or the
            // style picker applies · icon buttons render through the shared
            // segmented renderer (the zone look shared with the nav rails).
            if (!forceGhost && !SpheneUI.ThemeScopeTracker.InCompactScope && overrideStyle == null
                && (string.IsNullOrEmpty(styleKey) || !ButtonStyleManagerUI.IsPickerEnabled))
            {
                ImGui.PopID();
                return Controls.SegCore(glyph, null, icon,
                    new Vector2(buttonWidth, buttonHeight), Colors.Accent,
                    enabled: enabled, iconScale: fontScale);
            }
            if (overrideStyle != null)
            {
                buttonWidth += overrideStyle.WidthDelta;
                buttonHeight += overrideStyle.HeightDelta;
            }
            // Compact scope renders ghost buttons: no background at rest — the
            // glyph sits bare on the surface and hover wraps it in light that
            // emanates from the icon shape itself. The style picker keeps the
            // classic frame so edited Button/Hover/Active colors stay visible
            // while they are being configured.
            var ghost = forceGhost || !ButtonStyleManagerUI.IsPickerEnabled;
            bool hovered = false;
            bool held = false;
            if (ghost)
            {
                result = ImGui.InvisibleButton("##ghostframe", new Vector2(buttonWidth, buttonHeight));
                hovered = enabled && ImGui.IsItemHovered();
                held = enabled && ImGui.IsItemActive();
            }
            else
            {
                result = DrawButtonFrame(buttonWidth, buttonHeight, overrideStyle, theme);
            }

            var glyphCenterX = alignIconRight
                ? buttonWidth - glyphSize.X / 2f
                : buttonWidth / 2f;
            var glyphPos = new Vector2(buttonPos.X + glyphCenterX - (glyphSize.X / 2f),
                buttonPos.Y + (iconCenterY ?? buttonHeight / 2f) - (glyphSize.Y / 2f));
            if (overrideStyle != null)
            {
                glyphPos += overrideStyle.IconOffset;
            }
            if (ghost && held)
            {
                glyphPos += new Vector2(0f, SpheneUI.Scale);
            }
            using (PushIconFont())
            {
                if (MathF.Abs(fontScale - 1f) > 0.0001f)
                {
                    ImGui.SetWindowFontScale(fontScale);
                }
                var glowTone = overrideStyle?.Icon ?? theme.CompactAccent;
                if (ghost && hovered)
                {
                    AddGlyphGlow(drawList, glyphPos, glyph, glowTone, held ? 0.55f : 0.38f);
                }
                uint iconColorU32;
                if (overrideStyle?.Icon.HasValue == true)
                {
                    iconColorU32 = ImGui.GetColorU32(overrideStyle.Icon.Value);
                }
                else if (ghost)
                {
                    iconColorU32 = ColorUtils.ToU32(hovered
                        ? ColorUtils.LerpColor(theme.CompactAccent, Vector4.One, 0.35f)
                        : theme.CompactTextSecondary);
                }
                else
                {
                    iconColorU32 = ImGui.GetColorU32(ImGuiCol.Text);
                }
                drawList.AddText(glyphPos, iconColorU32, glyph);
                if (MathF.Abs(fontScale - 1f) > 0.0001f)
                {
                    ImGui.SetWindowFontScale(1f);
                }
            }
            ImGui.PopID();

            if (result && !string.IsNullOrEmpty(styleKey) && ButtonStyleManagerUI.IsPickerEnabled)
            {
                Mediator?.Publish(new ThemeNavigateToButtonSettingsMessage(styleKey));
                return false;
            }

            return result;
        }

        /// <summary>Short uppercase text rendered as an icon-only button -
        /// for badges that exist as letters rather than font glyphs
        /// ("GIF"). Shares the segmented zone look and the icon button's
        /// height; the width grows to fit the text.</summary>
        public static bool Button(string badgeText, float? height = null,
            float? width = null, bool enabled = true)
        {
            using var disabledScope = ImRaii.Disabled(!enabled);
            const float badgeScale = 0.58f;
            var buttonHeight = height ?? ImGui.GetFrameHeight();
            ImGui.SetWindowFontScale(badgeScale);
            var textSize = ImGui.CalcTextSize(badgeText);
            ImGui.SetWindowFontScale(1f);
            var buttonWidth = width ?? MathF.Max(buttonHeight,
                textSize.X + ImGui.GetStyle().FramePadding.X * 2f);
            if (!SpheneUI.ThemeScopeTracker.InCompactScope)
            {
                return Controls.SegCore(badgeText, null, null,
                    new Vector2(buttonWidth, buttonHeight), Colors.Accent,
                    enabled: enabled,
                    zoneContent: (drawList, zoneMin, zoneMax) =>
                    {
                        var hovered = enabled && ImGui.IsItemHovered();
                        var held = enabled && ImGui.IsItemActive();
                        var dim = enabled ? 1f : 0.45f;
                        var col = hovered
                            ? ColorUtils.LerpColor(Colors.Accent, Vector4.One, 0.3f)
                            : ColorUtils.LerpColor(Colors.Accent, Vector4.One, 0.1f);
                        col.W *= dim;
                        ImGui.SetWindowFontScale(badgeScale);
                        drawList.AddText((zoneMin + zoneMax) * 0.5f - textSize * 0.5f
                                + new Vector2(0f, held ? SpheneUI.Scale : 0f),
                            ColorUtils.ToU32(col), badgeText);
                        ImGui.SetWindowFontScale(1f);
                    });
            }
            var cursorPos = ImGui.GetCursorScreenPos();
            var theme = Theme.Current;
            var clicked = DrawButtonFrame(buttonWidth, buttonHeight, null, theme);
            var dl = ImGui.GetWindowDrawList();
            ImGui.SetWindowFontScale(badgeScale);
            dl.AddText(cursorPos + new Vector2(
                    (buttonWidth - textSize.X) * 0.5f,
                    (buttonHeight - textSize.Y) * 0.5f),
                ImGui.GetColorU32(ImGuiCol.Text), badgeText);
            ImGui.SetWindowFontScale(1f);
            return clicked;
        }

        /// <summary>Borderless icon button - a plain glyph that tints on
        /// hover, for controls embedded inside another frame (composer
        /// caps). Same hit area as a normal icon button.</summary>
        public static bool GhostButton(FontAwesomeIcon icon, bool enabled = true)
            => GhostButtonCore(icon.ToIconString(), iconFont: true, enabled);

        /// <summary>Borderless short-text button ("GIF" badge) - same ghost
        /// treatment as <see cref="GhostButton(FontAwesomeIcon, bool)"/>.</summary>
        public static bool GhostButton(string badgeText, bool enabled = true)
            => GhostButtonCore(badgeText, iconFont: false, enabled);

        private static bool GhostButtonCore(string glyph, bool iconFont, bool enabled)
        {
            using var disabledScope = ImRaii.Disabled(!enabled);
            // the hit slot measures at slotScale while the badge draws at
            // drawScale - text badges grow visually without moving their
            // neighbors (ghost caps have no visible bounds anyway)
            const float slotScale = 0.58f;
            const float drawScale = 0.9f;
            var h = ImGui.GetFrameHeight();
            Vector2 slotSize, drawSize;
            using (iconFont ? PushIconFont() : new EmptyScope())
            {
                if (!iconFont)
                {
                    ImGui.SetWindowFontScale(slotScale);
                }
                slotSize = ImGui.CalcTextSize(glyph);
                if (!iconFont)
                {
                    ImGui.SetWindowFontScale(drawScale);
                }
                drawSize = ImGui.CalcTextSize(glyph);
                if (!iconFont)
                {
                    ImGui.SetWindowFontScale(1f);
                }
            }
            var w = MathF.Max(h, slotSize.X + ImGui.GetStyle().FramePadding.X);
            ImGui.PushID(glyph);
            var pos = ImGui.GetCursorScreenPos();
            var clicked = ImGui.InvisibleButton("##ghostbtn", new Vector2(w, h));
            var hovered = enabled && ImGui.IsItemHovered();
            var held = enabled && ImGui.IsItemActive();
            var dim = enabled ? 1f : 0.45f;
            var col = hovered
                ? ColorUtils.LerpColor(Colors.Accent, Vector4.One, 0.3f)
                : ColorUtils.LerpColor(Colors.Accent, Vector4.One, 0.1f);
            col.W *= dim;
            var dl = ImGui.GetWindowDrawList();
            var center = pos + new Vector2(w, h) * 0.5f;
            using (iconFont ? PushIconFont() : new EmptyScope())
            {
                if (!iconFont)
                {
                    ImGui.SetWindowFontScale(drawScale);
                }
                dl.AddText(center - drawSize * 0.5f
                        + new Vector2(0f, held ? SpheneUI.Scale : 0f),
                    ColorUtils.ToU32(col), glyph);
                if (!iconFont)
                {
                    ImGui.SetWindowFontScale(1f);
                }
            }
            ImGui.PopID();
            return clicked;
        }

        /// <summary>Icon + label button in the standard theme colors.</summary>
        public static bool TextButton(FontAwesomeIcon icon, string text, float? width = null,
            bool isInPopup = false, string? styleKey = null)
        {
            return TextButtonInternal(icon, text,
                isInPopup ? ColorHelpers.RgbaUintToVector4(ImGui.GetColorU32(ImGuiCol.PopupBg)) : null,
                width <= 0 ? null : width,
                null, null, styleKey);
        }

        /// <summary>Icon + label button tinted with the theme's action-button colors.</summary>
        public static bool ActionButton(FontAwesomeIcon icon, string text, float? width = null,
            string? styleKey = null)
        {
            var theme = Theme.Current;
            return TextButtonInternal(icon, text, theme.CompactActionButton, width <= 0 ? null : width,
                theme.CompactActionButtonHovered, theme.CompactActionButtonActive, styleKey);
        }

        private static bool TextButtonInternal(FontAwesomeIcon icon, string text,
            Vector4? defaultColor = null, float? width = null,
            Vector4? hoveredColor = null, Vector4? activeColor = null, string? styleKey = null)
        {
            // Outside compact scopes, icon + label buttons render through the
            // shared segmented renderer (icon zone + seam + label).
            if (!SpheneUI.ThemeScopeTracker.InCompactScope)
            {
                ButtonStyleOverride? routeOverride = null;
                if (!string.IsNullOrEmpty(styleKey))
                {
                    Theme.Current.ButtonStyles.TryGetValue(styleKey, out routeOverride);
                }
                if (routeOverride == null
                    && (string.IsNullOrEmpty(styleKey) || !ButtonStyleManagerUI.IsPickerEnabled))
                {
                    return Controls.SegCore(text, text, icon,
                        width.HasValue ? new Vector2(width.Value, 0f) : null, Colors.Accent);
                }
            }
            var pushedColors = 0;
            var pushedVars = 0;
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, Metrics.ButtonRadius); pushedVars++;
            ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, Metrics.ButtonBorderSize); pushedVars++;
            if (defaultColor.HasValue)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, defaultColor.Value);
                pushedColors++;
            }
            if (hoveredColor.HasValue)
            {
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, hoveredColor.Value);
                pushedColors++;
            }
            if (activeColor.HasValue)
            {
                ImGui.PushStyleColor(ImGuiCol.ButtonActive, activeColor.Value);
                pushedColors++;
            }
            ButtonStyleOverride? overrideStyle = null;
            if (!string.IsNullOrEmpty(styleKey))
            {
                var theme = Theme.Current;
                if (theme.ButtonStyles.TryGetValue(styleKey, out var found))
                {
                    overrideStyle = found;
                    if (found.Button.HasValue) { ImGui.PushStyleColor(ImGuiCol.Button, found.Button.Value); pushedColors++; }
                    if (found.ButtonHovered.HasValue) { ImGui.PushStyleColor(ImGuiCol.ButtonHovered, found.ButtonHovered.Value); pushedColors++; }
                    if (found.ButtonActive.HasValue) { ImGui.PushStyleColor(ImGuiCol.ButtonActive, found.ButtonActive.Value); pushedColors++; }
                    if (found.Text.HasValue) { ImGui.PushStyleColor(ImGuiCol.Text, found.Text.Value); pushedColors++; }
                    ImGui.PushStyleColor(ImGuiCol.Border, found.Border ?? theme.Border); pushedColors++;
                    ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, found.BorderSize ?? 0f); pushedVars++;
                }
            }

            ImGui.PushID(text);
            Vector2 glyphSize;
            using (PushIconFont())
            {
                glyphSize = ImGui.CalcTextSize(icon.ToIconString());
            }
            var textSize = ImGui.CalcTextSize(text);
            var drawList = ImGui.GetWindowDrawList();
            var cursorPos = ImGui.GetCursorScreenPos();
            var gap = 3f * SpheneUI.Scale;
            var buttonWidth = width ?? glyphSize.X + textSize.X + ImGui.GetStyle().FramePadding.X * 2f + gap;
            var buttonHeight = ImGui.GetFrameHeight();
            if (overrideStyle != null)
            {
                buttonWidth += overrideStyle.WidthDelta;
                buttonHeight += overrideStyle.HeightDelta;
            }
            var result = ImGui.Button(string.Empty, new Vector2(buttonWidth, buttonHeight));
            var glyphPos = new Vector2(cursorPos.X + ImGui.GetStyle().FramePadding.X,
                cursorPos.Y + ImGui.GetStyle().FramePadding.Y);
            using (PushIconFont())
            {
                if (overrideStyle != null)
                {
                    glyphPos += overrideStyle.IconOffset;
                }
                var iconColorU32 = overrideStyle?.Icon.HasValue == true
                    ? ImGui.GetColorU32(overrideStyle.Icon.Value)
                    : ImGui.GetColorU32(ImGuiCol.Text);
                drawList.AddText(glyphPos, iconColorU32, icon.ToIconString());
            }
            var labelPos = new Vector2(glyphPos.X + glyphSize.X + gap,
                cursorPos.Y + ImGui.GetStyle().FramePadding.Y);
            var labelColorU32 = overrideStyle?.Text.HasValue == true
                ? ImGui.GetColorU32(overrideStyle.Text.Value)
                : ImGui.GetColorU32(ImGuiCol.Text);
            drawList.AddText(labelPos, labelColorU32, text);
            ImGui.PopID();
            if (pushedVars > 0)
            {
                ImGui.PopStyleVar(pushedVars);
            }
            if (pushedColors > 0)
            {
                ImGui.PopStyleColor(pushedColors);
            }

            return result;
        }

        /// <summary>Renders the clickable button frame with style-override colors pushed.</summary>
        private static bool DrawButtonFrame(float buttonWidth, float buttonHeight,
            ButtonStyleOverride? overrideStyle, ThemeConfiguration theme)
        {
            var pushedColors = 0;
            var pushedVars = 0;
            if (overrideStyle != null)
            {
                if (overrideStyle.Button.HasValue) { ImGui.PushStyleColor(ImGuiCol.Button, overrideStyle.Button.Value); pushedColors++; }
                if (overrideStyle.ButtonHovered.HasValue) { ImGui.PushStyleColor(ImGuiCol.ButtonHovered, overrideStyle.ButtonHovered.Value); pushedColors++; }
                if (overrideStyle.ButtonActive.HasValue) { ImGui.PushStyleColor(ImGuiCol.ButtonActive, overrideStyle.ButtonActive.Value); pushedColors++; }
                if (overrideStyle.Text.HasValue) { ImGui.PushStyleColor(ImGuiCol.Text, overrideStyle.Text.Value); pushedColors++; }
            }
            ImGui.PushStyleColor(ImGuiCol.Border, overrideStyle?.Border ?? theme.Border); pushedColors++;
            ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, overrideStyle?.BorderSize ?? 0f); pushedVars++;
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, Metrics.ButtonRadius); pushedVars++;
            var result = ImGui.Button(string.Empty, new Vector2(buttonWidth, buttonHeight));
            if (pushedVars > 0)
            {
                ImGui.PopStyleVar(pushedVars);
            }
            if (pushedColors > 0)
            {
                ImGui.PopStyleColor(pushedColors);
            }
            return result;
        }
    }
}
