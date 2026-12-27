using Dalamud.Plugin.Services;
using Sphene.API.Data;
using Sphene.API.Data.Comparer;
using Sphene.API.Data.Extensions;
using Sphene.API.Dto.CharaData;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using Sphene.SpheneConfiguration;
using Sphene.SpheneConfiguration.Models;
using Sphene.PlayerData.Factories;
using Sphene.Services.Events;
using Sphene.Services.Mediator;
using Sphene.Services.ServerConfiguration;
using Sphene.Services;
using Sphene.WebAPI;
using System.Globalization;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using Dalamud.Interface.ImGuiNotification;
using Sphene.API.Dto.Visibility;
using System.Threading;
using Sphene.SpheneConfiguration.Configurations;
using Sphene.Utils;

namespace Sphene.PlayerData.Pairs;

public sealed class PairManager : DisposableMediatorSubscriberBase
{
    private const string SyncProgressTag = "[SyncProgress]";
    private readonly ConcurrentDictionary<UserData, Pair> _allClientPairs = new(UserDataComparer.Instance);
    private readonly ConcurrentDictionary<GroupData, GroupFullInfoDto> _allGroups = new(GroupDataComparer.Instance);
    private readonly SessionAcknowledgmentManager _sessionAcknowledgmentManager;
    private readonly SpheneConfigService _configurationService;
    private readonly IContextMenu _dalamudContextMenu;
    private readonly PairFactory _pairFactory;
    private readonly Lazy<ApiController> _apiController;
    private readonly MessageService _messageService;
    private readonly AcknowledgmentTimeoutManager _acknowledgmentTimeoutManager;
    private readonly Lazy<AreaBoundSyncshellService> _areaBoundSyncshellService;
    private readonly VisibilityGateService _visibilityGateService;
    private readonly PairCharacterCacheConfigService _pairCharacterCacheConfigService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    /// <summary>Lazy - ApiController sits upstream of PairManager, so the
    /// profile manager cannot be resolved at construction.</summary>
    private readonly Lazy<SpheneProfileManager> _spheneProfileManager;
    private const int LegacyAckAssumeSuccessSeconds = 5;
    private readonly ConcurrentDictionary<string, Timer> _legacyAckAssumeSuccessTimers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pendingOfflineGrace = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pendingOfflineCharacterDataPurge = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, OnlineUserIdentDto> _pendingOnlineDtos = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, OnlineUserCharaDataDto> _pendingCharaDataDtos = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, MutualVisibilityDto> _pendingMutualVisibilityDtos = new(StringComparer.Ordinal);
    private readonly TimeSpan _offlineGraceWindow = TimeSpan.FromSeconds(10);
    private readonly TimeSpan _offlineCharacterDataPurgeWindow = TimeSpan.FromMinutes(1);
    private const int MaxPairCharacterCacheEntries = 200;

    private volatile bool _localVisibilityGateActive = false;
    private readonly Lock _individualPairRequestLock = new();
    private readonly HashSet<string> _inboundIndividualPairRequestUids = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unseenInboundIndividualPairRequestUids = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ignoredInboundIndividualPairRequestUids = new(StringComparer.Ordinal);

    private readonly PairListSyncGate _pairListSyncGate = new();
    private Lazy<List<Pair>> _directPairsInternal;
    private Lazy<Dictionary<GroupFullInfoDto, List<Pair>>> _groupPairsInternal;
    private Lazy<Dictionary<Pair, List<GroupFullInfoDto>>> _pairsWithGroupsInternal;

