using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using ImGui = Dalamud.Bindings.ImGui.ImGui;
using Sphene.API.Dto.Group;
using Sphene.UI.Design;
using Sphene.UI.Syncshell;

namespace Sphene.UI.Components;

/// <summary>
/// Photo lightbox shared by the in-page community overlay and the standalone popout window: dim backdrop,
/// letterboxed image, chevrons, filmstrip, counter, caption. Navigation: chevrons, wheel, arrows.
/// </summary>
internal static class SyncshellImageViewer
{
    /// <summary>Draws the viewer inside the current window region.</summary>
    /// <param name="images">The navigable image list (album-filtered or full gallery).</param>
    /// <param name="index">Current position.</param>
    /// <param name="closeOnBackdrop">Overlay mode: a click on the dim closes the viewer.</param>
    /// <param name="onPopOut">When set, a popout affordance opens the standalone viewer window.</param>
    /// <param name="standalone">Popout mode: close renders in the titlebar icon style instead of the lightbox circle.</param>
    public static bool Draw(IReadOnlyList<SyncshellGalleryImageDto> images, int index,
        string texturePrefix, string gid, bool closeOnBackdrop,
        Action<int> setIndex, Action onClose, Action? onPopOut, bool standalone = false,
        float openT = 1f, Action<int>? onLike = null,
        bool editOpen = false, Action? onEditToggle = null,
        Action<SyncshellGalleryImageDto, Vector2, float>? drawEditor = null,
        float? editHeight = null,
        Func<SyncshellGalleryImageDto, bool>? isResolvingFullImage = null)
    {
        if (images.Count == 0)
        {
            return false;
        }
        index = Math.Clamp(index, 0, images.Count - 1);
        var scale = SpheneUI.Scale;
        var dl = ImGui.GetWindowDrawList();
        var winMin = ImGui.GetWindowPos();
        var winSize = ImGui.GetWindowSize();
        var winMax = winMin + winSize;
        var pad = 14f * scale;
        var open = true;

        var ease = 1f - MathF.Pow(1f - Math.Clamp(openT, 0f, 1f), 3f);

        var img = images[index];
        var topH = ImGui.GetFrameHeight() + 12f * scale;
        var stripH = 52f * scale;
        var capH = ImGui.GetTextLineHeight() + 10f * scale;
        var showEditor = editOpen && drawEditor != null;
        var editH = showEditor ? (editHeight ?? 76f * scale) : 0f;
        var areaMin = winMin + new Vector2(pad, pad + topH);
        var areaMax = winMax - new Vector2(pad, pad + stripH + capH + editH);

        var center = (areaMin + areaMax) * 0.5f;
        var grow = 0.94f + 0.06f * ease;
        var drift = (1f - ease) * 14f * scale;
        var imgMin = center + (areaMin - center) * grow + new Vector2(0f, drift);
        var imgMax = center + (areaMax - center) * grow + new Vector2(0f, drift);

        // Feed rows ship a thumbnail in ImageBase64 while the full payload resolves
        // separately - a resolving image never falls back to its own thumb under the
        // full key (a failed CDN fetch would cache the 256px blob as "full").
        var resolving = isResolvingFullImage?.Invoke(img) == true;
        // A resolving image without a media hash has no full source yet - the hub upgrade swaps the DTO in,
        // so a lazy resolve against "no source" would only spin the 5s retry while the hub call is in flight.
        var wrap = resolving && img.ImageMediaHash == null
            ? null
            : SpheneUI.Media.Texture($"{texturePrefix}gallery:{gid}:{img.Id}:"
                    + SyncshellCommunityView.MediaVersion(img.ImageMediaHash, img.ImageBase64),
                SyncshellCommunityView.ResolveBytes(img.ImageMediaHash,
                    resolving ? null : img.ImageBase64));
        IDalamudTextureWrap? preview = null;
        if (resolving && !string.IsNullOrEmpty(img.ImageBase64))
        {
            preview = SpheneUI.Media.Texture($"{texturePrefix}gallery-preview:{gid}:{img.Id}:"
                    + SyncshellCommunityView.MediaVersion(null, img.ImageBase64),
                SyncshellCommunityView.ResolveBlurredPreviewBytes(img.ImageBase64));
        }
        var hero = wrap ?? preview;
        var loading = wrap == null && (resolving || img.ImageMediaHash != null || img.ImageBase64 != null);
        var winRounding = ImGui.GetStyle().WindowRounding;

        ImGui.PushClipRect(winMin, winMax, false);
        try
        {
            // Backdrop -
            // the photo's own colors bleed through cover-fitted copies at rising zoom (defocus ghosting), dimmed under a themed
            // veil. The base stays translucent so the window blur still frosts through.
            dl.AddRectFilled(winMin, winMax, SpheneUI.ColorUtils.ToU32(
                new Vector4(0f, 0f, 0f, 0.76f * ease)), winRounding);
            if (hero != null)
            {
                var ambA = 0.5f * ease;
                SpheneUI.Media.ImageInRect(dl, hero, winMin, winMax, ImageFit.Cover,
                    tint: new Vector4(1f, 1f, 1f, ambA * 0.5f),
                    rounding: winRounding, zoom: 1.05f);
                SpheneUI.Media.ImageInRect(dl, hero, winMin, winMax, ImageFit.Cover,
                    tint: new Vector4(1f, 1f, 1f, ambA * 0.32f),
                    rounding: winRounding, zoom: 1.14f);
                SpheneUI.Media.ImageInRect(dl, hero, winMin, winMax, ImageFit.Cover,
                    tint: new Vector4(1f, 1f, 1f, ambA * 0.22f),
                    rounding: winRounding, zoom: 1.26f);
            }
            dl.AddRectFilled(winMin, winMax, SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(SpheneUI.Colors.Surface, 0.42f * ease)), winRounding);

            var chromeTop = new Vector4(0f, 0f, 0f, 0.5f * ease);
            var chromeNone = chromeTop with { W = 0f };
            SpheneUI.Media.FillRoundedGradient(dl, winMin, new Vector2(winMax.X, areaMin.Y),
                chromeTop, chromeTop, chromeNone, chromeNone,
                winRounding, ImDrawFlags.RoundCornersTop);
            SpheneUI.Media.FillRoundedGradient(dl, new Vector2(winMin.X, areaMax.Y), winMax,
                chromeNone, chromeNone, chromeTop, chromeTop,
                winRounding, ImDrawFlags.RoundCornersBottom);

            if (standalone)
            {
                dl.AddRect(winMin, winMax, SpheneUI.ColorUtils.ToU32(
                    SpheneUI.Colors.Border with { W = 0.55f * ease }),
                    winRounding, ImDrawFlags.None, MathF.Max(1f, scale));
            }
        }
        finally
        {
            // A leaked clip rect clips every later draw to the stale viewer rect -
            // the page renders "invisible" until ImGui resets on a window move.
            ImGui.PopClipRect();
        }

