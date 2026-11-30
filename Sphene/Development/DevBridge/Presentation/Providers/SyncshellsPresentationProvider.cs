using Microsoft.Extensions.Logging;
using Sphene.API.Data.Enum;
using Sphene.API.Data.Extensions;
using Sphene.DevBridge.Contracts;
using Sphene.PlayerData.Pairs;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.Services.ServerConfiguration;
using Sphene.WebAPI;

namespace Sphene.Development.DevBridge.Presentation.Providers;

/// <summary>Projects syncshell membership, roster presence state and roles
/// from caches PairManager already maintains. Member identities are reduced to
/// session-scoped pseudonyms plus approved-or-synthetic presentation names.</summary>
[PresentationDependency("shell.identity")]
[PresentationDependency("shell.owner-identity")]
[PresentationDependency("shell.role-flags")]
[PresentationDependency("shell.group-permissions")]
[PresentationDependency("shell.preferred-perms")]
[PresentationDependency("shell.member-perm-detail")]
[PresentationDependency("shell.area-bound-membership")]
[PresentationDependency("shell.invite-link")]
[PresentationDependency("shell.own-flags")]
[PresentationDependency("shell.member-rows")]
[PresentationDependency("avail.role-permission")]
[PresentationTrigger(typeof(ConnectedMessage))]
[PresentationTrigger(typeof(DisconnectedMessage))]
[PresentationTrigger(typeof(RefreshUiMessage))]
[PresentationTrigger(typeof(StructuralRefreshUiMessage))]
internal sealed class SyncshellsPresentationProvider : PresentationProviderBase
{
    private readonly PairManager _pairManager;
    private readonly ApiController _apiController;
    private readonly SpheneProfileManager _profileManager;
    private readonly DevBridgePresentationMediaService _media;
    private readonly AreaBoundSyncshellService _areaBoundSyncshells;
    private readonly ServerConfigurationManager _serverConfigurationManager;

    public SyncshellsPresentationProvider(
        ILogger<SyncshellsPresentationProvider> logger,
        SpheneMediator mediator,
        PairManager pairManager,
        ApiController apiController,
        SpheneProfileManager profileManager,
        DevBridgePresentationMediaService media,
        AreaBoundSyncshellService areaBoundSyncshells,
        ServerConfigurationManager serverConfigurationManager)
        : base(logger, mediator)
    {
        _pairManager = pairManager;
        _apiController = apiController;
        _profileManager = profileManager;
        _media = media;
        _areaBoundSyncshells = areaBoundSyncshells;
        _serverConfigurationManager = serverConfigurationManager;
        SubscribeDirty<ConnectedMessage>();
        SubscribeDirty<DisconnectedMessage>();
        SubscribeDirty<RefreshUiMessage>();
        SubscribeDirty<StructuralRefreshUiMessage>();
    }

    public override string ProviderId => DevBridgePresentationContract.SyncshellsProvider;

