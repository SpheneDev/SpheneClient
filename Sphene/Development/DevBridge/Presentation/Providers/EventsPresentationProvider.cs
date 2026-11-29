using Microsoft.Extensions.Logging;
using Sphene.DevBridge.Contracts;
using Sphene.Services.Mediator;

namespace Sphene.Development.DevBridge.Presentation.Providers;

/// <summary>Events are acquired lazily per syncshell when the production UI
/// opens them; no reusable application-state cache exists yet. The provider
/// therefore reports the domain as unloaded instead of synthesizing data or
/// issuing additional server requests.</summary>
[PresentationDependency("events.entries")]
internal sealed class EventsPresentationProvider : PresentationProviderBase
{
    public EventsPresentationProvider(ILogger<EventsPresentationProvider> logger, SpheneMediator mediator)
        : base(logger, mediator)
    {
    }

    public override string ProviderId => DevBridgePresentationContract.EventsProvider;

    protected override string? BuildStateJson()
    {
        RefreshState = "unloaded";
        IsPartial = true;
        return Serialize(new PresentationEventsState([], IsUnloaded: true));
    }
}
