using Sphene.API.Dto.Group;
using Sphene.PlayerData.Pairs;
using Sphene.WebAPI;
using Sphene.WebAPI.SignalR.Utils;

namespace Sphene.UI.Panels;

public sealed class FixtureCompactUiPresentationSource : ICompactUiPresentationSource
{
    public required List<Pair> MutableDirectPairs { get; init; }
    public required Dictionary<GroupFullInfoDto, List<Pair>> MutableGroupPairs { get; init; }
    public required Dictionary<Pair, List<GroupFullInfoDto>> MutablePairsWithGroups { get; init; }

    public List<Pair> DirectPairs => MutableDirectPairs;
    public IReadOnlyDictionary<GroupFullInfoDto, List<Pair>> GroupPairs => MutableGroupPairs;
    public IReadOnlyDictionary<Pair, List<GroupFullInfoDto>> PairsWithGroups => MutablePairsWithGroups;
    public int UnseenInboundIndividualPairRequestCount { get; init; }
    public IReadOnlyList<Pair> GetInboundIndividualPairRequestsSnapshot() => [];
    public IReadOnlyList<Pair> GetOutboundIndividualPairRequestsSnapshot() => [];
    public Pair? ConsumeLastAddedUser() => null;

    public required ServerState DisplayServerState { get; init; }
    public required ServerState ServerState { get; init; }
    public required bool IsConnected { get; init; }
    public required bool IsConnectionPaused { get; init; }
    public required bool HasEverConnected { get; init; }
    public required bool IsPostGraceUiHoldActive { get; init; }
    public string PostGraceUiHoldReason { get; init; } = string.Empty;
    public int PostGraceUiHoldStageValue { get; init; }
    public TimeSpan PostGraceUiHoldElapsed { get; init; }
    public TimeSpan InitialConnectElapsed { get; init; }
    public bool IsTransientDisconnectInProgress { get; init; }
    public required bool IsCurrentVersion { get; init; }
    public required Version CurrentClientVersion { get; init; }
    public ClientVersionStatus VersionStatus { get; init; } = ClientVersionStatus.Current;
    public Version InstalledClientVersion { get; init; } = new Version(0, 0, 0);
    public int ServerApiVersion { get; init; }
    public string AuthFailureMessage { get; init; } = string.Empty;
    public required string UID { get; init; }
    public string? OwnAlias { get; init; }
    public string? OwnDisplayName { get; init; }
    public required string DisplayName { get; init; }
    public long? ControlledTextureSizeBytes { get; init; }
    public bool? ControlledTextureConversionActive { get; init; }
    public bool SuppressLiveServicePresentation { get; init; } = true;
}
