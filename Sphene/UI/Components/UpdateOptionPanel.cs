using Dalamud.Interface;
using Sphene.SpheneConfiguration;
using Sphene.SpheneConfiguration.Configurations;
using Sphene.Services.Mediator;
using Sphene.UI.Design;

namespace Sphene.UI.Components;

public static class UpdateOptionPanel
{
    public sealed record ReleaseOptionGroup(string Tag, IReadOnlyList<Link> Links);
    private sealed record ReleaseDefinition(string Tag, IReadOnlyList<Link> Links);

    public enum Link
    {
        ReopenSpheneHubOnStartup,
        IconNotificationBubble,
        ChatGifs,
        ChatNotificationSound,
        SupporterNameplateIndicators,
        SupporterIconSize
    }

    public enum OptionCategory
    {
        Interface,
        Chat,
        SupporterNameplates
    }

    public sealed record CategoryInfo(OptionCategory Category, string Title, FontAwesomeIcon Icon, string Description);

    private static readonly IReadOnlySet<Link> SupporterFeatureLinks = new HashSet<Link>
    {
        Link.SupporterNameplateIndicators,
        Link.SupporterIconSize
    };

    /// <summary>First-seen date of a release tag, if the panel recorded one.</summary>
    public static DateTime? ReleaseDate(string tag, SpheneConfigService configService)
        => configService.Current.ReleaseSeenDates.TryGetValue(tag, out var d) ? d : null;

    private static readonly ReleaseDefinition[] Releases =
    [
        new("v.2.0.0.0",
        [
            // Interface
            Link.ReopenSpheneHubOnStartup,
            Link.IconNotificationBubble,
            // Chat
            Link.ChatGifs,
            Link.ChatNotificationSound,
            // Supporter nameplates
            Link.SupporterNameplateIndicators,
            Link.SupporterIconSize
        ]),
    ];

    private static readonly IReadOnlyDictionary<Link, OptionCategory> LinkCategories = new Dictionary<Link, OptionCategory>
    {
        [Link.ReopenSpheneHubOnStartup] = OptionCategory.Interface,
        [Link.IconNotificationBubble] = OptionCategory.Interface,
        [Link.ChatGifs] = OptionCategory.Chat,
        [Link.ChatNotificationSound] = OptionCategory.Chat,
        [Link.SupporterNameplateIndicators] = OptionCategory.SupporterNameplates,
        [Link.SupporterIconSize] = OptionCategory.SupporterNameplates
    };

    private static readonly IReadOnlyDictionary<OptionCategory, CategoryInfo> CategoryInfos = new Dictionary<OptionCategory, CategoryInfo>
    {
        [OptionCategory.Interface] = new(OptionCategory.Interface, "Interface",
            FontAwesomeIcon.Desktop, "General interface and window behavior."),
        [OptionCategory.Chat] = new(OptionCategory.Chat, "Chat",
            FontAwesomeIcon.Comments, "Media and notification behavior in private chat."),
        [OptionCategory.SupporterNameplates] = new(OptionCategory.SupporterNameplates, "Supporter Nameplates",
            FontAwesomeIcon.Crown, "How supporter nameplates render on your screen.")
    };

    private static readonly IReadOnlyDictionary<Link, string> LinkTitles = new Dictionary<Link, string>
    {
        [Link.ReopenSpheneHubOnStartup] = "Reopen Sphene Hub on Startup",
        [Link.IconNotificationBubble] = "Icon Notification Bubble",
        [Link.ChatGifs] = "External GIF & Sticker Media",
        [Link.ChatNotificationSound] = "Private Message Sound & Toasts",
        [Link.SupporterNameplateIndicators] = "Nameplate Indicators & Sphene Icon",
        [Link.SupporterIconSize] = "Supporter Icon Size"
    };

    private static readonly IReadOnlyDictionary<Link, string> LinkDefaultHints = new Dictionary<Link, string>
    {
        [Link.ReopenSpheneHubOnStartup] = "default: off",
        [Link.IconNotificationBubble] = "default: on",
        [Link.ChatGifs] = "default: on",
        [Link.ChatNotificationSound] = "default: Wind Bells",
        [Link.SupporterNameplateIndicators] = "default: on",
        [Link.SupporterIconSize] = "default: 150%"
    };