        if (hero != null)
        {
            SpheneUI.Fx.SoftShadow(dl, imgMin, imgMax, 10f * scale, 1.4f * ease);
            // The preview is a genuinely blurred copy of the thumbnail (pixel-level blur
            // baked once into its own texture) - kept slightly dimmed so the swap to the
            // full payload still reads as a sharpen.
            SpheneUI.Media.ImageInRect(dl, hero, imgMin, imgMax, ImageFit.Fit,
                tint: new Vector4(1f, 1f, 1f, ease * (wrap == null ? 0.82f : 1f)),
                rounding: 10f * scale);
        }
        if (loading)
        {
            DrawLoadingChip(dl, (imgMin + imgMax) * 0.5f, scale, ease);
        }

        // ImGui hit order is first-submitted-wins: controls on the photo claim clicks before the swallow zone and backdrop.
        var chevR = 18f * scale;
        var midY = (areaMin.Y + areaMax.Y) * 0.5f;
        CircleButton(dl, new Vector2(areaMin.X + chevR + 4f * scale, midY), chevR,
            FontAwesomeIcon.ChevronLeft, "##viewer-prev", "Previous photo",
            images.Count > 1, () => setIndex((index - 1 + images.Count) % images.Count));
        CircleButton(dl, new Vector2(areaMax.X - chevR - 4f * scale, midY), chevR,
            FontAwesomeIcon.ChevronRight, "##viewer-next", "Next photo",
            images.Count > 1, () => setIndex((index + 1) % images.Count));

