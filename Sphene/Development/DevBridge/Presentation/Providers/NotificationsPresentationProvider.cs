using Microsoft.Extensions.Logging;
using Sphene.DevBridge.Contracts;
using Sphene.Services;
using Sphene.Services.Mediator;

namespace Sphene.Development.DevBridge.Presentation.Providers;

/// <summary>Projects the notification inbox (pending actionable items).
/// Message contents never enter the contract - only kinds, length-preserving
/// redacted titles and timestamps.</summary>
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
        var entries = items.Take(64).Select(item => new PresentationNotificationEntry(
            PresentationSanitizer.Pseudonym(item.Id),
            item.Kind.ToString(),
            PresentationSanitizer.Redact(item.Title),
            IsUnread: true,
            item.Timestamp)).ToArray();
        return Serialize(new PresentationNotificationsState(entries.Length, items.Count, entries, IsUnloaded: false));
    }
}