    private static readonly IReadOnlyDictionary<Link, Action<SpheneConfigService, UiSharedService, SpheneMediator>> LinkDrawers
        = new Dictionary<Link, Action<SpheneConfigService, UiSharedService, SpheneMediator>>
    {
        [Link.ReopenSpheneHubOnStartup] = (configService, _, _) =>
        {
            var reopen = configService.Current.ReopenSpheneHubOnStartup;
            if (SpheneUI.Controls.Toggle("Reopen Sphene Hub on startup##UpdateOptionReopenSpheneHubOnStartup", ref reopen,
                    inlineHint: GetDefaultHint(Link.ReopenSpheneHubOnStartup)))
            {
                configService.Current.ReopenSpheneHubOnStartup = reopen;
                configService.Save();
            }
        },
        [Link.IconNotificationBubble] = (configService, _, _) =>
        {
            var bubble = configService.Current.ShowIconNotificationBubble;
            if (SpheneUI.Controls.Toggle("Icon notification bubble##UpdateOptionIconBubble", ref bubble,
                    inlineHint: GetDefaultHint(Link.IconNotificationBubble)))
            {
                configService.Current.ShowIconNotificationBubble = bubble;
                configService.Save();
            }
            SpheneUI.Text.MutedWrapped("Click for the inbox - right-click the floating icon for the quick panel.");
        },
        [Link.ChatGifs] = (configService, _, _) =>
        {
            ChatOptionBlock.DrawExternalMediaOption(configService, "UpdateOptionChatExternalMedia");
            ChatOptionBlock.DrawGifAnimationOption(configService, "UpdateOptionChatGifAnimation");
            SpheneUI.Text.MutedWrapped("GIF sending is rolled out gradually by the server.");
        },
        [Link.ChatNotificationSound] = (configService, _, _) =>
        {
            ChatOptionBlock.DrawNotificationSoundEnabledOption(configService, "UpdateOptionChatNotificationSoundEnabled");
            ChatOptionBlock.DrawToastNotificationsOption(configService, "UpdateOptionChatToastNotifications");
        },
        [Link.SupporterNameplateIndicators] = (configService, uiShared, _) =>
        {
            SupporterNameplateOptionBlock.DrawShowSupporterNameplateOption(configService, uiShared, "UpdateOptionShowSupporterNameplate");
            SupporterNameplateOptionBlock.DrawSupporterIconOverlayOption(configService, uiShared, "UpdateOptionSupporterIconOverlay");
            SupporterNameplateOptionBlock.DrawSupporterIconLabelOption(configService, uiShared, "UpdateOptionSupporterIconLabel");
        },
        [Link.SupporterIconSize] = (configService, _, _) =>
        {
            var percent = configService.Current.SupporterIconSizePercent;
            if (SpheneUI.Controls.SliderInt("##UpdateOptionSupporterIconSize", ref percent, 50, 200, "%d%%"))
            {
                configService.Current.SupporterIconSizePercent = percent;
                configService.Save();
            }
        }
    };

    public static string GetTitle(Link link)
        => LinkTitles.TryGetValue(link, out var title) ? title : "Option";

    /// <summary>Short default-value hint rendered muted next to the entry
    /// heading, or empty when the entry declares none.</summary>
    public static string GetDefaultHint(Link link)
        => LinkDefaultHints.TryGetValue(link, out var hint) ? hint : string.Empty;

    /// <summary>Entries whose drawer is a single self-titled row: the row
    /// label already carries the feature name, so the group heading would
    /// only duplicate it. Multi-control entries keep their heading.</summary>
    public static bool IsSingleRowEntry(Link link)
        => link is Link.ReopenSpheneHubOnStartup or Link.IconNotificationBubble;

    public static CategoryInfo? GetCategoryInfo(Link link)
        => LinkCategories.TryGetValue(link, out var category) && CategoryInfos.TryGetValue(category, out var info)
            ? info
            : null;

    /// <summary>Groups ordered links by their category, preserving the order
    /// of first appearance - categories interleaved in the source stay in
    /// one group each. Categories without links are omitted.</summary>
    public static IReadOnlyList<(CategoryInfo Info, IReadOnlyList<Link> Links)> GroupByCategory(IReadOnlyList<Link> links)
    {
        var groups = new List<(CategoryInfo Info, List<Link> Links)>();
        foreach (var link in links)
        {
            var info = GetCategoryInfo(link);
            if (info == null)
            {
                continue;
            }

            var group = groups.Find(g => g.Info.Category == info.Category);
            if (group.Links == null)
            {
                group = (info, new List<Link>());
                groups.Add(group);
            }

            group.Links.Add(link);
        }

        return [.. groups.Select(g => (g.Info, (IReadOnlyList<Link>)g.Links))];
    }