        var topY = winMin.Y + pad + 14f * scale;
        var xr = 14f * scale;
        var right = winMax.X - pad - xr;
        if (standalone)
        {
            var btnSize = ImGui.GetFrameHeight();
            ImGui.SetCursorScreenPos(new Vector2(winMax.X - pad - btnSize, topY - btnSize * 0.5f));
            if (SpheneUI.Icons.Button(FontAwesomeIcon.Times, width: btnSize))
            {
                onClose();
            }
            SpheneUI.AttachTooltip("Close");
            right = winMax.X - pad - btnSize;
        }
        else
        {
            CircleButton(dl, new Vector2(right, topY), xr, FontAwesomeIcon.Times,
                "##viewer-close", "Close", true, onClose);
            right -= xr * 2f + 8f * scale;
            if (onPopOut != null)
            {
                CircleButton(dl, new Vector2(right, topY), xr, FontAwesomeIcon.ExternalLinkAlt,
                    "##viewer-popout", "Open in own window", true, onPopOut);
                right -= xr * 2f + 8f * scale;
            }
            if (onEditToggle != null)
            {
                CircleButton(dl, new Vector2(right, topY), xr, FontAwesomeIcon.Pen,
                    "##viewer-edit", "Edit photo", true, onEditToggle, active: editOpen);
            }
        }

        // Swallow zone over the photo - clicks on the image itself do nothing.
        ImGui.SetCursorScreenPos(areaMin);
        ImGui.InvisibleButton("##viewer-img", areaMax - areaMin);

