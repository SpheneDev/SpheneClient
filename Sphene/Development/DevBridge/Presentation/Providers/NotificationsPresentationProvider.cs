using Microsoft.Extensions.Logging;
using Sphene.DevBridge.Contracts;
using Sphene.Services;
using Sphene.Services.Mediator;

namespace Sphene.Development.DevBridge.Presentation.Providers;

/// <summary>Projects the notification inbox (pending actionable items).
/// Message contents never enter the contract - only kinds, length-preserving
/// redacted titles and timestamps.</summary>
[PresentationDependency("notif.entries")]
[PresentationDependency("notif.unread-accuracy")]
[PresentationDependency("notif.action-payload")]
[PresentationTrigger(typeof(UserNotificationReceivedMessage))]
[PresentationTrigger(typeof(RefreshUiMessage))]
[PresentationTrigger(typeof(ConnectedMessage))]
[PresentationTrigger(typeof(DisconnectedMessage))]
internal sealed class NotificationsPresentationProvider : PresentationProviderBase
{
    private readonly NotificationInboxService _inbox;

    public NotificationsPresentationProvider(ILogger<NotificationsPresentationProvider> logger, SpheneMediator mediator, NotificationInboxService inbox)
        : base(logger, mediator)
    {
        _inbox = inbox;
        SubscribeDirty<UserNotificationReceivedMessage>();
        SubscribeDirty<RefreshUiMessage>();
        SubscribeDirty<ConnectedMessage>();
        SubscribeDirty<DisconnectedMessage>();
    }

    public override string ProviderId => DevBridgePresentationContract.NotificationsProvider;

    protected override string? BuildStateJson()
    {
        IReadOnlyList<InboxItem> items;
        try
        {
            items = _inbox.GetItems();
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Development notifications projection could not read the inbox");
            RefreshState = "error";
            return Serialize(new PresentationNotificationsState(0, 0, [], IsUnloaded: true));
        }

        RefreshState = "ready";
        IsPartial = false;
        // The inbox only stores pending/unread items, so every transported
        // entry is unread and UnreadCount is the full item count - not the
        // capped entry slice.
        var entries = items.Take(64).Select(item => new PresentationNotificationEntry(
            PresentationSanitizer.Pseudonym(item.Id),
            item.Kind.ToString(),
            PresentationSanitizer.Redact(item.Title),
            IsUnread: true,
            item.Timestamp,
            item.Actor == null ? null : PresentationSanitizer.Pseudonym(item.Actor.UID),
            string.IsNullOrWhiteSpace(item.GroupGid) ? null : PresentationSanitizer.GroupPseudonym(item.GroupGid),
            item.Source,
            string.IsNullOrWhiteSpace(item.Detail) ? null : PresentationSanitizer.Redact(item.Detail),
            ActionKind(item))).ToArray();
        return Serialize(new PresentationNotificationsState(items.Count, items.Count, entries, IsUnloaded: false));
    }

    /// <summary>Semantic row action - payload objects stay client-side, only
    /// the action category travels so hosts can route the row correctly.</summary>
    private static string ActionKind(InboxItem item) => item.Kind switch
    {
        InboxKind.ModTransferDone => DevBridgePresentationContract.NotificationActionOpenDownloads,
        InboxKind.Update => DevBridgePresentationContract.NotificationActionViewUpdate,
        InboxKind.AreaBoundConsent => DevBridgePresentationContract.NotificationActionReviewConsent,
        InboxKind.Chat => DevBridgePresentationContract.NotificationActionOpenChat,
        InboxKind.Announcement => DevBridgePresentationContract.NotificationActionReadAnnouncement,
        _ => DevBridgePresentationContract.NotificationActionNone,
    };
}
