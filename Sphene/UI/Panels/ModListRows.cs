using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Sphene.UI.Design;

namespace Sphene.UI.Panels;

/// <summary>Shared rich list-row renderer for Mod Sharing: hover fx, rounded thumbnail, ellipsized title, muted meta line.</summary>
internal static class ModListRows
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    public readonly record struct Result(bool Clicked, bool Hovered, Vector2 TrailingPos, Vector2 RowEnd);

    /// <summary>Full row height including padding.</summary>
    public static float Height => 48f * SpheneUI.Scale;

    /// <summary>Square thumbnail size inside the row.</summary>
    public static float ThumbSize => 38f * SpheneUI.Scale;

    /// <summary>Draws one list row and advances past it - trailing widgets win input in their rect; restore via Result.RowEnd.</summary>
    public static Result Draw(string id, string title, string? meta,
        IDalamudTextureWrap? thumb, FontAwesomeIcon placeholderIcon,
        bool selected, Vector4 accent, float trailingReserve = 0f,
        bool checkIndicator = false, bool enabled = true,
        string? trailingText = null, Vector4? trailingTextColor = null,
        FontAwesomeIcon? trailingIcon = null, string? trailingTooltip = null)
    {
        var scale = SpheneUI.Scale;
        var rowH = Height;
        var width = SpheneUI.Controls.BoundedAvailX();
        var pos = ImGui.GetCursorScreenPos();
        var max = pos + new Vector2(width, rowH);
        var drawList = ImGui.GetWindowDrawList();
        var checkW = checkIndicator ? 20f * scale : 0f;
        var trailingW = 0f;
        if (!string.IsNullOrEmpty(trailingText))
        {
            trailingW = ImGui.CalcTextSize(trailingText).X + 8f * scale;
            if (trailingIcon != null)
            {
                using (SpheneUI.Icons.PushFont())
                {
                    trailingW += ImGui.CalcTextSize(trailingIcon.Value.ToIconString()).X + 3f * scale;
                }
            }
        }

        var clicked = false;
        var hovered = false;
        var rowId = ImGui.GetID($"##modrow{id}");
        if (enabled)
        {
            // The row button must not cover the trailing reserve or the trailing text -
            // submitted first it would claim the hover id and swallow clicks and tooltips meant for the trailing zone.
            ImGui.InvisibleButton($"##modrow{id}",
                new Vector2(MathF.Max(0f, width - trailingReserve - trailingW), rowH));
            clicked = ImGui.IsItemClicked(ImGuiMouseButton.Left);
            hovered = ImGui.IsItemHovered();
        }
        else
        {
            ImGui.Dummy(new Vector2(width, rowH));
        }
        var cursorAfterRow = ImGui.GetCursorScreenPos();

        var hoverT = SpheneUI.Fx.HoverT(rowId, hovered);
        SpheneUI.Fx.HoverRow(drawList, pos, max, accent,
            MathF.Max(hoverT, selected ? 1f : 0f), 6f * scale);

        var thumbSize = ThumbSize;
        var thumbMin = pos + new Vector2(5f * scale, (rowH - thumbSize) * 0.5f);
        var thumbMax = thumbMin + new Vector2(thumbSize);
        var rounding = thumbSize * 0.18f;
        if (thumb != null)
        {
            SpheneUI.Media.ImageInRect(drawList, thumb, thumbMin, thumbMax,
                ImageFit.Cover, tint: null, rounding: rounding, border: true);
        }
        else
        {
            SpheneUI.Media.PlaceholderInRect(drawList, thumbMin, thumbMax,
                rounding, border: true, icon: placeholderIcon);
        }

        var textX = thumbMax.X + 8f * scale;
        var rightX = max.X - 8f * scale - MathF.Max(trailingReserve, checkW) - trailingW;
        var lineH = ImGui.GetTextLineHeight();
        var titleCol = enabled ? SpheneUI.Colors.TextPrimary : SpheneUI.Colors.TextMuted;
        var metaCol = SpheneUI.Colors.TextMuted;

        if (string.IsNullOrEmpty(meta))
        {
            drawList.AddText(new Vector2(textX, pos.Y + (rowH - lineH) * 0.5f),
                SpheneUI.ColorUtils.ToU32(titleCol), SpheneUI.Text.Ellipsize(title, MathF.Max(0f, rightX - textX)));
        }
        else
        {
            var titleY = pos.Y + (rowH - lineH * 2f - 2f * scale) * 0.5f;
            drawList.AddText(new Vector2(textX, titleY),
                SpheneUI.ColorUtils.ToU32(titleCol), SpheneUI.Text.Ellipsize(title, MathF.Max(0f, rightX - textX)));
            drawList.AddText(new Vector2(textX, titleY + lineH + 2f * scale),
                SpheneUI.ColorUtils.ToU32(metaCol), SpheneUI.Text.Ellipsize(meta, MathF.Max(0f, rightX - textX)));
        }

        if (trailingW > 0f)
        {
            var tx = max.X - 8f * scale - MathF.Max(trailingReserve, checkW)
                - trailingW + 6f * scale;
            ImGui.SetCursorScreenPos(new Vector2(tx, pos.Y + (rowH - lineH) * 0.5f));
            var trailColor = trailingTextColor ?? metaCol;
            ImGui.BeginGroup();
            if (trailingIcon is { } tIcon)
            {
                SpheneUI.Icons.Icon(tIcon, trailColor);
                ImGui.SameLine(0f, 3f * scale);
            }
            ImGui.TextColored(trailColor, trailingText);
            ImGui.EndGroup();
            if (!string.IsNullOrEmpty(trailingTooltip))
            {
                SpheneUI.AttachTooltip(trailingTooltip);
            }
            ImGui.SetCursorScreenPos(cursorAfterRow);
        }

        if (checkIndicator)
        {
            var box = 14f * scale;
            var boxMin = new Vector2(max.X - 8f * scale - box, pos.Y + (rowH - box) * 0.5f);
            var boxMax = boxMin + new Vector2(box);
            if (selected)
            {
                drawList.AddRectFilled(boxMin, boxMax, SpheneUI.ColorUtils.ToU32(accent), 3f * scale);
                using (SpheneUI.Icons.PushFont())
                {
                    var glyph = FontAwesomeIcon.Check.ToIconString();
                    var glyphSize = ImGui.CalcTextSize(glyph);
                    drawList.AddText(boxMin + (new Vector2(box) - glyphSize) * 0.5f,
                        SpheneUI.ColorUtils.ToU32(Vector4.One), glyph);
                }
            }
            else
            {
                drawList.AddRect(boxMin, boxMax,
                    SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.Border with { W = 0.5f }), 3f * scale);
            }
        }

        var trailingPos = new Vector2(max.X - 8f * scale - trailingReserve,
            pos.Y + (rowH - ImGui.GetFrameHeight()) * 0.5f);
        return new Result(clicked, hovered, trailingPos, pos + new Vector2(0f, rowH));
    }

    /// <summary>Joins non-empty parts into a "A · B · C" meta line.</summary>
    public static string Meta(params string?[] parts)
    {
        var span = parts.AsSpan();
        var count = 0;
        foreach (var p in span)
        {
            if (!string.IsNullOrWhiteSpace(p)) count++;
        }
        if (count == 0) return string.Empty;
        var partsArr = new string[count];
        var i = 0;
        foreach (var p in span)
        {
            if (!string.IsNullOrWhiteSpace(p)) partsArr[i++] = p!.Trim();
        }
        return string.Join(" · ", partsArr);
    }
}
