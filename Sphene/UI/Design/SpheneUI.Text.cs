using System;
using System.Numerics;
using System.Collections.Concurrent;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace Sphene.UI.Design;

public static partial class SpheneUI
{
    /// <summary>
    /// Every text primitive of the design system -
    /// all helpers render through ImGui.TextUnformatted and resolve colors through theme tokens.
    /// </summary>
    public static class Text
    {
        /// <summary>Plain text in the themed text color · replaces raw ImGui.Text/TextUnformatted.</summary>
        public static void Plain(string text) => ImGui.TextUnformatted(text);

        /// <summary>Wrapped text in the themed text color.</summary>
        public static void Wrapped(string text, float wrapPos = 0)
        {
            ImGui.PushTextWrapPos(wrapPos);
            ImGui.TextUnformatted(text);
            ImGui.PopTextWrapPos();
        }

        /// <summary>Truncates text to maxWidth pixels with an ellipsis - first line only, binary-search measured.</summary>
        public static string Ellipsize(string text, float maxWidth)
        {
            if (maxWidth <= 0f || ImGui.CalcTextSize(text).X <= maxWidth)
            {
                return text;
            }
            var newline = text.IndexOf('\n', StringComparison.Ordinal);
            var line = newline >= 0 ? text[..newline] : text;
            if (line.Length > 256)
            {
                line = line[..256];
            }
            var ellipsisW = ImGui.CalcTextSize("...").X;
            var lo = 0;
            var hi = line.Length;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (ImGui.CalcTextSize(line[..mid]).X + ellipsisW <= maxWidth)
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return lo <= 0 ? "..." : line[..lo].TrimEnd() + "...";
        }

        /// <summary>
        /// Inline navigational text - plain themed text that tints accent on hover, shows a hand cursor and reports the click;
        /// pair with AttachTooltip for the destination hint.
        /// </summary>
        public static bool Link(string text) => Link(text, null);

        /// <summary>
        /// Link with a fixed accent tint - the "All X" jump-link style under teasers: accent ~0.75 at rest,
        /// full accent + underline + hand on hover; the label carries its own arrow.
        /// </summary>
        public static bool Link(string text, Vector4? accent)
        {
            var pos = ImGui.GetCursorScreenPos();
            var size = ImGui.CalcTextSize(text);
            var hovered = ImGui.IsMouseHoveringRect(pos, pos + size);
            if (accent.HasValue)
            {
                Colored(text, ColorUtils.WithAlpha(accent.Value, hovered ? 1f : 0.75f));
            }
            else
            {
                Colored(text, hovered ? Colors.Accent : null);
            }
            if (hovered)
            {
                if (accent.HasValue)
                {
                    var underlineY = pos.Y + size.Y - 1f;
                    ImGui.GetWindowDrawList().AddLine(
                        new Vector2(pos.X, underlineY),
                        new Vector2(pos.X + size.X, underlineY),
                        ColorUtils.ToU32(accent.Value));
                }
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }
            return ImGui.IsItemClicked();
        }

        /// <summary>Text in an explicit color; null keeps the themed text color.</summary>
        public static void Colored(string text, Vector4? color)
        {
            if (color.HasValue)
            {
                using var pushed = ImRaii.PushColor(ImGuiCol.Text, color.Value);
                ImGui.TextUnformatted(text);
            }
            else
            {
                ImGui.TextUnformatted(text);
            }
        }

        /// <summary>Colored wrapped text.</summary>
        public static void ColoredWrapped(string text, Vector4 color, float wrapPos = 0)
        {
            using var pushed = ImRaii.PushColor(ImGuiCol.Text, color);
            Wrapped(text, wrapPos);
        }

        /// <summary>Bullet-prefixed text line · replaces raw ImGui.BulletText.</summary>
        public static void Bullet(string text) => ImGui.BulletText(text);

        /// <summary>Secondary-tone wrapped text · the standard description style.</summary>
        public static void Muted(string text) => Colored(text, Colors.TextMuted);

