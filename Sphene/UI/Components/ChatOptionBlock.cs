using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Sphene.SpheneConfiguration;
using Sphene.UI.Design;

namespace Sphene.UI.Components;

/// <summary>Settings rows for private chat (external GIF media, animation).</summary>
public static class ChatOptionBlock
{
    public static void DrawExternalMediaOption(SpheneConfigService configService, string blockId = "ChatExternalMedia")
    {
        var enabled = configService.Current.ChatExternalMediaEnabled;
        if (SpheneUI.Controls.Toggle("Load external GIFs and stickers (KLIPY)##" + blockId, ref enabled))
        {
            configService.Current.ChatExternalMediaEnabled = enabled;
            configService.Save();
        }
        SpheneUI.Controls.HelpText("GIF and sticker search sends your query to KLIPY and media loading contacts KLIPY's servers. Message contents stay end-to-end encrypted - only the search text and media ids leave this device.");
    }

    public static void DrawGifAnimationOption(SpheneConfigService configService, string blockId = "ChatGifAnimation")
    {
        var enabled = configService.Current.ChatGifAnimation;
        if (SpheneUI.Controls.Toggle("Animate GIFs in chat##" + blockId, ref enabled))
        {
            configService.Current.ChatGifAnimation = enabled;
            configService.Save();
        }
        SpheneUI.Controls.HelpText("Reduced-motion mode: when off, GIFs render their first frame as a static image.");
    }

    public static void DrawToastNotificationsOption(SpheneConfigService configService, string blockId = "ChatToastNotifications")
    {
        var enabled = configService.Current.ChatToastNotificationsEnabled;
        if (SpheneUI.Controls.Toggle("Show a toast for the first unread message##" + blockId, ref enabled))
        {
            configService.Current.ChatToastNotificationsEnabled = enabled;
            configService.Save();
        }
        SpheneUI.Controls.HelpText("Unread inbox rows and conversation badges still appear when toast popups are off. The toast uses your Info notification channel settings.");
    }

    public static void DrawNotificationSoundEnabledOption(SpheneConfigService configService, string blockId = "ChatNotificationSoundEnabled")
    {
        var enabled = configService.Current.ChatNotificationSound.Enabled;
        if (SpheneUI.Controls.Toggle("Enable private message sound##" + blockId, ref enabled))
        {
            configService.Current.ChatNotificationSound.Enabled = enabled;
            configService.Save();
        }
        SpheneUI.Controls.HelpText("Master switch for the private-message sound. Choose the sound, output mode and volume in Settings > Chat.");
    }

    /// <summary>Favorite-GIF count plus a clear action. The favorites list is
    /// a metadata reference (provider id + rendition URLs), never media.</summary>
    public static void DrawGifFavoritesOption(SpheneConfigService configService, string blockId = "ChatGifFavorites")
    {
        var count = configService.Current.GifFavorites.Count;
        ImGui.AlignTextToFramePadding();
        SpheneUI.Text.Muted(count == 0
            ? "No favorites pinned"
            : count + " favorite" + (count == 1 ? "" : "s") + " pinned");
        ImGui.SameLine();
        using (ImRaii.Disabled(count == 0))
        {
            if (SpheneUI.Controls.SmallButton("Clear##" + blockId))
            {
                configService.Current.GifFavorites.Clear();
                configService.Save();
            }
        }
        SpheneUI.Controls.HelpText("Star a GIF or sticker in the picker's grid or preview to pin it under the Favorites tab. Favorites store the provider reference only - never the media itself.");
    }
}