    public static IReadOnlyList<ReleaseOptionGroup> GetPendingReleaseGroups(SpheneConfigService configService, bool supporterFeaturesEnabled)
    {
        var seenTags = GetSeenTags(configService);
        return
        [
            .. Releases
                .Where(release => !seenTags.Contains(release.Tag))
                .Select(release => new ReleaseOptionGroup(release.Tag, FilterLinks(release.Links, supporterFeaturesEnabled)))
                .Where(group => group.Links.Count > 0)
        ];
    }

    /// <summary>All release tags known to the panel, in definition order.</summary>
    public static IReadOnlyList<string> GetKnownTags()
        => [.. Releases.Select(release => release.Tag)];

    /// <summary>The group of one specific tag regardless of its seen state,
    /// or null when the tag is unknown or carries no visible links.</summary>
    public static ReleaseOptionGroup? GetReleaseGroup(string tag, bool supporterFeaturesEnabled)
    {
        foreach (var release in Releases)
        {
            if (!string.Equals(release.Tag, tag, StringComparison.Ordinal))
            {
                continue;
            }

            var links = FilterLinks(release.Links, supporterFeaturesEnabled);
            return links.Count > 0 ? new ReleaseOptionGroup(release.Tag, links) : null;
        }

        return null;
    }

    private static IReadOnlyList<Link> FilterLinks(IReadOnlyList<Link> links, bool supporterFeaturesEnabled)
    {
        if (supporterFeaturesEnabled)
        {
            return links;
        }

        return [.. links.Where(link => !SupporterFeatureLinks.Contains(link))];
    }

    public static IReadOnlyList<Link> GetVisibleLinks(SpheneConfigService configService, bool supporterFeaturesEnabled)
    {
        return
        [
            .. GetPendingReleaseGroups(configService, supporterFeaturesEnabled)
                .SelectMany(release => release.Links)
                .Distinct()
        ];
    }

    public static void DrawByLink(Link link, SpheneConfigService configService, UiSharedService uiShared, SpheneMediator mediator, bool supporterFeaturesEnabled)
    {
        if (!supporterFeaturesEnabled && SupporterFeatureLinks.Contains(link))
        {
            return;
        }

        if (LinkDrawers.TryGetValue(link, out var drawer))
        {
            drawer(configService, uiShared, mediator);
        }
    }

    public static bool HasUnseenTag(SpheneConfigService configService, bool supporterFeaturesEnabled)
    {
        return GetPendingReleaseGroups(configService, supporterFeaturesEnabled).Count > 0;
    }

    public static void MarkCurrentTagAsSeen(SpheneConfigService configService, bool supporterFeaturesEnabled)
    {
        var seenTags = GetSeenTags(configService);
        var latestSeenTag = configService.Current.LastSeenNewOptionsTag;
        var pendingReleases = GetPendingReleaseGroups(configService, supporterFeaturesEnabled);

        var seenNow = DateTime.UtcNow;
        foreach (var release in pendingReleases)
        {
            seenTags.Add(release.Tag);
            latestSeenTag = release.Tag;
            if (!configService.Current.ReleaseSeenDates.ContainsKey(release.Tag))
            {
                configService.Current.ReleaseSeenDates[release.Tag] = seenNow;
            }
        }

        configService.Current.SeenNewOptionsTags = GetOrderedSeenTags(seenTags);
        configService.Current.LastSeenNewOptionsTag = latestSeenTag;
        configService.Save();
    }

    private static HashSet<string> GetSeenTags(SpheneConfigService configService)
    {
        var seenTags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tag in configService.Current.SeenNewOptionsTags)
        {
            if (!string.IsNullOrWhiteSpace(tag))
            {
                seenTags.Add(tag);
            }
        }

        var lastSeenTag = configService.Current.LastSeenNewOptionsTag;
        if (!string.IsNullOrWhiteSpace(lastSeenTag))
        {
            seenTags.Add(lastSeenTag);
        }

        return seenTags;
    }

    private static List<string> GetOrderedSeenTags(HashSet<string> seenTags)
    {
        var orderedReleaseTags = Releases
            .Select(release => release.Tag)
            .Where(seenTags.Contains);

        return [.. orderedReleaseTags, .. seenTags.Except(orderedReleaseTags, StringComparer.Ordinal)];
    }
}
