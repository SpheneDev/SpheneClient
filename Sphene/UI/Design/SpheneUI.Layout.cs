using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Sphene.Services;

namespace Sphene.UI.Design;

public static partial class SpheneUI
{
    /// <summary>
    /// Layout containers and geometry: content bounds, cards, scroll areas, tab strips, pinned labels, separators, groups,
    /// indents and spacing. All bounds flow through ContentBounds.
    /// </summary>
    public static partial class Layout
    {
        /// <summary>
        /// Standard horizontal inner spacing for noPadding scroll areas - applied as left indent;
        /// edge-bleed elements respect it on the right.
        /// </summary>
        public const float ScrollAreaContentInset = 10f;

        /// <summary>Screen-space right bound of the innermost content region, or -1.</summary>
        public static float ContentRightBound => ContentBounds.CurrentRight;

        /// <summary>Screen-space left bound of the innermost content region, or -1.</summary>
        public static float ContentLeftBound => ContentBounds.CurrentLeft;

        internal const float AccentCardRounding = 8f;

        /// <summary>The AccentCard's accent-tinted body color - shared so banners can fade into the same tone.</summary>
        internal static Vector4 AccentCardTint(Vector4 accent)
            => new(accent.X * 0.16f, accent.Y * 0.14f, accent.Z * 0.07f, 0.82f);

        /// <summary>Content width aligned with the current page's section cards - for elements outside cards that must share the cards' edges.</summary>
        public static float CardAlignedAvailX()
        {
            var scale = SpheneUI.Scale;
            var cursorX = ImGui.GetCursorScreenPos().X;
            var rightEdge = MathF.Min(
                MathF.Min(cursorX + ImGui.GetContentRegionAvail().X,
                    ImGui.GetWindowPos().X + ImGui.GetWindowSize().X - 1f * scale),
                ScrollAreaRightBound);
            return MathF.Max(60f * scale, rightEdge - cursorX);
        }

        // The scroll area's right edge wins Min() against nested children's own edges so their cards are never
        // double-inset. Popup windows are excluded.
        private static float ScrollAreaRightBound
        {
            get
            {
                if (ScrollAreaStack.Count == 0 || !ScrollAreaStack.Peek().Begun)
                {
                    return float.MaxValue;
                }
                var state = ScrollAreaStack.Peek();
                if (ImGui.GetWindowPos().X + ImGui.GetWindowSize().X > state.ChildRight + 1f)
                {
                    return float.MaxValue;
                }
                return state.ChildRight - 1f * SpheneUI.Scale - state.ContentInset;
            }
        }

        /// <summary>Suppresses the active content bound until disposed - use while drawing modals so right-docked helpers measure against the popup.</summary>
        public static IDisposable SuppressBound() => ContentBounds.PushNone();