        /// <summary>Secondary-tone wrapped text · the standard description style.</summary>
        public static void MutedWrapped(string text, float wrapPos = 0)
            => ColoredWrapped(text, Colors.TextMuted, wrapPos);

        /// <summary>Meta text for feed rows and card footers (timestamps, counts, separators) - a touch dimmer than Muted.</summary>
        /// <summary>Word-wraps text into at most maxLines lines at maxWidth; the last line is ellipsized on overflow.</summary>
        public static List<string> WrapLines(string text, float maxWidth,
            int maxLines)
        {
            var lines = new List<string>();
            var remaining = text.Trim();
            while (remaining.Length > 0 && lines.Count < maxLines)
            {
                if (ImGui.CalcTextSize(remaining).X <= maxWidth)
                {
                    lines.Add(remaining);
                    break;
                }
                var cut = 0;
                var sp = -1;
                for (var i = 0; i < remaining.Length; i++)
                {
                    if (remaining[i] == ' ') sp = i;
                    if (ImGui.CalcTextSize(remaining[..i]).X > maxWidth) break;
                    cut = i;
                }
                if (sp > 0 && sp < cut) cut = sp;
                if (lines.Count == maxLines - 1)
                {
                    lines.Add(Ellipsize(remaining, maxWidth));
                    break;
                }
                lines.Add(remaining[..cut].TrimEnd());
                remaining = remaining[cut..].TrimStart();
            }
            return lines;
        }

        /// <summary>Canonical date format for user-facing text: "Jun 12, 2026" - ISO strings pass through when unparseable.</summary>
        public static string FormatDate(string date)
            => DateTime.TryParse(date,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var d)
                ? d.ToString("MMM d, yyyy",
                    System.Globalization.CultureInfo.InvariantCulture)
                : date;

        /// <summary>"Jun 12, 2026"</summary>
        public static string FormatDate(DateTime date)
            => date.ToString("MMM d, yyyy",
                System.Globalization.CultureInfo.InvariantCulture);

        public static string FormatDate(DateTimeOffset date)
            => FormatDate(date.DateTime);

        /// <summary>"Jun 12, 2026 14:30"</summary>
        public static string FormatDateTime(DateTime date, bool includeSeconds = false)
            => date.ToString(
                includeSeconds ? "MMM d, yyyy HH:mm:ss" : "MMM d, yyyy HH:mm",
                System.Globalization.CultureInfo.InvariantCulture);

        public static string FormatDateTime(DateTimeOffset date,
                bool includeSeconds = false)
            => FormatDateTime(date.DateTime, includeSeconds);

        /// <summary>"14:30" - bare local time for dense meta rows.</summary>
        public static string FormatTime(DateTime date)
            => date.ToString("HH:mm",
                System.Globalization.CultureInfo.InvariantCulture);

        public static string FormatTime(DateTimeOffset date)
            => FormatTime(date.DateTime);

        /// <summary>"Jun 12" · short form for dense lists.</summary>
        public static string FormatShortDate(DateTime date)
            => date.ToString("MMM d",
                System.Globalization.CultureInfo.InvariantCulture);

        public static string FormatShortDate(DateTimeOffset date)
            => FormatShortDate(date.DateTime);

        public static void Timestamp(string text)
            => Colored(text, ColorUtils.WithAlpha(Colors.TextMuted,
                Colors.TextMuted.W * 0.82f));

        /// <summary>Right-aligned variant of Timestamp for meta text docked to the row's end.</summary>
        public static void TimestampRight(string text)
        {
            var w = ImGui.CalcTextSize(text).X;
            var avail = ImGui.GetContentRegionAvail().X;
            if (w < avail)
            {
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + avail - w);
            }
            Timestamp(text);
        }