    protected override string? BuildStateJson()
    {
        Dictionary<Sphene.API.Dto.Group.GroupFullInfoDto, List<Pair>> groupPairs;
        try
        {
            groupPairs = _pairManager.GroupPairs;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Development syncshell projection could not read group collections");
            RefreshState = "error";
            return Serialize(new PresentationSyncshellsState([], IsUnloaded: true));
        }

        var connected = _apiController.IsConnected;
        RefreshState = connected ? "ready" : "unavailable";
        IsPartial = !connected;

        var shells = new List<PresentationSyncshellEntry>(groupPairs.Count);
        foreach (var (group, members) in groupPairs)
        {
            var pairsByUid = new Dictionary<string, Pair>(StringComparer.Ordinal);
            foreach (var pair in members)
            {
                if (!string.IsNullOrWhiteSpace(pair.UserData.UID)) pairsByUid[pair.UserData.UID] = pair;
            }

            var rosterUids = new HashSet<string>(group.GroupPairUserInfos.Keys, StringComparer.Ordinal);
            foreach (var uid in pairsByUid.Keys) rosterUids.Add(uid);
            var memberEntries = new List<PresentationSyncshellMember>(rosterUids.Count);
            var online = 0;
            var ownerUid = group.Owner?.UID;
            foreach (var uid in rosterUids.OrderBy(x => x, StringComparer.Ordinal))
            {
                pairsByUid.TryGetValue(uid, out var pair);
                var userInfo = group.GroupPairUserInfos.TryGetValue(uid, out var info) ? info : GroupPairUserInfo.None;
                var role = userInfo.HasFlag(GroupPairUserInfo.IsModerator) ? "Moderator"
                    : userInfo.HasFlag(GroupPairUserInfo.IsPinned) ? "Pinned"
                    : userInfo.HasFlag(GroupPairUserInfo.IsStaff) ? "Staff"
                    : "Member";
                var isShellOwner = string.Equals(uid, ownerUid, StringComparison.Ordinal);
                const GroupPairUserInfo roleMask = GroupPairUserInfo.IsModerator
                    | GroupPairUserInfo.IsPinned | GroupPairUserInfo.IsStaff;
                var roleFlags = (int)(userInfo & roleMask)
                    | (isShellOwner ? DevBridgePresentationContract.MemberRoleOwner : 0);
                Sphene.API.Data.UserData? identity = null;
                group.MemberIdentities?.TryGetValue(uid, out identity);
                var preferredName = pair?.UserData.PreferredName ?? identity?.PreferredName ?? string.Empty;
                var userData = pair?.UserData ?? identity;
                var profile = userData == null ? null : _profileManager.GetCachedRenderableProfile(userData);
                var isOwner = string.Equals(uid, _apiController.UID, StringComparison.Ordinal);
                var media = _media.RegisterProfileMedia(uid, isOwner, profile);
                var isOnline = pair?.IsOnline == true;
                if (isOnline) online++;
                memberEntries.Add(new PresentationSyncshellMember(
                    PresentationSanitizer.Pseudonym(uid),
                    PresentationSanitizer.Redact(preferredName),
                    isOnline,
                    pair?.IsVisible == true,
                    pair?.UserPair.OwnPermissions.IsPaused() == true,
                    userData?.IsSupporter == true,
                    role,
                    DevBridgePresentationPolicy.DisplayName(uid, preferredName, isOwner),
                    DevBridgePresentationPolicy.StatusMessage(uid, profile?.StatusMessage, isOwner),
                    DevBridgePresentationPolicy.ProfileTheme(uid, profile?.Theme, isOwner),
                    media.AvatarHash,
                    media.BannerHash,
                    media.RowImageHash,
                    roleFlags,
                    pair == null ? null : (int)pair.UserPair.OwnPermissions,
                    pair == null ? null : (int)pair.UserPair.OtherPermissions,
                    isShellOwner));
            }

            var isOwnerShell = string.Equals(ownerUid, _apiController.UID, StringComparison.Ordinal);
            var groupNote = _serverConfigurationManager.GetNoteForGid(group.Group.GID);
            bool? isAreaBound;
            bool? inviteAvailable;
            try
            {
                isAreaBound = _areaBoundSyncshells.IsAreaBoundSyncshell(group.Group.GID);
                inviteAvailable = !group.GroupPermissions.IsDisableInvites();
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Development syncshell projection could not resolve area-bound state");
                isAreaBound = null;
                inviteAvailable = null;
            }
            shells.Add(new PresentationSyncshellEntry(
                PresentationSanitizer.GroupPseudonym(group.Group.GID),
                PresentationSanitizer.Redact(group.Group.AliasOrGID),
                isOwnerShell,
                group.GroupUserInfo.HasFlag(GroupPairUserInfo.IsModerator),
                group.MemberCount >= 0 ? group.MemberCount : memberEntries.Count,
                online,
                group.GroupUserPermissions.IsPaused(),
                null,
                isAreaBound,
                memberEntries.ToArray(),
                DevBridgePresentationPolicy.GroupAlias(group.Group.GID, group.Group.AliasOrGID),
                string.IsNullOrWhiteSpace(ownerUid) ? null : PresentationSanitizer.Pseudonym(ownerUid),
                (int)group.GroupPermissions,
                (int)group.GroupUserPermissions,
                group.GroupUserInfo.HasFlag(GroupPairUserInfo.IsPinned),
                group.GroupUserInfo.HasFlag(GroupPairUserInfo.IsStaff),
                inviteAvailable,
                groupNote != null,
                DevBridgePresentationPolicy.GroupNote(group.Group.GID, groupNote)));
        }

        return Serialize(new PresentationSyncshellsState(shells.ToArray(), IsUnloaded: false));
    }
}
