using Microsoft.Extensions.Logging;
using Sphene.API.Data.Enum;
using Sphene.API.Data.Extensions;
using Sphene.DevBridge.Contracts;
using Sphene.PlayerData.Pairs;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.WebAPI;

namespace Sphene.Development.DevBridge.Presentation.Providers;

/// <summary>Projects the pair (friend) state the PairManager already
/// maintains. Reads existing caches only - no additional server requests.</summary>
[PresentationDependency("pairs.collection")]
[PresentationDependency("pair.presence")]
[PresentationDependency("pair.relationship")]
[PresentationDependency("pair.pause-perms")]
[PresentationDependency("pair.applied-data")]
[PresentationDependency("pair.remote-version")]
[PresentationDependency("pair.group-memberships")]
[PresentationDependency("pair.note-presence")]
[PresentationDependency("pair.supporter-flag")]
[PresentationTrigger(typeof(ConnectedMessage))]
[PresentationTrigger(typeof(DisconnectedMessage))]
[PresentationTrigger(typeof(RefreshUiMessage))]
[PresentationTrigger(typeof(StructuralRefreshUiMessage))]
[PresentationTrigger(typeof(CharacterDataReceivedForPairMessage))]
internal sealed class PairsPresentationProvider : PresentationProviderBase
{
    private readonly PairManager _pairManager;
    private readonly ApiController _apiController;
    private readonly SpheneProfileManager _profileManager;
    private readonly DevBridgePresentationMediaService _media;

    public PairsPresentationProvider(ILogger<PairsPresentationProvider> logger, SpheneMediator mediator, PairManager pairManager, ApiController apiController, SpheneProfileManager profileManager, DevBridgePresentationMediaService media)
        : base(logger, mediator)
    {
        _pairManager = pairManager;
        _apiController = apiController;
        _profileManager = profileManager;
        _media = media;
        SubscribeDirty<ConnectedMessage>();
        SubscribeDirty<DisconnectedMessage>();
        SubscribeDirty<RefreshUiMessage>();
        SubscribeDirty<StructuralRefreshUiMessage>();
        SubscribeDirty<CharacterDataReceivedForPairMessage>();
    }

    public override string ProviderId => DevBridgePresentationContract.PairsProvider;

    protected override string? BuildStateJson()
    {
        List<Pair> directPairs;
        Dictionary<Pair, List<Sphene.API.Dto.Group.GroupFullInfoDto>> pairsWithGroups;
        try
        {
            directPairs = _pairManager.DirectPairs;
            pairsWithGroups = _pairManager.PairsWithGroups;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Development pairs projection could not read pair collections");
            RefreshState = "error";
            return Serialize(new PresentationPairsState([], 0, 0, 0, IsUnloaded: true));
        }

        var connected = _apiController.IsConnected;
        RefreshState = connected ? "ready" : "unavailable";
        IsPartial = !connected;

        var entries = new List<PresentationPairEntry>(directPairs.Count);
        var online = 0;
        var visible = 0;
        foreach (var pair in directPairs)
        {
            string[] groups;
            try
            {
                groups = pairsWithGroups.TryGetValue(pair, out var groupList)
                    ? groupList.Select(g => PresentationSanitizer.GroupPseudonym(g.Group.GID)).ToArray()
                    : pair.UserPair.Groups.Select(PresentationSanitizer.GroupPseudonym).ToArray();
            }
            catch
            {
                groups = [];
            }

            var user = pair.UserData;
            var preferredName = user?.PreferredName ?? string.Empty;
            var profile = user == null ? null : _profileManager.GetCachedRenderableProfile(user);
            var media = _media.RegisterProfileMedia(user?.UID, isOwner: false, profile);
            if (pair.IsOnline) online++;
            if (pair.IsVisible) visible++;
            entries.Add(new PresentationPairEntry(
                PresentationSanitizer.Pseudonym(user?.UID),
                PresentationSanitizer.Redact(preferredName),
                null,
                string.IsNullOrWhiteSpace(pair.HomeWorldName) ? null : pair.HomeWorldName,
                pair.IsOnline,
                pair.IsVisible,
                pair.IsMutuallyVisible,
                pair.IsPaused,
                pair.UserPair.OtherPermissions.IsPaused(),
                pair.IsOneSidedPair,
                pair.IsDirectlyPaired,
                pair.IsInGpose,
                pair.UserData.IsSupporter,
                pair.IndividualPairStatus.ToString(),
                !pair.UserPair.OwnPermissions.IsDisableSounds(),
                !pair.UserPair.OwnPermissions.IsDisableAnimations(),
                !pair.UserPair.OwnPermissions.IsDisableVFX(),
                pair.LastAppliedDataBytes,
                pair.LastAppliedDataTris,
                pair.LastAppliedApproximateVRAMBytes,
                pair.RemoteClientVersion,
                groups,
                DevBridgePresentationPolicy.DisplayName(user?.UID, preferredName, isOwner: false),
                DevBridgePresentationPolicy.StatusMessage(user?.UID, profile?.StatusMessage, isOwner: false),
                DevBridgePresentationPolicy.ProfileTheme(user?.UID, profile?.Theme, isOwner: false),
                media.AvatarHash,
                media.BannerHash,
                media.RowImageHash,
                HasNote: pair.GetNote() != null,
                OwnPermissions: (int)pair.UserPair.OwnPermissions,
                OtherPermissions: (int)pair.UserPair.OtherPermissions));
        }

        var state = new PresentationPairsState(entries.ToArray(), entries.Count, online, visible, IsUnloaded: false);
        return Serialize(state);
    }
}