        /// <summary>One-line muted page blurb - ellipsized to the content width, full text rides the hover tooltip.</summary>
        public static void PageIntro(string text)
        {
            var shown = Ellipsize(text, ImGui.GetContentRegionAvail().X);
            Muted(shown);
            if (shown.Length != text.Length)
            {
                SpheneUI.AttachTooltip(text);
            }
        }

        /// <summary>
        /// Large display text in the shared UI font -
        /// renders in the display font (~26px) under Compact so headings stay proportional on small windows.
        /// </summary>
        public static void Big(string text, Vector4? color = null)
        {
            if ((Density.IsCompact ? _displayFont : _uidFont) is { } handle)
            {
                Font(handle, text, color);
            }
            else
            {
                Colored(text, color);
            }
        }

        /// <summary>
        /// Display-size heading text in the dedicated display font (~26px) - never use SetWindowFontScale for headings,
        /// it raster-scales glyphs.
        /// </summary>
        public static void Display(string text, Vector4? color = null)
        {
            if (SpheneUI.DisplayFont is { } font)
            {
                Font(font, text, color);
            }
            else
            {
                Colored(text, color);
            }
        }

        /// <summary>Text rendered in one of the shared font handles.</summary>
        internal static void Font(IFontHandle handle, string text, Vector4? color = null)
            => Font(handle, text, color.HasValue ? ColorUtils.ToU32(color.Value) : ImGui.GetColorU32(ImGuiCol.Text));

        internal static void Font(IFontHandle handle, string text, uint color)
        {
            using var pushedFont = handle.Push();
            using var pushedColor = ImRaii.PushColor(ImGuiCol.Text, color);
            ImGui.TextUnformatted(text);
        }

        /// <summary>Text with a same-size outline, drawn via 8 offset passes - for text over arbitrary imagery.</summary>
        public static void Outlined(string text, Vector4 fontColor, Vector4 outlineColor, int thickness = 1)
        {
            var original = ImGui.GetCursorPos();
            using (ImRaii.PushColor(ImGuiCol.Text, outlineColor))
            {
                ImGui.SetCursorPos(original with { Y = original.Y - thickness });
                ImGui.TextUnformatted(text);
                ImGui.SetCursorPos(original with { X = original.X - thickness });
                ImGui.TextUnformatted(text);
                ImGui.SetCursorPos(original with { Y = original.Y + thickness });
                ImGui.TextUnformatted(text);
                ImGui.SetCursorPos(original with { X = original.X + thickness });
                ImGui.TextUnformatted(text);
                ImGui.SetCursorPos(original with { X = original.X - thickness, Y = original.Y - thickness });
                ImGui.TextUnformatted(text);
                ImGui.SetCursorPos(original with { X = original.X + thickness, Y = original.Y + thickness });
                ImGui.TextUnformatted(text);
                ImGui.SetCursorPos(original with { X = original.X - thickness, Y = original.Y + thickness });
                ImGui.TextUnformatted(text);
                ImGui.SetCursorPos(original with { X = original.X + thickness, Y = original.Y - thickness });
                ImGui.TextUnformatted(text);
            }
            using (ImRaii.PushColor(ImGuiCol.Text, fontColor))
            {
                ImGui.SetCursorPos(original);
                ImGui.TextUnformatted(text);
            }
        }

        /// <summary>Outlined text at the current cursor · alias of <see cref="Outlined"/>.</summary>
        public static void OutlinedOn(string text, Vector4 fontColor, Vector4 outlineColor,
            int thickness = 1)
            => Outlined(text, fontColor, outlineColor, thickness);

