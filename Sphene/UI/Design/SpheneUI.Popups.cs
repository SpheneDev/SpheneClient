using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace Sphene.UI.Design;

public static partial class SpheneUI
{
    /// <summary>
    /// Styled popup helpers -
    /// ImGui popups wrapped in the design-system popup theme so rounding/border/padding apply to the popup frame itself.
    /// </summary>
    public static class Popups
    {
        /// <summary>Flags shared by styled popup windows (fixed size, no scroll chrome).</summary>
        public static readonly ImGuiWindowFlags WindowFlags = ImGuiWindowFlags.NoResize |
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;

        private static readonly Stack<IDisposable> _styledPopupThemeStack = new();

        /// <summary>
        /// BeginPopup wrapped in the design-system popup theme - pushed before the window is created so the frame is styled.
        /// Pair with EndStyled.
        /// </summary>
        public static bool BeginStyled(string id)
        {
            var themeScope = Theme.ContextMenuScope();
            if (!ImGui.BeginPopup(id))
            {
                themeScope.Dispose();
                return false;
            }
            _styledPopupThemeStack.Push(themeScope);
            ContentBounds.PushNoneSentinel();
            return true;
        }

        /// <summary>Ends a popup opened via <see cref="BeginStyled"/>.</summary>
        public static void EndStyled()
        {
            ImGui.EndPopup();
            ContentBounds.Pop();
            if (_styledPopupThemeStack.Count > 0)
            {
                _styledPopupThemeStack.Pop().Dispose();
            }
        }

        /// <summary>BeginPopupModal wrapped in the design-system popup theme. Pair with EndStyled.</summary>
        public static bool BeginModalStyled(string label, ref bool open,
            ImGuiWindowFlags flags = default)
        {
            var themeScope = Theme.ContextMenuScope();
            if (!ImGui.BeginPopupModal(label, ref open,
                    flags == default ? WindowFlags : flags))
            {
                themeScope.Dispose();
                return false;
            }
            _styledPopupThemeStack.Push(themeScope);
            ContentBounds.PushNoneSentinel();
            return true;
        }

        /// <summary>BeginModalStyled for modals without a close button (e.g. progress dialogs).</summary>
        public static bool BeginModalStyled(string label,
            ImGuiWindowFlags flags = default)
        {
            var themeScope = Theme.ContextMenuScope();
            if (!ImGui.BeginPopupModal(label, flags == default ? WindowFlags : flags))
            {
                themeScope.Dispose();
                return false;
            }
            _styledPopupThemeStack.Push(themeScope);
            ContentBounds.PushNoneSentinel();
            return true;
        }

        /// <summary>BeginPopupContextItem wrapped in the design-system popup theme. Pair with EndStyled.</summary>
        public static bool BeginContextStyled(string? id = null,
            ImGuiPopupFlags flags = ImGuiPopupFlags.MouseButtonRight)
        {
            var themeScope = Theme.ContextMenuScope();
            if (!ImGui.BeginPopupContextItem(id, flags))
            {
                themeScope.Dispose();
                return false;
            }
            _styledPopupThemeStack.Push(themeScope);
            ContentBounds.PushNoneSentinel();
            return true;
        }

        private sealed class DropdownState
        {
            public bool Open;
            public float T;
            public Vector2 AnchorMin;
            public Vector2 AnchorMax;
            public float WinMinY;
            public float ContentH;
        }

        private static readonly Dictionary<string, DropdownState> _dropdowns = new(StringComparer.Ordinal);
        private static string? _activeDropdown;
        private static int _dropdownDepth;

        /// <summary>True while executing inside a <see cref="BeginDropdown"/> scope.</summary>
        public static bool InsideDropdown => _dropdownDepth > 0;

        /// <summary>
        /// Toggles the anchored dropdown id and captures the anchor rect from the last submitted item -
        /// call from the trigger button's click handler.
        /// </summary>
        public static void ToggleDropdown(string id)
        {
            if (!_dropdowns.TryGetValue(id, out var st))
            {
                st = new DropdownState();
                _dropdowns[id] = st;
            }
            st.Open = !st.Open;
            st.AnchorMin = ImGui.GetItemRectMin();
            st.AnchorMax = ImGui.GetItemRectMax();
        }

