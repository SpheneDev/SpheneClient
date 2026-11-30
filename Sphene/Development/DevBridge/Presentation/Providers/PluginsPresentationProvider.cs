using Dalamud.Plugin;
using Microsoft.Extensions.Logging;
using Sphene.DevBridge.Contracts;
using Sphene.Interop.Ipc;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration;

namespace Sphene.Development.DevBridge.Presentation.Providers;

/// <summary>Projects third-party plugin integration availability. Presence
/// and API versions are public local facts - no personal data involved.</summary>
[PresentationDependency("plugins.entries")]
[PresentationDependency("plugins.version-detail")]
[PresentationDependency("plugins.missing-entries")]
[PresentationDependency("plugins.triggers")]
[PresentationDependency("avail.plugin-runtime")]
[PresentationTrigger(typeof(PenumbraInitializedMessage))]
[PresentationTrigger(typeof(PenumbraDisposedMessage))]
[PresentationTrigger(typeof(GlamourerChangedMessage))]
[PresentationTrigger(typeof(CustomizePlusMessage))]
[PresentationTrigger(typeof(HeelsOffsetMessage))]
[PresentationTrigger(typeof(HonorificMessage))]
[PresentationTrigger(typeof(HonorificReadyMessage))]
[PresentationTrigger(typeof(MoodlesMessage))]
[PresentationTrigger(typeof(PetNamesMessage))]
[PresentationTrigger(typeof(PetNamesReadyMessage))]
[PresentationTrigger(typeof(BypassEmoteMessage))]
[PresentationTrigger(typeof(BypassEmoteReadyMessage))]
[PresentationTrigger(typeof(BypassEmoteUpdateMessage))]
[PresentationTrigger(typeof(LifestreamTravelStateChangedMessage))]
[PresentationTrigger(typeof(DelayedFrameworkUpdateMessage))]
[PresentationTrigger(typeof(RefreshUiMessage))]
internal sealed class PluginsPresentationProvider : PresentationProviderBase
{
    private readonly IpcManager _ipcManager;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly SpheneConfigService _configService;

    public PluginsPresentationProvider(
        ILogger<PluginsPresentationProvider> logger,
        SpheneMediator mediator,
        IpcManager ipcManager,
        IDalamudPluginInterface pluginInterface,
        SpheneConfigService configService)
        : base(logger, mediator)
    {
        _ipcManager = ipcManager;
        _pluginInterface = pluginInterface;
        _configService = configService;
        SubscribeDirty<PenumbraInitializedMessage>();
        SubscribeDirty<PenumbraDisposedMessage>();
        SubscribeDirty<GlamourerChangedMessage>();
        SubscribeDirty<CustomizePlusMessage>();
        SubscribeDirty<HeelsOffsetMessage>();
        SubscribeDirty<HonorificMessage>();
        SubscribeDirty<HonorificReadyMessage>();
        SubscribeDirty<MoodlesMessage>();
        SubscribeDirty<PetNamesMessage>();
        SubscribeDirty<PetNamesReadyMessage>();
        SubscribeDirty<BypassEmoteMessage>();
        SubscribeDirty<BypassEmoteReadyMessage>();
        SubscribeDirty<BypassEmoteUpdateMessage>();
        SubscribeDirty<LifestreamTravelStateChangedMessage>();
        // IPC availability for callers without readiness messages is poll-based
        // (IpcManager.PeriodicApiStateCheck rides DelayedFrameworkUpdateMessage) -
        // mark dirty on the same cadence so projections follow the poll.
        SubscribeDirty<DelayedFrameworkUpdateMessage>();
        SubscribeDirty<RefreshUiMessage>();
    }

    public override string ProviderId => DevBridgePresentationContract.PluginsProvider;

    protected override string? BuildStateJson()
    {
        RefreshState = "ready";
        IsPartial = false;
        var entries = new List<PresentationPluginEntry>
        {
            Entry("Penumbra", _ipcManager.Penumbra, "Penumbra", "gate >=1.2.0.22"),
            Entry("Glamourer", _ipcManager.Glamourer, "Glamourer", "gate >=1.3.0.10"),
            Entry("CustomizePlus", _ipcManager.CustomizePlus, "CustomizePlus", "gate (6, >=0)"),
            Entry("Honorific", _ipcManager.Honorific, "Honorific", "gate (3, >=1)"),
            Entry("SimpleHeels", _ipcManager.Heels, "SimpleHeels", "gate (2, >=4)"),
            Entry("Moodles", _ipcManager.Moodles, "Moodles", "gate >=4"),
            Entry("Brio", _ipcManager.Brio, "Brio", "gate major==3"),
            Entry("BypassEmote", _ipcManager.BypassEmote, "BypassEmote", "gate >=(3,0)"),
            Entry("PetRenamer", _ipcManager.PetNames, "PetRenamer", "gate (4, >=0)"),
            Entry("Lifestream", _ipcManager.Lifestream, "Lifestream", "signal only"),
            ShrinkUEntry(),
        };
        return Serialize(new PresentationPluginsState(entries.ToArray()));
    }

    private PresentationPluginEntry Entry(string name, IIpcCaller? caller, string internalName, string gate)
    {
        var installed = _pluginInterface.InstalledPlugins
            .FirstOrDefault(p => string.Equals(p.InternalName, internalName, StringComparison.OrdinalIgnoreCase));
        var version = caller?.ApiVersionDetail ?? installed?.Version?.ToString();
        var detail = caller?.ApiVersionDetail != null
            ? gate + " (api " + caller.ApiVersionDetail + ")"
            : gate;
        return new PresentationPluginEntry(name, caller?.APIAvailable ?? false, version, detail);
    }

    private PresentationPluginEntry ShrinkUEntry()
        => new("ShrinkU",
            _configService.Current.EnableShrinkUIntegration,
            typeof(ShrinkU.Plugin).Assembly.GetName().Version?.ToString(),
            "integrated plugin (no ipc gate)");
}
