using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace Sphene.UI.Design;

public static partial class SpheneUI
{
    /// <summary>
    /// Themed data tables in the settings-card language - rounded frame, tonal header, striping;
    /// scrollable tables hide the native scrollbar.
    /// </summary>
    public static class Tables
    {
        private static TableScope? ActiveScope { get; set; }

        internal static void CloseScope(TableScope scope) => ActiveScope = scope.Previous;

        /// <summary>
        /// Begins a themed table - pushes slim CellPadding, tonal header bg and alternating row tint;
        /// the inner scroll child gets a zero-width scrollbar. Check TableScope.Success before emitting cells.
        /// </summary>
        public static TableScope Begin(string id, int columns, ImGuiTableFlags flags,
            Vector2 size = default, Vector4? accent = null)
        {
            var scale = Scale;
            var acc = accent ?? Colors.Accent;
            var wantsScrollY = (flags & ImGuiTableFlags.ScrollY) != ImGuiTableFlags.None;
            flags &= ~(ImGuiTableFlags.BordersOuterH | ImGuiTableFlags.BordersOuterV);
            ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, new Vector2(8f, 2.5f) * scale);
            // Only windows created while pushed inherit it -
            // hides exactly the table's inner scrollbar.Wheel/programmatic scroll keep working.
            if (wantsScrollY)
            {
                ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarSize, 0f);
            }
            // The header band is drawn by HeaderRow - keep the native fill transparent.
            ImGui.PushStyleColor(ImGuiCol.TableHeaderBg, 0u);
            ImGui.PushStyleColor(ImGuiCol.TableRowBgAlt, ColorUtils.ToU32(
                ColorUtils.WithAlpha(Vector4.One, 0.035f)));
            var outerDrawList = ImGui.GetWindowDrawList();
            var scope = new TableScope(ImGui.BeginTable(id, columns, flags, size));
            scope.OuterDrawList = outerDrawList;
            if (scope.Success)
            {
                scope.TableMin = ImGui.GetItemRectMin();
                scope.TableMax = ImGui.GetItemRectMax();
            }
            scope.WantsScrollY = wantsScrollY;
            scope.Accent = acc;
            scope.Previous = ActiveScope;
            ActiveScope = scope;
            return scope;
        }

        /// <summary>Registers a column - header labels render uppercase like the rail category labels; pass plain title case.</summary>
        public static void Column(string label,
            ImGuiTableColumnFlags flags = ImGuiTableColumnFlags.None, float width = 0f)
            => ImGui.TableSetupColumn(label.ToUpperInvariant(), flags, width);

        /// <summary>Column width fitting the uppercased header label plus sort-arrow room - for compact fixed columns next to a stretch column.</summary>
        public static float HeaderFitWidth(string label, float extra = 0f)
            => ImGui.CalcTextSize(label.ToUpperInvariant()).X
               + ImGui.GetFontSize() + 16f * Scale + extra;

        /// <summary>Read-only access to the current sort specs for sortable tables.</summary>
        public static ImGuiTableSortSpecsPtr SortSpecs() => ImGui.TableGetSortSpecs();

        /// <summary>Freezes the header row and draws the designed chrome: rounded tonal cap, quiet column ticks, accent seam, muted caps labels.</summary>
        public static void HeaderRow()
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            var scale = Scale;
            var dl = ActiveScope?.OuterDrawList ?? ImGui.GetWindowDrawList();
            var acc = ActiveScope?.Accent ?? Colors.Accent;
            using var headerPad = ImRaii.PushStyle(ImGuiStyleVar.CellPadding,
                new Vector2(8f, 4f) * scale);
            // Cursor pos inside the scroll child is scroll-shifted but the frozen header renders UNSCROLLED -
            // without this the band floats above the table once scrolled.
            var y0 = ImGui.GetCursorScreenPos().Y
                + (ActiveScope is { WantsScrollY: true } ? ImGui.GetScrollY() : 0f);
            var headerH = ImGui.GetTextLineHeight() + ImGui.GetStyle().CellPadding.Y * 2f;
            var minX = ActiveScope?.TableMin.X ?? ImGui.GetCursorScreenPos().X;
            var maxX = ActiveScope?.TableMax.X ?? minX + ImGui.GetContentRegionAvail().X;
            var frameInset = Chrome.CardBorderThickness;
            var bandMin = new Vector2(minX + frameInset, y0);
            var bandMax = new Vector2(maxX - frameInset, y0 + headerH);

            dl.AddRectFilled(bandMin, bandMax,
                ColorUtils.ToU32(ColorUtils.LerpColor(Layout.NavRailBandColor(), acc, 0.12f)),
                MathF.Max(2f * scale, Layout.AccentCardRounding * scale - frameInset),
                ImDrawFlags.RoundCornersTop);
            var seamH = MathF.Max(1f, scale);
            dl.AddRectFilled(new Vector2(bandMin.X, bandMax.Y - seamH), bandMax,
                ColorUtils.ToU32(ColorUtils.WithAlpha(acc, 0.35f)));

            using var color = ImRaii.PushColor(ImGuiCol.Text, ColorUtils.ToU32(Colors.TextMuted));
            ApplyHeaderLabelInset(9f * scale);
            ImGui.TableHeadersRow();
            // Column positions are only final once the first row ran layout.
            DrawHeaderColumnSeparators(bandMin, bandMax);
            if (ActiveScope is { } scope)
            {
                scope.HeaderSeen = true;
                // The band's bottom edge is the authoritative boundary for the top fade - the child's pos can sit above it.
                scope.HeaderBottomY = bandMax.Y;
            }
            CaptureScroll();
        }

        /// <summary>Header labels lay out from the per-column WorkRect - refresh the snapshotted cell padding so labels sit at the design inset.</summary>
        private static unsafe void ApplyHeaderLabelInset(float padX)
        {
            var table = ImGui.GetCurrentContext().CurrentTable;
            if (table.Handle == null) return;
            table.Handle->CellPaddingX = padX;
        }

        /// <summary>Quiet vertical ticks between header columns - inset to the band's middle.</summary>
        private static unsafe void DrawHeaderColumnSeparators(Vector2 bandMin, Vector2 bandMax)
        {
            var table = ImGui.GetCurrentContext().CurrentTable;
            if (table.Handle == null) return;
            var dl = ActiveScope?.OuterDrawList ?? ImGui.GetWindowDrawList();
            var col = ColorUtils.ToU32(ColorUtils.WithAlpha(Colors.TextMuted, 0.22f));
            var insetY = (bandMax.Y - bandMin.Y) * 0.30f;
            var y1 = bandMin.Y + insetY;
            var y2 = bandMax.Y - insetY;
            var thickness = MathF.Max(1f, Scale * 0.75f);
            for (var i = 1; i < table.ColumnsCount; i++)
            {
                var column = table.Columns.Data[i];
                var x = column.MinX;
                if (column.IsEnabled == 0 || x <= bandMin.X + 1f || x >= bandMax.X - 1f) continue;
                dl.AddLine(new Vector2(x, y1), new Vector2(x, y2), col, thickness);
            }
        }

        /// <summary>Advances to the next row without entering a column.</summary>
        public static void Row()
        {
            ImGui.TableNextRow();
            CaptureScroll();
        }

        /// <summary>Jumps to an explicit column index inside the current row.</summary>
        public static void SetColumn(int index)
        {
            ImGui.TableSetColumnIndex(index);
            CaptureScroll();
        }

        /// <summary>Advances to the next row, applies themed state tints and enters the first column - for non-interactive rows.</summary>
        public static void BeginRow(bool selected = false, bool flagged = false,
            Vector4? accent = null)
        {
            ImGui.TableNextRow();
            ApplyRowTint(selected, flagged, accent);
            ImGui.TableNextColumn();
            CaptureScroll();
        }

        /// <summary>
        /// BeginRow variant rendering the row as a clickable span-all-columns selectable, then paints label in the first column;
        /// hover/selection render as an inset accent chip. Returns true when clicked.
        /// </summary>
        public static bool SelectableRow(string id, string label,
            bool selected = false, bool flagged = false, Vector4? accent = null)
        {
            var clicked = SelectableRowCore(id, selected, flagged, accent);
            CellText(label);
            return clicked;
        }

        /// <summary>
        /// SelectableRow variant leaving the row unlabelled - the whole row is the click target while the caller paints cells;
        /// for click-to-select rows.
        /// </summary>
        public static bool SelectableRowSpan(string id,
            bool selected = false, bool flagged = false, Vector4? accent = null)
            => SelectableRowCore(id, selected, flagged, accent);

        /// <summary>Row chrome shared by the selectable row helpers - invisible hit area followed by the selection chip, drawn before cell content.</summary>
        private static bool SelectableRowCore(string id, bool selected, bool flagged, Vector4? accent)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            var acc = accent ?? Colors.Accent;
            var scale = Scale;
            // The invisible selectable occupies the full row - remember the cell start so content draws on top.
            var cellPos = ImGui.GetCursorScreenPos();
            var scope = ActiveScope;
            var tableMinX = scope?.TableMin.X ?? cellPos.X;
            var tableMaxX = scope?.TableMax.X ?? cellPos.X + ImGui.GetContentRegionAvail().X;
            using var pad = ImRaii.PushStyle(ImGuiStyleVar.FramePadding,
                new Vector2(4f, 1f) * scale);
            using var style = Controls.PushValueControlStyle();
            // Native selectable fills stay transparent - the chip owns the visual state.
            using var fills = ImRaii.PushColor(ImGuiCol.Header, 0u)
                .Push(ImGuiCol.HeaderHovered, 0u)
                .Push(ImGuiCol.HeaderActive, 0u);
            var clicked = ImGui.Selectable($"##rowspan_{id}", false,
                ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowItemOverlap,
                new Vector2(MathF.Max(0f, tableMaxX - cellPos.X), 0f));
            var hovered = ImGui.IsItemHovered();
            var active = ImGui.IsItemActive();
            if (selected || flagged || hovered || active)
            {
                var rowMin = ImGui.GetItemRectMin();
                var rowMax = ImGui.GetItemRectMax();
                var chipMin = new Vector2(tableMinX, rowMin.Y) + new Vector2(3f, 0.5f) * scale;
                var chipMax = new Vector2(tableMaxX, rowMax.Y) - new Vector2(3f, 0.5f) * scale;
                var radius = Metrics.SwatchRadius(rowMax.Y - rowMin.Y);
                var col = flagged ? Colors.Danger : acc;
                var dl = ImGui.GetWindowDrawList();
                var clipMinY = dl.GetClipRectMin().Y;
                var clipMaxY = dl.GetClipRectMax().Y;
                ImGui.PushClipRect(
                    new Vector2(tableMinX, clipMinY),
                    new Vector2(tableMaxX, clipMaxY), false);
                dl.AddRectFilled(chipMin, chipMax,
                    ColorUtils.ToU32(ColorUtils.WithAlpha(col,
                        selected || flagged ? 0.13f : active ? 0.16f : 0.06f)), radius);
                dl.AddRect(chipMin, chipMax,
                    ColorUtils.ToU32(ColorUtils.WithAlpha(col,
                        selected || flagged ? 0.55f : active ? 0.45f : 0.28f)),
                    radius, ImDrawFlags.None, MathF.Max(1f, scale));
                ImGui.PopClipRect();
            }
            // Back to the first column AND the cell's content start -
            // the selectable's ItemSize advanced the cursor. The extra nudge gives the chip interior padding so text never hugs the
            // frame.
            ImGui.TableSetColumnIndex(0);
            ImGui.SetCursorScreenPos(cellPos + new Vector2(5f * scale, 0f));
            Lint.CheckBounds(id);
            CaptureScroll();
            return clicked;
        }

        /// <summary>Moves to the next column - use before custom cell content.</summary>
        public static void NextColumn()
        {
            ImGui.TableNextColumn();
            CaptureScroll();
        }

        /// <summary>Next column + plain cell text - overlong text truncates with ellipsis and shows full on hover.</summary>
        public static void Cell(string text)
        {
            ImGui.TableNextColumn();
            Text.Plain(EllipsizeRight(text, ImGui.GetContentRegionAvail().X, out var cut));
            if (cut) AttachTooltip(text);
            CaptureScroll();
        }

        /// <summary>Next column + muted cell text for secondary data - same ellipsis/tooltip guarantee as Cell.</summary>
        public static void MutedCell(string text)
        {
            ImGui.TableNextColumn();
            Text.Muted(EllipsizeRight(text, ImGui.GetContentRegionAvail().X, out var cut));
            if (cut) AttachTooltip(text);
            CaptureScroll();
        }

        /// <summary>Next column + path text truncated from the LEFT - the file name is the informative part; full path via tooltip.</summary>
        public static void PathCell(string text, bool muted = true)
        {
            ImGui.TableNextColumn();
            PathText(text, muted);
        }

        /// <summary>Path text in the CURRENT column - same left-truncation without advancing; for SelectableRowSpan rows and custom layouts.</summary>
        public static void PathText(string text, bool muted = true)
        {
            var avail = ImGui.GetContentRegionAvail().X;
            var shown = text;
            if (ImGui.CalcTextSize(shown).X > avail)
            {
                while (shown.Length > 4 && ImGui.CalcTextSize("..." + shown).X > avail)
                {
                    shown = shown[1..];
                }
                shown = "..." + shown;
            }
            if (muted)
            {
                Text.Muted(shown);
            }
            else
            {
                Text.Plain(shown);
            }
            if (!ReferenceEquals(shown, text))
            {
                AttachTooltip(text);
            }
            CaptureScroll();
        }

        /// <summary>Plain text in the CURRENT column with right-ellipsis and tooltip - Cell without the advance, for custom layouts.</summary>
        public static void CellText(string text, bool muted = false)
        {
            var shown = EllipsizeRight(text, ImGui.GetContentRegionAvail().X, out var cut);
            if (muted)
            {
                Text.Muted(shown);
            }
            else
            {
                Text.Plain(shown);
            }
            if (cut) AttachTooltip(text);
            CaptureScroll();
        }

        private static string EllipsizeRight(string text, float avail, out bool cut)
        {
            cut = false;
            if (ImGui.CalcTextSize(text).X <= avail) return text;
            while (text.Length > 1 && ImGui.CalcTextSize(text + "...").X > avail)
            {
                text = text[..^1];
            }
            cut = true;
            return text + "...";
        }

        /// <summary>Quiet empty-state note centered across the table - a regular cell would clip the text to its column.</summary>
        public static void EmptyRow(string message, float height = 0f)
        {
            var scale = Scale;
            var lineH = ImGui.GetTextLineHeight();
            var rowH = height > 0f ? height : lineH + 16f * scale;
            ImGui.TableNextRow(ImGuiTableRowFlags.None, rowH);
            ImGui.TableNextColumn();
            var pos = ImGui.GetCursorScreenPos();
            var scope = ActiveScope;
            var tableMinX = scope?.TableMin.X ?? ImGui.GetWindowPos().X;
            var tableW = scope is { } s && s.TableMax.X > s.TableMin.X
                ? s.TableMax.X - s.TableMin.X
                : ImGui.GetWindowSize().X;
            var textW = ImGui.CalcTextSize(message).X;
            var x = MathF.Max(pos.X, tableMinX + MathF.Max(0f, (tableW - textW) * 0.5f));
            var dl = ImGui.GetWindowDrawList();
            ImGui.PushClipRect(
                new Vector2(tableMinX, dl.GetClipRectMin().Y),
                new Vector2(tableMinX + tableW, dl.GetClipRectMax().Y), false);
            dl.AddText(
                new Vector2(x, pos.Y + MathF.Max(0f, (rowH - lineH) * 0.5f)),
                ColorUtils.ToU32(Colors.TextMuted), message);
            ImGui.PopClipRect();
            CaptureScroll();
        }

        /// <summary>Records the inner scroll child's position so the scope can paint edge fades over the body on Dispose.</summary>
        private static void CaptureScroll()
        {
            if (ActiveScope is not { Success: true, WantsScrollY: true } scope) return;
            scope.ScrollY = ImGui.GetScrollY();
            scope.ScrollMaxY = ImGui.GetScrollMaxY();
            scope.InnerTopY = ImGui.GetWindowPos().Y;
        }

        private static void ApplyRowTint(bool selected, bool flagged, Vector4? accent)
        {
            if (!selected && !flagged) return;
            var tint = selected
                ? ColorUtils.WithAlpha(accent ?? Colors.Accent, 0.14f)
                : ColorUtils.WithAlpha(Colors.Danger, 0.10f);
            var col = ColorUtils.ToU32(tint);
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, col);
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, col);
        }

    }

    /// <summary>RAII scope returned by <see cref="Tables.Begin"/>.</summary>
    public sealed class TableScope : IDisposable
    {
        internal TableScope(bool success)
        {
            Success = success;
        }

        /// <summary>Whether the underlying ImGui table was successfully begun.</summary>
        public bool Success { get; }

        internal TableScope? Previous { get; set; }
        internal bool WantsScrollY { get; set; }
        internal Vector4 Accent { get; set; }
        internal Vector2 TableMin { get; set; }
        internal Vector2 TableMax { get; set; }
        internal float ScrollY { get; set; }
        internal float ScrollMaxY { get; set; }
        internal float InnerTopY { get; set; }
        internal float HeaderBottomY { get; set; }
        internal bool HeaderSeen { get; set; }
        internal ImDrawListPtr OuterDrawList { get; set; }

        public static implicit operator bool(TableScope scope) => scope.Success;

        public void Dispose()
        {
            if (Success)
            {
                ImGui.EndTable();
                var min = ImGui.GetItemRectMin();
                var max = ImGui.GetItemRectMax();
                if (WantsScrollY)
                {
                    var parentMin = ImGui.GetWindowPos();
                    var parentMax = parentMin + ImGui.GetWindowSize();
                    // Fades must start below the frozen header band - prefer the recorded band edge.
                    var topInset = HeaderBottomY > 0f
                        ? HeaderBottomY - min.Y
                        : InnerTopY - min.Y;
                    Chrome.ScrollFades(min, max, ScrollY, ScrollMaxY, border: false,
                        MathF.Max(0f, topInset), parentMin, parentMax, null);
                }
                if (HeaderSeen)
                {
                    ImGui.GetWindowDrawList().AddRect(min, max,
                        ColorUtils.ToU32(ColorUtils.WithAlpha(Accent, 0.38f)),
                        Layout.AccentCardRounding * SpheneUI.Scale,
                        ImDrawFlags.RoundCornersAll, Chrome.CardBorderThickness);
                }
            }
            Tables.CloseScope(this);
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(WantsScrollY ? 2 : 1);
        }
    }
}