        /// <summary>
        /// Anchored dropdown growing out of its trigger - eases to contentSize,
        /// trigger repaints as a flat-bottomed tab so both read as one shape. Pair with EndDropdown.
        /// </summary>
        public static bool BeginDropdown(string id, Vector2 contentSize,
            FontAwesomeIcon icon = FontAwesomeIcon.None, string? label = null)
        {
            if (!_dropdowns.TryGetValue(id, out var st))
            {
                return false;
            }
            var dt = ImGui.GetIO().DeltaTime;
            st.T = Math.Clamp(st.T + (st.Open ? dt : -dt) * 7f, 0f, 1f);
            var eased = st.T * st.T * (3f - 2f * st.T);
            if (eased <= 0.004f && !st.Open)
            {
                _dropdowns.Remove(id);
                _flyouts.Clear();
                return false;
            }

            var btnSize = st.AnchorMax - st.AnchorMin;
            // Height adapts to last frame's measured content so the menu never reserves dead space.
            var targetH = st.ContentH > 0f ? MathF.Min(contentSize.Y, st.ContentH) : contentSize.Y;
            var size = Vector2.Lerp(new Vector2(btnSize.X, 3f * Scale),
                new Vector2(contentSize.X, targetH), eased);
            var pos = new Vector2(st.AnchorMax.X - size.X, st.AnchorMax.Y - 1f);
            var disp = ImGui.GetIO().DisplaySize;
            if (pos.X < 4f) pos.X = 4f;
            if (pos.Y + size.Y > disp.Y - 4f)
            {
                pos.Y = Math.Max(4f, st.AnchorMin.Y - size.Y + 1f);
            }
            ImGui.SetNextWindowPos(pos);
            ImGui.SetNextWindowSize(size);
            // The focus pin must yield while an inner popup/flyout is open, else it pulls the menu in front of its own popup.
            if (st.Open && !ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId)
                && !AnyFlyoutOpen)
            {
                ImGui.SetNextWindowFocus();
            }
            ImGui.PushStyleColor(ImGuiCol.WindowBg,
                ColorUtils.ToU32(ColorUtils.WithAlpha(Colors.Surface, 1f)));
            // The window's own border stays invisible - the merged button+menu outline is drawn manually.
            ImGui.PushStyleColor(ImGuiCol.Border, 0u);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 10f) * Scale);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 10f * Scale);
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, Math.Clamp(eased * 1.35f, 0f, 1f));
            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize
                | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings
                | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoDocking
                | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.Popup;
            var visible = ImGui.Begin($"##dropdown_{id}", flags);
            var wMin = ImGui.GetWindowPos();
            var wMax = wMin + ImGui.GetWindowSize();
            st.WinMinY = wMin.Y;
            _activeDropdown = id;
            var drawList = ImGui.GetWindowDrawList();
            DrawDropdownTab(drawList, st, wMin, wMax, eased, icon, label);
            var io = ImGui.GetIO();
            var m = io.MousePos;
            var inWindow = m.X >= wMin.X && m.X <= wMax.X && m.Y >= wMin.Y && m.Y <= wMax.Y;
            var anyPopup = ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId)
                || AnyFlyoutOpen;
            if (st.Open && !inWindow && !anyPopup
                && (ImGui.IsMouseClicked(ImGuiMouseButton.Left)
                    || ImGui.IsMouseClicked(ImGuiMouseButton.Right)))
            {
                st.Open = false;
            }
            if (st.Open && ImGui.IsKeyPressed(ImGuiKey.Escape)
                && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            {
                st.Open = false;
            }
            if (!visible)
            {
                _activeDropdown = null;
                ImGui.End();
                ImGui.PopStyleVar(3);
                ImGui.PopStyleColor(2);
                return false;
            }
            _dropdownDepth++;
            ContentBounds.PushNoneSentinel();
            return true;
        }

        /// <summary>
        /// Repaints the trigger button as a flat-bottomed tab sharing the menu surface -
        /// the fill extends into the window edge so both borders merge into one outline.
        /// </summary>
        private static void DrawDropdownTab(ImDrawListPtr drawList, DropdownState st,
            Vector2 wMin, Vector2 wMax, float eased, FontAwesomeIcon icon, string? label)
        {
            if (eased <= 0.05f)
            {
                return;
            }
            var btnSize = st.AnchorMax - st.AnchorMin;
            var frameR = ImGui.GetStyle().FrameRounding;
            var surface = ColorUtils.ToU32(ColorUtils.WithAlpha(Colors.Surface, 1f));
            var border = ColorUtils.ToU32(Colors.Border);
            var below = wMin.Y >= st.AnchorMin.Y;
            drawList.PushClipRectFullScreen();
            var cover = 1f * Scale;
            var winR = 10f * Scale;
            if (below)
            {
                drawList.AddRectFilled(st.AnchorMin - new Vector2(cover),
                    new Vector2(st.AnchorMax.X + cover, wMin.Y + 1f), surface,
                    frameR + cover, ImDrawFlags.RoundCornersTop);
                drawList.AddRectFilled(new Vector2(wMax.X - winR - cover, wMin.Y - cover),
                    new Vector2(wMax.X + cover, wMin.Y + winR + cover), surface);
            }
            else
            {
                drawList.AddRectFilled(new Vector2(st.AnchorMin.X - cover, wMax.Y - 1f),
                    st.AnchorMax + new Vector2(cover), surface,
                    frameR + cover, ImDrawFlags.RoundCornersBottom);
                drawList.AddRectFilled(new Vector2(wMax.X - winR - cover, wMax.Y - winR - cover),
                    new Vector2(wMax.X + cover, wMax.Y + cover), surface);
            }
            AddDropdownOutline(drawList, st, wMin, wMax, frameR, 10f * Scale, below, border);
            var accent = ColorUtils.ToU32(Colors.Accent);
            var lineH = ImGui.GetTextLineHeight();
            var iconStr = icon != FontAwesomeIcon.None ? icon.ToIconString() : null;
            var iconSize = Vector2.Zero;
            if (iconStr != null)
            {
                ImGui.PushFont(UiBuilder.IconFont);
                iconSize = ImGui.CalcTextSize(iconStr);
                ImGui.PopFont();
            }
            var labelW = label != null ? ImGui.CalcTextSize(label).X : 0f;
            var gap = iconStr != null && label != null ? 5f * Scale : 0f;
            var tx = st.AnchorMin.X + (btnSize.X - iconSize.X - gap - labelW) * 0.5f;
            var ty = st.AnchorMin.Y + (btnSize.Y - lineH) * 0.5f;
            if (iconStr != null)
            {
                ImGui.PushFont(UiBuilder.IconFont);
                drawList.AddText(new Vector2(tx,
                    ty + (lineH - iconSize.Y) * 0.5f), accent, iconStr);
                ImGui.PopFont();
                tx += iconSize.X + gap;
            }
            if (label != null)
            {
                drawList.AddText(new Vector2(tx, ty), accent, label);
            }
            drawList.PopClipRect();
        }

        /// <summary>Strokes one continuous outline around the union of trigger button and dropdown window so the border reads as one shape.</summary>
        private static void AddDropdownOutline(ImDrawListPtr drawList, DropdownState st,
            Vector2 wMin, Vector2 wMax, float btnR, float winR, bool below, uint color)
        {
            const float pi = MathF.PI;
            var bMin = st.AnchorMin;
            var bMax = st.AnchorMax;
            if (below)
            {
                Arc(drawList, new Vector2(bMin.X + btnR, bMin.Y + btnR), btnR, pi, pi * 1.5f);
                drawList.PathLineTo(new Vector2(bMax.X - btnR, bMin.Y));
                Arc(drawList, new Vector2(bMax.X - btnR, bMin.Y + btnR), btnR, pi * 1.5f, pi * 2f);
                drawList.PathLineTo(new Vector2(bMax.X, wMin.Y));
                drawList.PathLineTo(new Vector2(bMax.X, wMax.Y - winR));
                Arc(drawList, new Vector2(wMax.X - winR, wMax.Y - winR), winR, 0f, pi * 0.5f);
                drawList.PathLineTo(new Vector2(wMin.X + winR, wMax.Y));
                Arc(drawList, new Vector2(wMin.X + winR, wMax.Y - winR), winR, pi * 0.5f, pi);
                drawList.PathLineTo(new Vector2(wMin.X, wMin.Y + winR));
                Arc(drawList, new Vector2(wMin.X + winR, wMin.Y + winR), winR, pi, pi * 1.5f);
                drawList.PathLineTo(new Vector2(bMin.X, wMin.Y));
                drawList.PathLineTo(new Vector2(bMin.X, bMin.Y + btnR));
            }
            else
            {
                drawList.PathLineTo(new Vector2(bMax.X, wMax.Y));
                drawList.PathLineTo(new Vector2(bMax.X, bMax.Y - btnR));
                Arc(drawList, new Vector2(bMax.X - btnR, bMax.Y - btnR), btnR, 0f, pi * 0.5f);
                drawList.PathLineTo(new Vector2(bMin.X + btnR, bMax.Y));
                Arc(drawList, new Vector2(bMin.X + btnR, bMax.Y - btnR), btnR, pi * 0.5f, pi);
                drawList.PathLineTo(new Vector2(bMin.X, wMax.Y));
                drawList.PathLineTo(new Vector2(wMin.X + winR, wMax.Y));
                Arc(drawList, new Vector2(wMin.X + winR, wMax.Y - winR), winR, pi * 0.5f, pi);
                drawList.PathLineTo(new Vector2(wMin.X, wMin.Y + winR));
                Arc(drawList, new Vector2(wMin.X + winR, wMin.Y + winR), winR, pi, pi * 1.5f);
                drawList.PathLineTo(new Vector2(wMax.X - winR, wMin.Y));
                Arc(drawList, new Vector2(wMax.X - winR, wMin.Y + winR), winR, pi * 1.5f, pi * 2f);
                drawList.PathLineTo(new Vector2(wMax.X, wMax.Y));
            }
            drawList.PathStroke(color, ImDrawFlags.Closed, MathF.Max(1f, 1.25f * Scale));
        }

        /// <summary>Appends an arc segment to the current path (angles: 0 = +X, pi/2 = +Y).</summary>
        private static void Arc(ImDrawListPtr drawList, Vector2 center, float radius,
            float aMin, float aMax)
        {
            var seg = Math.Max(3, (int)MathF.Ceiling((aMax - aMin) * radius / 6f));
            drawList.PathArcTo(center, radius, aMin, aMax, seg);
        }

        /// <summary>Closes the dropdown <paramref name="id"/> (plays the collapse animation).</summary>
        public static void CloseDropdown(string id)
        {
            if (_dropdowns.TryGetValue(id, out var st))
            {
                st.Open = false;
            }
        }

        /// <summary>Drops all dropdown and flyout state - call on page/window resets like Fx.Reset.</summary>
        public static void ResetDropdowns()
        {
            _dropdowns.Clear();
            _flyouts.Clear();
        }

        /// <summary>Ends a dropdown opened via <see cref="BeginDropdown"/>.</summary>
        public static void EndDropdown()
        {
            // No-op without a matching BeginDropdown - an unmatched End would pop style vars and a window it never opened.
            if (_activeDropdown == null)
            {
                return;
            }
            if (_dropdowns.TryGetValue(_activeDropdown, out var st))
            {
                // Measured content height incl. bottom padding - the next BeginDropdown shrinks the menu to fit.
                st.ContentH = Math.Max(0f, ImGui.GetCursorScreenPos().Y - st.WinMinY
                    + ImGui.GetStyle().WindowPadding.Y);
            }
            _activeDropdown = null;
            if (_dropdownDepth > 0)
            {
                _dropdownDepth--;
            }
            ContentBounds.Pop();
            ImGui.End();
            ImGui.PopStyleVar(3);
            ImGui.PopStyleColor(2);
        }

        private sealed class FlyoutState
        {
            public bool Open;
            public float T;
            public Vector2 AnchorMin;
            public Vector2 AnchorMax;
            public bool JustOpened;
            public bool WasFocused;
            public bool PreferAbove;
            public int LastFrame = -1;
        }

        private static readonly Dictionary<string, FlyoutState> _flyouts = new(StringComparer.Ordinal);

        // Entries age out when their host stopped rendering them - an orphaned flyout would hold the gates forever.
        private static bool AnyFlyoutOpen
        {
            get
            {
                var frame = ImGui.GetFrameCount();
                foreach (var st in _flyouts.Values)
                {
                    if (st.Open && st.LastFrame >= frame - 1)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// Toggles the anchored flyout id and captures the anchor rect (call from the trigger's click).
        /// Plain styled windows pinned above the dropdown - bypasses OpenPopup whose first frame loses against the parent layer.
        /// </summary>
        public static void ToggleFlyout(string id, bool preferAbove = false)
        {
            if (!_flyouts.TryGetValue(id, out var st))
            {
                st = new FlyoutState();
                _flyouts[id] = st;
            }
            st.PreferAbove = preferAbove;
            st.Open = !st.Open;
            st.AnchorMin = ImGui.GetItemRectMin();
            st.AnchorMax = ImGui.GetItemRectMax();
            st.JustOpened = st.Open;
            foreach (var kv in _flyouts)
            {
                if (!ReferenceEquals(kv.Value, st))
                {
                    kv.Value.Open = false;
                }
            }
        }

        /// <summary>
        /// Opens a flyout without toggling - for programmatic entries where no trigger item exists;
        /// anchorAt sets the anchor rect (default: window content origin). Idempotent.
        /// </summary>
        public static void OpenFlyout(string id, Vector2? anchorAt = null)
        {
            if (!_flyouts.TryGetValue(id, out var st))
            {
                st = new FlyoutState();
                _flyouts[id] = st;
            }
            if (!st.Open)
            {
                st.Open = true;
                st.JustOpened = true;
            }
            var anchor = anchorAt ?? ImGui.GetCursorScreenPos();
            st.AnchorMin = anchor;
            st.AnchorMax = anchor;
            foreach (var kv in _flyouts)
            {
                if (!ReferenceEquals(kv.Value, st))
                {
                    kv.Value.Open = false;
                }
            }
        }

        /// <summary>True while the flyout <paramref name="id"/> is open or fading in.</summary>
        public static bool IsFlyoutOpen(string id)
            => _flyouts.TryGetValue(id, out var st) && st.Open;

        /// <summary>Closes the flyout <paramref name="id"/> (fades out on the next frames).</summary>
        public static void CloseFlyout(string id)
        {
            if (_flyouts.TryGetValue(id, out var st))
            {
                st.Open = false;
            }
        }

        /// <summary>Anchored flyout panel fading in at the trigger's edge, auto-sized, focus-pinned; closes on outside click or Escape.</summary>
        public static bool BeginFlyout(string id, float? width = null)
        {
            if (!_flyouts.TryGetValue(id, out var st))
            {
                return false;
            }
            st.LastFrame = ImGui.GetFrameCount();
            st.T = Math.Clamp(st.T + (st.Open
                ? ImGui.GetIO().DeltaTime : -ImGui.GetIO().DeltaTime) * 12f, 0f, 1f);
            var eased = st.T * st.T * (3f - 2f * st.T);
            if (eased <= 0.004f && !st.Open)
            {
                _flyouts.Remove(id);
                return false;
            }
            var disp = ImGui.GetIO().DisplaySize;
            var gap = 4f * Scale;
            var flip = (st.PreferAbove && st.AnchorMin.Y > disp.Y - st.AnchorMax.Y)
                || st.AnchorMax.Y + gap + 260f * Scale > disp.Y - 4f;
            // Horizontal edge guard - near the left screen edge the panel mirrors and expands rightward from the anchor's left edge.
            var panelWidth = Math.Clamp(width ?? 280f * Scale, 1f, Math.Max(1f, disp.X - 8f));
            var flipX = st.AnchorMin.X - panelWidth < 4f;
            var x = flipX ? st.AnchorMin.X : st.AnchorMax.X;
            if (width.HasValue)
            {
                x = Math.Clamp(flipX ? x : x - panelWidth, 4f, Math.Max(4f, disp.X - panelWidth - 4f));
                ImGui.SetNextWindowSize(new Vector2(panelWidth, 0f), ImGuiCond.Always);
            }
            ImGui.SetNextWindowPos(new Vector2(x, flip ? st.AnchorMin.Y - gap : st.AnchorMax.Y + gap),
                ImGuiCond.None, new Vector2(width.HasValue || flipX ? 0f : 1f, flip ? 1f : 0f));
            if (st.JustOpened)
            {
                ImGui.SetNextWindowFocus();
            }
            ImGui.PushStyleColor(ImGuiCol.WindowBg,
                ColorUtils.ToU32(ColorUtils.WithAlpha(Colors.Surface, 1f)));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 10f) * Scale);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 10f * Scale);
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, Math.Clamp(eased * 1.35f, 0f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ResizeGrip, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.ResizeGripHovered, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.ResizeGripActive, Vector4.Zero);
            // Deliberately NOT Popup: Begin() reads the live popup stack for Popup-flagged windows -
            // a window never opened through OpenPopup gets a garbage PopupId and erratic focus/close handling.
            var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize
                | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoSavedSettings
                | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoDocking
                | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoFocusOnAppearing
                | ImGuiWindowFlags.AlwaysAutoResize;
            var visible = ImGui.Begin($"##flyout_{id}", flags);
            // Hovered = flyout window or any child - reliable even while AlwaysAutoResize settles.
            var m = ImGui.GetIO().MousePos;
            var inWindow = ImGui.IsWindowHovered(
                ImGuiHoveredFlags.RootAndChildWindows);
            var inAnchor = m.X >= st.AnchorMin.X && m.X <= st.AnchorMax.X
                && m.Y >= st.AnchorMin.Y && m.Y <= st.AnchorMax.Y;
            var outsideClick = (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !inAnchor)
                || (ImGui.IsMouseClicked(ImGuiMouseButton.Right) && !inAnchor);
            if (st.Open && !st.JustOpened && !inWindow && outsideClick)
            {
                st.Open = false;
            }
            // Focus-loss close - the pin only applies on open, so clicking another window dismisses the panel.
            var focused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
            var anchorInteraction = inAnchor
                && (ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseDown(ImGuiMouseButton.Right));
            if (st.Open && !st.JustOpened && st.WasFocused && !focused && !anchorInteraction)
            {
                st.Open = false;
            }
            st.WasFocused = focused;
            if (st.Open && ImGui.IsKeyPressed(ImGuiKey.Escape)
                && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            {
                st.Open = false;
            }
            st.JustOpened = false;
            if (!visible)
            {
                ImGui.End();
                ImGui.PopStyleVar(3);
                ImGui.PopStyleColor(4);
                return false;
            }
            _activeFlyout = id;
            ContentBounds.PushNoneSentinel();
            return true;
        }

        /// <summary>Ends a flyout opened via <see cref="BeginFlyout"/>.</summary>
        public static void EndFlyout()
        {
            // No-op without a matching BeginFlyout - an unmatched End pops style vars and a window it never opened.
            if (_activeFlyout == null)
            {
                return;
            }
            _activeFlyout = null;
            ContentBounds.Pop();
            ImGui.End();
            ImGui.PopStyleVar(3);
            ImGui.PopStyleColor(4);
        }

        private static string? _activeFlyout;

        /// <summary>
        /// Reusable confirmation window - one instance per call site; Open on request, Draw unconditionally.
        /// Small draggable window at the click position, no dim/focus steal; callback only on confirm.
        /// </summary>
        public sealed class ConfirmDialog
        {
            private bool _open;
            private Action? _onConfirm;
            private Vector2 _openPos;
            private bool _justOpened;

            /// <summary>True while the window is up.</summary>
            public bool IsOpen => _open;

            /// <summary>Queues the window to open at the current mouse position; onConfirm fires on the confirm button.</summary>
            public void Open(Action onConfirm)
            {
                _open = true;
                _onConfirm = onConfirm;
                _openPos = ImGui.GetIO().MousePos;
                _justOpened = true;
            }

            /// <summary>Closes the window without running the pending action.</summary>
            public void Dismiss()
            {
                _open = false;
                _onConfirm = null;
            }

            /// <summary>Renders the confirm window while open - call every frame; semantic green confirm + red cancel, danger flips the accent.</summary>
            public void Draw(string id, string title, string message,
                string confirmLabel = "Confirm", string cancelLabel = "Cancel",
                FontAwesomeIcon icon = FontAwesomeIcon.None, string? detail = null,
                bool danger = false, float width = 300f,
                FontAwesomeIcon confirmIcon = FontAwesomeIcon.Check,
                FontAwesomeIcon cancelIcon = FontAwesomeIcon.Times,
                IDalamudTextureWrap? media = null)
            {
                if (!_open)
                {
                    return;
                }
                var scale = Scale;
                var winName = $"###confirm-{id}";
                var view = ImGui.GetMainViewport();
                var pos = new Vector2(
                    MathF.Min(_openPos.X, view.WorkPos.X + view.WorkSize.X - width * scale - 8f),
                    MathF.Min(_openPos.Y, view.WorkPos.Y + view.WorkSize.Y - 160f * scale));
                ImGui.SetNextWindowPos(pos, ImGuiCond.Appearing);
                if (_justOpened)
                {
                    ImGui.SetNextWindowFocus();
                    _justOpened = false;
                }
                ImGui.SetNextWindowSizeConstraints(
                    new Vector2(width * scale, 0f),
                    new Vector2(width * scale, float.MaxValue));
                var show = _open;
                var clicked = 0;
                var accent = danger ? Colors.Danger : Colors.Accent;
                var confirmColor = danger ? Colors.Danger : Colors.Success;
                var cancelColor = danger ? Colors.TextMuted : Colors.Danger;
                using var themeScope = Theme.ContextMenuScope();
                using var winRounding = ImRaii.PushStyle(ImGuiStyleVar.WindowRounding,
                    Theme.Current.WindowRounding * scale);
                // Custom chrome: no native title bar - Chrome.TitleBar paints the shared chrome and still drags.
                if (ImGui.Begin(winName,
                        ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoCollapse
                        | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoSavedSettings
                        | ImGuiWindowFlags.AlwaysAutoResize))
                {
                    var dismissed = false;
                    Chrome.TitleBar(winName, title,
                        leadingIcon: icon == FontAwesomeIcon.None
                            ? FontAwesomeIcon.QuestionCircle : icon,
                        accentColor: accent,
                        rightButtons:
                        [
                            new Chrome.TitleBarButton(cancelIcon, cancelLabel,
                                () => dismissed = true)
                        ]);
                    using var bound = Layout.SuppressBound();
                    if (media != null)
                    {
                        Media.Image(media,
                            new Vector2(ImGui.GetContentRegionAvail().X, 92f * scale),
                            ImageFit.Cover, rounding: Spacing.X8, border: true);
                        Layout.VerticalSpace();
                    }
                    DrawConfirmBody(icon == FontAwesomeIcon.None
                            ? FontAwesomeIcon.QuestionCircle : icon,
                        accent, message, detail, scale);
                    Layout.VerticalSpace();
                    var gap = Metrics.Gap;
                    var buttonWidth = MathF.Max(80f * scale,
                        (ImGui.GetContentRegionAvail().X - gap) * 0.5f);
                    var buttonSize = new Vector2(buttonWidth, 0f);
                    if (Controls.SegCore($"{confirmLabel}##confirm-{id}", confirmLabel,
                            confirmIcon, buttonSize, confirmColor, solidFill: true))
                    {
                        clicked = 1;
                    }
                    ImGui.SameLine(0f, gap);
                    if (Controls.SegCore($"{cancelLabel}##cancel-{id}", cancelLabel,
                            cancelIcon, buttonSize, cancelColor,
                            solidFill: danger))
                    {
                        clicked = 2;
                    }
                    if (clicked == 0 && ImGui.IsKeyPressed(ImGuiKey.Escape)
                        && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
                    {
                        clicked = 2;
                    }
                    if (dismissed)
                    {
                        show = false;
                    }
                }
                ImGui.End();
                if (clicked == 1)
                {
                    var callback = _onConfirm;
                    _open = false;
                    _onConfirm = null;
                    callback?.Invoke();
                }
                else if (clicked == 2 || !show)
                {
                    _open = false;
                    _onConfirm = null;
                }
            }

            private static void DrawConfirmBody(FontAwesomeIcon icon, Vector4 accent,
                string message, string? detail, float scale)
            {
                var drawList = ImGui.GetWindowDrawList();
                var boxSide = ImGui.GetFrameHeight() * 1.7f;
                var pos = ImGui.GetCursorScreenPos();
                drawList.AddRectFilled(pos, pos + new Vector2(boxSide),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(accent, 0.14f)), 8f * scale);
                drawList.AddRect(pos, pos + new Vector2(boxSide),
                    ColorUtils.ToU32(ColorUtils.WithAlpha(accent, 0.5f)), 8f * scale,
                    ImDrawFlags.None, MathF.Max(1f, scale));
                string glyph;
                Vector2 glyphSize;
                using (Icons.PushFont())
                {
                    glyph = icon.ToIconString();
                    glyphSize = ImGui.CalcTextSize(glyph);
                    drawList.AddText(
                        pos + (new Vector2(boxSide) - glyphSize) * 0.5f,
                        ColorUtils.ToU32(accent), glyph);
                }
                ImGui.Dummy(new Vector2(boxSide));
                ImGui.SameLine(0f, Spacing.X8.Scaled);
                using (ImRaii.Group())
                {
                    ImGui.SetNextItemWidth(-1f);
                    Text.Wrapped(message);
                }
                if (!string.IsNullOrEmpty(detail))
                {
                    Text.MutedWrapped(detail);
                }
            }
        }
    }
}