        /// <summary>Outlined text painted directly into a draw list.</summary>
        public static void OutlinedOn(ImDrawListPtr drawList, string text, Vector2 textPos,
            uint fontColor, uint outlineColor, int thickness = 1)
        {
            drawList.AddText(textPos with { Y = textPos.Y - thickness }, outlineColor, text);
            drawList.AddText(textPos with { X = textPos.X - thickness }, outlineColor, text);
            drawList.AddText(textPos with { Y = textPos.Y + thickness }, outlineColor, text);
            drawList.AddText(textPos with { X = textPos.X + thickness }, outlineColor, text);
            drawList.AddText(new Vector2(textPos.X - thickness, textPos.Y - thickness), outlineColor, text);
            drawList.AddText(new Vector2(textPos.X + thickness, textPos.Y + thickness), outlineColor, text);
            drawList.AddText(new Vector2(textPos.X - thickness, textPos.Y + thickness), outlineColor, text);
            drawList.AddText(new Vector2(textPos.X + thickness, textPos.Y - thickness), outlineColor, text);
            drawList.AddText(textPos, fontColor, text);
        }

        /// <summary>Page-level header: bold accent title in the display font plus an optional muted description - once at the top of a page.</summary>
        public static void PageHeader(string title, string? description = null)
        {
            Big(title, Colors.TextPrimary);
            if (!string.IsNullOrWhiteSpace(description))
            {
                MutedWrapped(description);
            }
            Layout.VerticalSpace(Spacing.Section);
        }

        /// <summary>Section-level header inside a page or card: accent title plus optional muted description and the section gap.</summary>
        public static void SectionHeader(string title, string? description = null,
            FontAwesomeIcon? icon = null, Vector4? accent = null)
        {
            var tone = accent ?? Palette.CrystalBlue;
            if (icon.HasValue)
            {
                Icons.Icon(icon.Value, tone);
                ImGui.SameLine();
            }
            Colored(title, tone);
            if (!string.IsNullOrWhiteSpace(description))
            {
                MutedWrapped(description);
            }
            Layout.VerticalSpace(Spacing.X8);
        }