        /// <summary>
        /// Runs content inside a fixed-width single-column table so every widget respects the bound (wrapped text,
        /// right-aligned rows, stretched tables).
        /// </summary>
        public static void ContentRegion(float width, string? id, Action content)
        {
            // Window-space Y stays constant while scrolling - screen Y would mint a new table instance per scroll position.
            var tableId = $"##card-content-{(id ?? "region")}-{(int)ImGui.GetCursorPos().Y}";
            var cursorX = ImGui.GetCursorScreenPos().X;
            ContentBounds.Push(new Vector2(cursorX, cursorX + width));
            try
            {
                using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, Vector2.Zero))
                {
                    if (!ImGui.BeginTable(tableId, 1, ImGuiTableFlags.None, new Vector2(width, 0f)))
                    {
                        return;
                    }
                }
                ImGui.TableNextColumn();
                // Wrap at the cell's right edge - PushTextWrapPos takes a window-local X, so mid-row starts must add the column offset.
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X);
                content();
                ImGui.PopTextWrapPos();
                ImGui.EndTable();
            }
            finally
            {
                ContentBounds.Pop();
            }
        }

        /// <summary>
        /// Full-width card with padded content, tinted background, animated shimmer and pulsing accent border -
        /// the prominent promo/status card. fxHover/fxIdle stack ProfileRowFx layers on the chrome.
        /// </summary>
        /// <param name="topBleed">Chrome-layer draw callback with the card's outer rect - renders above the background, below border/effects; for full-bleed media.</param>
        public static void AccentCard(Action content, Vector4? accentColor = null,
            bool animatedBackdrop = true, string? id = null,
            ProfileRowFx fxHover = ProfileRowFx.None, ProfileRowFx fxIdle = ProfileRowFx.None,
            Action<ImDrawListPtr, Vector2, Vector2, float>? topBleed = null)
        {
            if (InChannelSplit)
            {
                ChannelSplitFallback(nameof(AccentCard), id, content);
                return;
            }

            var scale = SpheneUI.Scale;
            var padX = Spacing.CardPaddingX.Scaled;
            var padY = Spacing.CardPadding.Scaled;
            var rounding = AccentCardRounding * scale;
            var availWidth = ImGui.GetContentRegionAvail().X;
            var accent = accentColor ?? Palette.SpheneGold;

            var drawList = ImGui.GetWindowDrawList();
            var cardMin = ImGui.GetCursorScreenPos();
            var cardRightX = MathF.Min(
                MathF.Min(cardMin.X + availWidth,
                    ImGui.GetWindowPos().X + ImGui.GetWindowSize().X - 1f * scale),
                ScrollAreaRightBound);
            // An explicitly pushed bound clamps the card to it.
            var bound = ContentRightBound;
            if (bound > 0f)
            {
                cardRightX = MathF.Min(cardRightX, bound);
            }
            var innerWidth = MathF.Max(60f * scale, cardRightX - cardMin.X - padX * 2f);
            using var splitScope = new ChannelSplitGuard(drawList);
            drawList.ChannelsSetCurrent(1);

            ImGui.SetCursorScreenPos(cardMin + new Vector2(padX, padY));
            using (ImRaii.Group())
            {
                ContentRegion(innerWidth, id, content);
            }

            var cardMax = new Vector2(cardRightX, ImGui.GetItemRectMax().Y + padY);
            drawList.ChannelsSetCurrent(0);

            var background = AccentCardTint(accent);
            drawList.AddRectFilled(cardMin, cardMax, ColorUtils.ToU32(background), rounding);
            topBleed?.Invoke(drawList, cardMin, cardMax, rounding);

            if (animatedBackdrop)
            {
                Fx.SoftShadow(drawList, cardMin, cardMax, rounding);
                Chrome.AccentCardBackdrop(drawList, cardMin, cardMax, rounding, accent);
            }

            var (eDeep, eHi) = Colors.AccentRamp(accent);
            drawList.AddRect(cardMin, cardMax, ColorUtils.ToU32(
                ColorUtils.WithAlpha(eDeep, 0.55f)),
                rounding, ImDrawFlags.RoundCornersAll, Chrome.CardBorderThickness);
            var kissW = (cardMax.X - cardMin.X) * 0.55f;
            var kissHi = ColorUtils.ToU32(ColorUtils.WithAlpha(eHi, 0.55f));
            var kissIn = MathF.Min(16f * scale, kissW * 0.5f);
            drawList.AddRectFilledMultiColor(
                new Vector2(cardMin.X + rounding, cardMin.Y + 0.5f),
                new Vector2(cardMin.X + rounding + kissIn, cardMin.Y + 0.5f + 1.5f * scale),
                0u, kissHi, kissHi, 0u);
            drawList.AddRectFilledMultiColor(
                new Vector2(cardMin.X + rounding + kissIn, cardMin.Y + 0.5f),
                new Vector2(cardMin.X + rounding + kissW, cardMin.Y + 0.5f + 1.5f * scale),
                kissHi, 0u, 0u, kissHi);
            if (fxHover != ProfileRowFx.None || fxIdle != ProfileRowFx.None)
            {
                var fxHovered = ImGui.IsMouseHoveringRect(cardMin, cardMax);
                var fxT = Fx.HoverT(ImGui.GetID(id ?? "##accentcardfx"), fxHovered);
                Profile.RowFx(drawList, cardMin, cardMax, accent,
                    fxHovered, fxT, fxHover, fxIdle, rounding);
            }

            ImGui.SetCursorScreenPos(cardMin);
            ImGui.Dummy(new Vector2(cardMax.X - cardMin.X, cardMax.Y - cardMin.Y));
        }

        /// <summary>
        /// Calm full-width section panel - borderless tonal surface;
        /// with a title it renders the integrated header band (icon slot + heading + count/description + right-docked actions).
        /// Use AccentCard for prominent cards.
        /// </summary>
        public static void SectionCard(Action content, string? title = null,
            Vector4? accentColor = null, string? description = null, bool animatedBackdrop = true,
            string? id = null, bool border = false, FontAwesomeIcon? icon = null,
            int? count = null,
            (float Width, Action<Vector2> Draw)? headerAccessory = null,
            params (FontAwesomeIcon Icon, string Tooltip, Action OnClick)?[] actions)
        {
            if (InChannelSplit)
            {
                ChannelSplitFallback(nameof(SectionCard), id ?? title, content);
                return;
            }

            var scale = SpheneUI.Scale;
            var padX = Spacing.CardPaddingX.Scaled;
            var padY = Spacing.CardPadding.Scaled;
            var rounding = AccentCardRounding * scale;
            var availWidth = ImGui.GetContentRegionAvail().X;
            var accent = accentColor ?? Theme.Current.AccentCyan;

            var drawList = ImGui.GetWindowDrawList();
            var cardMin = ImGui.GetCursorScreenPos();
            var cardRightX = MathF.Min(
                MathF.Min(cardMin.X + availWidth,
                    ImGui.GetWindowPos().X + ImGui.GetWindowSize().X - 1f * scale),
                ScrollAreaRightBound);
            var bound = ContentRightBound;
            if (bound > 0f)
            {
                cardRightX = MathF.Min(cardRightX, bound);
            }
            var innerWidth = MathF.Max(60f * scale, cardRightX - cardMin.X - padX * 2f);
            var innerRight = cardRightX - padX;
            using var splitScope = new ChannelSplitGuard(drawList);
            drawList.ChannelsSetCurrent(1);

            var bandTopPad = Spacing.X8.Scaled;
            ImGui.SetCursorScreenPos(cardMin + new Vector2(padX,
                string.IsNullOrEmpty(title) ? padY : bandTopPad));
            var bandBottom = -1f;
            if (!string.IsNullOrEmpty(title))
            {
                var headerBottom = CardHeader(title, icon, accent,
                    count, innerRight, headerAccessory, actions);
                bandBottom = headerBottom + bandTopPad;
                ImGui.SetCursorScreenPos(new Vector2(cardMin.X + padX,
                    bandBottom + HeaderBodyGap));
                if (!string.IsNullOrWhiteSpace(description))
                {
                    CardDescriptionWell(description, accent, innerWidth);
                }
            }
            using (ImRaii.Group())
            {
                ContentRegion(innerWidth, id ?? title, content);
            }

            var cardMax = new Vector2(cardRightX, ImGui.GetItemRectMax().Y + padY);
            drawList.ChannelsSetCurrent(0);

            Fx.SoftShadow(drawList, cardMin, cardMax, rounding);
            var background = NavRailBandColor();
            drawList.AddRectFilled(cardMin, cardMax, ColorUtils.ToU32(background), rounding);
            if (border)
            {
                drawList.AddRect(cardMin, cardMax,
                    ColorUtils.ToU32(ColorUtils.WithAlpha(Colors.Border, 0.30f)),
                    rounding, ImDrawFlags.RoundCornersAll, MathF.Max(1f, scale));
            }

            if (animatedBackdrop)
            {
                Chrome.SectionCardBackdrop(drawList, cardMin, cardMax, rounding, accent);
            }

            if (bandBottom > 0f)
            {
                drawList.AddRectFilled(cardMin, new Vector2(cardRightX, bandBottom),
                    ColorUtils.ToU32(ColorUtils.LerpColor(background, accent, 0.07f)),
                    rounding, ImDrawFlags.RoundCornersTop);
                drawList.AddLine(new Vector2(cardMin.X, bandBottom),
                    new Vector2(cardRightX, bandBottom),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(Colors.Border, 0.5f)));
            }
            else if (accentColor.HasValue)
            {
                var seamColor = ColorUtils.WithAlpha(accent, 0.32f);
                var seamCol = ImGui.ColorConvertFloat4ToU32(seamColor);
                var seamFade = ImGui.ColorConvertFloat4ToU32(ColorUtils.WithAlpha(seamColor, 0f));
                var seamH = MathF.Max(1f, 1.5f * scale);
                var seamInset = rounding * 0.9f;
                var seamMin = new Vector2(cardMin.X + seamInset, cardMin.Y + 0.5f);
                var seamFadeW = 24f * scale;
                drawList.AddRectFilledMultiColor(seamMin,
                    new Vector2(seamMin.X + seamFadeW, seamMin.Y + seamH),
                    seamFade, seamCol, seamCol, seamFade);
                drawList.AddRectFilled(new Vector2(seamMin.X + seamFadeW, seamMin.Y),
                    new Vector2(cardMax.X - seamInset - seamFadeW, seamMin.Y + seamH), seamCol);
                drawList.AddRectFilledMultiColor(
                    new Vector2(cardMax.X - seamInset - seamFadeW, seamMin.Y),
                    new Vector2(cardMax.X - seamInset, seamMin.Y + seamH),
                    seamCol, seamFade, seamFade, seamCol);
            }

            ImGui.SetCursorScreenPos(cardMin);
            ImGui.Dummy(new Vector2(cardMax.X - cardMin.X, cardMax.Y - cardMin.Y));
        }

        /// <summary>
        /// Integrated card header row - icon slot, heading, optional count, right-docked actions,
        /// one title line shared across stacked cards. Returns the header's bottom Y; draws no hairline inside a RowGroup.
        /// <paramref name="headerAccessory"/> docks a measured-width widget (e.g. a ToggleChip pill) left of the icon actions.
        /// </summary>
        public static float CardHeader(string title, FontAwesomeIcon? icon = null,
            Vector4? accent = null, int? count = null,
            float rightEdge = -1f,
            (float Width, Action<Vector2> Draw)? headerAccessory = null,
            params (FontAwesomeIcon Icon, string Tooltip, Action OnClick)?[] actions)
        {
            var scale = SpheneUI.Scale;
            var drawList = ImGui.GetWindowDrawList();
            var tone = accent ?? Colors.Accent;
            var headerMin = ImGui.GetCursorScreenPos();

            var lineH = ImGui.GetTextLineHeight();
            var iconSize = icon.HasValue ? Icons.Size(icon.Value) : Vector2.Zero;
            // Heading metrics measured inside the pushed scope.
            var titleH = lineH;
            var titleW = ImGui.CalcTextSize(title).X;
            if (HeadingFont is { } hf)
            {
                using (hf.Push())
                {
                    titleH = ImGui.GetFontSize();
                    titleW = ImGui.CalcTextSize(title).X;
                }
            }
            var rowH = MathF.Max(iconSize.Y, titleH);
            // Uniform invisible icon slot - the title's X offset never depends on glyph width (TitleX = left + IconSlot + gap).
            var iconSlotW = CardHeaderIconSlot * scale;
            var textX = headerMin.X + iconSlotW + Spacing.X8.Scaled;
            var boundRight = rightEdge > 0f ? rightEdge
                : headerMin.X + Controls.BoundedAvailX();

            // Right-edge icon actions - measured first, docked at the bound.
            var actionCount = 0;
            foreach (var a in actions)
            {
                if (a.HasValue)
                {
                    actionCount++;
                }
            }
            var actionsLeft = boundRight;
            if (actionCount > 0)
            {
                var gap = Spacing.X4.Scaled;
                var total = -gap;
                var btnH = 0f;
                foreach (var a in actions)
                {
                    if (a.HasValue)
                    {
                        var sz = Icons.ButtonSize(a.Value.Icon);
                        total += sz.X + gap;
                        btnH = MathF.Max(btnH, sz.Y);
                    }
                }
                actionsLeft = boundRight - total;
                var btnY = headerMin.Y + (rowH - btnH) * 0.5f;
                var x = actionsLeft;
                // Icons.Button seeds its ImGui id from the glyph alone - same-icon
                // actions across card headers collide without these scopes.
                ImGui.PushID($"##card-actions-{title}");
                for (var i = 0; i < actions.Length; i++)
                {
                    var a = actions[i];
                    if (!a.HasValue)
                    {
                        continue;
                    }
                    using var actionScope = ImRaii.PushId(i);
                    ImGui.SetCursorScreenPos(new Vector2(x, btnY));
                    if (Icons.Button(a.Value.Icon))
                    {
                        a.Value.OnClick();
                    }
                    AttachTooltip(a.Value.Tooltip);
                    x += Icons.ButtonSize(a.Value.Icon).X + gap;
                }
                ImGui.PopID();
            }
            // Measured-width accessory (e.g. a ToggleChip pill) docks left of the icon actions.
            if (headerAccessory is { } accessory)
            {
                var accGap = Spacing.X4.Scaled;
                var accLeft = actionsLeft - (actionCount > 0 ? accGap : 0f) - accessory.Width;
                accessory.Draw(new Vector2(accLeft,
                    headerMin.Y + (rowH - ImGui.GetFrameHeight()) * 0.5f));
                actionsLeft = accLeft - accGap;
            }
            var textRight = actionsLeft - Spacing.X8.Scaled;

            var glyphX = headerMin.X + MathF.Max(0f, (iconSlotW - iconSize.X) * 0.5f);
                var glyphY = headerMin.Y + (rowH - titleH) * 0.5f
                    + (titleH - iconSize.Y) * 0.5f;
                if (icon.HasValue)
                {
                    using (Icons.PushFont())
                    {
                        drawList.AddText(new Vector2(glyphX, glyphY),
                            ColorUtils.ToU32(tone), icon.Value.ToIconString());
                    }
                }

            // Title/desc clipped left of the action dock so a long title never runs under the buttons.
            var titleY = headerMin.Y + (rowH - titleH) * 0.5f;
            drawList.PushClipRect(new Vector2(textX, headerMin.Y - 1f),
                new Vector2(MathF.Max(textX + 4f, textRight),
                    headerMin.Y + rowH + 1f), true);
            var titleU32 = ColorUtils.ToU32(Colors.TextPrimary);
            if (HeadingFont is { } hf2)
            {
                using (hf2.Push())
                {
                    drawList.AddText(new Vector2(textX, titleY), titleU32, title);
                }
            }
            else
            {
                drawList.AddText(new Vector2(textX, titleY), titleU32, title);
            }
            if (count.HasValue)
            {
                drawList.AddText(new Vector2(textX + titleW + 6f * scale,
                        titleY + (titleH - lineH) * 0.5f),
                    ColorUtils.ToU32(Colors.TextMuted), $"· {count.Value}");
            }
            drawList.PopClipRect();

            ImGui.SetCursorScreenPos(new Vector2(headerMin.X,
                headerMin.Y + rowH));
            return headerMin.Y + rowH;
        }

        /// <summary>Unscaled width of the invisible icon slot each card header reserves; titles begin at left + slot + Spacing.X8.</summary>
        private const float CardHeaderIconSlot = 20f;

        /// <summary>
        /// Card description well - wrapped secondary text in a tonal well with a left accent seam,
        /// the first body element below the header divider.
        /// </summary>
        internal static void CardDescriptionWell(string description, Vector4 tone, float width)
        {
            var scale = SpheneUI.Scale;
            var drawList = ImGui.GetWindowDrawList();
            var pos = ImGui.GetCursorScreenPos();
            var padX = Spacing.X10.Scaled;
            var padY = Spacing.X4.Scaled + Spacing.X2.Scaled;
            var wrapWidth = MathF.Max(20f, width - padX * 2f);
            var textSize = ImGui.CalcTextSize(description, wrapWidth: wrapWidth);
            var boxMax = new Vector2(pos.X + width,
                pos.Y + textSize.Y + padY * 2f);
            var fill = NavRailBandColor();
            var radius = AccentCardRounding * scale * 0.75f;

            var wellFill = ColorUtils.LerpColor(fill, tone, 0.08f);
            drawList.AddRectFilled(pos, boxMax, ColorUtils.ToU32(wellFill), radius);
            DrawWellSeam(drawList, pos, boxMax, radius, tone, wellFill);

            var innerMin = pos + new Vector2(padX, padY);
            ImGui.SetCursorScreenPos(innerMin);
            using (ImRaii.PushColor(ImGuiCol.Text, Colors.TextSecondary))
            {
                // PushTextWrapPos is window-local, not screen space.
                var wrapLocalX = pos.X - ImGui.GetWindowPos().X + width - padX;
                ImGui.PushTextWrapPos(wrapLocalX);
                ImGui.TextUnformatted(description);
                ImGui.PopTextWrapPos();
            }

            ImGui.SetCursorScreenPos(new Vector2(pos.X, boxMax.Y + Spacing.X4.Scaled));
        }

        /// <summary>
        /// The description well's left accent seam - constant width along the straight edge,
        /// tapering to a point inside the corner arcs; stroked sample-to-sample, precomposed opaque against the well fill.
        /// </summary>
        private static void DrawWellSeam(ImDrawListPtr drawList, Vector2 min, Vector2 max,
            float radius, Vector4 tone, Vector4 wellFill)
        {
            const float arcFraction = 0.8f;
            var scale = SpheneUI.Scale;
            var inset = 2f * scale;
            var maxWidth = 2.5f * scale;
            var r = MathF.Max(1f, radius - inset);
            var x = min.X + inset;
            var topCenter = new Vector2(x + r, min.Y + inset + r);
            var bottomCenter = new Vector2(x + r, max.Y - inset - r);
            var straightTop = topCenter.Y;
            var straightBottom = MathF.Max(straightTop, bottomCenter.Y);

            var halfPi = MathF.PI * 0.5f;
            var arcSweep = arcFraction * halfPi;
            var arcLen = arcSweep * r;
            var straightLen = straightBottom - straightTop;
            var totalLen = 2f * arcLen + straightLen;
            if (totalLen <= 0.01f)
            {
                return;
            }

            var color = ColorUtils.ToU32(ColorUtils.LerpColor(wellFill, tone, 0.6f));
            var step = MathF.Max(0.3f * scale, totalLen / 160f);
            var prevCenter = Vector2.Zero;
            var prevWidth = 0f;
            var hasPrev = false;
            for (var s = 0f; s <= totalLen + step * 0.5f; s += step)
            {
                var clamped = MathF.Min(s, totalLen);
                Vector2 outer;
                Vector2 inward;
                if (clamped < arcLen)
                {
                    var angle = MathF.PI + arcSweep - clamped / r;
                    var dir = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                    outer = topCenter + dir * r;
                    inward = -dir;
                }
                else if (clamped < arcLen + straightLen)
                {
                    outer = new Vector2(x, straightTop + (clamped - arcLen));
                    inward = Vector2.UnitX;
                }
                else
                {
                    var angle = MathF.PI - (clamped - arcLen - straightLen) / r;
                    var dir = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                    outer = bottomCenter + dir * r;
                    inward = -dir;
                }

                var taper = MathF.Min(Math.Clamp(clamped / arcLen, 0f, 1f),
                    Math.Clamp((totalLen - clamped) / arcLen, 0f, 1f));
                var width = maxWidth * MathF.Pow(taper, 0.75f);
                var center = outer + inward * (width * 0.5f);
                if (hasPrev)
                {
                    var thickness = (width + prevWidth) * 0.5f;
                    var seg = center - prevCenter;
                    var segLen = seg.Length();
                    if (thickness > 0.01f && segLen > 0.001f)
                    {
                        var dir = seg / segLen;
                        var ext = step * 0.5f;
                        drawList.AddLine(prevCenter - dir * ext, center + dir * ext, color,
                            MathF.Max(0.5f, thickness));
                    }
                }

                prevCenter = center;
                prevWidth = width;
                hasPrev = true;
            }
        }

        /// <summary>The authoritative header-to-body gap for integrated cards - callers must not add leading space before their first body element.</summary>
        internal static float HeaderBodyGap
            => Spacing.X4.Scaled + MathF.Max(0f,
                (Metrics.RowHeight - ImGui.GetFrameHeight()) * 0.5f);

        /// <summary>
        /// A RowGroup whose first row is a CardHeader - lifted tonal band edge-to-edge, top-rounded, closed by a divider;
        /// the first body row lands at HeaderBodyGap.
        /// </summary>
        public static void HeadedRowGroup(string title, Action content,
            FontAwesomeIcon icon, string? description = null,
            Vector4? accent = null, int? count = null, string? id = null,
            params (FontAwesomeIcon Icon, string Tooltip, Action OnClick)?[] actions)
        {
            if (InChannelSplit)
            {
                ChannelSplitFallback(nameof(HeadedRowGroup), id ?? title, content);
                return;
            }

            var scale = SpheneUI.Scale;
            var padX = Spacing.CardPaddingX.Scaled;
            var padY = Spacing.X8.Scaled;
            var radius = AccentCardRounding * scale;

            var drawList = ImGui.GetWindowDrawList();
            var cardMin = ImGui.GetCursorScreenPos();
            var cardRightX = SurfaceRightBound(cardMin, scale);
            var innerWidth = MathF.Max(60f * scale,
                cardRightX - cardMin.X - padX * 2f);
            var innerRight = cardRightX - padX;

            using var splitScope = new ChannelSplitGuard(drawList);
            drawList.ChannelsSetCurrent(1);

            var tone = accent ?? Colors.Accent;
            ImGui.SetCursorScreenPos(cardMin + new Vector2(padX, padY));
            var headerBottom = CardHeader(title, icon, accent,
                count, innerRight, null, actions);
            var bandBottom = headerBottom + padY;
            // The shared gap below the divider is owned by this helper (HeaderBodyGap).
            ImGui.SetCursorScreenPos(new Vector2(cardMin.X + padX,
                bandBottom + HeaderBodyGap));

            if (!string.IsNullOrWhiteSpace(description))
            {
                CardDescriptionWell(description, tone, innerWidth);
            }

            using (ImRaii.Group())
            {
                GroupState.Push(cardMin.X + padX, innerRight);
                GroupState.SuppressNextRowPadding();
                try
                {
                    ContentRegion(innerWidth, id ?? $"headed-{title}", content);
                }
                finally
                {
                    GroupState.Pop();
                }
            }

            var cardMax = new Vector2(cardRightX,
                ImGui.GetItemRectMax().Y + padY);
            drawList.ChannelsSetCurrent(0);
            Fx.SoftShadow(drawList, cardMin, cardMax, radius);
            var fill = NavRailBandColor();
            drawList.AddRectFilled(cardMin, cardMax, ColorUtils.ToU32(fill), radius);
            drawList.AddRectFilled(cardMin, new Vector2(cardRightX, bandBottom),
                ColorUtils.ToU32(ColorUtils.LerpColor(fill, tone, 0.07f)),
                radius, ImDrawFlags.RoundCornersTop);
            drawList.AddLine(new Vector2(cardMin.X, bandBottom),
                new Vector2(cardRightX, bandBottom),
                ColorUtils.ToU32(ColorUtils.WithAlpha(Colors.Border, 0.5f)));

            ImGui.SetCursorScreenPos(cardMin);
            ImGui.Dummy(new Vector2(cardMax.X - cardMin.X, cardMax.Y - cardMin.Y));
        }

        /// <summary>A Surface with the HeadedRowGroup header band - the free-content counterpart.</summary>
        public static void HeadedSurface(string title, Action content,
            FontAwesomeIcon icon, string? description = null,
            Vector4? accent = null, int? count = null, string? id = null,
            params (FontAwesomeIcon Icon, string Tooltip, Action OnClick)?[] actions)
        {
            if (InChannelSplit)
            {
                ChannelSplitFallback(nameof(HeadedSurface), id ?? title, content);
                return;
            }

            var scale = SpheneUI.Scale;
            var padX = Spacing.CardPaddingX.Scaled;
            var padY = Spacing.CardPadding.Scaled;
            var radius = AccentCardRounding * scale;

            var drawList = ImGui.GetWindowDrawList();
            var cardMin = ImGui.GetCursorScreenPos();
            var cardRightX = SurfaceRightBound(cardMin, scale);
            var innerWidth = MathF.Max(60f * scale,
                cardRightX - cardMin.X - padX * 2f);
            var innerRight = cardRightX - padX;

            using var splitScope = new ChannelSplitGuard(drawList);
            drawList.ChannelsSetCurrent(1);

            var tone = accent ?? Colors.Accent;
            ImGui.SetCursorScreenPos(cardMin + new Vector2(padX,
                Spacing.X8.Scaled));
            var headerBottom = CardHeader(title, icon, accent,
                count, innerRight, null, actions);
            var bandBottom = headerBottom + Spacing.X8.Scaled;
            ImGui.SetCursorScreenPos(new Vector2(cardMin.X + padX,
                bandBottom + HeaderBodyGap));

            if (!string.IsNullOrWhiteSpace(description))
            {
                CardDescriptionWell(description, tone, innerWidth);
            }

            using (ImRaii.Group())
            {
                ContentBounds.Push(new Vector2(cardMin.X + padX, innerRight));
                try
                {
                    ContentRegion(innerWidth, id ?? $"headed-{title}", content);
                }
                finally
                {
                    ContentBounds.Pop();
                }
            }

            var cardMax = new Vector2(cardRightX,
                ImGui.GetItemRectMax().Y + padY);
            drawList.ChannelsSetCurrent(0);
            var fill = NavRailBandColor();
            drawList.AddRectFilled(cardMin, cardMax, ColorUtils.ToU32(fill), radius);
            drawList.AddRectFilled(cardMin, new Vector2(cardRightX, bandBottom),
                ColorUtils.ToU32(ColorUtils.LerpColor(fill, tone, 0.07f)),
                radius, ImDrawFlags.RoundCornersTop);
            drawList.AddLine(new Vector2(cardMin.X, bandBottom),
                new Vector2(cardRightX, bandBottom),
                ColorUtils.ToU32(ColorUtils.WithAlpha(Colors.Border, 0.5f)));

            ImGui.SetCursorScreenPos(cardMin);
            ImGui.Dummy(new Vector2(cardMax.X - cardMin.X, cardMax.Y - cardMin.Y));
        }

        private sealed class ScrollAreaState
        {
            public string Id = string.Empty;
            public bool Begun;
            public bool ClipPushed;
            public bool Border;
            public bool ChainWheel = true;
            public bool GripHeld;
            public float GripAnim;
            public Vector2 ParentMin;
            public Vector2 ParentMax;
            public float ContentInset;
            public bool HideTopBorder;
            public float TopInset;
            public bool BoundsPushed;
            public int Depth;
            public float ChildRight;
        }

        private static bool HasNonScrollableNavContentAncestor()
        {
            foreach (var state in NavContentStack)
            {
                if (!state.Scrollable) return true;
            }
            return false;
        }

        private static readonly Stack<ScrollAreaState> ScrollAreaStack = new();

        // Last measured scrollMax per scroll-area id,
        // stored EXCLUDING the emitted spacer (its own height would latch the gate forever).
        private static readonly Dictionary<string, float> ScrollAreaLastMax = new(StringComparer.Ordinal);
        // Whether the spacer was emitted last pass - GetScrollMaxY lags one Begin pass,
        // so the measured range contains the PREVIOUS spacer.
        private static readonly Dictionary<string, bool> ScrollAreaLastSpacer = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, bool> ScrollFadeLatched = new(StringComparer.Ordinal);
        // Eased fade strength per scroll-area id - the latch only picks the on/off target.
        private static readonly Dictionary<string, float> ScrollFadeVis = new(StringComparer.Ordinal);

        /// <summary>
        /// Begins a scrollbar-less child region; close with EndScrollArea (edge fades).
        /// noPadding/contentInset/edgeToEdge/chainWheel shape the clip. Returns false when fully clipped - child already closed.
        /// </summary>
        public static bool BeginScrollArea(string id, Vector2 size, bool border = false,
            ImGuiWindowFlags windowFlags = ImGuiWindowFlags.None, bool noPadding = false,
            bool hideTopBorder = false, float topInset = 0f, float contentInset = -1f,
            Vector2? contentPadding = null, bool edgeToEdge = false, bool chainWheel = true)
        {
            var state = new ScrollAreaState
            {
                Id = id,
                Border = border,
                ChainWheel = chainWheel,
                HideTopBorder = hideTopBorder,
                TopInset = topInset,
                ParentMin = ImGui.GetWindowPos(),
                ParentMax = ImGui.GetWindowPos() + ImGui.GetWindowSize(),
                Depth = ScrollAreaStack.Count + (HasNonScrollableNavContentAncestor() ? 1 : 0),
            };
            if (noPadding || contentPadding.HasValue)
            {
                ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding,
                    noPadding ? Vector2.Zero : contentPadding!.Value * SpheneUI.Scale);
            }
            // Borderless children ignore WindowPadding unless the flag opts in.
            if (contentPadding.HasValue)
            {
                windowFlags |= ImGuiWindowFlags.AlwaysUseWindowPadding;
            }
            if (edgeToEdge && size.X > 0f && size.Y > 0f)
            {
                var bg = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
                ImGui.PushClipRect(state.ParentMin, state.ParentMax, false);
                ImGui.GetWindowDrawList().AddRectFilled(state.ParentMin, state.ParentMax,
                    ColorUtils.ToU32(new Vector4(bg.X, bg.Y, bg.Z, 1f)),
                    ImGui.GetStyle().WindowRounding);
                ImGui.PopClipRect();
            }
            var begun = ImGui.BeginChild(id, size, false, windowFlags | ImGuiWindowFlags.NoScrollbar);
            if (!begun)
            {
                // A clipped child still owns a window -
                // close it so callers may skip content AND EndScrollArea on !begun (a leaked child was the "page slides then snaps back"
                // desync).
                ImGui.EndChild();
            }
            if (noPadding || contentPadding.HasValue)
            {
                ImGui.PopStyleVar();
            }
            if (noPadding)
            {
                state.ContentInset = contentInset < 0f
                    ? ScrollAreaContentInset * SpheneUI.Scale
                    : contentInset;
                if (state.ContentInset > 0f)
                {
                    ImGui.Indent(state.ContentInset);
                }
            }
            state.Begun = begun;
            if (begun)
            {
                state.ChildRight = ImGui.GetWindowPos().X + ImGui.GetWindowSize().X;
                if (state.TopInset > 0f && ImGui.GetScrollY() <= Chrome.ScrollFadeDeadZone)
                {
                    state.TopInset = 0f;
                }
                var min = ImGui.GetWindowPos();
                var max = min + ImGui.GetWindowSize();
                GetScrollInsets(border, out _, out var insetY);
                if (border)
                {
                    var clipX = 1f * SpheneUI.Scale;
                    var inner = min + new Vector2(clipX, insetY + state.TopInset);
                    var innerMax = max - new Vector2(clipX, insetY);
                    if (innerMax.X > inner.X && innerMax.Y > inner.Y)
                    {
                        ImGui.PushClipRect(inner, innerMax, true);
                        state.ClipPushed = true;
                    }
                }
                else
                {
                    // Content may reach the window's inner edge so separators/fades span wider than a padded child.
                    // Vertically the child bounds are NOT safe (a child past the parent viewport paints below the window) -
                    // clamp to the active clip.
                    var borderSize = MathF.Max(ImGui.GetStyle().WindowBorderSize, 0f);
                    var clipInsetX = edgeToEdge ? 0f : borderSize;
                    var clipMin = ImGui.GetWindowDrawList().GetClipRectMin();
                    var clipMax = ImGui.GetWindowDrawList().GetClipRectMax();
                    var lo = new Vector2(state.ParentMin.X + clipInsetX,
                        MathF.Max(min.Y + state.TopInset, clipMin.Y));
                    var hi = new Vector2(state.ParentMax.X - clipInsetX,
                        MathF.Min(max.Y, clipMax.Y));
                    if (hi.X > lo.X && hi.Y > lo.Y)
                    {
                        ImGui.PushClipRect(lo, hi, false);
                        state.ClipPushed = true;
                    }
                }
                var contentX = ImGui.GetCursorScreenPos().X;
                var rightEdge = MathF.Min(
                    contentX + ImGui.GetContentRegionAvail().X - state.ContentInset,
                    state.ChildRight - 1f * SpheneUI.Scale - state.ContentInset);
                ContentBounds.Push(new Vector2(contentX, rightEdge));
                state.BoundsPushed = true;
            }
            ScrollAreaStack.Push(state);
            return begun;
        }

        /// <summary>
        /// Remaining height for a scroll child reaching the bottom edge without page scroll - subtracts card bottom padding,
        /// the bottom-inset reserve and item spacing. bottomReserve overrides the computed reserve.
        /// </summary>
        public static float FillToViewBottomHeight(float bottomReserve = -1f)
        {
            var scale = SpheneUI.Scale;
            if (bottomReserve < 0f)
            {
                bottomReserve = Spacing.CardPadding.Scaled
                    + ScrollAreaContentInset * scale
                    + ImGui.GetStyle().ItemSpacing.Y * 2f
                    + 1f * scale;
            }
            var minHeight = ImGui.GetTextLineHeightWithSpacing() * 2f;
            // Screen-space fill to the window's unscrolled content bottom - an avail-based fill leaks scrollY into the height,
            // collapses scrollMax and clamps (the slide-then-snap-back on feed pages).
            var innerBottomScreen = ImGui.GetWindowPos().Y + ImGui.GetWindowSize().Y
                - ImGui.GetStyle().WindowPadding.Y;
            return MathF.Max(minHeight,
                innerBottomScreen - ImGui.GetCursorScreenPos().Y
                - ImGui.GetScrollY() - bottomReserve);
        }

        /// <summary>BeginScrollArea variant whose height fills the rest of the view - the card closes flush at the page bottom.</summary>
        public static bool BeginFillToBottomScrollArea(string id, float bottomReserve = -1f,
            bool border = false, Vector2? contentPadding = null,
            ImGuiWindowFlags windowFlags = ImGuiWindowFlags.None)
            => BeginScrollArea(id, new Vector2(0f, FillToViewBottomHeight(bottomReserve)),
                border, windowFlags, contentPadding: contentPadding);

        /// <summary>
        /// Invisible multi-column layout for side-by-side cards -
        /// halved CellPadding + NoPadOuterX so neighbours sit CardGap apart,
        /// edges flush with the page. Emit one row and draw a card per column.
        /// </summary>
        public static CardColumnsScope BeginCardColumns(string id, int columns,
            ImGuiTableFlags flags = ImGuiTableFlags.SizingStretchProp)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.CellPadding,
                new Vector2(Spacing.CardGap.Scaled * 0.5f, 0f));
            return new CardColumnsScope(ImGui.BeginTable(id, columns,
                flags | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX));
        }

        public static CardColumnsScope BeginWeightedCardColumns(string id, IReadOnlyList<float> weights,
            ImGuiTableFlags flags = ImGuiTableFlags.SizingStretchProp)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.CellPadding,
                new Vector2(Spacing.CardGap.Scaled * 0.5f, 0f));
            var begun = ImGui.BeginTable(id, weights.Count,
                flags | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX);
            if (begun)
            {
                for (var i = 0; i < weights.Count; i++)
                    ImGui.TableSetupColumn("##column" + i, ImGuiTableColumnFlags.WidthStretch, weights[i]);
            }
            return new CardColumnsScope(begun);
        }

        /// <summary>
        /// Titled bordered pane - muted header label above a bordered box. size (0,0) fills the cell;
        /// scrollable keeps scroll fades; padding insets content; border toggles the framed look.
        /// </summary>
        public static PaneScope BeginPane(string id, string? title = null,
            Vector2 size = default, bool scrollable = false, Vector2? padding = null,
            bool border = true)
        {
            if (!string.IsNullOrEmpty(title))
            {
                Text.Muted(title);
                VerticalSpace(Spacing.X4);
            }
            var flags = scrollable ? ImGuiWindowFlags.None : ImGuiWindowFlags.NoScrollbar;
            var begun = BeginScrollArea(id, size, border: border, windowFlags: flags,
                contentPadding: (padding ?? new Vector2(5f, 4f) * Scale));
            return new PaneScope(begun);
        }

        private sealed class ExpanderState
        {
            public bool Open;
            public float T;
            public float ContentH;
            public float TopY;
        }

        private static readonly Dictionary<string, ExpanderState> _expanders =
            new(StringComparer.Ordinal);
        private static ExpanderState? _activeExpander;

        /// <summary>Toggles the inline expander <paramref name="id"/> (plays the grow animation).</summary>
        public static void ToggleExpander(string id)
        {
            if (!_expanders.TryGetValue(id, out var st))
            {
                st = new ExpanderState();
                _expanders[id] = st;
            }
            st.Open = !st.Open;
        }

        /// <summary>Sets an expander's open state explicitly · use for external close paths.</summary>
        public static void SetExpanderOpen(string id, bool open)
        {
            if (!_expanders.TryGetValue(id, out var st))
            {
                if (!open)
                {
                    return;
                }
                st = new ExpanderState();
                _expanders[id] = st;
            }
            st.Open = open;
        }

        /// <summary>Whether the expander is logically open (regardless of the animation phase).</summary>
        public static bool IsExpanderOpen(string id)
            => _expanders.TryGetValue(id, out var st) && st.Open;

        /// <summary>Drops all expander state · call on window/page resets like <see cref="Fx.Reset"/>.</summary>
        public static void ResetExpanders() => _expanders.Clear();

        /// <summary>
        /// In-flow expanding panel - content inside the current window, grows/collapses with height + alpha animation;
        /// fully open = exactly content-sized. Returns true while visible; pair with EndExpander.
        /// </summary>
        public static bool BeginExpander(string id)
        {
            if (!_expanders.TryGetValue(id, out var st))
            {
                return false;
            }
            var dt = ImGui.GetIO().DeltaTime;
            st.T = Math.Clamp(st.T + (st.Open ? dt : -dt) * 6f, 0f, 1f);
            var eased = st.T * st.T * (3f - 2f * st.T);
            if (eased <= 0.004f && !st.Open)
            {
                _expanders.Remove(id);
                return false;
            }
            var scale = SpheneUI.Scale;
            var height = MathF.Max(2f, st.ContentH * eased);
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, eased);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 10f) * scale);
            ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 10f * scale);
            ImGui.PushStyleVar(ImGuiStyleVar.ChildBorderSize, 1f * scale);
            // The panel paints on the PARENT draw list before the child exists -
            // ChildBg stays transparent or nested children would hide the card surfaces beneath.
            var wbg = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
            var panelBg = Vector4.Lerp(wbg, Vector4.One, 0.04f);
            panelBg.W = MathF.Max(wbg.W, 0.96f) * eased;
            var panelMin = ImGui.GetCursorScreenPos();
            var panelW = ImGui.GetContentRegionAvail().X;
            var panelBound = MathF.Min(
                ContentRightBound > 0f ? ContentRightBound : float.MaxValue,
                ScrollAreaRightBound);
            if (panelBound < float.MaxValue)
            {
                panelW = MathF.Min(panelW, panelBound - panelMin.X);
            }
            ImGui.GetWindowDrawList().AddRectFilled(panelMin,
                panelMin + new Vector2(panelW, height), ColorUtils.ToU32(panelBg),
                10f * scale);
            ImGui.PushStyleColor(ImGuiCol.ChildBg, 0u);
            ImGui.PushStyleColor(ImGuiCol.Border, ColorUtils.ToU32(Colors.Border));
            // NoScrollWithMouse - an inner scroll offset would only exist mid-animation and fight the height measurement.
            ImGui.BeginChild($"##expander_{id}", new Vector2(0f, height), true,
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
                | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoSavedSettings);
            st.TopY = ImGui.GetWindowPos().Y;
            _activeExpander = st;
            return true;
        }

        /// <summary>Ends a region opened by <see cref="BeginExpander"/>.</summary>
        public static void EndExpander()
        {
            if (_activeExpander == null)
            {
                return;
            }
            var st = _activeExpander;
            _activeExpander = null;
            var bottom = ImGui.GetCursorScreenPos().Y;
            var pad = ImGui.GetStyle().WindowPadding.Y;
            if (st.T < 1f || st.ContentH <= 0f)
            {
                st.ContentH = bottom - st.TopY + pad;
            }
            ImGui.EndChild();
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(4);
        }

        /// <summary>
        /// Ends a BeginScrollArea child and overlays the scroll fades. fadeBaseColor should match the background;
        /// edgePaddingX/fadeSpanX control the fade span; bottomInset adds spacing; fadeStrength scales visibility.
        /// </summary>
        public static void EndScrollArea(Vector4? fadeBaseColor = null, float edgePaddingX = -1f,
            Vector2? fadeSpanX = null, float? fadeMinY = null, float bottomInset = 0f,
            float fadeStrength = 1f, bool scrollHints = true)
        {
            var state = ScrollAreaStack.Count > 0 ? ScrollAreaStack.Pop() : new ScrollAreaState();

            if (state.Begun)
            {
                if (state.BoundsPushed)
                {
                    ContentBounds.Pop();
                }
                if (state.ContentInset > 0f)
                {
                    ImGui.Unindent(state.ContentInset);
                }
                // The bottom spacer clears genuinely scrolling content past the fade -
                // inside a near-fit child it IS the overflow (phantom scroll range), so emit only when the real range exceeds the inset.
                var spacerThreshold = ScrollAreaContentInset * SpheneUI.Scale;
                var prevSpacerOn = ScrollAreaLastSpacer.TryGetValue(state.Id, out var ps) && ps;
                var spacerOn = ScrollAreaLastMax.TryGetValue(state.Id,
                    out var prevScrollMax) && prevScrollMax > spacerThreshold;
                if (spacerOn)
                {
                    ImGuiHelpers.ScaledDummy(0, ScrollAreaContentInset);
                }
                if (bottomInset > 0f)
                {
                    ImGui.Dummy(new Vector2(0f, bottomInset));
                }
                var scrollY = ImGui.GetScrollY();
                var scrollMaxY = ImGui.GetScrollMaxY();
                // Store the range WITHOUT our own spacer -
                // gating on the measured scrollMax makes the spacer a one-way ratchet (permanent phantom scroll).
                // GetScrollMaxY lags a pass, so subtract LAST frame's spacer (prevSpacerOn), never this frame's decision.
                ScrollAreaLastMax[state.Id] = MathF.Max(0f,
                    prevSpacerOn ? scrollMaxY - spacerThreshold : scrollMaxY);
                ScrollAreaLastSpacer[state.Id] = spacerOn;
                var childHovered = ImGui.IsWindowHovered();
                var min = ImGui.GetWindowPos();
                var max = min + ImGui.GetWindowSize();
                if (state.ClipPushed)
                {
                    ImGui.PopClipRect();
                }
                ImGui.EndChild();

                // Nested scroll chaining: ImGui still consumes wheel input at the child's edges -
                // forward the delta clamped to the parent's range, never to a nav-rail host (its range is incidental overflow).
                // chainWheel=false opts out.
                if (childHovered && state.ChainWheel)
                {
                    var wheel = ImGui.GetIO().MouseWheel;
                    var atTop = scrollY <= 0.5f;
                    var atBottom = scrollY >= scrollMaxY - 0.5f;
                    if (MathF.Abs(wheel) > 0.001f && ((wheel < 0f && atBottom) || (wheel > 0f && atTop))
                        && !IsNavRailHost(ImGui.GetWindowPos(), ImGui.GetWindowSize()))
                    {
                        // Only chain into a parent with a meaningful scroll range - a near-fit host would get jittering micro SetScrollY writes.
                        var parentMaxY = ImGui.GetScrollMaxY();
                        if (parentMaxY > ImGui.GetTextLineHeightWithSpacing())
                        {
                            var parentY = ImGui.GetScrollY();
                            var parentTarget = parentY
                                - wheel * ImGui.GetTextLineHeightWithSpacing() * 4f;
                            var clamped = Math.Clamp(parentTarget, 0f, parentMaxY);
                            ImGui.SetScrollY(clamped);
                        }
                    }
                }

                var resumeCursor = ImGui.GetCursorScreenPos();
                ImGui.SetCursorScreenPos(min);
                ImGui.BeginChild(state.Id + "##scroll-overlay", max - min, false,
                    ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoInputs
                    | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
                    | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoSavedSettings);
                if (state.Border)
                {
                    Chrome.CornerSpillMasks(min, max, state.ParentMin, state.ParentMax);
                    Chrome.RoundedFrame(min, max, ImGui.GetStyle().ChildRounding,
                        MathF.Max(ImGui.GetStyle().ChildBorderSize, 1f), openTop: state.HideTopBorder);
                }
                // Hysteresis on the fade gate -
                // content at the overflow boundary jitters scrollMax. Latch enter above the line, release a dead band under it.
                // ScrollFades dissolves the band over the whole range now.
                var scale = SpheneUI.Scale;
                var fadeLine = ImGui.GetTextLineHeightWithSpacing();
                // Gate on the spacer-corrected real range, not the raw measured scrollMax.
                var realRange = ScrollAreaLastMax.TryGetValue(state.Id, out var rr) ? rr : scrollMaxY;
                var fadeOn = ScrollFadeLatched.TryGetValue(state.Id, out var latched) && latched;
                if (!fadeOn && realRange > fadeLine + 2f * scale)
                {
                    fadeOn = true;
                }
                else if (fadeOn && realRange < fadeLine - ScrollAreaContentInset * scale)
                {
                    fadeOn = false;
                }
                ScrollFadeLatched[state.Id] = fadeOn;
                var visTarget = fadeOn ? 1f : 0f;
                var vis = ScrollFadeVis.TryGetValue(state.Id, out var prevVis) ? prevVis : visTarget;
                var visDt = ImGui.GetIO().DeltaTime;
                vis += (visTarget - vis) * MathF.Min(1f, visDt * 12f);
                if (MathF.Abs(visTarget - vis) < 0.02f)
                {
                    vis = visTarget;
                }
                ScrollFadeVis[state.Id] = vis;
                Chrome.ScrollFades(min, max, scrollY, scrollMaxY, state.Border, state.TopInset,
                    state.ParentMin, state.ParentMax, fadeBaseColor, edgePaddingX, fadeSpanX, fadeMinY,
                    fadeStrength * vis, scrollHints);
                var styleVars = ImGui.GetStyle();
                var cornerReach = MathF.Max(styleVars.WindowBorderSize,
                        MathF.Max(styleVars.WindowPadding.X, styleVars.WindowPadding.Y))
                    + 4f * SpheneUI.Scale;
                // Only the outermost scroll area may own the frame corner - nested areas' "corner" sits mid-window.
                var ownsCorner = state.Depth == 0
                    && state.ParentMax.X - max.X <= cornerReach
                    && state.ParentMax.Y - max.Y <= cornerReach;
                Chrome.RedrawWindowBorder(min, max, state.ParentMin, state.ParentMax, cornerReach);
                if (!state.Border && ownsCorner)
                {
                    Chrome.GripCorner(state.ParentMax, state.GripHeld, state.GripAnim,
                        out var held, out var anim);
                    state.GripHeld = held;
                    state.GripAnim = anim;
                }
                ImGui.EndChild();
                ImGui.SetCursorScreenPos(resumeCursor);
            }
        }

        /// <summary>
        /// Draws a non-interactive overlay inside the owning window by creating a transparent child after the content it covers.
        /// The child ordering puts the overlay above earlier nested scroll children while keeping normal cross-window z-order;
        /// the cursor is restored so the overlay does not consume layout space beyond the covered region.
        /// </summary>
        public static void DrawWindowOverlay(string id, Vector2 min, Vector2 max, Action<ImDrawListPtr> draw)
        {
            var size = max - min;
            if (size.X <= 1f || size.Y <= 1f)
            {
                return;
            }

            var resumeCursor = ImGui.GetCursorScreenPos();
            ImGui.SetCursorScreenPos(min);
            var begun = ImGui.BeginChild(id, size, false,
                ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoInputs
                | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
                | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoSavedSettings);
            if (begun)
            {
                draw(ImGui.GetWindowDrawList());
            }
            ImGui.EndChild();
            ImGui.SetCursorScreenPos(resumeCursor);
        }

        private static void GetScrollInsets(bool border, out float insetX, out float insetY)
        {
            var scale = SpheneUI.Scale;
            var style = ImGui.GetStyle();
            if (border)
            {
                insetX = MathF.Max(style.ChildRounding, 3f * scale);
                insetY = MathF.Max(style.ChildBorderSize + 1f * scale, 2f * scale);
            }
            else
            {
                insetX = 0f;
                insetY = 0f;
            }
        }

        /// <summary>Draws a separator spanning the scroll area from the parent window's inner edge, inset by edgePadding.</summary>
        public static void ScrollAreaSeparator(float edgePadding)
        {
            if (ScrollAreaStack.Count == 0)
            {
                ImGui.Separator();
                return;
            }
            var state = ScrollAreaStack.Peek();
            var style = ImGui.GetStyle();
            var border = MathF.Max(style.WindowBorderSize, 0f);
            var spacing = MathF.Max(style.ItemSpacing.Y, 1f);
            var y = ImGui.GetCursorScreenPos().Y + spacing * 0.5f;
            var minX = state.ParentMin.X + border + edgePadding;
            var maxX = state.ParentMax.X - border - edgePadding;
            if (maxX > minX)
            {
                ImGui.GetWindowDrawList().AddLine(new Vector2(minX, y),
                    new Vector2(maxX, y), ImGui.GetColorU32(ImGuiCol.Separator));
            }
            ImGui.Dummy(new Vector2(0f, spacing));
        }

        /// <summary>Segmented tab strip - rounded pills, selection persisted per id; preferredIndex force-selects once; wraps instead of overflowing.</summary>
        public static int TabStrip(string id, IReadOnlyList<string> labels,
            int preferredIndex = -1, bool scrollIntoViewOnChange = false)
        {
            if (labels.Count == 0)
            {
                return -1;
            }

            var scale = SpheneUI.Scale;
            var style = ImGui.GetStyle();
            var selected = TabStripSelection(id, labels.Count, preferredIndex);
            var previous = selected;
            var padX = style.FramePadding.X + 8f * scale;

            using var frameStyle = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding,
                    ImGui.GetFrameHeight() * 0.5f)
                .Push(ImGuiStyleVar.FrameBorderSize, 1f * scale);

            for (var i = 0; i < labels.Count; i++)
            {
                var width = ImGui.CalcTextSize(labels[i]).X + padX * 2f;
                if (i > 0)
                {
                    Controls.SameLineIfFits(width);
                }
                if (TabStripButton(id, i, labels[i], i == selected, new Vector2(width, 0f)))
                {
                    selected = i;
                }
            }

            if (scrollIntoViewOnChange && selected != previous)
            {
                ImGui.SetScrollHereY(0f);
            }
            ImGui.GetStateStorage().SetInt(ImGui.GetID(id), selected);
            return selected;
        }

        /// <summary>TabStrip variant for many/long labels - fixed-width left column; call SameLine and render content right of it.</summary>
        public static int VerticalTabStrip(string id, IReadOnlyList<string> labels,
            int preferredIndex = -1)
        {
            if (labels.Count == 0)
            {
                return -1;
            }

            var selected = TabStripSelection(id, labels.Count, preferredIndex);
            var clicked = DrawVerticalNavColumn(id, labels, selected);
            if (clicked >= 0)
            {
                selected = clicked;
            }

            ImGui.GetStateStorage().SetInt(ImGui.GetID(id), selected);
            return selected;
        }

        /// <summary>
        /// Controlled VerticalTabStrip for scrollspy navigation - activeIndex selects, return value is the clicked index or -1;
        /// nothing persisted.
        /// </summary>
        public static int VerticalTabNav(string id, IReadOnlyList<string> labels, int activeIndex)
        {
            if (labels.Count == 0)
            {
                return -1;
            }

            return DrawVerticalNavColumn(id, labels,
                Math.Clamp(activeIndex, 0, labels.Count - 1));
        }

        private static int DrawVerticalNavColumn(string id, IReadOnlyList<string> labels,
            int activeIndex)
        {
            var scale = SpheneUI.Scale;
            var padX = ImGui.GetStyle().FramePadding.X + 8f * scale;
            var width = 0f;
            for (var i = 0; i < labels.Count; i++)
            {
                width = MathF.Max(width, ImGui.CalcTextSize(labels[i]).X);
            }
            width += padX * 2f;

            var clicked = -1;
            using var frameStyle = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding,
                    AccentCardRounding * scale)
                .Push(ImGuiStyleVar.FrameBorderSize, 1f * scale);

            for (var i = 0; i < labels.Count; i++)
            {
                if (TabStripButton(id, i, labels[i], i == activeIndex, new Vector2(width, 0f)))
                {
                    clicked = i;
                }
            }

            return clicked;
        }

        private static int TabStripSelection(string id, int count, int preferredIndex)
            => Math.Clamp(
                preferredIndex >= 0 && preferredIndex < count
                    ? preferredIndex
                    : ImGui.GetStateStorage().GetInt(ImGui.GetID(id), 0),
                0, count - 1);

        private static bool TabStripButton(string id, int index, string label, bool isActive,
            Vector2 size)
        {
            var accent = Theme.Current.AccentCyan;
            var textDim = ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled];
            var textActive = new Vector4(
                accent.X + (1f - accent.X) * 0.55f,
                accent.Y + (1f - accent.Y) * 0.55f,
                accent.Z + (1f - accent.Z) * 0.55f, 1f);

            using var colors = ImRaii.PushColor(ImGuiCol.Button, isActive
                    ? new Vector4(accent.X, accent.Y, accent.Z, 0.30f)
                    : new Vector4(1f, 1f, 1f, 0.05f))
                .Push(ImGuiCol.ButtonHovered, isActive
                    ? new Vector4(accent.X, accent.Y, accent.Z, 0.42f)
                    : new Vector4(1f, 1f, 1f, 0.12f))
                .Push(ImGuiCol.ButtonActive, isActive
                    ? new Vector4(accent.X, accent.Y, accent.Z, 0.52f)
                    : new Vector4(1f, 1f, 1f, 0.18f))
                .Push(ImGuiCol.Border, isActive
                    ? new Vector4(accent.X, accent.Y, accent.Z, 0.80f)
                    : new Vector4(1f, 1f, 1f, 0.14f))
                .Push(ImGuiCol.Text, isActive ? textActive : textDim);

            return ImGui.Button($"{label}##{id}{index}", size);
        }

        /// <summary>
        /// Sticky section header pinned inside the frame's top edge -
        /// the next section's label pushes the pinned band away and takes over.
        /// labels carry center-Y + accent recorded while drawing.
        /// </summary>
        public static void PinnedSectionLabel(Vector2 frameMin, Vector2 frameMax,
            IReadOnlyList<(string Label, float CenterY, Vector4 Accent)> labels,
            Vector2 surfaceMin, Vector2 surfaceMax, Vector4? baseColor = null,
            float? pinCenterY = null)
        {
            if (labels.Count == 0)
            {
                return;
            }

            var scale = SpheneUI.Scale;
            var lineHeight = ImGui.GetTextLineHeight();
            var bandHeight = lineHeight + 8f * scale;
            var pinCenter = pinCenterY ?? (frameMin.Y + bandHeight * 0.5f);

            var current = -1;
            var next = -1;
            for (var i = 0; i < labels.Count; i++)
            {
                if (labels[i].CenterY <= pinCenter)
                {
                    current = i;
                }
                else
                {
                    next = i;
                    break;
                }
            }
            if (current < 0)
            {
                // The first label is pinned even before it has scrolled past.
                current = 0;
                next = labels.Count > 1 ? 1 : -1;
            }

            var centerY = pinCenter;
            if (next >= 0)
            {
                centerY = MathF.Min(centerY, labels[next].CenterY - (bandHeight + lineHeight) * 0.5f);
            }

            var drawList = ImGui.GetWindowDrawList();
            var rounding = MathF.Max(ImGui.GetStyle().ChildRounding, 2f);
            var label = labels[current].Label;
            var textWidth = ImGui.CalcTextSize(label).X;
            var stripMin = new Vector2(frameMin.X + rounding * 0.5f, centerY - bandHeight * 0.5f);
            var stripMax = new Vector2(frameMax.X - rounding * 0.5f, centerY + bandHeight * 0.5f);
            var stripBase = baseColor ?? Chrome.WindowSurfaceColorAt(surfaceMin, surfaceMax, centerY);
            var stripColor = baseColor.HasValue
                ? ColorUtils.WithAlpha(baseColor.Value, 1f)
                : Vector4.Lerp(stripBase, Theme.Current.HeaderBg, 0.35f);
            stripColor.W = MathF.Max(stripColor.W, 0.9f);

            drawList.PushClipRect(new Vector2(frameMin.X, frameMin.Y), frameMax, true);
            drawList.AddRectFilled(stripMin, stripMax, ColorUtils.ToU32(stripColor),
                MathF.Min(rounding * 0.5f, bandHeight * 0.5f));
            drawList.AddText(new Vector2(
                frameMin.X + (frameMax.X - frameMin.X - textWidth) * 0.5f,
                centerY - lineHeight * 0.5f),
                ColorUtils.ToU32(labels[current].Accent), label);
            drawList.PopClipRect();
        }

        /// <summary>Thin horizontal divider in the design border color - replaces raw ImGui.Separator().</summary>
        public static void Separator()
        {
            var scale = SpheneUI.Scale;
            var cursor = ImGui.GetCursorScreenPos();
            var width = Controls.BoundedAvailX();
            var thickness = MathF.Max(1f, scale);
            var gap = Metrics.Gap * 0.5f;
            var y = cursor.Y + gap;
            ImGui.GetWindowDrawList().AddLine(
                new Vector2(cursor.X, y), new Vector2(cursor.X + width, y),
                ColorUtils.ToU32(Colors.Border with { W = 0.35f }), thickness);
            ImGui.Dummy(new Vector2(width, gap * 2f + thickness));
        }

        /// <summary>Hairline between stacked free-form entries outside a RowGroup - same line GroupState.RowStart draws, full bounded width.</summary>
        public static void ItemSeparator()
        {
            var scale = SpheneUI.Scale;
            var thickness = MathF.Max(1f, scale);
            var pad = Spacing.X2.Scaled;
            var cursor = ImGui.GetCursorScreenPos();
            var width = Controls.BoundedAvailX();
            var y = MathF.Round(cursor.Y + pad) + thickness * 0.5f;
            ImGui.GetWindowDrawList().AddLine(
                new Vector2(cursor.X, y), new Vector2(cursor.X + width, y),
                ColorUtils.ToU32(ColorUtils.WithAlpha(Vector4.One, 0.08f)),
                thickness);
            ImGui.Dummy(new Vector2(0f, pad * 2f + thickness));
        }

        /// <summary>Horizontal divider with a centered label flanked by line segments.</summary>
        public static void SectionSeparator(string text)
        {
            var drawList = ImGui.GetWindowDrawList();
            var cursor = ImGui.GetCursorScreenPos();
            var availWidth = ImGui.GetContentRegionAvail().X;
            var height = ImGui.GetTextLineHeightWithSpacing();

            var textSize = ImGui.CalcTextSize(text);
            var lineY = cursor.Y + height / 2;
            var lineColor = ImGui.GetColorU32(ImGuiCol.Separator);

            var leftLineEnd = cursor.X + (availWidth - textSize.X) / 2 - 5;
            if (leftLineEnd > cursor.X)
            {
                drawList.AddLine(new Vector2(cursor.X, lineY), new Vector2(leftLineEnd, lineY), lineColor);
            }

            ImGui.SetCursorScreenPos(new Vector2(cursor.X + (availWidth - textSize.X) / 2, cursor.Y));
            ImGui.TextUnformatted(text);

            var rightLineStart = cursor.X + (availWidth + textSize.X) / 2 + 5;
            if (rightLineStart < cursor.X + availWidth)
            {
                drawList.AddLine(new Vector2(rightLineStart, lineY), new Vector2(cursor.X + availWidth, lineY), lineColor);
            }

            ImGui.SetCursorScreenPos(new Vector2(cursor.X, cursor.Y + height));
        }

        /// <summary>
        /// Secondary group label inside a card body - separated by whitespace, no line above;
        /// inside a RowGroup it suppresses the next row hairline. Owns all group-transition spacing -
        /// no leading space before the first group.
        /// </summary>
        public static void SettingsGroup(string label,
            FontAwesomeIcon? icon = null, bool firstGroup = false, string? hint = null,
            string? inlineHint = null)
        {
            var scale = SpheneUI.Scale;
            var drawList = ImGui.GetWindowDrawList();
            GroupState.BreakRow();
            if (!firstGroup)
            {
                VerticalSpace(Spacing.Section);
            }
            var labelPos = ImGui.GetCursorScreenPos();
            var lineH = ImGui.GetTextLineHeight();
            var textX = labelPos.X;
            if (icon.HasValue)
            {
                var iconSize = Icons.Size(icon.Value);
                using (Icons.PushFont())
                {
                    drawList.AddText(new Vector2(textX,
                            labelPos.Y + (lineH - iconSize.Y) * 0.5f),
                        ColorUtils.ToU32(Colors.Accent),
                        icon.Value.ToIconString());
                }
                textX += iconSize.X + Spacing.X4.Scaled;
            }
            // Faux-bold via double-draw 1px offset (no semibold face loaded) - stays subordinate to the card header's HeadingFont.
            var labelU32 = ColorUtils.ToU32(Colors.TextSecondary);
            drawList.AddText(new Vector2(textX, labelPos.Y), labelU32, label);
            drawList.AddText(
                new Vector2(textX + MathF.Max(1f, scale), labelPos.Y),
                labelU32, label);
            if (!string.IsNullOrEmpty(hint))
            {
                var rightBound = GroupState.CurrentRightBound;
                if (rightBound > 0f)
                {
                    var hintWidth = ImGui.CalcTextSize(hint).X;
                    drawList.AddText(new Vector2(rightBound - hintWidth, labelPos.Y),
                        ColorUtils.ToU32(Colors.TextMuted), hint);
                }
            }
            if (!string.IsNullOrEmpty(inlineHint))
            {
                var labelWidth = ImGui.CalcTextSize(label).X;
                drawList.AddText(new Vector2(textX + labelWidth + Spacing.X8.Scaled, labelPos.Y),
                    ColorUtils.ToU32(Colors.TextMuted), $"· {inlineHint}");
            }
            ImGui.SetCursorScreenPos(new Vector2(labelPos.X,
                labelPos.Y + lineH + Spacing.X4.Scaled));
        }

        /// <summary>Separator padded with <see cref="Spacing.X8"/>-level breathing room on both sides.</summary>
        public static void DistanceSeparator()
        {
            GroupState.BreakRow();
            ImGuiHelpers.ScaledDummy(0, 5);
            ImGui.Separator();
            ImGuiHelpers.ScaledDummy(0, 5);
        }

        /// <summary>Section header (crystal accent underline) wrapping indented content.</summary>
        public static void Section(string title, Action content, bool spacing = true)
        {
            if (spacing)
            {
                ImGui.Spacing();
            }

            Text.Colored(title, Palette.CrystalBlue);

            var drawList = ImGui.GetWindowDrawList();
            var titleSize = ImGui.CalcTextSize(title);
            var lineStart = new Vector2(ImGui.GetItemRectMin().X, ImGui.GetItemRectMax().Y + 2.0f);
            var lineEnd = new Vector2(lineStart.X + titleSize.X, lineStart.Y);
            var lineColor = ColorUtils.ToU32(ColorUtils.WithAlpha(Palette.CrystalBlue, 0.6f));
            drawList.AddLine(lineStart, lineEnd, lineColor, 2.0f);

            ImGui.Spacing();

            using (ImRaii.PushIndent(12.0f))
            {
                content();
            }

            if (spacing)
            {
                ImGui.Spacing();
            }
        }

        /// <summary>Info callout - accent icon + wrapped text in a tonal box; title adds a colored line (info/warning/error).
        /// <paramref name="emoji"/>: user-provided text renders through the emoji pipeline (sprites instead of fallback glyphs).</summary>
        public static void Callout(string text, FontAwesomeIcon icon = FontAwesomeIcon.InfoCircle,
            Vector4? color = null, string? title = null, bool emoji = false)
        {
            var scale = SpheneUI.Scale;
            var accent = color ?? Palette.CrystalBlue;
            var hasTitle = !string.IsNullOrEmpty(title);

            var drawList = ImGui.GetWindowDrawList();
            var startPos = ImGui.GetCursorScreenPos();
            var boxWidth = CardAlignedAvailX();
            var padX = 12.0f * scale;
            var padY = 8.0f * scale;
            var radius = AccentCardRounding * scale;
            var wrapWidth = MathF.Max(1f, boxWidth - padX * 2f);
            // Untitled callouts start the text right of the icon - the emoji layout needs
            // the remaining width, not the full inner width.
            var emojiWrapW = MathF.Max(16f, wrapWidth
                - (hasTitle ? 0f : ImGui.GetTextLineHeightWithSpacing()));

            var textSize = emoji
                ? Emoji.Measure(text, emojiWrapW)
                : ImGui.CalcTextSize(text, wrapWidth: wrapWidth);
            var boxHeight = padY * 2f + textSize.Y
                + (hasTitle ? ImGui.GetTextLineHeightWithSpacing() : 0f);
            var boxMax = new Vector2(startPos.X + boxWidth, startPos.Y + boxHeight);

            drawList.AddRectFilled(startPos, boxMax,
                ColorUtils.ToU32(ColorUtils.WithAlpha(accent, 0.07f)), radius);

            var innerMin = startPos + new Vector2(padX, padY);
            ImGui.SetCursorScreenPos(innerMin);
            SpheneUI.Icons.Icon(icon, accent);
            ImGui.SameLine();
            if (hasTitle)
            {
                using (ImRaii.PushColor(ImGuiCol.Text, accent))
                {
                    ImGui.TextUnformatted(title);
                }
                ImGui.SetCursorScreenPos(new Vector2(innerMin.X, ImGui.GetCursorScreenPos().Y));
            }

            if (emoji)
            {
                Emoji.DrawAt(drawList, ImGui.GetCursorScreenPos(), text, emojiWrapW,
                    hasTitle ? Colors.TextPrimary : accent);
            }
            else
            {
                using (ImRaii.PushColor(ImGuiCol.Text, hasTitle ? Colors.TextPrimary : accent))
                {
                    // PushTextWrapPos is window-local, not screen space.
                    var wrapLocalX = startPos.X - ImGui.GetWindowPos().X + boxWidth - padX;
                    ImGui.PushTextWrapPos(wrapLocalX);
                    ImGui.TextUnformatted(text);
                    ImGui.PopTextWrapPos();
                }
            }

            ImGui.SetCursorScreenPos(new Vector2(startPos.X, boxMax.Y + Spacing.X4.Scaled));
        }

        /// <summary>Width <see cref="Badge"/> occupies for <paramref name="text"/>.</summary>
        public static float BadgeWidth(string text)
            => ImGui.CalcTextSize(text).X + 14f * SpheneUI.Scale;

        /// <summary>Height <see cref="Badge"/> occupies on the row.</summary>
        public static float BadgeHeight => ImGui.GetTextLineHeight() + Density.Current switch
        {
            DensityProfile.Compact => 2f,
            DensityProfile.Comfortable => 6f,
            _ => 4f,
        } * SpheneUI.Scale;

        /// <summary>Inline tag pill - tinted chip; solid renders the accent-gradient variant. Advances the cursor by the chip width.</summary>
        public static float Badge(string text, Vector4 color, bool solid = false)
        {
            var scale = SpheneUI.Scale;
            var drawList = ImGui.GetWindowDrawList();
            var pos = ImGui.GetCursorScreenPos();
            var chipW = BadgeWidth(text);
            var chipH = BadgeHeight;
            var padX = 7f * scale;
            var padY = MathF.Max(0f, (chipH - ImGui.GetTextLineHeight()) * 0.5f);
            var chipMax = pos + new Vector2(chipW, chipH);
            if (solid)
            {
                var (gDeep, gHi) = Colors.AccentRamp(color);
                Chrome.RoundedHorizontalGradient(drawList, pos, chipMax,
                    chipH * 0.5f, gDeep, gHi);
                drawList.AddRect(pos, chipMax,
                    ColorUtils.ToU32(ColorUtils.WithAlpha(
                        ColorUtils.LerpColor(color, Vector4.One, 0.4f), 0.55f)),
                    chipH * 0.5f);
                drawList.AddText(pos + new Vector2(padX, padY),
                    ColorUtils.ToU32(ColorUtils.ContrastTextColor(color)), text);
            }
            else
            {
                drawList.AddRectFilled(pos, chipMax,
                    ColorUtils.ToU32(ColorUtils.WithAlpha(color, 0.14f)), chipH * 0.5f);
                drawList.AddRect(pos, chipMax,
                    ColorUtils.ToU32(ColorUtils.WithAlpha(color, 0.35f)), chipH * 0.5f);
                drawList.AddText(pos + new Vector2(padX, padY),
                    ColorUtils.ToU32(Colors.TextPrimary), text);
            }
            ImGui.SetCursorScreenPos(pos);
            ImGui.Dummy(new Vector2(chipW, chipH));
            return chipW;
        }

        /// <summary>Draws <paramref name="imguiDrawAction"/> inside a group with a rounded frame.</summary>
        /// <summary>Channel-free tonal item container - SurfaceFlat's treatment without a channel split, legal inside any surface.</summary>
        public static void Group(Action imguiDrawAction, float rounding = 5f, float? expectedWidth = null)
        {
            var cursorPos = ImGui.GetCursorPos();
            using (ImRaii.Group())
            {
                if (expectedWidth != null)
                {
                    ImGui.Dummy(new(expectedWidth.Value, 0));
                    ImGui.SetCursorPos(cursorPos);
                }

                imguiDrawAction.Invoke();
            }

            var scale = SpheneUI.Scale;
            var dl = ImGui.GetWindowDrawList();
            var min = ImGui.GetItemRectMin() - ImGui.GetStyle().ItemInnerSpacing;
            var max = ImGui.GetItemRectMax() + ImGui.GetStyle().ItemInnerSpacing;
            dl.AddRectFilled(min, max, ColorUtils.ToU32(NavRailBandColor()), rounding * scale);
            dl.AddRect(min, max,
                ColorUtils.ToU32(ColorUtils.WithAlpha(Colors.Border, 0.6f)),
                rounding * scale, ImDrawFlags.RoundCornersAll, MathF.Max(1f, scale));
        }

        /// <summary>
        /// Re-anchors the layout's line origin (Pos.x + DC.Indent.x) to x in screen space -
        /// SetCursorScreenPos alone lets wrapped lines snap back to the old origin. Returns the delta for FlowUnindent.
        /// </summary>
        public static float FlowIndentTo(float x)
        {
            var resume = ImGui.GetCursorScreenPos();
            // An epsilon Indent() probe reads the current origin without disturbing the layout.
            ImGui.Indent(0.0001f);
            var lineOriginX = ImGui.GetCursorScreenPos().X;
            ImGui.Unindent(0.0001f);
            var delta = x - lineOriginX;
            if (MathF.Abs(delta) > 0.01f)
            {
                ImGui.Indent(delta);
            }
            ImGui.SetCursorScreenPos(resume);
            return delta;
        }

        /// <summary>Reverses <see cref="FlowIndentTo"/>, preserving the cursor.</summary>
        public static void FlowUnindent(float delta)
        {
            if (MathF.Abs(delta) <= 0.01f)
            {
                return;
            }
            var resume = ImGui.GetCursorScreenPos();
            ImGui.Unindent(delta);
            ImGui.SetCursorScreenPos(resume);
        }

        /// <summary>Vertical gap on the spacing grid.</summary>
        public static void VerticalSpace(Space space) => ImGui.Dummy(new Vector2(0f, space.Scaled));

        /// <summary>One themed vertical gap · the standard row break.</summary>
        public static void VerticalSpace() => ImGui.Spacing();

        /// <summary>Square gap reserving X and Y on the spacing grid.</summary>
        public static void Space(Space size) => ImGui.Dummy(new Vector2(size.Scaled));

        /// <summary>Gap reserving X and Y on the spacing grid independently.</summary>
        public static void Space(Space x, Space y) => ImGui.Dummy(new Vector2(x.Scaled, y.Scaled));

        /// <summary>Horizontal gap on the spacing grid.</summary>
        public static void HorizontalSpace(Space space) => ImGui.Dummy(new Vector2(space.Scaled, 0f));

        /// <summary>Indented content scope with a grid spacing width.</summary>
        public static IDisposable IndentScope(Space space) => ImRaii.PushIndent(space.Scaled);

        /// <summary>Page-level help affordance - a muted "?" button opening an anchored flyout; replaces per-page prose.</summary>
        public static void PageHelp(string id, Action drawHelp)
        {
            var flyoutId = "pagehelp:" + id;
            if (Controls.IconButton("##" + flyoutId, FontAwesomeIcon.Question))
            {
                Popups.ToggleFlyout(flyoutId);
            }
            AttachTooltip("About this page");
            if (Popups.BeginFlyout(flyoutId))
            {
                drawHelp();
                Popups.EndFlyout();
            }
        }

        /// <summary>Page header row - section title left, "?" help button docked right when helpId is set.</summary>
        public static void PageHeader(string title, string helpId, Action drawHelp)
        {
            var rowH = ImGui.GetFrameHeight();
            var lineMin = ImGui.GetCursorScreenPos();
            Controls.DockToCardEdge(Metrics.ControlHeight);
            var dockMin = ImGui.GetCursorScreenPos();
            ImGui.SetCursorScreenPos(lineMin);
            Text.SectionHeader(title);
            ImGui.SetCursorScreenPos(dockMin);
            RegisterPageHelp(helpId, drawHelp);
            PageHelp(helpId, _helpDrawers[helpId]);
            ImGui.SetCursorScreenPos(new Vector2(lineMin.X,
                MathF.Max(ImGui.GetCursorScreenPos().Y, lineMin.Y + rowH)));
        }

        /// <summary>Registers the active page's "?" flyout content without drawing - call once per frame while the page draws.</summary>
        public static void RegisterPageHelp(string helpId, Action drawHelp)
        {
            _currentHelpId = helpId;
            if (!string.Equals(_lastHelpId, helpId, StringComparison.Ordinal))
            {
                _helpExtras.Remove(_lastHelpId ?? "");
                _lastHelpId = helpId;
            }
            _helpDrawers[helpId] = ComposeHelp(helpId, drawHelp);
        }

        /// <summary>Registers a "?" flyout's content without claiming page context - nav rail items call it so help exists before the page opens.</summary>
        public static void EnsurePageHelp(string helpId, Action? drawer)
        {
            if (drawer != null)
            {
                _helpDrawers[helpId] = ComposeHelp(helpId, drawer);
            }
        }

        /// <summary>The composed flyout body - the page's help text plus merged HelpExtra blocks.</summary>
        private static Action ComposeHelp(string helpId, Action drawHelp) => () =>
        {
            drawHelp();
            if (_helpExtras.TryGetValue(helpId, out var extra))
            {
                VerticalSpace(Spacing.Row);
                extra();
            }
        };

        /// <summary>
        /// The "?" affordance docked at a nav row's right edge - manual hit-testing (the row's button claimed HoveredId);
        /// glyph only while hovered or open.
        /// </summary>
        private static bool NavHelpDock(Vector2 min, Vector2 max, bool rowHovered,
            string helpId, ImDrawListPtr drawList, Action? drawer = null)
        {
            EnsurePageHelp(helpId, drawer);
            if (!_helpDrawers.TryGetValue(helpId, out var helpDraw))
            {
                return false;
            }
            var scale = SpheneUI.Scale;
            var side = NavRailItemHeight * scale;
            var iconMin = new Vector2(max.X - side, min.Y);
            var flyoutId = "pagehelp:" + helpId;
            // The row's button advanced the cursor - restore the resume point so the next item's gap stays intact.
            var resume = ImGui.GetCursorScreenPos();
            ImGui.SetCursorScreenPos(iconMin);
            ImGui.InvisibleButton("##navhelp:" + helpId, new Vector2(side, side));
            var helpFocused = ImGui.IsItemFocused();
            ImGui.SetCursorScreenPos(resume);
            var helpHover = ImGui.IsMouseHoveringRect(iconMin, max);
            var helpClicked = helpHover && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
            if (rowHovered || helpHover || helpFocused
                || Popups.IsFlyoutOpen(flyoutId))
            {
                var qColor = helpHover
                    ? Colors.Accent
                    : ColorUtils.WithAlpha(Colors.TextMuted, 0.85f);
                using (Icons.PushFont())
                {
                    var q = FontAwesomeIcon.Question.ToIconString();
                    var qSize = ImGui.CalcTextSize(q);
                    drawList.AddText(new Vector2(
                            iconMin.X + (side - qSize.X) * 0.5f,
                            iconMin.Y + (max.Y - iconMin.Y - qSize.Y) * 0.5f),
                        ColorUtils.ToU32(qColor), q);
                }
            }
            if (helpHover)
            {
                AttachTooltip("About this page", true);
            }
            if (helpClicked
                || (helpFocused
                    && (ImGui.IsKeyPressed(ImGuiKey.Enter)
                        || ImGui.IsKeyPressed(ImGuiKey.Space))))
            {
                Popups.ToggleFlyout(flyoutId);
            }
            if (Popups.BeginFlyout(flyoutId))
            {
                helpDraw();
                Popups.EndFlyout();
            }
            return helpClicked;
        }

        private static readonly Dictionary<string, Action> _helpExtras = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, Action> _helpDrawers = new(StringComparer.Ordinal);
        private static string? _currentHelpId;
        private static string? _lastHelpId;

        /// <summary>Registers extra explanation content for the current page's "?" flyout.</summary>
        public static void HelpExtra(Action draw)
        {
            if (_currentHelpId != null)
            {
                _helpExtras[_currentHelpId] = draw;
            }
        }

        /// <summary>Tree node that runs <paramref name="drawOnOpened"/> while open.</summary>
        public static void Tree(string leafName, Action drawOnOpened,
            ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.None)
        {
            using var tree = ImRaii.TreeNode(leafName, flags);
            if (tree)
            {
                drawOnOpened();
            }
        }

        /// <summary>
        /// Page-anatomy action bar pinned below the scroll region -
        /// drawRight renders the right-docked cluster inside rightWidth px,
        /// drawLeft fills the remaining space. Reserve the bar's height so it never scrolls.
        /// </summary>
        public static void ActionBar(float rightWidth, Action drawRight,
            Action<float>? drawLeft = null)
        {
            var lineMin = ImGui.GetCursorScreenPos();
            var rowH = ImGui.GetFrameHeight();
            var rowMaxY = lineMin.Y + rowH;

            Controls.DockToCardEdge(rightWidth);
            var dockMin = ImGui.GetCursorScreenPos();
            drawRight();
            rowMaxY = MathF.Max(rowMaxY, ImGui.GetItemRectMax().Y);

            if (drawLeft != null)
            {
                var leftAvail = dockMin.X - lineMin.X - Spacing.Inline.Scaled;
                if (leftAvail > 0f)
                {
                    ImGui.SetCursorScreenPos(lineMin);
                    ContentBounds.Push(new Vector2(lineMin.X,
                        dockMin.X - Spacing.Inline.Scaled));
                    try
                    {
                        drawLeft(leftAvail);
                    }
                    finally
                    {
                        ContentBounds.Pop();
                    }
                    rowMaxY = MathF.Max(rowMaxY, ImGui.GetItemRectMax().Y);
                }
            }
            ImGui.SetCursorScreenPos(new Vector2(lineMin.X, rowMaxY));
        }

        /// <summary>
        /// Collapsible section - tonal header row toggling a bordered body; state persists per window keyed on label.
        /// setOpen force-opens for the frame; "##id" suffixes hide.
        /// </summary>
        public static bool Collapsible(string label, Action drawContent,
            FontAwesomeIcon? icon = null, string? hint = null,
            Vector4? accent = null, bool defaultOpen = false, bool setOpen = false)
        {
            var acc = accent ?? Colors.Accent;
            var scale = SpheneUI.Scale;
            var w = Controls.BoundedAvailX();
            var h = ImGui.GetFrameHeight();
            var radius = Metrics.ButtonRadius;
            var padX = ImGui.GetStyle().ItemInnerSpacing.X;
            var displayIdx = label.IndexOf("##", StringComparison.Ordinal);
            var display = displayIdx >= 0 ? label[..displayIdx] : label;

            var storage = ImGui.GetStateStorage();
            var key = ImGui.GetID($"collapsible:{label}");
            var open = storage.GetBool(key, defaultOpen);
            if (setOpen)
            {
                open = true;
                storage.SetBool(key, true);
            }

            var min = ImGui.GetCursorScreenPos();
            var max = min + new Vector2(w, h);
            var drawList = ImGui.GetWindowDrawList();

            ImGui.PushID(label);
            var clicked = ImGui.InvisibleButton("##collapsible", new Vector2(w, h));
            ImGui.PopID();
            if (clicked)
            {
                open = !open;
                storage.SetBool(key, open);
            }
            var hovered = ImGui.IsItemHovered();

            var corners = open ? ImDrawFlags.RoundCornersTop : ImDrawFlags.RoundCornersAll;
            var scrim = ColorUtils.LerpColor(Colors.FrameBg,
                new Vector4(0.02f, 0.02f, 0.035f, 1f), 0.5f);
            scrim.W = MathF.Max(scrim.W, 0.66f);
            var fill = hovered
                ? ColorUtils.WithAlpha(acc, 0.11f)
                : ColorUtils.WithAlpha(Vector4.One, open ? 0.085f : 0.055f);
            drawList.AddRectFilled(min, max, ColorUtils.ToU32(scrim), radius, corners);
            drawList.AddRectFilled(min, max, ColorUtils.ToU32(fill), radius, corners);
            drawList.AddRect(min, max, ColorUtils.ToU32(
                ColorUtils.WithAlpha(Colors.Border, hovered ? 0.5f : 0.3f)), radius, corners);

            var zoneW = h;
            using (SpheneUI.IconFont.Push())
            {
                var glyph = (open ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight).ToIconString();
                var glyphSize = ImGui.CalcTextSize(glyph);
                var glyphCol = open || hovered
                    ? ColorUtils.WithAlpha(acc, 0.95f)
                    : ColorUtils.WithAlpha(Colors.TextMuted, 0.9f);
                drawList.AddText(min + new Vector2((zoneW - glyphSize.X) * 0.5f,
                        (h - glyphSize.Y) * 0.5f), ColorUtils.ToU32(glyphCol), glyph);
            }
            var seamInset = h * 0.22f;
            drawList.AddLine(new Vector2(min.X + zoneW - 0.5f, min.Y + seamInset),
                new Vector2(min.X + zoneW - 0.5f, max.Y - seamInset),
                ColorUtils.ToU32(ColorUtils.WithAlpha(Vector4.One, open ? 0.18f : 0.13f)));

            var textX = min.X + zoneW + 10f * scale;
            if (icon.HasValue)
            {
                using (SpheneUI.IconFont.Push())
                {
                    var iconGlyph = icon.Value.ToIconString();
                    var iconSize = ImGui.CalcTextSize(iconGlyph);
                    drawList.AddText(new Vector2(textX, min.Y + (h - iconSize.Y) * 0.5f),
                        ColorUtils.ToU32(ColorUtils.WithAlpha(acc, 0.9f)), iconGlyph);
                    textX += iconSize.X + 6f * scale;
                }
            }

            var labelSize = ImGui.CalcTextSize(display);
            var textY = min.Y + (h - labelSize.Y) * 0.5f;
            drawList.AddText(new Vector2(textX, textY),
                ColorUtils.ToU32(open ? ColorUtils.LerpColor(acc, Vector4.One, 0.25f) : Colors.TextPrimary), display);

            if (!string.IsNullOrEmpty(hint))
            {
                var hintW = ImGui.CalcTextSize(hint).X;
                drawList.AddText(new Vector2(max.X - padX * 2f - hintW, textY),
                    ColorUtils.ToU32(Colors.TextMuted), hint);
            }

            if (!open)
            {
                return false;
            }

            var bodyTop = max.Y;
            var padY = ImGui.GetStyle().ItemInnerSpacing.Y;
            ImGui.SetCursorScreenPos(new Vector2(min.X + padX, bodyTop + padY));
            ContentBounds.Push(new Vector2(min.X + padX, max.X - padX));
            using (ImRaii.Group())
            {
                drawContent();
            }
            ContentBounds.Pop();
            var bodyMax = new Vector2(max.X, ImGui.GetItemRectMax().Y + padY);
            drawList.AddRect(new Vector2(min.X, bodyTop), bodyMax,
                ColorUtils.ToU32(ColorUtils.WithAlpha(Colors.Border, 0.3f)),
                radius, ImDrawFlags.RoundCornersBottom);
            ImGui.SetCursorScreenPos(new Vector2(min.X, bodyMax.Y));
            return true;
        }

        /// <summary>SetNextItemWidth in unscaled units (multiplied by the UI scale).</summary>
        public static void ScaledNextItemWidth(float width)
            => ImGui.SetNextItemWidth(width * SpheneUI.Scale);

        /// <summary>SameLine with an unscaled offset (multiplied by the UI scale).</summary>
        public static void ScaledSameLine(float offset)
            => ImGui.SameLine(offset * SpheneUI.Scale);

        /// <summary>Window content region width.</summary>
        public static float WindowContentWidth()
            => ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;

        /// <summary>Centers the next window on the main viewport.</summary>
        public static void CenterNextWindow(float width, float height, ImGuiCond cond = ImGuiCond.None)
        {
            var center = ImGui.GetMainViewport().GetCenter();
            ImGui.SetNextWindowPos(new Vector2(center.X - width / 2, center.Y - height / 2), cond);
        }

        /// <summary>Resizes the current window to a scaled width, auto-computed height.</summary>
        public static void SetScaledWindowSize(float width, bool centerWindow = true)
        {
            var newLineHeight = ImGui.GetCursorPosY();
            ImGui.NewLine();
            newLineHeight = ImGui.GetCursorPosY() - newLineHeight;
            var y = ImGui.GetCursorPos().Y + ImGui.GetWindowContentRegionMin().Y
                - newLineHeight * 2 - ImGui.GetStyle().ItemSpacing.Y;

            SetScaledWindowSize(width, y, centerWindow, scaledHeight: true);
        }

        /// <summary>Resizes the current window to scaled (or explicit scaled) dimensions.</summary>
        public static void SetScaledWindowSize(float width, float height, bool centerWindow = true,
            bool scaledHeight = false)
        {
            ImGui.SameLine();
            var x = width * SpheneUI.Scale;
            var y = scaledHeight ? height : height * SpheneUI.Scale;

            if (centerWindow)
            {
                CenterWindow(x, y);
            }

            ImGui.SetWindowSize(new Vector2(x, y));
        }

        private static void CenterWindow(float width, float height, ImGuiCond cond = ImGuiCond.None)
        {
            var center = ImGui.GetMainViewport().GetCenter();
            ImGui.SetWindowPos(new Vector2(center.X - width / 2, center.Y - height / 2), cond);
        }

        private sealed class NavRailState
        {
            public string Id = string.Empty;
            public Vector2 RailMin;
            public Vector2 RailMax;
            public Vector4 RailBg;
            public Vector2 ContentTop;
            public Vector2 Available;
            public float Width;
            public Vector2 WindowMin;
            public float WindowRight;
            public float WindowBottom;
            public bool Pattern;
            public float Transition;
        }

        private static readonly Stack<NavRailState> NavRailStack = new();

        // Rail+content hosts are fixed surfaces - their scroll range is incidental overflow.
        // BeginNavRail registers the host's rect each frame.EndScrollArea refuses to chain wheel into it.
        private static readonly List<(Vector4 Rect, int Frame)> _navRailHostRects = new();

        private static bool IsNavRailHost(Vector2 pos, Vector2 size)
        {
            var frame = ImGui.GetFrameCount();
            for (var i = _navRailHostRects.Count - 1; i >= 0; i--)
            {
                var (rect, registered) = _navRailHostRects[i];
                if (registered < frame - 1)
                {
                    _navRailHostRects.RemoveAt(i);
                    continue;
                }
                if (MathF.Abs(rect.X - pos.X) < 0.5f && MathF.Abs(rect.Y - pos.Y) < 0.5f
                    && MathF.Abs(rect.Z - size.X) < 0.5f && MathF.Abs(rect.W - size.Y) < 0.5f)
                {
                    return true;
                }
            }
            return false;
        }

        private static void RegisterNavRailHost(Vector2 pos, Vector2 size)
            => _navRailHostRects.Add((new Vector4(pos.X, pos.Y, size.X, size.Y), ImGui.GetFrameCount()));

        /// <summary>Rail width fitting every label at the current font - widest label plus padding and margin.</summary>
        private const float NavRailItemPadX = 10f;

        /// <summary>Nav item pill height · matches the header nav buttons. Density-aware.</summary>
        private static float NavRailItemHeight => Density.Current switch
        {
            DensityProfile.Compact => 26f,
            DensityProfile.Comfortable => 34f,
            _ => 30f,
        };

        /// <summary>Inner horizontal margin of a nav rail band (unscaled).</summary>
        public const float NavRailPadX = 10f;

        public static float NavRailWidth(IReadOnlyList<string> labels)
        {
            var style = ImGui.GetStyle();
            var maxText = 0f;
            foreach (var label in labels)
            {
                var size = ImGui.CalcTextSize(label);
                if (size.X > maxText)
                {
                    maxText = size.X;
                }
            }
            var padX = MathF.Max(NavRailItemPadX * SpheneUI.Scale, style.FramePadding.X * 0.65f);
            return maxText + padX * 2f + NavRailPadX * 2f * SpheneUI.Scale + 2f * SpheneUI.Scale;
        }

        /// <summary>NavRailWidth for icon items - widest glyph plus padding; icon rails show labels as tooltips.</summary>
        public static float NavRailWidth(IReadOnlyList<(FontAwesomeIcon Icon, string Label)> items)
        {
            var style = ImGui.GetStyle();
            var iconW = 0f;
            using (Icons.PushFont())
            {
                foreach (var (icon, _) in items)
                {
                    var w = ImGui.CalcTextSize(icon.ToIconString()).X;
                    if (w > iconW)
                    {
                        iconW = w;
                    }
                }
            }
            var padX = MathF.Max(NavRailItemPadX * SpheneUI.Scale, style.FramePadding.X * 0.65f);
            return iconW + padX * 2f + NavRailPadX * 2f * SpheneUI.Scale + 2f * SpheneUI.Scale;
        }

        /// <summary>Rail width for NavRailSegmentItem rows - square icon zone plus widest label.</summary>
        public static float NavRailSegmentedWidth(IReadOnlyList<(FontAwesomeIcon Icon, string Label)> items)
        {
            var scale = SpheneUI.Scale;
            var maxText = 0f;
            foreach (var (_, label) in items)
            {
                var w = ImGui.CalcTextSize(label).X;
                if (w > maxText)
                {
                    maxText = w;
                }
            }
            return NavRailPadX * 2f * scale
                + NavRailItemHeight * scale
                + NavRailItemPadX * scale
                + maxText
                + 14f * scale;
        }

        /// <summary>Scaled height of one <see cref="NavRailSegmentItem"/> row.</summary>
        public static float NavRailItemHeightPx => NavRailItemHeight * SpheneUI.Scale;

        /// <summary>Scaled vertical footprint of <see cref="NavRailDivider"/> · pad, line, pad.</summary>
        public static float NavRailDividerHeight => Density.Current switch
        {
            DensityProfile.Compact => 9f,
            DensityProfile.Comfortable => 13f,
            _ => 11.5f,
        } * SpheneUI.Scale;

        /// <summary>The solid color behind the nav rail - header bands should paint it so rail and header merge.</summary>
        public static Vector4 NavRailBandColor()
        {
            var theme = SpheneTheme.Current;
            var railBg = ColorUtils.LerpColor(theme.WindowBg, Vector4.One, 0.07f);
            return ColorUtils.WithAlpha(railBg, MathF.Min(1f, theme.WindowBg.W + 0.08f));
        }

        /// <summary>
        /// Opens a navigation rail holding NavRailItem entries; returns the rail width for BeginNavContent.
        /// embedded anchors to the current child window.
        /// </summary>
        public static float BeginNavRail(string id, float width, bool embedded = false,
            float topInset = 0f, bool backdropPattern = false, float transition = 0f,
            float bottomInset = 0f)
        {
            var windowPos = ImGui.GetWindowPos();
            var windowSize = ImGui.GetWindowSize();
            RegisterNavRailHost(windowPos, windowSize);
            // Fresh frame, fresh claim - a rail with no active item draws no stale indicator.
            if (!string.IsNullOrEmpty(id)
                && RailIndicators.TryGetValue(id, out var claimed))
            {
                claimed.Reported = false;
                claimed.ReportKey = null;
            }
            // Hard-reset residual scroll - a host carrying an offset would draw children shifted.
            ImGui.SetScrollY(0f);
            var contentTop = ImGui.GetCursorScreenPos();
            var available = ImGui.GetContentRegionAvail();
            var railMin = new Vector2(windowPos.X, windowPos.Y + (embedded ? 0f : Chrome.TitleBarHeight));
            var railMax = new Vector2(contentTop.X + width, windowPos.Y + windowSize.Y);
            var railBg = NavRailBandColor();
            var style = ImGui.GetStyle();
            var railRadius = embedded ? 0f : MathF.Max(0f, style.WindowRounding - MathF.Max(style.WindowBorderSize, 0f));
            var drawList = ImGui.GetWindowDrawList();
            ImGui.PushClipRect(windowPos, windowPos + windowSize, false);
            drawList.AddRectFilled(railMin, railMax, ColorUtils.ToU32(railBg),
                railRadius, embedded ? ImDrawFlags.None : ImDrawFlags.RoundCornersBottomLeft);
            drawList.AddLine(new Vector2(railMax.X - 0.5f, railMin.Y),
                new Vector2(railMax.X - 0.5f, railMax.Y),
                ColorUtils.ToU32(ColorUtils.WithAlpha(Vector4.One, 0.09f)));
            Fx.RailMotes(drawList, railMin, railMax);
            ImGui.PopClipRect();

            NavRailStack.Push(new NavRailState
            {
                Id = id,
                RailMin = railMin,
                RailMax = railMax,
                RailBg = railBg,
                ContentTop = contentTop,
                Available = available,
                Width = width,
                WindowMin = windowPos,
                WindowRight = windowPos.X + windowSize.X,
                WindowBottom = windowPos.Y + windowSize.Y,
                Pattern = backdropPattern,
                Transition = transition,
            });
            var railPad = NavRailPadX * SpheneUI.Scale;
            ImGui.SetCursorScreenPos(new Vector2(railMin.X + railPad, contentTop.Y));
            BeginScrollArea(id + "##nav", new Vector2(
                    MathF.Max(0f, railMax.X - railMin.X - railPad * 2f),
                    MathF.Max(0f, windowPos.Y + windowSize.Y - contentTop.Y - bottomInset)),
                contentPadding: new Vector2(0f, 8f), topInset: topInset);
            return width;
        }

        /// <summary>Closes the rail opened by BeginNavRail - ends the nav scroll area with rail-tinted fades.</summary>
        /// <summary>
        /// Per-rail sliding active indicator gliding toward the reported item;
        /// the tracked key separates navigation (glide) from the item physically moving (stay glued).
        /// </summary>
        private sealed class RailIndicator
        {
            public float Y;
            public float Target;
            public float PrevTarget;
            public Vector4 Accent;
            public string? TrackKey;
            public string? ReportKey;
            public double Born;
            public bool Reported;
        }

        private static readonly Dictionary<string, RailIndicator> RailIndicators = new(StringComparer.Ordinal);

        public static void EndNavRail(float? fadeMinY = null)
        {
            var state = NavRailStack.Count > 0 ? NavRailStack.Peek() : new NavRailState();
            // The indicator fades with the scroll-fade ramp so it never rides past the dissolve zone.
            var railScrollY = ImGui.GetScrollY();
            var railScrollMaxY = ImGui.GetScrollMaxY();
            EndScrollArea(fadeBaseColor: state.RailBg,
                fadeSpanX: new Vector2(state.RailMin.X, state.RailMax.X), fadeMinY: fadeMinY);

            if (!string.IsNullOrEmpty(state.Id)
                && RailIndicators.TryGetValue(state.Id, out var ind)
                && ind.Reported)
            {
                var dt = ImGui.GetIO().DeltaTime;
                var targetMoving = MathF.Abs(ind.Target - ind.PrevTarget) > 0.1f;
                ind.PrevTarget = ind.Target;
                var railSwapping = state.Transition is > 0.01f and < 0.99f;
                if (!string.Equals(ind.TrackKey, ind.ReportKey, StringComparison.Ordinal))
                {
                    if (ind.Y <= 0f)
                    {
                        ind.Y = ind.Target;
                    }
                    else if (!targetMoving && !railSwapping)
                    {
                        ind.Y += (ind.Target - ind.Y) * MathF.Min(1f, dt * 13f);
                        if (MathF.Abs(ind.Y - ind.Target) < 0.5f)
                        {
                            ind.Y = ind.Target;
                            ind.TrackKey = ind.ReportKey;
                        }
                    }
                }
                else
                {
                    // Same item, physically moved - glued to it, never a delayed chase.
                    ind.Y = ind.Target;
                }

                var scale = SpheneUI.Scale;
                var grow = Math.Clamp((float)((ImGui.GetTime() - ind.Born) / 0.18f), 0f, 1f);
                var y = ind.Y;
                var fadeH = Chrome.ScrollFadeHeight * scale;
                var fadeEdge = 1f;
                if (railScrollY > Chrome.ScrollFadeDeadZone && fadeH > 0f)
                {
                    var top = fadeMinY ?? state.ContentTop.Y;
                    fadeEdge = Math.Min(fadeEdge, Math.Clamp((y - top) / fadeH, 0f, 1f));
                }
                if (railScrollMaxY - railScrollY > Chrome.ScrollFadeDeadZone && fadeH > 0f)
                {
                    fadeEdge = Math.Min(fadeEdge,
                        Math.Clamp((state.RailMax.Y - y) / fadeH, 0f, 1f));
                }
                grow *= fadeEdge * fadeEdge * (3f - 2f * fadeEdge);
                var barH = NavRailItemHeight * scale * 0.55f * (0.65f + 0.35f * grow);
                var x = state.RailMin.X + NavRailPadX * scale * 0.45f;
                var dl = ImGui.GetWindowDrawList();
                // The bar sits in the rail's horizontal padding -
                // drawn after EndChild on the host list where the content clip would cut it. Clip to the host window explicitly.
                ImGui.PushClipRect(state.WindowMin, new Vector2(state.WindowRight, state.WindowBottom), false);
                dl.AddRectFilled(new Vector2(x - 2f * scale, y - barH * 0.5f - 2f * scale),
                    new Vector2(x + 4.5f * scale, y + barH * 0.5f + 2f * scale),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(ind.Accent, 0.16f * grow)), 3f * scale);
                dl.AddRectFilled(new Vector2(x, y - barH * 0.5f),
                    new Vector2(x + 2.5f * scale, y + barH * 0.5f),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(ind.Accent, 0.9f * grow)), 2f * scale);
                ImGui.PopClipRect();
            }
        }

        // Remembers per nested nav-content how it was opened so EndNavContent pairs correctly and re-stamps frame chrome.
        private sealed class NavContentState
        {
            public bool Scrollable;
            public bool ScrollHints;
            public Vector4? BaseColor;
            public bool HasHost;
            public bool Begun;
            public int Depth;
            public Vector2 HostMin;
            public Vector2 HostMax;
        }

        private static readonly Stack<NavContentState> NavContentStack = new();

        /// <summary>
        /// Moves the cursor right of the rail and begins the content scroll area. scrollable=false for self-scrolling content;
        /// fixedContent draws fixed chrome above the child and returns its height.
        /// </summary>
        public static bool BeginNavContent(string id, bool scrollable = true, bool padded = true,
            float contentInset = -1f, Func<Vector2, float>? fixedContent = null,
            bool scrollHints = true)
        {
            var hadRail = NavRailStack.Count > 0;
            var state = hadRail ? NavRailStack.Pop() : new NavRailState();
            var contentMin = state.ContentTop + new Vector2(state.Width, 0f);
            var size = new Vector2(
                MathF.Max(0f, state.WindowRight - contentMin.X),
                MathF.Max(0f, state.WindowBottom - contentMin.Y));
            var parentMax = new Vector2(state.WindowRight, state.WindowBottom);
            var bgTop = Chrome.WindowSurfaceColorAt(state.WindowMin, parentMax, contentMin.Y);
            var bgBottom = Chrome.WindowSurfaceColorAt(state.WindowMin, parentMax,
                contentMin.Y + size.Y);
            var baseColor = Vector4.Lerp(bgTop, bgBottom, 0.5f);
            baseColor.W = 1f;
            bgTop.W = 1f;
            bgBottom.W = 1f;
            // Corners shared with the window silhouette keep the frame arc.
            var style = ImGui.GetStyle();
            var cornerR = MathF.Max(0f, style.WindowRounding);
            var topRightR = contentMin.Y <= state.WindowMin.Y + 0.5f ? cornerR : 0f;
            var bottomRightR = contentMin.Y + size.Y >= parentMax.Y - 0.5f ? cornerR : 0f;
            ImGui.PushClipRect(state.WindowMin, parentMax, false);
            Chrome.VerticalFade(ImGui.GetWindowDrawList(), contentMin, contentMin + size,
                bgTop, bgBottom, 0f, topRightR, 0f, bottomRightR);
            if (state.Pattern)
            {
                Fx.Constellation(ImGui.GetWindowDrawList(), contentMin, contentMin + size);
            }
            ImGui.PopClipRect();
            // Fixed page chrome drawn as parent-window widgets at contentMin -
            // never scrolls. The scroll child's bound is mirrored here.
            var fixedH = 0f;
            if (fixedContent != null)
            {
                var insetX = padded
                    ? Spacing.PagePadding.Scaled
                    : (contentInset < 0f ? ScrollAreaContentInset * SpheneUI.Scale : contentInset);
                var insetRight = padded
                    ? insetX
                    : insetX + 1f * SpheneUI.Scale;
                ContentBounds.Push(new Vector2(contentMin.X + insetX,
                    contentMin.X + size.X - insetRight));
                try
                {
                    fixedH = MathF.Max(0f, fixedContent(contentMin));
                }
                finally
                {
                    ContentBounds.Pop();
                }
                // The fixed zone never consumes the body - the child keeps a usable minimum height.
                fixedH = MathF.Min(fixedH,
                    MathF.Max(0f, size.Y - 48f * SpheneUI.Scale));
            }
            var navContent = new NavContentState
            {
                Scrollable = scrollable,
                ScrollHints = scrollHints,
                BaseColor = baseColor,
                HasHost = hadRail,
                Depth = ScrollAreaStack.Count + (HasNonScrollableNavContentAncestor() ? 1 : 0),
                HostMin = state.WindowMin,
                HostMax = parentMax,
            };
            NavContentStack.Push(navContent);
            ImGui.SetCursorScreenPos(contentMin + new Vector2(0f, fixedH));
            var bodySize = size - new Vector2(0f, fixedH);
            if (scrollable)
            {
                if (padded)
                {
                    return BeginScrollArea(id + "##content", bodySize,
                        windowFlags: ImGuiWindowFlags.NoBackground,
                        contentPadding: new Vector2(Spacing.PagePadding.Value));
                }
                return BeginScrollArea(id + "##content", bodySize,
                    windowFlags: ImGuiWindowFlags.NoBackground, noPadding: true,
                    contentInset: contentInset);
            }
            // Non-scrollable nav content offers the same geometry:
            // padded applies the PagePadding inset, unpadded stays edge-to-edge.NoScrollbar avoids a permanent bar from trailing
            // item spacing.
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding,
                padded ? new Vector2(Spacing.PagePadding.Value * SpheneUI.Scale) : Vector2.Zero);
            var contentBegun = ImGui.BeginChild(id + "##content", bodySize, false,
                ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar
                | ImGuiWindowFlags.NoScrollWithMouse
                | (padded ? ImGuiWindowFlags.AlwaysUseWindowPadding : ImGuiWindowFlags.None));
            ImGui.PopStyleVar();
            navContent.Begun = contentBegun;
            return contentBegun;
        }

        /// <summary>Ends the content area opened by <see cref="BeginNavContent"/>.</summary>
        public static void EndNavContent()
        {
            var state = NavContentStack.Count > 0 ? NavContentStack.Pop() : null;
            if (state?.Scrollable ?? true)
            {
                EndScrollArea(fadeBaseColor: state?.BaseColor,
                    scrollHints: state?.ScrollHints ?? true);
                return;
            }
            var childMin = ImGui.GetWindowPos();
            var childMax = childMin + ImGui.GetWindowSize();
            ImGui.EndChild();
            var isTopLevel = NavContentStack.Count == 0 && state.Depth == 0;
            if (state is not { Begun: true, HasHost: true } || !isTopLevel)
            {
                return;
            }
            // The fixed child never passes EndScrollArea where pages get their frame chrome -
            // re-stamp border + resize grip through the same sibling overlay.
            var styleVars = ImGui.GetStyle();
            var cornerReach = MathF.Max(styleVars.WindowBorderSize,
                    MathF.Max(styleVars.WindowPadding.X, styleVars.WindowPadding.Y))
                + 4f * SpheneUI.Scale;
            var ownsCorner = state.HostMax.X - childMax.X <= cornerReach
                && state.HostMax.Y - childMax.Y <= cornerReach;
            var resumeCursor = ImGui.GetCursorScreenPos();
            ImGui.SetCursorScreenPos(childMin);
            ImGui.BeginChild("##navcontent-chrome", childMax - childMin, false,
                ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoInputs
                | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
                | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoSavedSettings);
            Chrome.RedrawWindowBorder(childMin, childMax, state.HostMin, state.HostMax, cornerReach);
            if (ownsCorner)
            {
                Chrome.GripCorner(state.HostMax, false, 0f, out _, out _);
            }
            ImGui.EndChild();
            ImGui.SetCursorScreenPos(resumeCursor);
        }

        /// <summary>
        /// Navigation item inside a rail - full-width pill; active fills with accent + left bar + top sheen,
        /// inactive tints on hover. special paints the label accent.
        /// </summary>
        public static bool NavRailItem(string label, bool active, Vector4 accent, bool special = false,
            FontAwesomeIcon? icon = null)
        {
            if (icon.HasValue)
            {
                return NavRailIconItem(label, icon.Value, active, accent);
            }
            var scale = SpheneUI.Scale;
            var style = ImGui.GetStyle();
            var padX = MathF.Max(NavRailItemPadX * scale, style.FramePadding.X * 0.65f);
            var buttonSize = new Vector2(-1f, NavRailItemHeight * scale);
            using var buttonPadding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding,
                new Vector2(padX, style.FramePadding.Y));
            using var buttonStyle = Controls.PushButtonStyle();
            var pushedColors = 0;
            if (active)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, accent);
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ColorUtils.LerpColor(accent, Vector4.One, 0.15f));
                ImGui.PushStyleColor(ImGuiCol.Text, ColorUtils.ContrastTextColor(accent));
                pushedColors += 3;
            }
            else
            {
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ColorUtils.WithAlpha(accent, 0.22f));
                ImGui.PushStyleColor(ImGuiCol.ButtonActive, ColorUtils.WithAlpha(accent, 0.32f));
                pushedColors += 2;
                if (special)
                {
                    ImGui.PushStyleColor(ImGuiCol.Text, accent);
                    pushedColors++;
                }
            }
            var clicked = ImGui.Button(label, buttonSize);
            if (active)
            {
                var itemMin = ImGui.GetItemRectMin();
                var itemMax = ImGui.GetItemRectMax();
                var drawList = ImGui.GetWindowDrawList();
                var sheenTop = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0.13f));
                var sheenBottom = ImGui.ColorConvertFloat4ToU32(new Vector4(1f, 1f, 1f, 0f));
                drawList.AddRectFilledMultiColor(itemMin, itemMax,
                    sheenTop, sheenTop, sheenBottom, sheenBottom);
                var accentEdge = ColorUtils.LerpColor(accent, Vector4.One, 0.35f);
                var edgeCol = ImGui.ColorConvertFloat4ToU32(accentEdge);
                var fadeCol = ImGui.ColorConvertFloat4ToU32(ColorUtils.WithAlpha(accentEdge, 0f));
                var buttonRadius = Metrics.ButtonRadius;
                var fadeWidth = (itemMax.X - itemMin.X) * 0.35f;
                drawList.AddRectFilled(itemMin, new Vector2(itemMin.X + buttonRadius, itemMax.Y),
                    edgeCol, buttonRadius, ImDrawFlags.RoundCornersLeft);
                drawList.AddRectFilledMultiColor(
                    new Vector2(itemMin.X + buttonRadius, itemMin.Y),
                    new Vector2(itemMin.X + buttonRadius + fadeWidth, itemMax.Y),
                    edgeCol, fadeCol, fadeCol, edgeCol);
            }
            if (pushedColors > 0)
            {
                ImGui.PopStyleColor(pushedColors);
            }
            return clicked;
        }

        /// <summary>Square icon button for icon-mode rails - gray idle, accent on hover, solid accent when active; label as tooltip.</summary>
        private static bool NavRailIconItem(string label, FontAwesomeIcon icon, bool active, Vector4 accent)
        {
            var availW = ImGui.GetContentRegionAvail().X;
            ImGui.PushID(label);
            var clicked = ImGui.InvisibleButton("##navrail-icon", new Vector2(availW, availW));
            var hovered = ImGui.IsItemHovered();
            var held = ImGui.IsItemActive();
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            ImGui.PopID();
            Lint.CheckBounds(label);

            var drawList = ImGui.GetWindowDrawList();
            var fill = active ? ColorUtils.WithAlpha(accent, 0.92f)
                : held ? ColorUtils.WithAlpha(accent, 0.34f)
                : hovered ? ColorUtils.WithAlpha(accent, 0.24f)
                : ColorUtils.WithAlpha(Vector4.One, 0.08f);
            drawList.AddRectFilled(min, max, ColorUtils.ToU32(fill), Metrics.ButtonRadius);

            var glyphColor = active ? ColorUtils.ContrastTextColor(accent)
                : hovered ? ColorUtils.LerpColor(accent, Vector4.One, 0.3f)
                : ColorUtils.LerpColor(accent, Vector4.One, 0.1f);
            using (Icons.PushFont())
            {
                var glyph = icon.ToIconString();
                var glyphSize = ImGui.CalcTextSize(glyph);
                drawList.AddText(min + (max - min - glyphSize) * 0.5f,
                    ColorUtils.ToU32(glyphColor), glyph);
            }
            SpheneUI.AttachTooltip(label);
            return clicked;
        }

        /// <summary>
        /// Segmented nav item - square icon zone left, seam, label right; zone carries the accent.
        /// special tints the idle label (e.g. Supporter). Size the rail with NavRailSegmentedWidth.
        /// </summary>
        /// <summary>Per-item engagement blend driving the nav item transition, keyed by label.</summary>
        private static readonly Dictionary<string, float> NavItemBlend = new(StringComparer.Ordinal);

        public static bool NavRailSegmentItem(string label, FontAwesomeIcon icon, bool active, Vector4 accent,
            bool special = false, string? helpId = null, Action? helpDrawer = null)
        {
            var scale = SpheneUI.Scale;
            var radius = Metrics.ButtonRadius;
            ImGui.PushID(label);
            var clicked = ImGui.InvisibleButton("##navrail-seg",
                new Vector2(-1f, NavRailItemHeight * scale));
            var hovered = ImGui.IsItemHovered();
            var held = ImGui.IsItemActive();
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            ImGui.PopID();
            Lint.CheckBounds(label);

            var target = active ? 1f : held ? 0.62f : hovered ? 0.45f : 0f;
            var blend = NavItemBlend.GetValueOrDefault(label);
            blend += (target - blend) * MathF.Min(1f, ImGui.GetIO().DeltaTime * 12f);
            if (MathF.Abs(blend - target) < 0.005f) blend = target;
            NavItemBlend[label] = blend;

            if (active && NavRailStack.Count > 0)
            {
                NavRailReportActive(NavRailStack.Peek().Id, label, (min.Y + max.Y) * 0.5f, accent);
            }

            var drawList = ImGui.GetWindowDrawList();
            var zoneW = NavRailItemHeight * scale;
            var zoneMax = new Vector2(min.X + zoneW, max.Y);

            var activeT = Math.Clamp((blend - 0.85f) / 0.15f, 0f, 1f);
            if (activeT > 0f)
            {
                var (gDeep, gHi) = Colors.AccentRamp(accent);
                gDeep.W = (0.40f + 0.50f * activeT) * ImGui.GetStyle().Alpha;
                gHi.W = (0.40f + 0.50f * activeT) * ImGui.GetStyle().Alpha;
                Fx.AmbientGlow(drawList, min, max, radius, accent, 0.55f * activeT);
                Chrome.RoundedHorizontalGradient(drawList, min, max, radius, gDeep, gHi);
            }
            else
            {
                var pillTint = ColorUtils.LerpColor(Vector4.One, accent, MathF.Min(1f, blend * 2f));
                var pillFill = ColorUtils.WithAlpha(pillTint, 0.045f + 0.115f * blend);
                drawList.AddRectFilled(min, max, ColorUtils.ToU32(pillFill), radius);
            }

            var zoneFill = blend > 0.85f
                ? ColorUtils.WithAlpha(accent, 0.08f + 0.84f * blend)
                : ColorUtils.WithAlpha(
                    ColorUtils.LerpColor(Vector4.One, accent, MathF.Min(1f, blend * 2.4f)),
                    0.08f + 0.26f * blend);
            drawList.AddRectFilled(min, zoneMax, ColorUtils.ToU32(zoneFill),
                radius, ImDrawFlags.RoundCornersLeft);

            var seamColor = blend > 0.85f
                ? ColorUtils.WithAlpha(ColorUtils.LerpColor(accent, Vector4.One, 0.5f), 0.55f)
                : ColorUtils.WithAlpha(Vector4.One, 0.09f + 0.2f * blend);
            var seamInset = 6f * scale;
            drawList.AddLine(new Vector2(zoneMax.X - 0.5f, min.Y + seamInset),
                new Vector2(zoneMax.X - 0.5f, max.Y - seamInset), ColorUtils.ToU32(seamColor));

            var glyphColor = blend > 0.85f ? ColorUtils.ContrastTextColor(accent)
                : ColorUtils.LerpColor(accent, Vector4.One, 0.1f + 0.2f * blend);
            using (Icons.PushFont())
            {
                var glyph = icon.ToIconString();
                var glyphSize = ImGui.CalcTextSize(glyph);
                drawList.AddText(new Vector2(min.X + (zoneW - glyphSize.X) * 0.5f,
                    min.Y + (max.Y - min.Y - glyphSize.Y) * 0.5f),
                    ColorUtils.ToU32(glyphColor), glyph);
            }

            var textPadX = NavRailItemPadX * scale;
            var textX = zoneMax.X + textPadX;
            var labelSize = ImGui.CalcTextSize(label);
            var textColor = activeT > 0f
                ? ColorUtils.ToU32(ColorUtils.LerpColor(
                    ColorUtils.LerpColor(accent, Vector4.One, 0.25f),
                    ColorUtils.ContrastTextColor(accent), activeT))
                : special ? ColorUtils.ToU32(accent) : ImGui.GetColorU32(ImGuiCol.Text);
            ImGui.PushClipRect(new Vector2(textX, min.Y),
                new Vector2(max.X - textPadX * 0.5f, max.Y), true);
            drawList.AddText(new Vector2(textX,
                    min.Y + (max.Y - min.Y - labelSize.Y) * 0.5f), textColor, label);
            ImGui.PopClipRect();
            var helpConsumed = helpId != null
                && NavHelpDock(min, max, hovered, helpId, drawList, helpDrawer);
            return clicked && !helpConsumed;
        }

        /// <summary>Fixed first rail row morphing between two identities in place - glyph decay + materialize, label crossfade; never scrolls.</summary>
        public static bool NavRailTopSlotItem(string labelA, FontAwesomeIcon iconA, bool activeA,
            string labelB, FontAwesomeIcon iconB, bool activeB, float morph, Vector4 accent,
            string? helpId = null, Action? helpDrawer = null)
        {
            var scale = SpheneUI.Scale;
            var radius = Metrics.ButtonRadius;
            var clicked = ImGui.InvisibleButton("##navrail-top", new Vector2(-1f, NavRailItemHeight * scale));
            var hovered = ImGui.IsItemHovered();
            var held = ImGui.IsItemActive();
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            Lint.CheckBounds("navrail-top");

            var active = morph < 0.5f ? activeA : activeB;
            var target = active ? 1f : held ? 0.62f : hovered ? 0.45f : 0f;
            var blend = NavItemBlend.GetValueOrDefault("rail-top-slot");
            blend += (target - blend) * MathF.Min(1f, ImGui.GetIO().DeltaTime * 12f);
            if (MathF.Abs(blend - target) < 0.005f) blend = target;
            NavItemBlend["rail-top-slot"] = blend;

            var drawList = ImGui.GetWindowDrawList();
            var zoneW = NavRailItemHeight * scale;
            var zoneMax = new Vector2(min.X + zoneW, max.Y);
            var charge = MathF.Sin(morph * MathF.PI);

            var activeT = Math.Clamp((blend - 0.85f) / 0.15f, 0f, 1f);
            if (activeT > 0f)
            {
                var (gDeep, gHi) = Colors.AccentRamp(accent);
                gDeep.W = (0.40f + 0.50f * activeT) * ImGui.GetStyle().Alpha;
                gHi.W = (0.40f + 0.50f * activeT) * ImGui.GetStyle().Alpha;
                Fx.AmbientGlow(drawList, min, max, radius, accent, 0.55f * activeT);
                Chrome.RoundedHorizontalGradient(drawList, min, max, radius, gDeep, gHi);
            }
            else
            {
                var pillTint = ColorUtils.LerpColor(Vector4.One, accent, MathF.Min(1f, blend * 2f));
                var pillFill = ColorUtils.WithAlpha(pillTint, 0.045f + 0.115f * blend + 0.05f * charge);
                drawList.AddRectFilled(min, max, ColorUtils.ToU32(pillFill), radius);
            }

            var zoneFill = blend > 0.85f
                ? ColorUtils.WithAlpha(accent, 0.08f + 0.84f * blend)
                : ColorUtils.WithAlpha(
                    ColorUtils.LerpColor(Vector4.One, accent, MathF.Min(1f, blend * 2.4f)),
                    0.08f + 0.26f * blend);
            drawList.AddRectFilled(min, zoneMax, ColorUtils.ToU32(zoneFill),
                radius, ImDrawFlags.RoundCornersLeft);

            var seamColor = blend > 0.85f
                ? ColorUtils.WithAlpha(ColorUtils.LerpColor(accent, Vector4.One, 0.5f), 0.55f)
                : ColorUtils.WithAlpha(Vector4.One, 0.09f + 0.2f * blend);
            var seamInset = 6f * scale;
            drawList.AddLine(new Vector2(zoneMax.X - 0.5f, min.Y + seamInset),
                new Vector2(zoneMax.X - 0.5f, max.Y - seamInset), ColorUtils.ToU32(seamColor));

            var sweepX = min.X + zoneW * morph;
            var glyphColor = blend > 0.85f
                ? ColorUtils.ContrastTextColor(accent)
                : ColorUtils.LerpColor(accent, Vector4.One, 0.1f + 0.2f * blend);
            using (Icons.PushFont())
            {
                var glyphA = iconA.ToIconString();
                var glyphB = iconB.ToIconString();
                var glyphSizeA = ImGui.CalcTextSize(glyphA);
                var glyphSizeB = ImGui.CalcTextSize(glyphB);
                var posA = new Vector2(min.X + (zoneW - glyphSizeA.X) * 0.5f,
                    min.Y + (max.Y - min.Y - glyphSizeA.Y) * 0.5f);
                var posB = new Vector2(min.X + (zoneW - glyphSizeB.X) * 0.5f,
                    min.Y + (max.Y - min.Y - glyphSizeB.Y) * 0.5f);
                if (morph < 0.999f)
                {
                    drawList.PushClipRect(new Vector2(sweepX, min.Y), zoneMax, true);
                    // Ghost fragments - the memory shedding data as it decays.
                    var ghost = ColorUtils.WithAlpha(accent, 0.5f * charge);
                    drawList.AddText(posA + new Vector2(morph * 2f * scale, -morph * 2f * scale),
                        ColorUtils.ToU32(ghost), glyphA);
                    drawList.AddText(posA + new Vector2(-morph * 1.5f * scale, morph * 1.5f * scale),
                        ColorUtils.ToU32(ColorUtils.WithAlpha(accent, 0.3f * charge)), glyphA);
                    drawList.AddText(posA, ColorUtils.ToU32(
                        ColorUtils.WithAlpha(glyphColor, glyphColor.W * (1f - morph))), glyphA);
                    drawList.PopClipRect();
                }
                if (morph > 0.001f)
                {
                    drawList.PushClipRect(min, new Vector2(sweepX, max.Y), true);
                    drawList.AddCircleFilled(
                        new Vector2(min.X + zoneW * 0.5f, (min.Y + max.Y) * 0.5f),
                        zoneW * 0.32f, ColorUtils.ToU32(ColorUtils.WithAlpha(accent, 0.3f * charge)));
                    drawList.AddText(posB, ColorUtils.ToU32(
                        ColorUtils.WithAlpha(glyphColor, glyphColor.W * morph)), glyphB);
                    drawList.PopClipRect();
                }
            }
            if (morph is > 0.001f and < 0.999f)
            {
                var lineMin = new Vector2(sweepX - 0.75f, min.Y + 4f * scale);
                var lineMax = new Vector2(sweepX + 0.75f, max.Y - 4f * scale);
                drawList.AddRectFilled(new Vector2(sweepX - 3f * scale, lineMin.Y),
                    new Vector2(sweepX + 3f * scale, lineMax.Y),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(accent, 0.35f * charge)));
                drawList.AddRectFilled(lineMin, lineMax, ColorUtils.ToU32(
                    ColorUtils.WithAlpha(ColorUtils.LerpColor(accent, Vector4.One, 0.5f), charge)));
            }

            var textPadX = NavRailItemPadX * scale;
            var textX = zoneMax.X + textPadX;
            var textColor = activeT > 0f
                ? ColorUtils.LerpColor(
                    ColorUtils.LerpColor(accent, Vector4.One, 0.25f),
                    ColorUtils.ContrastTextColor(accent), activeT)
                : ImGui.GetStyle().Colors[(int)ImGuiCol.Text];
            var textY = min.Y + (max.Y - min.Y - ImGui.GetTextLineHeight()) * 0.5f;
            var drift = 5f * scale;
            drawList.PushClipRect(new Vector2(textX, min.Y),
                new Vector2(max.X - textPadX * 0.5f, max.Y), true);
            if (morph < 0.999f)
            {
                drawList.AddText(new Vector2(textX - drift * morph, textY),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(textColor, textColor.W * (1f - morph))), labelA);
            }
            if (morph > 0.001f)
            {
                drawList.AddText(new Vector2(textX + drift * (1f - morph), textY),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(textColor, textColor.W * morph)), labelB);
            }
            drawList.PopClipRect();
            // The "?" dock belongs to the A identity - in "Back to Hub" state the slot is a back button.
            var helpConsumed = helpId != null && morph < 0.5f
                && NavHelpDock(min, max, hovered, helpId, drawList, helpDrawer);
            return clicked && !helpConsumed;
        }

        /// <summary>Feeds the rail's sliding indicator from outside the scroll child - used by fixed overlay items like NavRailTopSlotItem.</summary>
        public static void NavRailReportActive(string railId, string key, float centerY, Vector4 accent)
        {
            if (!RailIndicators.TryGetValue(railId, out var ind))
            {
                ind = new RailIndicator { Born = ImGui.GetTime() };
                RailIndicators[railId] = ind;
            }
            if (!ind.Reported
                || !string.Equals(ind.ReportKey, ind.TrackKey, StringComparison.Ordinal))
            {
                ind.ReportKey = key;
                ind.Target = centerY;
                ind.Accent = accent;
            }
            ind.Reported = true;
        }

        /// <summary>Uppercase centered category label inside a nav rail.</summary>
        public static void NavRailCategory(string label, Vector4 accent)
        {
            ImGuiHelpers.ScaledDummy(0, 5);
            var text = label.ToUpperInvariant();
            var availWidth = ImGui.GetContentRegionAvail().X;
            var textWidth = ImGui.CalcTextSize(text).X;
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (availWidth - textWidth) * 0.5f));
            Text.Colored(text, accent);
            ImGuiHelpers.ScaledDummy(0, 3);
        }

        /// <summary>Thin divider inside a nav rail blending two accent colors.</summary>
        public static void NavRailDivider(Vector4 from, Vector4 to)
        {
            ImGuiHelpers.ScaledDummy(0, 5);
            var drawList = ImGui.GetWindowDrawList();
            var pos = ImGui.GetCursorScreenPos();
            var lineHeight = MathF.Max(1f, 1.5f * SpheneUI.Scale);
            var span = pos.X + ImGui.GetContentRegionAvail().X;
            var fromCol = ImGui.ColorConvertFloat4ToU32(ColorUtils.WithAlpha(from, 0.4f));
            var toCol = ImGui.ColorConvertFloat4ToU32(ColorUtils.WithAlpha(to, 0.4f));
            drawList.AddRectFilledMultiColor(new Vector2(pos.X, pos.Y),
                new Vector2(span, pos.Y + lineHeight), fromCol, toCol, toCol, fromCol);
            ImGuiHelpers.ScaledDummy(0, 5);
        }

        /// <summary>
        /// Category label cooperating with the pinned band -
        /// with pinnedCategories its center is recorded and it draws in-flow or reserves its slot once covered.
        /// </summary>
        public static void NavRailCategoryLabel(string label, Vector4 accent,
            List<(string Label, float CenterY, Vector4 Accent)>? pinnedCategories, float pinnedCenterY)
        {
            // The banded first label carries no top spacer - the pinned band's padding already covers that gap.
            if (pinnedCategories == null || pinnedCategories.Count > 0)
            {
                VerticalSpace(Spacing.X4);
            }
            var text = label.ToUpperInvariant();
            var drawnInBand = false;
            if (pinnedCategories != null)
            {
                var labelTop = ImGui.GetCursorScreenPos().Y;
                var labelCenter = labelTop + ImGui.GetTextLineHeight() * 0.5f;
                pinnedCategories.Add((text, labelCenter, accent));
                // The band owns the first label plus every label whose center reached the pin. An approaching label draws in-flow so the
                // band rides on its top edge.
                drawnInBand = pinnedCategories.Count == 1 || labelCenter <= pinnedCenterY;
            }
            if (drawnInBand)
            {
                ImGui.Dummy(new Vector2(1f, ImGui.GetTextLineHeight()));
            }
            else
            {
                var availWidth = ImGui.GetContentRegionAvail().X;
                var textWidth = ImGui.CalcTextSize(text).X;
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (availWidth - textWidth) * 0.5f));
                Text.Colored(text, accent);
            }
            VerticalSpace(Spacing.X4);
        }
    }

    /// <summary>RAII scope returned by <see cref="Layout.BeginPane"/>.</summary>
    public sealed class PaneScope : IDisposable
    {
        internal PaneScope(bool success)
        {
            Success = success;
        }

        /// <summary>Whether the inner child accepted content this frame.</summary>
        public bool Success { get; }

        public static implicit operator bool(PaneScope scope) => scope.Success;

        public void Dispose() => Layout.EndScrollArea();
    }

    /// <summary>RAII scope returned by <see cref="Layout.BeginCardColumns"/>.</summary>
    public sealed class CardColumnsScope : IDisposable
    {
        internal CardColumnsScope(bool success)
        {
            Success = success;
        }

        /// <summary>Whether the underlying ImGui table was successfully begun.</summary>
        public bool Success { get; }

        public static implicit operator bool(CardColumnsScope scope) => scope.Success;

        public void Dispose()
        {
            if (Success)
            {
                ImGui.EndTable();
            }
            ImGui.PopStyleVar();
        }
    }
}
