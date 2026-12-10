using Sphene.API.Dto.Group;
using Sphene.PlayerData.Pairs;
using Sphene.WebAPI;
using Sphene.WebAPI.SignalR.Utils;

namespace Sphene.UI.Panels;

public sealed class LiveCompactUiPresentationSource : ICompactUiPresentationSource
{
    private readonly ApiController _apiController;
    private readonly PairManager _pairManager;

    public LiveCompactUiPresentationSource(ApiController apiController, PairManager pairManager)
    {
        _apiController = apiController;
        _pairManager = pairManager;
    }

    public List<Pair> DirectPairs => _pairManager.DirectPairs;
    public IReadOnlyDictionary<GroupFullInfoDto, List<Pair>> GroupPairs => _pairManager.GroupPairs;
    public IReadOnlyDictionary<Pair, List<GroupFullInfoDto>> PairsWithGroups => _pairManager.PairsWithGroups;
    public int UnseenInboundIndividualPairRequestCount => _pairManager.UnseenInboundIndividualPairRequestCount;
    public IReadOnlyList<Pair> GetInboundIndividualPairRequestsSnapshot() => _pairManager.GetInboundIndividualPairRequestsSnapshot();
    public IReadOnlyList<Pair> GetOutboundIndividualPairRequestsSnapshot() => _pairManager.GetOutboundIndividualPairRequestsSnapshot();

    public Pair? ConsumeLastAddedUser()
    {
        var pair = _pairManager.LastAddedUser;
        _pairManager.LastAddedUser = null;
        return pair;
    }

    public ServerState DisplayServerState => _apiController.DisplayServerState;
    public ServerState ServerState => _apiController.ServerState;
    public bool IsConnected => _apiController.IsConnected;
    public bool IsConnectionPaused => _apiController.IsConnectionPaused;
    public bool HasEverConnected => _apiController.HasEverConnected;
    public bool IsPostGraceUiHoldActive => _apiController.IsPostGraceUiHoldActive;
    public string PostGraceUiHoldReason => _apiController.PostGraceUiHoldReason;
    public int PostGraceUiHoldStageValue => _apiController.PostGraceUiHoldStageValue;
    public TimeSpan PostGraceUiHoldElapsed => _apiController.PostGraceUiHoldElapsed;
    public TimeSpan InitialConnectElapsed => _apiController.InitialConnectElapsed;
    public bool IsTransientDisconnectInProgress => _apiController.IsTransientDisconnectInProgress;
    public bool IsCurrentVersion => _apiController.IsCurrentVersion;
    public Version CurrentClientVersion => _apiController.CurrentClientVersion;
    public ClientVersionStatus VersionStatus => _apiController.VersionStatus;
    public Version InstalledClientVersion => _apiController.InstalledClientVersion;
    public int ServerApiVersion => _apiController.ServerApiVersion;
    public string AuthFailureMessage => _apiController.AuthFailureMessage;
    public string UID => _apiController.UID;
    public string? OwnAlias => _apiController.OwnAlias;
    public string? OwnDisplayName => _apiController.OwnDisplayName;
    public string DisplayName => _apiController.DisplayName;
    public long? ControlledTextureSizeBytes => null;
    public bool? ControlledTextureConversionActive => null;
    public bool SuppressLiveServicePresentation => false;
}