        /// <summary>Accent header in the mono font with the double crystal underline - port of the former DrawSpheneHeader primitive.</summary>
        public static void Header(string text, bool underline = true)
        {
            using var font = ImRaii.PushFont(UiBuilder.MonoFont);
            using var color = ImRaii.PushColor(ImGuiCol.Text, ColorUtils.ToU32(Palette.SpheneGold));
            ImGui.TextUnformatted(text);
            if (underline)
            {
                var drawList = ImGui.GetWindowDrawList();
                var pos = ImGui.GetCursorScreenPos();
                var textWidth = ImGui.CalcTextSize(text).X;
                var startPos = new Vector2(pos.X, pos.Y - 2);
                var endPos = new Vector2(pos.X + textWidth, pos.Y - 2);
                drawList.AddLine(startPos, endPos, ColorUtils.ToU32(Palette.CrystalBlue), 2.0f);
                drawList.AddLine(new Vector2(startPos.X, startPos.Y + 1),
                    new Vector2(endPos.X, endPos.Y + 1),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(Palette.EtherealPurple, 0.6f)), 1.0f);
            }
        }

        /// <summary>Centered, optionally width-capped colored text inside a drawn group frame.</summary>
        public static void GroupedCentered(string text, Vector4 color, float? maxWidth = null)
        {
            var availWidth = ImGui.GetContentRegionAvail().X;
            var textWidth = ImGui.CalcTextSize(text, wrapWidth: availWidth).X;
            if (maxWidth != null && textWidth > maxWidth * Scale)
            {
                textWidth = maxWidth.Value * Scale;
            }
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availWidth / 2f) - (textWidth / 2f));
            Layout.Group(() =>
            {
                ColoredWrapped(text, color, ImGui.GetCursorPosX() + textWidth);
            }, expectedWidth: maxWidth == null ? null : maxWidth * Scale);
        }
    }

    /// <summary>Themed tooltip on the last item - honors --SEP-- segment separators and wraps at a readable width.</summary>
    public static void AttachTooltip(string text)
    {
        AttachTooltip(text, ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled));
    }

    /// <summary>Same themed tooltip driven by an explicit hover state - for drawlist-only hit zones that submit no ImGui item.</summary>
    public static void AttachTooltip(string text, bool hovered)
    {
        const string separator = "--SEP--";
        if (!hovered)
        {
            return;
        }
        using var scope = Theme.TooltipScope();
        ImGui.BeginTooltip();
        var wrapW = ImGui.GetFontSize() * 35f;
        ImGui.PushTextWrapPos(wrapW);
        if (text.IndexOf(separator, StringComparison.Ordinal) >= 0)
        {
            var segments = _tooltipSegmentsCache.GetOrAdd(text,
                t => t.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            for (var i = 0; i < segments.Length; i++)
            {
                TooltipText(segments[i], wrapW);
                if (i != segments.Length - 1)
                {
                    ImGui.Separator();
                }
            }
        }
        else
        {
            TooltipText(text, wrapW);
        }
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    /// <summary>
    /// One tooltip segment: emoji sequences render as atlas sprites inline (the font chain carries no emoji glyphs);
    /// plain text keeps the native path.
    /// </summary>
    private static void TooltipText(string segment, float wrapW)
    {
        if (Emoji.ContainsEmoji(segment))
        {
            Emoji.Wrapped(segment, wrapW, ImGui.GetStyle().Colors[(int)ImGuiCol.Text]);
        }
        else
        {
            ImGui.TextUnformatted(segment);
        }
    }

    /// <summary>
    /// Same themed tooltip painted on the foreground drawlist -
    /// for overlays that already float above ImGui tooltip windows (e.g. the unsaved-changes toast).
    /// </summary>
    public static void AttachTooltipForeground(string text, bool hovered)
    {
        const string separator = "--SEP--";
        if (!hovered)
        {
            return;
        }
        var scale = SpheneUI.Scale;
        var theme = SpheneTheme.Current;
        var dl = ImGui.GetForegroundDrawList();
        var wrapW = ImGui.GetFontSize() * 35f;
        var pad = theme.WindowPadding;
        var rounding = theme.CompactTooltipRounding;
        var segments = _tooltipSegmentsCache.GetOrAdd(text,
            t => t.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        float w = 0, h = 0;
        foreach (var seg in segments)
        {
            var s = ImGui.CalcTextSize(seg, false, wrapW);
            w = MathF.Max(w, s.X);
            h += s.Y;
        }
        var box = new Vector2(w, h) + pad * 2f + new Vector2(0, (segments.Length - 1) * 8f * scale);
        var mouse = ImGui.GetMousePos();
        var pos = mouse + new Vector2(14f, 16f) * scale;
        var bounds = ImGui.GetIO().DisplaySize;
        if (pos.X + box.X > bounds.X - 4f) pos.X = mouse.X - box.X - 14f * scale;
        if (pos.Y + box.Y > bounds.Y - 4f) pos.Y = mouse.Y - box.Y - 16f * scale;
        dl.AddRectFilled(pos, pos + box, ImGui.GetColorU32(ImGuiCol.PopupBg), rounding);
        if (theme.CompactTooltipBorderSize > 0)
        {
            dl.AddRect(pos, pos + box, ImGui.GetColorU32(ImGuiCol.Border),
                rounding, ImDrawFlags.None, theme.CompactTooltipBorderSize);
        }
        var ty = pos.Y + pad.Y;
        var textCol = ImGui.GetColorU32(ImGuiCol.Text);
        for (var i = 0; i < segments.Length; i++)
        {
            dl.AddText(ImGui.GetFont(), ImGui.GetFontSize(),
                new Vector2(pos.X + pad.X, ty), textCol, segments[i], wrapW);
            ty += ImGui.CalcTextSize(segments[i], false, wrapW).Y;
            if (i != segments.Length - 1)
            {
                ty += 4f * scale;
                dl.AddLine(new Vector2(pos.X + pad.X, ty), new Vector2(pos.X + box.X - pad.X, ty),
                    ImGui.GetColorU32(ImGuiCol.Separator));
                ty += 4f * scale;
            }
        }
    }

    private static readonly ConcurrentDictionary<string, string[]> _tooltipSegmentsCache = new(StringComparer.Ordinal);
}
