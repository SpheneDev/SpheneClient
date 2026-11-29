using Microsoft.Extensions.Logging;
using Sphene.DevBridge.Contracts;
using Sphene.Interop.Ipc;
using Sphene.Services.Mediator;

namespace Sphene.Development.DevBridge.Presentation.Providers;

/// <summary>Projects third-party plugin integration availability. Presence
/// and API versions are public local facts - no personal data involved.</summary>
internal sealed class PluginsPresentationProvider : PresentationProviderBase
{
    private readonly IpcManager _ipcManager;

    public PluginsPresentationProvider(ILogger<PluginsPresentationProvider> logger, SpheneMediator mediator, IpcManager ipcManager)
        : base(logger, mediator)
    {
        _ipcManager = ipcManager;
        SubscribeDirty<PenumbraInitializedMessage>();
        SubscribeDirty<PenumbraDisposedMessage>();
        SubscribeDirty<RefreshUiMessage>();
    }

    public override string ProviderId => DevBridgePresentationContract.PluginsProvider;

    protected override string? BuildStateJson()
    {
        RefreshState = "ready";
        IsPartial = false;
        var entries = new List<PresentationPluginEntry>
        {
            Entry("Penumbra", _ipcManager.Penumbra),
            Entry("Glamourer", _ipcManager.Glamourer),
            Entry("CustomizePlus", _ipcManager.CustomizePlus),
            Entry("Honorific", _ipcManager.Honorific),
            Entry("SimpleHeels", _ipcManager.Heels),
            Entry("Moodles", _ipcManager.Moodles),
            Entry("Brio", _ipcManager.Brio),
            Entry("BypassEmote", _ipcManager.BypassEmote),
        };
        return Serialize(new PresentationPluginsState(entries.ToArray()));
    }

    private static PresentationPluginEntry Entry(string name, IIpcCaller? caller)
        => new(name, caller?.APIAvailable ?? false, null, null);
}