        // Keyboard + wheel navigation - gated on window focus and no text field holding input.
        var typing = ImGui.GetIO().WantTextInput;
        if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
        {
            if (!typing && ImGui.IsKeyPressed(ImGuiKey.LeftArrow)) setIndex((index - 1 + images.Count) % images.Count);
            if (!typing && ImGui.IsKeyPressed(ImGuiKey.RightArrow)) setIndex((index + 1) % images.Count);
            if (ImGui.IsKeyPressed(ImGuiKey.Escape)) open = false;
        }
        if (ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows))
        {
            var wheel = ImGui.GetIO().MouseWheel;
            if (wheel > 0f) setIndex((index - 1 + images.Count) % images.Count);
            if (wheel < 0f) setIndex((index + 1) % images.Count);
        }

        dl.PushClipRect(winMin + new Vector2(pad, pad), new Vector2(right - xr, winMin.Y + pad + topH), true);
        dl.AddText(new Vector2(winMin.X + pad, topY - ImGui.GetTextLineHeight() * 0.5f),
            ImGui.GetColorU32(ImGuiCol.Text), $"{index + 1} / {images.Count}");
        dl.PopClipRect();

        var capY = areaMax.Y + 6f * scale;
        var chromeReserve = 0f;
        var statsEdge = winMax.X - pad;
        if (onLike != null)
        {
            var likeR = 11f * scale;
            var countText = img.LikeCount > 0 ? img.LikeCount.ToString() : string.Empty;
            var countW = countText.Length > 0 ? ImGui.CalcTextSize(countText).X : 0f;
            var likePos = new Vector2(statsEdge - likeR, capY + capH * 0.5f);
            var countPos = new Vector2(
                likePos.X - likeR - 6f * scale - countW,
                likePos.Y - ImGui.GetTextLineHeight() * 0.5f);
            chromeReserve = winMax.X - MathF.Min(likePos.X - likeR, countPos.X);
            statsEdge = MathF.Min(likePos.X - likeR, countPos.X) - 14f * scale;
            LikeButton(dl, likePos, likeR, img.LikedByMe, ease, () => onLike(index));
            if (countText.Length > 0)
            {
                dl.AddText(countPos,
                    SpheneUI.ColorUtils.ToU32(new Vector4(1f, 1f, 1f, 0.9f * ease)), countText);
            }
        }
        if (img.ViewCount is > 0)
        {
            // Passive "unique viewers" chip left of the heart cluster -
            // zero-suppressed like the feed stats line; absent on old servers.
            var viewText = img.ViewCount.Value.ToString();
            var vw = ImGui.CalcTextSize(viewText).X;
            var glyph = FontAwesomeIcon.Eye.ToIconString();
            float gw;
            using (SpheneUI.Icons.PushFont())
            {
                gw = ImGui.CalcTextSize(glyph).X;
            }
            var startX = statsEdge - vw - 4f * scale - gw;
            var textY = capY + capH * 0.5f - ImGui.GetTextLineHeight() * 0.5f;
            var col = SpheneUI.ColorUtils.ToU32(new Vector4(1f, 1f, 1f, 0.7f * ease));
            using (SpheneUI.Icons.PushFont())
            {
                dl.AddText(new Vector2(startX, textY), col, glyph);
            }
            dl.AddText(new Vector2(startX + gw + 4f * scale, textY), col, viewText);
            chromeReserve = winMax.X - startX;
        }
        if (!showEditor && !string.IsNullOrWhiteSpace(img.Caption))
        {
            var capW = ImGui.CalcTextSize(img.Caption).X;
            var cx = winMin.X + (winSize.X - capW) * 0.5f;
            dl.PushClipRect(new Vector2(winMin.X + pad, capY),
                new Vector2(winMax.X - pad - chromeReserve, capY + capH), true);
            dl.AddText(new Vector2(MathF.Max(winMin.X + pad, cx), capY),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextSecondary), img.Caption);
            dl.PopClipRect();
        }

        if (showEditor && drawEditor != null)
        {
            var editMin = new Vector2(winMin.X + pad, capY + capH);
            var editMax = new Vector2(winMax.X - pad, editMin.Y + editH - 6f * scale);
            dl.AddRectFilled(editMin, editMax, SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(SpheneUI.Colors.Surface, 0.94f * ease)), 8f * scale);
            dl.AddRect(editMin, editMax, SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(SpheneUI.Colors.Border, 0.5f * ease)), 8f * scale);
            drawEditor(img, editMin + new Vector2(10f * scale, 8f * scale),
                editMax.X - editMin.X - 20f * scale);
        }

        var stripY = capY + capH + editH;
        var thumb = 44f * scale;
        var gap = 6f * scale;
        var fit = Math.Max(1, (int)((winSize.X - pad * 2f + gap) / (thumb + gap)));
        var half = fit / 2;
        var lo = Math.Clamp(index - half, 0, Math.Max(0, images.Count - fit));
        var hi = Math.Min(images.Count, lo + fit);
        var stripW = (hi - lo) * (thumb + gap) - gap;
        var tx = winMin.X + (winSize.X - stripW) * 0.5f;
        for (var i = lo; i < hi; i++)
        {
            var tMin = new Vector2(tx + (i - lo) * (thumb + gap), stripY);
            var tMax = tMin + new Vector2(thumb, thumb);
            var cur = i == index;
            ImGui.SetCursorScreenPos(tMin);
            if (ImGui.InvisibleButton($"##viewer-thumb{i}", new Vector2(thumb, thumb)))
            {
                setIndex(i);
            }
            var tWrap = SpheneUI.Media.Texture($"{texturePrefix}gallery:{gid}:{images[i].Id}:"
                    + SyncshellCommunityView.MediaVersion(images[i].ImageMediaHash, images[i].ImageBase64),
                SyncshellCommunityView.ResolveBytes(images[i].ImageMediaHash, images[i].ImageBase64));
            if (tWrap != null)
            {
                SpheneUI.Media.ImageInRect(dl, tWrap, tMin, tMax, ImageFit.Cover,
                    tint: cur ? Vector4.One : new Vector4(1f, 1f, 1f, 0.55f), rounding: 6f * scale);
            }
            dl.AddRect(tMin, tMax, SpheneUI.ColorUtils.ToU32(cur
                ? SpheneUI.Palette.CrystalBlue
                : SpheneUI.Colors.Border with { W = 0.3f }), 6f * scale);
        }

        if (closeOnBackdrop)
        {
            ImGui.SetCursorScreenPos(winMin);
            if (ImGui.InvisibleButton("##viewer-bg", winSize))
            {
                open = false;
            }
        }

        return open;
    }

    private static void CircleButton(ImDrawListPtr dl, Vector2 center, float radius,
        FontAwesomeIcon icon, string id, string tooltip, bool enabled, Action onClick,
        bool active = false)
    {
        ImGui.SetCursorScreenPos(center - new Vector2(radius, radius));
        if (ImGui.InvisibleButton(id, new Vector2(radius * 2f, radius * 2f)) && enabled)
        {
            onClick();
        }
        var hovered = enabled && ImGui.IsItemHovered();
        dl.AddCircleFilled(center, radius, SpheneUI.ColorUtils.ToU32(
            active ? SpheneUI.ColorUtils.WithAlpha(SpheneUI.Colors.Accent, hovered ? 0.85f : 0.6f)
                : new Vector4(0f, 0f, 0f, hovered ? 0.75f : enabled ? 0.5f : 0.25f)), 48);
        if (hovered || active)
        {
            dl.AddCircle(center, radius,
                SpheneUI.ColorUtils.ToU32(new Vector4(1f, 1f, 1f, 0.5f)), 48);
        }
        if (hovered)
        {
            SpheneUI.AttachTooltip(tooltip);
        }
        using (SpheneUI.Icons.PushFont())
        {
            var g = icon.ToIconString();
            var gs = ImGui.CalcTextSize(g);
            dl.AddText(center - gs * 0.5f, SpheneUI.ColorUtils.ToU32(
                enabled ? Vector4.One : new Vector4(1f, 1f, 1f, 0.35f)), g);
        }
    }

    /// <summary>Centered "resolving" affordance - a dark chip carrying the compact orbital mark while the full payload lands.</summary>
    private static void DrawLoadingChip(ImDrawListPtr dl, Vector2 center, float scale, float alpha)
    {
        var half = 23f * scale;
        var min = center - new Vector2(half, half);
        var max = center + new Vector2(half, half);
        dl.AddRectFilled(min, max, SpheneUI.ColorUtils.ToU32(
            new Vector4(0f, 0f, 0f, 0.55f * alpha)), 12f * scale);
        dl.AddRect(min, max, SpheneUI.ColorUtils.ToU32(
            new Vector4(1f, 1f, 1f, 0.10f * alpha)), 12f * scale);
        SpheneUI.Loading.Spinner(dl, center, 13f * scale,
            SpheneLoadingTheme.Media, alpha);
    }

    /// <summary>Like heart · fills with the danger/rose tone when liked, pulses on hover.</summary>
    private static void LikeButton(ImDrawListPtr dl, Vector2 center, float radius,
        bool liked, float alpha, Action onClick)
    {
        ImGui.SetCursorScreenPos(center - new Vector2(radius, radius));
        var clicked = ImGui.InvisibleButton("##viewer-like", new Vector2(radius * 2f, radius * 2f));
        var hovered = ImGui.IsItemHovered();
        var t = SpheneUI.Fx.HoverT(ImGui.GetID("##viewer-like"), hovered);
        var heartCol = liked
            ? SpheneUI.Colors.Danger
            : new Vector4(1f, 1f, 1f, 0.85f);
        dl.AddCircleFilled(center, radius, SpheneUI.ColorUtils.ToU32(
            new Vector4(0f, 0f, 0f, (0.5f + 0.25f * t) * alpha)), 48);
        if (liked || hovered)
        {
            dl.AddCircle(center, radius, SpheneUI.ColorUtils.ToU32(
                liked ? heartCol : new Vector4(1f, 1f, 1f, 0.5f * alpha)), 48);
        }
        if (hovered)
        {
            SpheneUI.AttachTooltip(liked ? "Remove your like" : "Like this photo");
        }
        using (SpheneUI.Icons.PushFont())
        {
            var g = FontAwesomeIcon.Heart.ToIconString();
            var gs = ImGui.CalcTextSize(g);
            dl.AddText(center - gs * 0.5f,
                SpheneUI.ColorUtils.ToU32(heartCol with { W = heartCol.W * alpha }), g);
        }
        if (clicked)
        {
            onClick();
        }
    }
}
