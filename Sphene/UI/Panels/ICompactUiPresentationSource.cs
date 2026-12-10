using Sphene.API.Dto.Group;
using Sphene.PlayerData.Pairs;
using Sphene.WebAPI;
using Sphene.WebAPI.SignalR.Utils;

namespace Sphene.UI.Panels;

/// <summary>
/// Read-only presentation boundary consumed by the CompactUI renderer. The
/// production implementation delegates to the live services; development
/// fixtures provide the same narrow shape without replacing those services.
/// Mutating operations intentionally remain outside this boundary.
/// </summary>
public interface ICompactUiPresentationSource
{
    List<Pair> DirectPairs { get; }
    IReadOnlyDictionary<GroupFullInfoDto, List<Pair>> GroupPairs { get; }
    IReadOnlyDictionary<Pair, List<GroupFullInfoDto>> PairsWithGroups { get; }
    int UnseenInboundIndividualPairRequestCount { get; }
    IReadOnlyList<Pair> GetInboundIndividualPairRequestsSnapshot();
    IReadOnlyList<Pair> GetOutboundIndividualPairRequestsSnapshot();
    Pair? ConsumeLastAddedUser();

    ServerState DisplayServerState { get; }
    ServerState ServerState { get; }
    bool IsConnected { get; }
    bool IsConnectionPaused { get; }
    bool HasEverConnected { get; }
    bool IsPostGraceUiHoldActive { get; }
    string PostGraceUiHoldReason { get; }
    int PostGraceUiHoldStageValue { get; }
    TimeSpan PostGraceUiHoldElapsed { get; }
    TimeSpan InitialConnectElapsed { get; }
    bool IsTransientDisconnectInProgress { get; }
    bool IsCurrentVersion { get; }
    Version CurrentClientVersion { get; }
    ClientVersionStatus VersionStatus { get; }
    Version InstalledClientVersion { get; }
    int ServerApiVersion { get; }
    string AuthFailureMessage { get; }
    string UID { get; }
    string? OwnAlias { get; }
    string? OwnDisplayName { get; }
    string DisplayName { get; }
    long? ControlledTextureSizeBytes { get; }
    bool? ControlledTextureConversionActive { get; }
    bool SuppressLiveServicePresentation { get; }
}