    public PairManager(ILogger<PairManager> logger, PairFactory pairFactory,
                SpheneConfigService configurationService, SpheneMediator mediator,
                IContextMenu dalamudContextMenu,
                Lazy<ApiController> apiController, SessionAcknowledgmentManager sessionAcknowledgmentManager,
                MessageService messageService, AcknowledgmentTimeoutManager acknowledgmentTimeoutManager,
                Lazy<AreaBoundSyncshellService> areaBoundSyncshellService,
                VisibilityGateService visibilityGateService, PairCharacterCacheConfigService pairCharacterCacheConfigService,
                DalamudUtilService dalamudUtilService, PlayerPerformanceConfigService playerPerformanceConfigService,
                ServerConfigurationManager serverConfigurationManager,
                Lazy<SpheneProfileManager> spheneProfileManager) : base(logger, mediator)
    {
        _spheneProfileManager = spheneProfileManager;
        _pairFactory = pairFactory;
        _configurationService = configurationService;
        _dalamudContextMenu = dalamudContextMenu;
        _apiController = apiController;
        _sessionAcknowledgmentManager = sessionAcknowledgmentManager;
        _messageService = messageService;
        _acknowledgmentTimeoutManager = acknowledgmentTimeoutManager;
        _areaBoundSyncshellService = areaBoundSyncshellService;
        _visibilityGateService = visibilityGateService;
        _pairCharacterCacheConfigService = pairCharacterCacheConfigService;
        _dalamudUtilService = dalamudUtilService;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _serverConfigurationManager = serverConfigurationManager;

        Mediator.Subscribe<DisconnectedMessage>(this, (_) => ClearPairs());
        Mediator.Subscribe<ConnectedMessage>(this, (_message) =>
        {
            _ = Task.Run(ReconcilePairCacheWithServerAsync);
        });
        Mediator.Subscribe<CutsceneEndMessage>(this, (_) =>
        {
            ClearLocalVisibilityGate("CutsceneEnd");
            ReapplyPairData();
        });
        Mediator.Subscribe<CutsceneStartMessage>(this, (_) => ApplyLocalVisibilityGate(true, "CutsceneStart"));
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, (_) =>
        {
            ApplyLocalVisibilityGate(true, "ZoneSwitchStart");
            EnforceVanillaForPausedPairs("ZoneSwitchStart");
        });
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, (_) =>
        {
            ClearLocalVisibilityGate("ZoneSwitchEnd");
            EnforceVanillaForPausedPairs("ZoneSwitchEnd");
        });
        Mediator.Subscribe<CharacterDataBuildStartedMessage>(this, (_) => SetPendingAcknowledgmentForBuildStart());
        Mediator.Subscribe<CharacterDataBuildNoChangesMessage>(this, (_) => ClearBuildStartPendingAcknowledgments());
        Mediator.Subscribe<GposeStartMessage>(this, (msg) => { _ = _apiController.Value.UserUpdateGposeState(true); });
        Mediator.Subscribe<GposeEndMessage>(this, (msg) => { _ = _apiController.Value.UserUpdateGposeState(false); });
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) =>
        {
            foreach (var pair in _allClientPairs.Values)
            {
                pair.ResetSpheneDataToVanilla();
            }
        });
        Mediator.Subscribe<PenumbraModTransferCompletedMessage>(this, OnPenumbraModTransferCompleted);
        Mediator.Subscribe<AreaBoundSyncshellLeftMessage>(this, (msg) =>
        {
             RemoveGroup(new GroupData(msg.SyncshellId));
        });
        _directPairsInternal = DirectPairsLazy();
        _groupPairsInternal = GroupPairsLazy();
        _pairsWithGroupsInternal = PairsWithGroupsLazy();

        _dalamudContextMenu.OnMenuOpened += DalamudContextMenuOnOnOpenGameObjectContextMenu;

        ClearAllCachedPairCharacterDataOnStartup();
    }

    /// <summary>True until the authoritative pair list was pulled since the
    /// last <see cref="ClearPairs"/>. Early server pushes only patch single
    /// rows and must not suppress the full sweep.</summary>
    public bool RequiresInitialPairLoad => _pairListSyncGate.RequiresInitialLoad;

    internal void MarkInitialPairListLoaded() => _pairListSyncGate.MarkInitialListLoaded();

    public List<Pair> DirectPairs => _directPairsInternal.Value;

    public Dictionary<GroupFullInfoDto, List<Pair>> GroupPairs => _groupPairsInternal.Value;
    public Dictionary<GroupData, GroupFullInfoDto> Groups => _allGroups.ToDictionary(k => k.Key, k => k.Value);
    public Pair? LastAddedUser { get; internal set; }
    public Dictionary<Pair, List<GroupFullInfoDto>> PairsWithGroups => _pairsWithGroupsInternal.Value;
    public int UnseenInboundIndividualPairRequestCount
    {
        get
        {
            _individualPairRequestLock.Enter();
            try
            {
                return _unseenInboundIndividualPairRequestUids.Count;
            }
            finally
            {
                _individualPairRequestLock.Exit();
            }
        }
    }

    public IReadOnlyList<Pair> GetInboundIndividualPairRequestsSnapshot()
    {
        List<Pair> result = [];
        _individualPairRequestLock.Enter();
        try
        {
            if (_inboundIndividualPairRequestUids.Count == 0)
            {
                return result;
            }

            foreach (var kvp in _allClientPairs)
            {
                var uid = kvp.Key.UID;
                if (string.IsNullOrWhiteSpace(uid))
                {
                    continue;
                }

                if (_inboundIndividualPairRequestUids.Contains(uid))
                {
                    result.Add(kvp.Value);
                }
            }
        }
        finally
        {
            _individualPairRequestLock.Exit();
        }

        result.Sort((a, b) => string.Compare(a.UserData.AliasOrUID, b.UserData.AliasOrUID, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    public IReadOnlyList<Pair> GetOutboundIndividualPairRequestsSnapshot()
    {
        var list = new List<Pair>();
        foreach (var kvp in _allClientPairs)
        {
            var p = kvp.Value;
            if (p.IsOneSidedPair && p.UserPair.IsOutgoingIndividualPair)
            {
                list.Add(p);
            }
        }
        list.Sort((a, b) => string.Compare(a.UserData.AliasOrUID, b.UserData.AliasOrUID, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    public bool IsInboundIndividualPairRequestUnseen(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
        {
            return false;
        }

        _individualPairRequestLock.Enter();
        try
        {
            return _unseenInboundIndividualPairRequestUids.Contains(uid);
        }
        finally
        {
            _individualPairRequestLock.Exit();
        }
    }

    public void MarkInboundIndividualPairRequestSeen(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
        {
            return;
        }

        var changed = false;
        _individualPairRequestLock.Enter();
        try
        {
            changed = _unseenInboundIndividualPairRequestUids.Remove(uid);
        }
        finally
        {
            _individualPairRequestLock.Exit();
        }

        if (changed)
        {
            Mediator.Publish(new RefreshUiMessage());
        }
    }

    public void MarkAllInboundIndividualPairRequestsSeen()
    {
        var changed = false;
        _individualPairRequestLock.Enter();
        try
        {
            changed = _unseenInboundIndividualPairRequestUids.Count > 0;
            _unseenInboundIndividualPairRequestUids.Clear();
        }
        finally
        {
            _individualPairRequestLock.Exit();
        }

        if (changed)
        {
            Mediator.Publish(new RefreshUiMessage());
        }
    }

    /// <summary>Persists a local unpair/decline decision so a one-sided
    /// request from the same user does not reappear after every reconnect.</summary>
    public void SuppressFutureInboundPairRequests(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid)) return;
        if (_configurationService.Current.DeclinedPairRequestUids.Add(uid))
        {
            Logger.LogDebug("Pair requests: persisted decline for uid={uid} - inbound pairs will stay hidden across restarts", uid);
            _configurationService.Save();
        }
        DeclineInboundIndividualPairRequest(uid);
    }

    /// <summary>True for uids the local user declined - persisted via
    /// <c>DeclinedPairRequestUids</c> or rejected in this session. Inbound
    /// one-sided pairs for such uids must never surface as list entries.</summary>
    private bool IsDeclinedInboundRequest(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid)) return false;
        if (_configurationService.Current.DeclinedPairRequestUids.Contains(uid)) return true;
        _individualPairRequestLock.Enter();
        try
        {
            return _ignoredInboundIndividualPairRequestUids.Contains(uid);
        }
        finally
        {
            _individualPairRequestLock.Exit();
        }
    }

    /// <summary>Re-allows requests when the local user deliberately pairs or
    /// requests this user again.</summary>
    public void AllowFutureInboundPairRequests(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid)) return;
        if (_configurationService.Current.DeclinedPairRequestUids.Remove(uid))
        {
            _configurationService.Save();
        }
    }

    public void DeclineInboundIndividualPairRequest(string uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
        {
            return;
        }

        var changed = false;
        _individualPairRequestLock.Enter();
        try
        {
            _ignoredInboundIndividualPairRequestUids.Add(uid);
            changed |= _inboundIndividualPairRequestUids.Remove(uid);
            changed |= _unseenInboundIndividualPairRequestUids.Remove(uid);
        }
        finally
        {
            _individualPairRequestLock.Exit();
        }

        // An inbound one-sided entry already visible in the pair list must
        // drop to "no direct relation" - group ties stay intact. Outgoing
        // entries mid-unpair are left for RemoveUserPair to settle.
        if (GetPairByUID(uid) is { } existing
            && existing.IsOneSidedPair
            && !existing.UserPair.IsOutgoingIndividualPair)
        {
            Logger.LogDebug("Pair list: demoted inbound pair uid={uid} after decline", uid);
            existing.UserPair.IndividualPairStatus = API.Data.Enum.IndividualPairStatus.None;
            changed = true;
            if (!existing.HasAnyConnection())
            {
                existing.ResetSpheneDataToVanilla();
                existing.MarkOffline(wait: true, endGracePeriod: true);
                _allClientPairs.TryRemove(existing.UserData, out _);
                RemoveCachedPairCharacterData(existing.UserData);
                Mediator.Publish(new ClearProfileDataMessage(existing.UserData));
                RemoveLocalUserAssociations(existing.UserData);
            }
            RecreateLazy();
        }

        if (changed)
        {
            Mediator.Publish(new RefreshUiMessage());
        }
    }

    public void AddGroup(GroupFullInfoDto dto)
    {
        _allGroups[dto.Group] = dto;
        RecreateLazy();
    }

    public void AddGroupPair(GroupPairFullInfoDto dto)
    {
        var created = false;
        if (!_allClientPairs.ContainsKey(dto.User))
        {
            _allClientPairs[dto.User] = _pairFactory.Create(new UserFullPairDto(dto.User, API.Data.Enum.IndividualPairStatus.None,
                [dto.Group.GID], dto.SelfToOtherPermissions, dto.OtherToSelfPermissions));
            created = true;
        }
        else
        {
            _allClientPairs[dto.User].UserPair.Groups.Add(dto.GID);
        }

        RestorePairCharacterDataFromCache(_allClientPairs[dto.User], created);
        _spheneProfileManager.Value.WarmStart(dto.User);
        ProcessPendingPairEvents(dto.User.UID);
        RecreateLazy();
    }

    public Pair? GetPairByUID(string uid)
    {
        var existingPair = _allClientPairs.FirstOrDefault(f => string.Equals(f.Key.UID, uid, StringComparison.Ordinal));
        if (!Equals(existingPair, default(KeyValuePair<UserData, Pair>)))
        {
            return existingPair.Value;
        }

        return null;
    }

    /// <summary>
    /// Applies a pushed identity change (alias/display name) to a stored pair.
    /// Re-keys the dictionary entry so consumers reading the key get the fresh UserData.
    /// </summary>
    public void UpdatePairIdentity(UserData user)
    {
        var existingPair = _allClientPairs.FirstOrDefault(f => string.Equals(f.Key.UID, user.UID, StringComparison.Ordinal));
        if (Equals(existingPair, default(KeyValuePair<UserData, Pair>))) return;

        var updated = PairIdentityMerge.Apply(existingPair.Key, user);
        if (!_allClientPairs.Remove(existingPair.Key, out var pair)) return;
        _allClientPairs[updated] = pair;
        pair.UpdateIdentity(updated);
        RecreateLazy();
    }

    public void AddUserPair(UserFullPairDto dto)
    {
        var declinedInbound = dto.IndividualPairStatus == API.Data.Enum.IndividualPairStatus.OneSided
            && !dto.IsOutgoingIndividualPair && IsDeclinedInboundRequest(dto.User.UID);
        var created = false;
        if (!_allClientPairs.ContainsKey(dto.User))
        {
            if (declinedInbound)
            {
                Logger.LogDebug("Pair list: suppressed inbound pair user={user} status={status} (declined) - no entry created",
                    dto.User.AliasOrUID, dto.IndividualPairStatus);
                UpdateIndividualPairRequestState(dto.User, dto.IndividualPairStatus, dto.IsOutgoingIndividualPair);
                return;
            }
            _allClientPairs[dto.User] = _pairFactory.Create(dto);
            created = true;
        }
        else
        {
            _allClientPairs[dto.User].UserPair.IndividualPairStatus = declinedInbound
                ? API.Data.Enum.IndividualPairStatus.None : dto.IndividualPairStatus;
            _allClientPairs[dto.User].UserPair.IsOutgoingIndividualPair = dto.IsOutgoingIndividualPair;
            _allClientPairs[dto.User].UserPair.OtherSupporterStyle = dto.OtherSupporterStyle;
            _allClientPairs[dto.User].UserPair.RemoteClientVersion = dto.RemoteClientVersion;
            _allClientPairs[dto.User].ApplyLastReceivedData();
            if (declinedInbound)
            {
                Logger.LogDebug("Pair list: demoted declined inbound pair user={user} to no direct relation (group ties kept)",
                    dto.User.AliasOrUID);
            }
        }

        Logger.LogDebug("Pair list: add user={user} status={status} outgoing={outgoing} created={created} declined={declined}",
            dto.User.AliasOrUID, _allClientPairs[dto.User].UserPair.IndividualPairStatus,
            dto.IsOutgoingIndividualPair, created, declinedInbound);
        RestorePairCharacterDataFromCache(_allClientPairs[dto.User], created);
        _spheneProfileManager.Value.WarmStart(dto.User);
        ProcessPendingPairEvents(dto.User.UID);
        UpdateIndividualPairRequestState(dto.User, dto.IndividualPairStatus, dto.IsOutgoingIndividualPair);
        RecreateLazy();
    }

    public void AddUserPair(UserPairDto dto, bool addToLastAddedUser = true)
    {
        var declinedInbound = dto.IndividualPairStatus == API.Data.Enum.IndividualPairStatus.OneSided
            && !dto.IsOutgoingIndividualPair && IsDeclinedInboundRequest(dto.User.UID);
        var created = false;
        if (!_allClientPairs.ContainsKey(dto.User))
        {
            if (declinedInbound)
            {
                Logger.LogDebug("Pair list: suppressed inbound pair user={user} status={status} (declined) - no entry created",
                    dto.User.AliasOrUID, dto.IndividualPairStatus);
                UpdateIndividualPairRequestState(dto.User, dto.IndividualPairStatus, dto.IsOutgoingIndividualPair);
                return;
            }
            _allClientPairs[dto.User] = _pairFactory.Create(dto);
            created = true;
        }
        else
        {
            addToLastAddedUser = false;
        }

        _allClientPairs[dto.User].UserPair.IndividualPairStatus = declinedInbound
            ? API.Data.Enum.IndividualPairStatus.None : dto.IndividualPairStatus;
        _allClientPairs[dto.User].UserPair.IsOutgoingIndividualPair = dto.IsOutgoingIndividualPair;
        _allClientPairs[dto.User].UserPair.OwnPermissions = dto.OwnPermissions;
        _allClientPairs[dto.User].UserPair.OtherPermissions = dto.OtherPermissions;
        _allClientPairs[dto.User].UserPair.RemoteClientVersion = dto.RemoteClientVersion;
        if (addToLastAddedUser && !declinedInbound)
            LastAddedUser = _allClientPairs[dto.User];
        _allClientPairs[dto.User].ApplyLastReceivedData();
        Logger.LogDebug("Pair list: add user={user} status={status} outgoing={outgoing} created={created} declined={declined}",
            dto.User.AliasOrUID, _allClientPairs[dto.User].UserPair.IndividualPairStatus,
            dto.IsOutgoingIndividualPair, created, declinedInbound);
        RestorePairCharacterDataFromCache(_allClientPairs[dto.User], created);
        _spheneProfileManager.Value.WarmStart(dto.User);
        ProcessPendingPairEvents(dto.User.UID);
        UpdateIndividualPairRequestState(dto.User, dto.IndividualPairStatus, dto.IsOutgoingIndividualPair);
        RecreateLazy();
    }

    public void ClearPairs()
    {
        CancelAllPendingOfflineGrace();
        CancelAllPendingOfflineCharacterDataPurges();
        Logger.LogDebug("Clearing all Pairs");
        DisposePairs();
        ClearCurrentPairCharacterCache();
        _allClientPairs.Clear();
        _allGroups.Clear();
        _pairListSyncGate.OnPairsCleared();
        _pendingOnlineDtos.Clear();
        _pendingCharaDataDtos.Clear();
        _pendingMutualVisibilityDtos.Clear();
        _individualPairRequestLock.Enter();
        try
        {
            _inboundIndividualPairRequestUids.Clear();
            _unseenInboundIndividualPairRequestUids.Clear();
            _ignoredInboundIndividualPairRequestUids.Clear();
        }
        finally
        {
            _individualPairRequestLock.Exit();
        }
        RecreateLazy();
    }

    public List<Pair> GetOnlineUserPairs() => _allClientPairs.Where(p => !string.IsNullOrEmpty(p.Value.GetPlayerNameHash())).Select(p => p.Value).ToList();

    public int GetVisibleUserCount() => _allClientPairs.Count(p => p.Value.IsMutuallyVisible && !p.Value.IsEffectivelyOffline);

    public List<UserData> GetVisibleUsers() => [.. _allClientPairs.Where(p => p.Value.IsMutuallyVisible && !p.Value.IsEffectivelyOffline).Select(p => p.Key)];

    public bool IsUserInOfflineGrace(UserData user)
    {
        var key = GetOfflineGraceKey(user);
        return _pendingOfflineGrace.ContainsKey(key);
    }

    public void MarkPairOffline(UserData user)
    {
        var key = GetOfflineGraceKey(user);
        CancelPendingOfflineGraceByKey(key);
        CancelPendingOfflineCharacterDataPurgeByKey(key);

        // Paused pairs have nothing worth preserving across a reconnect - the grace window exists
        // purely to ride out connection hiccups of active pairs. Skipping it here also prevents
        // the offline notification that trails a permission change from re-scheduling a redundant
        // 10 second cleanup for a pair that was already torn down.
        if (_allClientPairs.TryGetValue(user, out var pausedCheck) && pausedCheck.IsPaused)
        {
            // Same work as the grace-expiry path but without the window - off the receive thread
            // because the dispose chain inside contains blocking IPC waits.
            _ = Task.Run(() =>
            {
                Mediator.Publish(new ClearProfileDataMessage(pausedCheck.UserData));
                pausedCheck.ResetSpheneDataToVanilla();
                pausedCheck.MarkOffline(wait: true, endGracePeriod: true);
                RecreateLazy();
                StartOfflineCharacterDataPurge(user);
            });
            return;
        }

        var cts = new CancellationTokenSource();
        _pendingOfflineGrace[key] = cts;

        // Immediately set grace flag and trigger UI update for smooth transition
        if (_allClientPairs.TryGetValue(user, out var pair))
        {
            pair.MarkOffline(wait: false, endGracePeriod: false);
            RecreateLazy();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_offlineGraceWindow, cts.Token).ConfigureAwait(false);

                if (!_pendingOfflineGrace.TryGetValue(key, out var activeCts) || !ReferenceEquals(activeCts, cts))
                {
                    return;
                }

                if (_allClientPairs.TryGetValue(user, out var pair) && pair.IsOnline)
                {
                    Mediator.Publish(new ClearProfileDataMessage(pair.UserData));
                    pair.ResetSpheneDataToVanilla();
                    pair.MarkOffline(wait: true, endGracePeriod: true);
                    RecreateLazy();
                }
                StartOfflineCharacterDataPurge(user);
            }
            catch (OperationCanceledException)
            {
                Logger.LogDebug("{tag} Offline grace cancelled for userKey={key}", SyncProgressTag, key);
            }
            finally
            {
                if (_pendingOfflineGrace.TryGetValue(key, out var activeCts) && ReferenceEquals(activeCts, cts))
                {
                    _pendingOfflineGrace.TryRemove(key, out _);
                }

                cts.Dispose();
            }
        });
    }

    public void MarkPairOnline(OnlineUserIdentDto dto, bool sendNotif = true)
    {
        if (!_allClientPairs.ContainsKey(dto.User))
        {
            if (!string.IsNullOrEmpty(dto.User.UID))
            {
                _pendingOnlineDtos[dto.User.UID] = dto;
                Logger.LogDebug("{tag} Online deferred: pair missing user={user}", SyncProgressTag, dto.User.AliasOrUID);
            }
            else
            {
                Logger.LogWarning("{tag} Online dropped: pair missing and uid empty user={user}", SyncProgressTag, dto.User.AliasOrUID);
            }
            return;
        }

        var key = GetOfflineGraceKey(dto.User);
        var hadPendingOfflineGrace = CancelPendingOfflineGraceByKey(key);
        CancelPendingOfflineCharacterDataPurgeByKey(key);

        var pair = _allClientPairs[dto.User];
        var wasOnline = pair.IsOnline;
        pair.UserPair.RemoteClientVersion = dto.ClientVersion;
        if (wasOnline)
        {
            return;
        }

        Mediator.Publish(new ClearProfileDataMessage(dto.User));

        if (!wasOnline
            && !hadPendingOfflineGrace
            && sendNotif && _configurationService.Current.ShowOnlineNotifications
            && (_configurationService.Current.ShowOnlineNotificationsOnlyForIndividualPairs && pair.IsDirectlyPaired && !pair.IsOneSidedPair
            || !_configurationService.Current.ShowOnlineNotificationsOnlyForIndividualPairs)
            && (_configurationService.Current.ShowOnlineNotificationsOnlyForNamedPairs && !string.IsNullOrEmpty(pair.GetNote())
            || !_configurationService.Current.ShowOnlineNotificationsOnlyForNamedPairs))
        {
            string? note = pair.GetNote();
            var msg = !string.IsNullOrEmpty(note)
                ? $"{note} ({pair.UserData.AliasOrUID}) is now online"
                : $"{pair.UserData.AliasOrUID} is now online";
            Mediator.Publish(new NotificationMessage("User online", msg, SpheneConfiguration.Models.NotificationType.Info, TimeSpan.FromSeconds(5)));
        }

        pair.CreateCachedPlayer(dto);
        pair.SetGposeState(dto.IsInGpose);

        RecreateLazy();
    }

    public void ReceiveEmoteState(Sphene.API.Dto.User.EmoteStateUpdateDto dto)
    {
        if (dto.Sender == null)
        {
            Logger.LogWarning("Received emote state update with null Sender");
            return;
        }

        if (_allClientPairs.TryGetValue(dto.Sender, out _))
        {
            Mediator.Publish(new PairEmoteStateReceivedMessage(dto.Sender, dto));
        }
        else
        {
            Logger.LogDebug("Emote state sender {User} not found in client pairs", dto.Sender.AliasOrUID);
        }
    }

    public void ReceiveBypassEmote(BypassEmoteUpdateDto dto)
    {
        if (dto.Sender == null)
        {
             Logger.LogWarning("Received BypassEmote update with null Sender");
             return;
        }

        Logger.LogDebug("Received BypassEmote update from {User}. Data Length: {Len}", dto.Sender.AliasOrUID, dto.BypassEmoteData.Length);

        if (_allClientPairs.TryGetValue(dto.Sender, out var pair))
        {
            pair.ApplyBypassEmote(dto.BypassEmoteData);
            Mediator.Publish(new PairBypassEmoteReceivedMessage(dto.Sender, dto.BypassEmoteData));
        }
        else
        {
            Logger.LogDebug("BypassEmote sender {User} not found in client pairs", dto.Sender.AliasOrUID);
        }
    }

    public void ReceiveCharaData(OnlineUserCharaDataDto dto)
    {
        Logger.LogDebug("{tag} Receive: user={user} hash={hash} requiresAck={requiresAck}",
            SyncProgressTag,
            dto.User.AliasOrUID, dto.DataHash[..Math.Min(8, dto.DataHash.Length)], dto.RequiresAcknowledgment);
        
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            if (!string.IsNullOrEmpty(dto.User.UID))
            {
                _pendingCharaDataDtos[dto.User.UID] = dto;
                Logger.LogDebug("{tag} Receive deferred: pair missing user={user} hash={hash}",
                    SyncProgressTag, dto.User.AliasOrUID, dto.DataHash[..Math.Min(8, dto.DataHash.Length)]);
            }
            else
            {
                Logger.LogWarning("{tag} Receive dropped: user not paired and uid empty user={user}", SyncProgressTag, dto.User.AliasOrUID);
            }
            return;
        }

        if (pair.IsPaused)
        {
            Logger.LogDebug("{tag} Receive dropped: pair is paused user={user} hash={hash}",
                SyncProgressTag, dto.User.AliasOrUID, dto.DataHash[..Math.Min(8, dto.DataHash.Length)]);
            return;
        }

        Mediator.Publish(new EventMessage(new Event(pair.UserData, nameof(PairManager), EventSeverity.Informational, "Received Character Data")));
        Logger.LogDebug("{tag} Apply enqueue: user={user} hash={hash}", SyncProgressTag, dto.User.AliasOrUID, dto.DataHash[..Math.Min(8, dto.DataHash.Length)]);
        pair.ApplyData(dto);
        CachePairCharacterData(dto.User, dto.CharaData);
        Mediator.Publish(new CharacterDataReceivedForPairMessage(pair, dto.CharaData));
    }


    public void ReceiveCharacterDataAcknowledgment(CharacterDataAcknowledgmentDto acknowledgmentDto)
    {

        var currentUserUID = _apiController.Value.UID;
        if (!string.IsNullOrEmpty(currentUserUID) && string.Equals(acknowledgmentDto.User.UID, currentUserUID, StringComparison.Ordinal))
        {
            Logger.LogDebug("{tag} Ack receive ignored: sender is local user={user}", SyncProgressTag, acknowledgmentDto.User.AliasOrUID);
            return;
        }

        // Process via session acknowledgment manager (single source of truth)
        var processedBySession = _sessionAcknowledgmentManager.ProcessReceivedAcknowledgment(acknowledgmentDto);
        if (!processedBySession)
        {
            Logger.LogDebug("{tag} Ack receive ignored: not latest user={user} hash={hash}", 
                SyncProgressTag, acknowledgmentDto.User.AliasOrUID, acknowledgmentDto.DataHash[..Math.Min(8, acknowledgmentDto.DataHash.Length)]);
            return;
        }

        Logger.LogDebug("{tag} Ack received: user={user} hash={hash} success={success}",
            SyncProgressTag, acknowledgmentDto.User.AliasOrUID,
            acknowledgmentDto.DataHash[..Math.Min(8, acknowledgmentDto.DataHash.Length)],
            acknowledgmentDto.Success);

        // Cancel timeout tracking since acknowledgment was received
        _acknowledgmentTimeoutManager.CancelTimeout(acknowledgmentDto.DataHash, acknowledgmentDto.User.UID);
        _acknowledgmentTimeoutManager.CancelInvalidHashTimeout(acknowledgmentDto.User.UID);

        Mediator.Publish(new EventMessage(new Event(acknowledgmentDto.User, nameof(PairManager), EventSeverity.Informational,
            acknowledgmentDto.Success ? "Character Data Acknowledged" : "Character Data Acknowledgment Failed")));
        Mediator.Publish(new RefreshUiMessage());
    }

    public void RemoveGroup(GroupData data)
    {
        _allGroups.TryRemove(data, out _);

        foreach (var item in _allClientPairs.ToList())
        {
            if (item.Value.UserPair.Groups.Contains(data.GID, StringComparer.Ordinal))
            {
                item.Value.UserPair.Groups.Remove(data.GID);

                // Only mark offline if not directly paired and has no other group connections
                if (!item.Value.UserPair.Groups.Any() && !item.Value.IsDirectlyPaired)
                {
                    item.Value.ResetSpheneDataToVanilla();
                    item.Value.MarkOffline(wait: true, endGracePeriod: true);
                    _allClientPairs.TryRemove(item.Key, out _);
                }
            }
        }

        RecreateLazy();
    }

    public void RemoveGroupPair(GroupPairDto dto)
    {
        if (_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            pair.UserPair.Groups.Remove(dto.Group.GID);

            // If the pair has no group connections left AND is not directly paired, mark them offline
            // Directly paired users should remain online regardless of group membership
            if (!pair.UserPair.Groups.Any() && !pair.IsDirectlyPaired)
            {
                pair.ResetSpheneDataToVanilla();
                pair.MarkOffline(wait: true, endGracePeriod: true);
                _allClientPairs.TryRemove(dto.User, out _);
            }
        }

        RecreateLazy();
    }

    public void UpdateMutualVisibility(MutualVisibilityDto dto)
    {
        try
        {
            var currentUid = _apiController.Value.UID;
            if (string.IsNullOrEmpty(currentUid)) return;

            UserData? other = null;
            if (string.Equals(dto.UserA.UID, currentUid, StringComparison.Ordinal))
                other = dto.UserB;
            else if (string.Equals(dto.UserB.UID, currentUid, StringComparison.Ordinal))
                other = dto.UserA;
            else
                return;

            if (other != null && !_allClientPairs.ContainsKey(other))
            {
                // Connect/zone-switch race: visibility state regularly arrives before the pair
                // list pull creates the entry. Dropping it strands the pair invisible until the
                // next state change - defer exactly like online/chara-data events instead.
                _pendingMutualVisibilityDtos[other.UID] = dto;
                Logger.LogDebug("{tag} Mutual visibility deferred: pair missing user={user} state={state}", SyncProgressTag, other.AliasOrUID, dto.IsMutuallyVisible);
                return;
            }

            if (other != null && _allClientPairs.TryGetValue(other, out var pair))
            {
                if (_localVisibilityGateActive)
                {
                    // Gate has precedence: never allow mutual=true while gate is active
                    if (dto.IsMutuallyVisible)
                    {
                        Logger.LogDebug("Ignoring mutual=true for {user} due to local gate active", other.AliasOrUID);
                    }
                    pair.SetMutualVisibility(false);
                }
                else
                {
                    pair.SetMutualVisibility(dto.IsMutuallyVisible);
                    Logger.LogDebug("Mutual visibility updated for {user}: {state}", other.AliasOrUID, dto.IsMutuallyVisible);
                }
                Mediator.Publish(new RefreshUiMessage());
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to update mutual visibility");
        }
    }

    public void UpdateGposeState(UserGposeStateDto dto)
    {
        try
        {
            if (dto == null) return;

            if (!_allClientPairs.TryGetValue(dto.User, out var pair))
            {
                pair = GetPairByUID(dto.User.UID);
            }

            if (pair == null) return;

            pair.SetGposeState(dto.IsInGpose);
            Mediator.Publish(new RefreshUiMessage());
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to update GPose state");
        }
    }

    /// <summary>Removes the direct-pair relation locally and clears UID-scoped
    /// client state that would otherwise keep a deleted user alive in folders,
    /// filters or performance exceptions.</summary>
    public void RemoveUserPair(UserDto dto)
    {
        var key = GetOfflineGraceKey(dto.User);
        CancelPendingOfflineGraceByKey(key);
        CancelPendingOfflineCharacterDataPurgeByKey(key);

        var pair = _allClientPairs.TryGetValue(dto.User, out var directPair)
            ? directPair
            : GetPairByUID(dto.User.UID);
        var removalUser = pair?.UserData ?? dto.User;
        Logger.LogDebug("Pair list: remove user={user} foundEntry={found} keepViaGroups={keep}",
            removalUser.AliasOrUID, pair != null, pair?.HasAnyConnection() ?? false);

        if (pair != null)
        {
            pair.UserPair.IndividualPairStatus = API.Data.Enum.IndividualPairStatus.None;
            pair.UserPair.IsOutgoingIndividualPair = false;

            if (!pair.HasAnyConnection())
            {
                pair.ResetSpheneDataToVanilla();
                pair.MarkOffline(wait: true, endGracePeriod: true);
                _allClientPairs.TryRemove(pair.UserData, out _);
                RemoveCachedPairCharacterData(pair.UserData);
                Mediator.Publish(new ClearProfileDataMessage(pair.UserData));
            }
        }

        UpdateIndividualPairRequestState(removalUser, API.Data.Enum.IndividualPairStatus.None, isOutgoingIndividualPair: false);

        if (!string.IsNullOrEmpty(removalUser.UID))
        {
            _pendingOnlineDtos.TryRemove(removalUser.UID, out _);
            _pendingCharaDataDtos.TryRemove(removalUser.UID, out _);
        }

        RemoveLocalUserAssociations(removalUser);
        RecreateLazy();
    }

    private void RemoveLocalUserAssociations(UserData user)
    {
        var uid = user.UID;
        if (string.IsNullOrWhiteSpace(uid))
        {
            return;
        }

        if (string.Equals(LastAddedUser?.UserData.UID, uid, StringComparison.Ordinal))
        {
            LastAddedUser = null;
        }

        if (_configurationService.Current.PrePausedPairs.Remove(uid))
        {
            _configurationService.Save();
        }

        var whitelist = _playerPerformanceConfigService.Current.UIDsToIgnore;
        var removedWhitelistEntries = whitelist.RemoveAll(entry =>
            string.Equals(entry, uid, StringComparison.Ordinal)
            || (!string.IsNullOrEmpty(user.Alias)
                && string.Equals(entry, user.Alias, StringComparison.Ordinal)));
        if (removedWhitelistEntries > 0)
        {
            _playerPerformanceConfigService.Save();
        }

        _serverConfigurationManager.RemoveLocalUserState(uid);
    }

    private void UpdateIndividualPairRequestState(UserData user, API.Data.Enum.IndividualPairStatus status, bool isOutgoingIndividualPair)
    {
        var uid = user.UID;
        if (string.IsNullOrWhiteSpace(uid))
        {
            return;
        }

        var shouldTrackInboundRequest = status == API.Data.Enum.IndividualPairStatus.OneSided && !isOutgoingIndividualPair;
        var addedNewInboundRequest = false;
        _individualPairRequestLock.Enter();
        try
        {
            if (shouldTrackInboundRequest)
            {
                if (_configurationService.Current.DeclinedPairRequestUids.Contains(uid))
                {
                    Logger.LogDebug("Pair requests: inbound uid={uid} ignored - on persisted decline list", uid);
                    _ignoredInboundIndividualPairRequestUids.Add(uid);
                    return;
                }
                if (_ignoredInboundIndividualPairRequestUids.Contains(uid))
                {
                    Logger.LogDebug("Pair requests: inbound uid={uid} ignored - declined this session", uid);
                    return;
                }
                if (_inboundIndividualPairRequestUids.Add(uid))
                {
                    _unseenInboundIndividualPairRequestUids.Add(uid);
                    addedNewInboundRequest = true;
                }
            }
            else
            {
                _inboundIndividualPairRequestUids.Remove(uid);
                _unseenInboundIndividualPairRequestUids.Remove(uid);
                _ignoredInboundIndividualPairRequestUids.Remove(uid);
            }
        }
        finally
        {
            _individualPairRequestLock.Exit();
        }

        if (addedNewInboundRequest)
        {
            Mediator.Publish(new RefreshUiMessage());
        }
    }

    public void SetGroupInfo(GroupInfoDto dto)
    {
        // The dictionary key is immutable GroupData - patch the stored value so
        // a rename broadcast lands even when the key still carries the old alias.
        if (_allGroups.TryGetValue(dto.Group, out var info))
        {
            info.Group = dto.Group;
            info.Owner = dto.Owner;
            info.GroupPermissions = dto.GroupPermissions;
        }

        RecreateLazy();
    }

    public void UpdatePairPermissions(UserPermissionsDto dto)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            throw new InvalidOperationException("No such pair for " + dto);
        }

        if (pair.UserPair == null) throw new InvalidOperationException("No direct pair for " + dto);

        if (pair.UserPair.OtherPermissions.IsPaused() != dto.Permissions.IsPaused())
        {
            Mediator.Publish(new ClearProfileDataMessage(dto.User));
            
            if (dto.Permissions.IsPaused())
            {
                var key = GetOfflineGraceKey(dto.User);
                CancelPendingOfflineGraceByKey(key);
                pair.ResetSpheneDataToVanilla();
                // Pausing is a deliberate act, not a connection hiccup: the grace window must not
                // apply here. End it immediately so cached character data is dropped and the pair
                // handler disposes now instead of 10 seconds later.
                pair.MarkOffline(endGracePeriod: true);
            }
        }

        pair.UserPair.OtherPermissions = dto.Permissions;

        Logger.LogTrace("Paused: {paused}, Anims: {anims}, Sounds: {sounds}, VFX: {vfx}",
            pair.UserPair.OtherPermissions.IsPaused(),
            pair.UserPair.OtherPermissions.IsDisableAnimations(),
            pair.UserPair.OtherPermissions.IsDisableSounds(),
            pair.UserPair.OtherPermissions.IsDisableVFX());

        if (!pair.IsPaused)
            pair.ApplyLastReceivedData();

        RecreateLazy();
    }

    public void UpdateSelfPairPermissions(UserPermissionsDto dto)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            throw new InvalidOperationException("No such pair for " + dto);
        }

        if (pair.UserPair.OwnPermissions.IsPaused() != dto.Permissions.IsPaused())
        {
            Mediator.Publish(new ClearProfileDataMessage(dto.User));
        }

        pair.UserPair.OwnPermissions = dto.Permissions;

        Logger.LogTrace("Paused: {paused}, Anims: {anims}, Sounds: {sounds}, VFX: {vfx}",
            pair.UserPair.OwnPermissions.IsPaused(),
            pair.UserPair.OwnPermissions.IsDisableAnimations(),
            pair.UserPair.OwnPermissions.IsDisableSounds(),
            pair.UserPair.OwnPermissions.IsDisableVFX());

        EnforceVanillaForPausedPairs("UpdateSelfPairPermissions");

        if (!pair.IsPaused)
            pair.ApplyLastReceivedData();

        RecreateLazy();
    }

    public void UpdatePenumbraReceivePreference(UserPenumbraReceivePreferenceDto dto)
    {
        if (!_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            return;
        }

        if (pair.UserPair.OtherAllowsReceivingPenumbraMods == dto.AllowReceivingPenumbraMods)
        {
            return;
        }

        pair.UserPair.OtherAllowsReceivingPenumbraMods = dto.AllowReceivingPenumbraMods;
        Mediator.Publish(new StructuralRefreshUiMessage());
    }

    public void UpdateSupporterStyle(UserSupporterStyleDto dto)
    {
        // The server embeds a bare UserData(uid) in style pushes; record equality
        // spans alias/displayname/supporter fields, so a direct dictionary lookup
        // would silently miss aliased pairs. UID comparison is the stable key here.
        var pair = GetPairByUID(dto.User.UID);
        if (pair == null)
        {
            return;
        }

        pair.UserPair.OtherSupporterStyle = dto.Style;
        Mediator.Publish(new StructuralRefreshUiMessage());
    }

    internal void ReceiveUploadStatus(UserUploadStatusDto dto)
    {
        if (_allClientPairs.TryGetValue(dto.User, out var existingPair) && existingPair.IsVisible)
        {
            existingPair.SetIsUploading(dto.IsUploading);
        }
    }

    private void OnPenumbraModTransferCompleted(PenumbraModTransferCompletedMessage message)
    {
        var senderUid = message.Notification.Sender?.UID ?? string.Empty;
        if (string.IsNullOrWhiteSpace(senderUid))
        {
            return;
        }

        var pair = GetPairByUID(senderUid);
        if (pair == null)
        {
            return;
        }

        pair.SetIsUploading(isUploading: false);
    }

    internal void SetGroupStaffState(GroupData group, SyncshellStaffStateDto staffState)
    {
        if (!_allGroups.TryGetValue(group, out var info)) return;

        info.StaffState = staffState;
        var assignedUids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var assignment in staffState.StaffAssignments)
        {
            assignedUids.Add(assignment.UserUID);
        }

        foreach (var entry in info.GroupPairUserInfos.ToList())
        {
            var flags = entry.Value;
            var hadStaffFlag = flags.IsStaff();
            flags.SetStaff(assignedUids.Contains(entry.Key));
            if (flags == API.Data.Enum.GroupPairUserInfo.None && hadStaffFlag)
            {
                info.GroupPairUserInfos.Remove(entry.Key);
            }
            else if (flags != entry.Value)
            {
                info.GroupPairUserInfos[entry.Key] = flags;
            }
        }

        foreach (var uid in assignedUids)
        {
            if (!info.GroupPairUserInfos.ContainsKey(uid))
            {
                info.GroupPairUserInfos[uid] = API.Data.Enum.GroupPairUserInfo.IsStaff;
            }
        }
        RecreateLazy();
    }

    internal void SetGroupPairStatusInfo(GroupPairUserInfoDto dto)
    {
        _allGroups[dto.Group].GroupPairUserInfos[dto.UID] = dto.GroupUserInfo;
        RecreateLazy();
    }

    internal void SetGroupPermissions(GroupPermissionDto dto)
    {
        _allGroups[dto.Group].GroupPermissions = dto.Permissions;
        RecreateLazy();
    }

    public void EnforceVanillaForPausedPairs(string source)
    {
        var affectedPairs = 0;
        foreach (var pair in _allClientPairs.Values)
        {
            if (!pair.IsPaused)
            {
                continue;
            }

            // Reset all Sphene-manipulated data to vanilla for ALL paused pairs, including non-visible and offline ones
            pair.ResetSpheneDataToVanilla();
            
            Mediator.Publish(new ClearProfileDataMessage(pair.UserData));
            pair.MarkOffline(endGracePeriod: true);
            
            affectedPairs++;
        }

        if (affectedPairs > 0)
        {
            Logger.LogInformation("Vanilla cleanup ({source}): enforced vanilla for {count} paused pair(s)", source, affectedPairs);
        }
    }

    internal void SetGroupStatusInfo(GroupPairUserInfoDto dto)
    {
        _allGroups[dto.Group].GroupUserInfo = dto.GroupUserInfo;
        RecreateLazy();
    }

    internal void UpdateGroupPairPermissions(GroupPairUserPermissionDto dto)
    {
        _allGroups[dto.Group].GroupUserPermissions = dto.GroupPairPermissions;
        RecreateLazy();
    }

    internal void UpdateIndividualPairStatus(UserIndividualPairStatusDto dto)
    {
        if (_allClientPairs.TryGetValue(dto.User, out var pair))
        {
            var declinedInbound = dto.IndividualPairStatus == API.Data.Enum.IndividualPairStatus.OneSided
                && !pair.UserPair.IsOutgoingIndividualPair
                && IsDeclinedInboundRequest(dto.User.UID);
            if (declinedInbound)
            {
                Logger.LogDebug("Pair list: status push user={user} OneSided inbound suppressed (declined)", dto.User.AliasOrUID);
            }
            pair.UserPair.IndividualPairStatus = declinedInbound
                ? API.Data.Enum.IndividualPairStatus.None : dto.IndividualPairStatus;
            if (dto.IndividualPairStatus != API.Data.Enum.IndividualPairStatus.OneSided)
            {
                pair.UserPair.IsOutgoingIndividualPair = false;
            }
            RecreateLazy();
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        CancelAllPendingOfflineGrace();
        CancelAllPendingOfflineCharacterDataPurges();
        _dalamudContextMenu.OnMenuOpened -= DalamudContextMenuOnOnOpenGameObjectContextMenu;

        DisposePairs();
    }

    private void DalamudContextMenuOnOnOpenGameObjectContextMenu(Dalamud.Game.Gui.ContextMenu.IMenuOpenedArgs args)
    {
        if (args.MenuType == Dalamud.Game.Gui.ContextMenu.ContextMenuType.Inventory) return;
        if (!_configurationService.Current.EnableRightClickMenus) return;

        foreach (var pair in _allClientPairs.Where((p => p.Value.IsMutuallyVisible)))
        {
            pair.Value.AddContextMenu(args);
        }
    }

    private Lazy<List<Pair>> DirectPairsLazy() => new(() => _allClientPairs.Select(k => k.Value)
        .Where(k => k.IndividualPairStatus != API.Data.Enum.IndividualPairStatus.None).ToList());

    private void DisposePairs()
    {
        Logger.LogDebug("Disposing all Pairs");
        foreach (var item in _allClientPairs.ToList())
        {
            try
            {
                item.Value.Dispose();
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed to dispose pair for {user}", item.Key);
            }
        }

        RecreateLazy();
    }

    private static string GetOfflineGraceKey(UserData user)
    {
        if (!string.IsNullOrWhiteSpace(user.UID))
        {
            return user.UID;
        }

        return user.AliasOrUID;
    }

    private bool CancelPendingOfflineGraceByKey(string key)
    {
        if (_pendingOfflineGrace.TryRemove(key, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
            return true;
        }

        return false;
    }

    private void CancelPendingOfflineCharacterDataPurgeByKey(string key)
    {
        if (_pendingOfflineCharacterDataPurge.TryRemove(key, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    private void CancelAllPendingOfflineCharacterDataPurges()
    {
        foreach (var pending in _pendingOfflineCharacterDataPurge.ToArray())
        {
            CancelPendingOfflineCharacterDataPurgeByKey(pending.Key);
        }
    }

    private void StartOfflineCharacterDataPurge(UserData user)
    {
        var key = GetOfflineGraceKey(user);
        CancelPendingOfflineCharacterDataPurgeByKey(key);

        var cts = new CancellationTokenSource();
        _pendingOfflineCharacterDataPurge[key] = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_offlineCharacterDataPurgeWindow, cts.Token).ConfigureAwait(false);

                if (!_pendingOfflineCharacterDataPurge.TryGetValue(key, out var activeCts) || !ReferenceEquals(activeCts, cts))
                {
                    return;
                }

                if (_allClientPairs.TryGetValue(user, out var pair) && !pair.IsOnline)
                {
                    RemoveCachedPairCharacterData(user);
                    pair.MarkOffline();
                    RecreateLazy();
                }
            }
            catch (OperationCanceledException)
            {
                Logger.LogDebug("{tag} Offline character data purge cancelled for userKey={key}", SyncProgressTag, key);
            }
            finally
            {
                if (_pendingOfflineCharacterDataPurge.TryGetValue(key, out var activeCts) && ReferenceEquals(activeCts, cts))
                {
                    _pendingOfflineCharacterDataPurge.TryRemove(key, out _);
                }

                cts.Dispose();
            }
        });
    }

    private void ClearAllCachedPairCharacterDataOnStartup()
    {
        try
        {
            if (_pairCharacterCacheConfigService.Current.PairCharacterDataCache.Count == 0)
            {
                return;
            }

            _pairCharacterCacheConfigService.Current.PairCharacterDataCache.Clear();
            _pairCharacterCacheConfigService.Save();
            Logger.LogInformation("Cleared cached pair character data on startup");
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to clear cached pair character data on startup");
        }
    }

    public void CancelAllPendingOfflineGrace()
    {
        foreach (var pending in _pendingOfflineGrace.ToArray())
        {
            CancelPendingOfflineGraceByKey(pending.Key);
        }
    }

    private Lazy<Dictionary<GroupFullInfoDto, List<Pair>>> GroupPairsLazy()
    {
        return new Lazy<Dictionary<GroupFullInfoDto, List<Pair>>>(() =>
        {
            Dictionary<GroupFullInfoDto, List<Pair>> outDict = [];
            foreach (var group in _allGroups)
            {
                // Get pairs that are official members of this group
                var memberPairs = _allClientPairs.Select(p => p.Value).Where(p => p.UserPair.Groups.Exists(g => GroupDataComparer.Instance.Equals(group.Key, new(g)))).ToList();
                
                // Also include visible users who are members of this group but not currently in memberPairs
                // This handles cases where visible users are syncshell members but not showing up
                var visibleMemberPairs = _allClientPairs.Select(p => p.Value)
                    .Where(p => p.IsMutuallyVisible && 
                               !memberPairs.Contains(p) && 
                               group.Value.GroupPairUserInfos.ContainsKey(p.UserData.UID))
                    .ToList();
                memberPairs.AddRange(visibleMemberPairs);
                
                // For area-bound syncshells with no permanent members, also include all visible users
                if (group.Value.GroupPairUserInfos.Count == 0 && _areaBoundSyncshellService.Value.IsAreaBoundSyncshell(group.Value.Group.GID))
                {
                    var areaBoundVisiblePairs = _allClientPairs.Select(p => p.Value).Where(p => p.IsMutuallyVisible && !memberPairs.Contains(p)).ToList();
                    memberPairs.AddRange(areaBoundVisiblePairs);
                }
                
                outDict[group.Value] = memberPairs;
            }
            return outDict;
        });
    }

    private Lazy<Dictionary<Pair, List<GroupFullInfoDto>>> PairsWithGroupsLazy()
    {
        return new Lazy<Dictionary<Pair, List<GroupFullInfoDto>>>(() =>
        {
            Dictionary<Pair, List<GroupFullInfoDto>> outDict = [];

            foreach (var pair in _allClientPairs.Select(k => k.Value))
            {
                // Get groups this pair is officially a member of
                var memberGroups = _allGroups.Where(k => pair.UserPair.Groups.Contains(k.Key.GID, StringComparer.Ordinal)).Select(k => k.Value).ToList();
                
                // For visible users, also check if they should be included in area-bound syncshells
                if (pair.IsMutuallyVisible)
                {
                    foreach (var group in _allGroups.Values)
                    {
                        // Skip if already a member
                        if (memberGroups.Contains(group)) continue;
                        
                        // Check if this is an area-bound syncshell with no permanent members
                        if (group.GroupPairUserInfos.Count == 0 && _areaBoundSyncshellService.Value.IsAreaBoundSyncshell(group.Group.GID))
                        {
                            memberGroups.Add(group);
                        }
                    }
                }
                
                outDict[pair] = memberGroups;
            }

            return outDict;
        });
    }

    private void ReapplyPairData()
    {
        foreach (var pair in _allClientPairs.Select(k => k.Value))
        {
            pair.ApplyLastReceivedData(forced: false);
        }
    }

    /// <summary>
    /// Apply local gate precedence: ensure mutual visibility is false server-side
    /// and proactively report proximity=false for all pairs during gate states.
    /// </summary>
    private void ApplyLocalVisibilityGate(bool hidden, string source)
    {
        try
        {
            if (!hidden) return;

            Logger.LogDebug("Applying local visibility gate from {source}", source);
            _localVisibilityGateActive = true;
            _visibilityGateService.Activate();
            foreach (var pair in _allClientPairs.Values)
            {
                // Force mutual visibility to false locally and inform the server
                pair.SetMutualVisibility(false);
                pair.ReportVisibility(false);
            }
            // Trigger immediate visibility reevaluation on handlers
            Mediator.Publish(new FrameworkUpdateMessage());
            Mediator.Publish(new RefreshUiMessage());
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to apply local visibility gate from {source}", source);
        }
    }

    private void ClearLocalVisibilityGate(string source)
    {
        try
        {
            if (!_localVisibilityGateActive) return;
            _localVisibilityGateActive = false;
            _visibilityGateService.Deactivate();
            Logger.LogDebug("Cleared local visibility gate from {source}", source);
            Mediator.Publish(new RefreshUiMessage());
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to clear local visibility gate from {source}", source);
        }
    }

    public void SetPendingAcknowledgmentForUsers(List<UserData> users, string acknowledgmentId)
    {
        foreach (var userData in users)
        {
            if (_allClientPairs.TryGetValue(userData, out var pair))
            {
                _ = pair.SetPendingAcknowledgment(acknowledgmentId);
                Logger.LogDebug("Set pending acknowledgment for user {user} with ID {id}", userData.AliasOrUID, acknowledgmentId);
                
                // Start timeout tracking for this acknowledgment
                _acknowledgmentTimeoutManager.StartTimeout(acknowledgmentId, userData, acknowledgmentId);
            }
        }
        
        // Add notification for multiple users
        if (users.Count > 1)
        {
            _messageService.AddTaggedMessage(
                $"ack_users_{acknowledgmentId}",
                $"Waiting for acknowledgment from {users.Count} users",
                SpheneConfiguration.Models.NotificationType.Info,
                "Acknowledgment Pending",
                TimeSpan.FromSeconds(3)
            );
        }
        else if (users.Count == 1)
        {
            _messageService.AddTaggedMessage(
                $"ack_user_{acknowledgmentId}_{users[0].UID}",
                $"Waiting for acknowledgment from {users[0].AliasOrUID}",
                SpheneConfiguration.Models.NotificationType.Info,
                "Acknowledgment Pending",
                TimeSpan.FromSeconds(3)
            );
        }
        
        Mediator.Publish(new RefreshUiMessage());
    }
    

    public void SetPendingAcknowledgmentForSender(List<UserData> recipients, string acknowledgmentId)
    {
        var ackRecipients = new List<UserData>();
        foreach (var recipient in recipients)
        {
            if (_allClientPairs.TryGetValue(recipient, out var pair))
            {
                ScheduleLegacyAssumedSuccess(pair.UserData.UID, acknowledgmentId);
                if (!pair.IsLegacyAcknowledgmentClient)
                {
                    ackRecipients.Add(recipient);
                }
                else
                {
                    _ = pair.SetPendingAcknowledgment(acknowledgmentId);
                }
            }
        }

        if (ackRecipients.Count > 0)
        {
            _sessionAcknowledgmentManager.SetPendingAcknowledgmentForHashVersion(ackRecipients, acknowledgmentId);

            foreach (var recipient in ackRecipients)
            {
                if (_allClientPairs.TryGetValue(recipient, out var pair))
                {
                    _ = pair.SetPendingAcknowledgment(acknowledgmentId);
                    Logger.LogDebug("Set pending acknowledgment on pair for recipient {user} with ID {id}", recipient.AliasOrUID, acknowledgmentId);
                    _acknowledgmentTimeoutManager.StartTimeout(acknowledgmentId, recipient, acknowledgmentId);
                }
            }
        }

        Mediator.Publish(new RefreshUiMessage());
    }

    private void ScheduleLegacyAssumedSuccess(string? userUid, string acknowledgmentId)
    {
        if (string.IsNullOrWhiteSpace(userUid) || string.IsNullOrWhiteSpace(acknowledgmentId))
        {
            return;
        }

        var key = userUid;
        var newTimer = new Timer(_ =>
        {
            try
            {
                var pair = GetPairByUID(userUid);
                if (pair == null)
                {
                    return;
                }

                if (!pair.IsLegacyAcknowledgmentClient)
                {
                    return;
                }

                if (!pair.HasPendingAcknowledgment || !string.Equals(pair.LastAcknowledgmentId, acknowledgmentId, StringComparison.Ordinal))
                {
                    return;
                }

                _acknowledgmentTimeoutManager.CancelTimeout(acknowledgmentId, userUid);
                pair.UpdateAcknowledgmentStatus(acknowledgmentId, true, DateTimeOffset.UtcNow).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Legacy ack auto-success failed for uid={uid} ackId={ackId}", userUid, acknowledgmentId);
            }
            finally
            {
                if (_legacyAckAssumeSuccessTimers.TryRemove(key, out var t))
                {
                    t.Dispose();
                }
            }
        }, null, TimeSpan.FromSeconds(LegacyAckAssumeSuccessSeconds), Timeout.InfiniteTimeSpan);

        _legacyAckAssumeSuccessTimers.AddOrUpdate(key, newTimer, (_, oldTimer) =>
        {
            oldTimer.Dispose();
            return newTimer;
        });
    }

    public bool HasPendingAcknowledgmentForUser(UserData userData)
    {
        var hasIndividualPending = false;
        if (_allClientPairs.TryGetValue(userData, out var pair))
        {
            hasIndividualPending = pair.HasPendingAcknowledgment;
        }
        return hasIndividualPending;
    }

    public bool HasAnySenderPendingAcknowledgments()
    {
        var anyPairPending = false;
        foreach (var pair in _allClientPairs.Values)
        {
            if (pair.HasPendingAcknowledgment)
            {
                anyPairPending = true;
                break;
            }
        }
        return anyPairPending || _sessionAcknowledgmentManager.HasPendingAcknowledgments();
    }

    public void SetPendingAcknowledgmentForBuildStart()
    {
        // Get all visible and online pairs
        var visiblePairs = _allClientPairs.Values
            .Where(p => p.IsVisible && p.IsOnline)
            .ToList();
        
        if (visiblePairs.Any())
        {
            // Set UI pending status without creating a trackable acknowledgment
            // This will show the yellow clock until real data is sent
            foreach (var pair in visiblePairs)
            {
                pair.SetBuildStartPendingStatus();
            }
            
            // Add notification for build start
            _messageService.AddTaggedMessage(
                "build_start_pending",
                "Character data build started - waiting for acknowledgments",
                SpheneConfiguration.Models.NotificationType.Info,
                "Build Started",
                TimeSpan.FromSeconds(3)
            );
        }
    }

    private void ClearBuildStartPendingAcknowledgments()
    {
        foreach (var pair in _allClientPairs.Values)
        {
            pair.ClearBuildStartPendingStatus();
        }

        Mediator.Publish(new RefreshUiMessage());
    }

    public Pair? GetPairForUser(UserData userData)
    {
        _allClientPairs.TryGetValue(userData, out var pair);
        return pair;
    }

    private void RecreateLazy()
    {
        _directPairsInternal = DirectPairsLazy();
        _groupPairsInternal = GroupPairsLazy();
        _pairsWithGroupsInternal = PairsWithGroupsLazy();
        Mediator.Publish(new StructuralRefreshUiMessage());
    }

    private async Task ReconcilePairCacheWithServerAsync()
    {
        if (!_apiController.Value.IsConnected)
        {
            return;
        }

        List<UserFullPairDto> pairedClients;
        try
        {
            pairedClients = await _apiController.Value.UserGetPairedClients().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to reconcile pair cache with server");
            return;
        }

        var permissionsChanged = false;
        foreach (var dto in pairedClients)
        {
            if (!_allClientPairs.TryGetValue(dto.User, out var pair))
            {
                continue;
            }

            var cachedHash = pair.LastReceivedCharacterDataHash;
            if (string.IsNullOrEmpty(cachedHash) || string.IsNullOrEmpty(dto.User.UID))
            {
                continue;
            }

            try
            {
                var validation = await _apiController.Value.ValidateCharaDataHash(dto.User.UID, cachedHash).ConfigureAwait(false);
                var cacheStale = validation != null
                    && (!validation.IsValid
                        || (!string.IsNullOrEmpty(validation.CurrentHash)
                            && !string.Equals(validation.CurrentHash, cachedHash, StringComparison.Ordinal)));

                if (cacheStale || pair.IsVisible)
                {
                    pair.ReportVisibility(true);
                }
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed to validate cached hash for {user}", dto.User.AliasOrUID);
            }
        }

        if (permissionsChanged) RecreateLazy();
    }

    private void ProcessPendingPairEvents(string? uid)
    {
        if (string.IsNullOrEmpty(uid))
        {
            return;
        }

        var pair = GetPairByUID(uid);
        if (pair == null)
        {
            return;
        }

        if (_pendingOnlineDtos.TryRemove(uid, out var pendingOnlineDto))
        {
            Logger.LogDebug("{tag} Online replay: user={user}", SyncProgressTag, pendingOnlineDto.User.AliasOrUID);
            MarkPairOnline(pendingOnlineDto, sendNotif: false);
        }

        if (_pendingMutualVisibilityDtos.TryRemove(uid, out var pendingVisibilityDto))
        {
            Logger.LogDebug("{tag} Mutual visibility replay: user={user} state={state}", SyncProgressTag, uid, pendingVisibilityDto.IsMutuallyVisible);
            if (!_localVisibilityGateActive)
            {
                pair.SetMutualVisibility(pendingVisibilityDto.IsMutuallyVisible);
            }
        }

        if (_pendingCharaDataDtos.TryRemove(uid, out var pendingCharaDataDto))
        {
            Logger.LogDebug("{tag} Data replay: user={user} hash={hash}", SyncProgressTag,
                pendingCharaDataDto.User.AliasOrUID, pendingCharaDataDto.DataHash[..Math.Min(8, pendingCharaDataDto.DataHash.Length)]);
            pair.ApplyData(pendingCharaDataDto);
            CachePairCharacterData(pendingCharaDataDto.User, pendingCharaDataDto.CharaData);
        }
    }

    private void RestorePairCharacterDataFromCache(Pair pair, bool created)
    {
        if (!created || pair.LastReceivedCharacterData != null || string.IsNullOrEmpty(pair.UserData.UID))
        {
            return;
        }

        var cache = GetCurrentPairCharacterCache();
        if (cache == null)
        {
            return;
        }
        if (!cache.TryGetValue(pair.UserData.UID, out var cachedData) || cachedData.CharacterData == null)
        {
            return;
        }

        pair.RestoreReceivedCharacterDataCache(cachedData.CharacterData, cachedData.LastUpdatedUtc);
        if (!pair.IsPaused)
        {
            pair.ApplyLastReceivedData();
        }
    }

    private void CachePairCharacterData(UserData user, CharacterData? characterData)
    {
        if (characterData == null || string.IsNullOrEmpty(user.UID))
        {
            return;
        }

        var cache = GetCurrentPairCharacterCache();
        if (cache == null)
        {
            return;
        }
        cache[user.UID] = new PairCharacterCacheConfig.CachedPairCharacterData
        {
            CharacterData = characterData.DeepClone(),
            DataHash = characterData.DataHash.Value,
            LastUpdatedUtc = DateTimeOffset.UtcNow
        };

        if (cache.Count > MaxPairCharacterCacheEntries)
        {
            var toRemove = cache.OrderBy(kvp => kvp.Value.LastUpdatedUtc).Take(cache.Count - MaxPairCharacterCacheEntries).Select(kvp => kvp.Key).ToList();
            foreach (var key in toRemove)
            {
                cache.Remove(key);
            }
        }

        _pairCharacterCacheConfigService.Save();
    }

    private void RemoveCachedPairCharacterData(UserData user)
    {
        if (string.IsNullOrEmpty(user.UID))
        {
            return;
        }

        var removed = false;
        var cache = GetCurrentPairCharacterCache(createIfMissing: false);
        if (cache != null)
        {
            removed = cache.Remove(user.UID);
        }

        try
        {
            var playerName = _dalamudUtilService.GetPlayerNameAsync().GetAwaiter().GetResult();
            var worldId = _dalamudUtilService.GetHomeWorldIdAsync().GetAwaiter().GetResult();
            var cacheKey = playerName + "_" + worldId.ToString(CultureInfo.InvariantCulture);
            var typedRoot = _pairCharacterCacheConfigService.Current.PairMinionMountDataCache;
            if (typedRoot.TryGetValue(cacheKey, out var typedOwnerCache))
            {
                removed |= typedOwnerCache.Remove(user.UID);
                if (typedOwnerCache.Count == 0)
                {
                    typedRoot.Remove(cacheKey);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to remove typed minion/mount cache for {user}", user.UID);
        }

        if (removed)
        {
            _pairCharacterCacheConfigService.Save();
        }
    }

    private void ClearCurrentPairCharacterCache()
    {
        try
        {
            var playerName = _dalamudUtilService.GetPlayerNameAsync().GetAwaiter().GetResult();
            var worldId = _dalamudUtilService.GetHomeWorldIdAsync().GetAwaiter().GetResult();
            var cacheKey = playerName + "_" + worldId.ToString(CultureInfo.InvariantCulture);

            if (_pairCharacterCacheConfigService.Current.PairCharacterDataCache.Remove(cacheKey))
            {
                _pairCharacterCacheConfigService.Save();
                Logger.LogDebug("Cleared pair character data cache for {cacheKey}", cacheKey);
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to clear pair character data cache");
        }
    }

    private Dictionary<string, PairCharacterCacheConfig.CachedPairCharacterData>? GetCurrentPairCharacterCache(bool createIfMissing = true)
    {
        var playerName = _dalamudUtilService.GetPlayerNameAsync().GetAwaiter().GetResult();
        var worldId = _dalamudUtilService.GetHomeWorldIdAsync().GetAwaiter().GetResult();
        var cacheKey = playerName + "_" + worldId.ToString(CultureInfo.InvariantCulture);

        if (!_pairCharacterCacheConfigService.Current.PairCharacterDataCache.TryGetValue(cacheKey, out var cache))
        {
            if (!createIfMissing)
            {
                return null;
            }

            _pairCharacterCacheConfigService.Current.PairCharacterDataCache[cacheKey] = cache = new Dictionary<string, PairCharacterCacheConfig.CachedPairCharacterData>(StringComparer.Ordinal);
        }

        return cache;
    }
}
