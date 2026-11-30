using Microsoft.Extensions.Logging;
using Sphene.DevBridge.Contracts;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.WebAPI;

namespace Sphene.Development.DevBridge.Presentation.Providers;

/// <summary>Projects the server connection state already maintained by the
/// ApiController. Never performs network traffic of its own.</summary>
[PresentationDependency("runtime.connection-state")]
[PresentationDependency("connection.pause-state")]
[PresentationDependency("connection.user-roles")]
[PresentationDependency("connection.own-identity")]
[PresentationDependency("connection.online-users")]
[PresentationDependency("connection.version")]
[PresentationDependency("connection.server-name")]
[PresentationDependency("connection.auth-failure")]
[PresentationDependency("connection.connected-services")]
[PresentationDependency("connection.own-media")]
[PresentationDependency("connection.area-syncshell-flags")]
[PresentationDependency("server.capabilities")]
[PresentationDependency("avail.connection-gating")]
[PresentationTrigger(typeof(ConnectedMessage))]
[PresentationTrigger(typeof(DisconnectedMessage))]
[PresentationTrigger(typeof(HubReconnectingMessage))]
[PresentationTrigger(typeof(HubReconnectedMessage))]
[PresentationTrigger(typeof(RefreshUiMessage))]
[PresentationTrigger(typeof(AreaBoundLocationChangedMessage))]
internal sealed class ServerConnectionPresentationProvider : PresentationProviderBase
{
    private readonly ApiController _apiController;
    private readonly SpheneProfileManager _profileManager;
    private readonly DevBridgePresentationMediaService _media;
    private readonly CharacterAnalyzer _characterAnalyzer;
    private readonly AreaBoundSyncshellService _areaBoundSyncshells;

    public ServerConnectionPresentationProvider(ILogger<ServerConnectionPresentationProvider> logger, SpheneMediator mediator, ApiController apiController, SpheneProfileManager profileManager, DevBridgePresentationMediaService media, CharacterAnalyzer characterAnalyzer, AreaBoundSyncshellService areaBoundSyncshells)
        : base(logger, mediator)
    {
        _apiController = apiController;
        _profileManager = profileManager;
        _media = media;
        _characterAnalyzer = characterAnalyzer;
        _areaBoundSyncshells = areaBoundSyncshells;
        SubscribeDirty<ConnectedMessage>();
        SubscribeDirty<DisconnectedMessage>();
        SubscribeDirty<HubReconnectingMessage>();
        SubscribeDirty<HubReconnectedMessage>();
        SubscribeDirty<RefreshUiMessage>();
        SubscribeDirty<AreaBoundLocationChangedMessage>();
    }

    public override string ProviderId => DevBridgePresentationContract.ServerConnectionProvider;

    private static string RedactServerShard(string? shard)
        => string.IsNullOrWhiteSpace(shard) ? string.Empty : shard;

    protected override string? BuildStateJson()
    {
        var serverState = _apiController.ServerState;
        RefreshState = "ready";
        IsPartial = false;
        var ownProfile = string.IsNullOrWhiteSpace(_apiController.UID)
            ? null
            : _profileManager.GetCachedRenderableProfile(new Sphene.API.Data.UserData(_apiController.UID));
        var media = _media.RegisterProfileMedia(_apiController.UID, isOwner: true, ownProfile);
        // Server-advertised capabilities only exist while the client holds an
        // authorized ServerInfo DTO (non-empty UID). Without one the field
        // stays null = unknown; consumers must never see a fabricated limit.
        var serverInfo = string.IsNullOrWhiteSpace(_apiController.UID) ? null : _apiController.ServerInfo;
        var capabilities = serverInfo == null ? null : new PresentationServerCapabilities(
            serverInfo.MaxGroupUserCount,
            serverInfo.MaxGroupsCreatedByUser,
            serverInfo.MaxGroupsJoinedByUser,
            serverInfo.MaxCharaData,
            serverInfo.MaxCharaDataVanity,
            serverInfo.PublicProfilesEnabled,
            serverInfo.GifEnabled,
            serverInfo.GifTestKeyLimit,
            serverInfo.FileServerAddress != null,
            serverInfo.FileServerFallbackAddress != null);
        var ownTextureBytes = 0L;
        foreach (var objectKindData in _characterAnalyzer.LastAnalysis.Values)
        {
            foreach (var fileEntry in objectKindData.Values)
            {
                if (fileEntry.FileType.Equals("tex", StringComparison.OrdinalIgnoreCase)) ownTextureBytes += fileEntry.OriginalSize;
            }
        }
        var state = new PresentationServerConnectionState(
            serverState.ToString(),
            _apiController.DisplayServerState.ToString(),
            _apiController.IsConnected,
            _apiController.IsConnectionPaused,
            _apiController.HasEverConnected,
            _apiController.IsPostGraceUiHoldActive,
            _apiController.IsPostGraceUiHoldActive ? _apiController.PostGraceUiHoldReason : null,
            _apiController.IsAdmin,
            _apiController.IsModerator,
            _apiController.IsSupporter,
            _apiController.SupporterTrialActive,
            _apiController.SupporterFeaturesEnabled,
            _apiController.RequiresAliasSetup,
            _apiController.OnlineUsers,
            _apiController.CurrentClientVersion?.ToString(),
            _apiController.IsCurrentVersion,
            RedactServerShard(_apiController.ServerInfo?.ShardName),
            string.IsNullOrWhiteSpace(_apiController.UID) ? null : PresentationSanitizer.Pseudonym(_apiController.UID),
            PresentationSanitizer.RedactOrNull(_apiController.OwnDisplayName),
            PresentationSanitizer.RedactOrNull(_apiController.OwnAlias),
            string.IsNullOrWhiteSpace(_apiController.AuthFailureMessage) ? null : "authentication failure (details redacted)",
            1,
            _apiController.OwnDisplayName,
            _apiController.OwnAlias,
            ownProfile?.StatusMessage,
            ownProfile?.Theme,
            media.AvatarHash,
            media.BannerHash,
            media.RowImageHash,
            ownTextureBytes,
            typeof(ServerConnectionPresentationProvider).Assembly.GetName().Version?.ToString(),
            _areaBoundSyncshells.HasAvailableAreaSyncshells(),
            _areaBoundSyncshells.IsInAreaSyncshellInCurrentLocation(),
            _areaBoundSyncshells.HasAnyAreaSyncshellsInCurrentLocation(),
            capabilities);
        return Serialize(state);
    }
}
