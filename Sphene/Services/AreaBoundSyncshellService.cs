using Dalamud.Plugin.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.API.Dto.CharaData;
using Sphene.API.Data;
using Sphene.API.Data.Extensions;
using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using Sphene.PlayerData.Pairs;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration.Models;
using Sphene.SpheneConfiguration;
using Sphene.Utils;
using Sphene.WebAPI;
using Sphene.WebAPI.SignalR.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sphene.Services;

public class AreaBoundSyncshellService : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly ILogger<AreaBoundSyncshellService> _logger;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly SpheneMediator _mediator;
    private readonly ApiController _apiController;
    private readonly SpheneConfigService _configService;
    private readonly PairManager _pairManager;
    
    private LocationInfo? _lastLocation;
    private string? _currentInteriorPropertyKey;
    private uint _currentInteriorEntryMapId;
    private readonly Dictionary<string, AreaBoundSyncshellDto> _areaBoundSyncshells = new(StringComparer.Ordinal);
    private readonly HashSet<string> _currentlyJoinedAreaSyncshells = new(StringComparer.Ordinal);
    private readonly Lock _joinedSyncshellsLock = new();
    private readonly HashSet<string> _notifiedSyncshells = new(StringComparer.Ordinal); // Track which syncshells we've already notified about
    private readonly Timer _locationCheckTimer;
    private bool _isEnabled = true;
    private volatile bool _hasRefreshedAreaSyncshells = false;
    private string _lastConnectedShard = string.Empty;
    private int _locationCheckInProgress = 0;
    private int _selectionTriggerInProgress = 0;
    private volatile bool _uiServiceInitialized = false;

    public AreaBoundSyncshellService(ILogger<AreaBoundSyncshellService> logger, 
        SpheneMediator mediator, 
        DalamudUtilService dalamudUtilService, 
        ApiController apiController,
        SpheneConfigService configService,
        PairManager pairManager) : base(logger, mediator)
    {
        _logger = logger;
        _dalamudUtilService = dalamudUtilService;
        _mediator = mediator;
        _apiController = apiController;
        _configService = configService;
        _pairManager = pairManager;
        
        // Check location every 1 second
        _locationCheckTimer = new Timer(CheckLocationChange, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        
        Mediator.Subscribe<AreaBoundJoinRequestMessage>(this, OnAreaBoundJoinRequest);
        Mediator.Subscribe<AreaBoundJoinResponseMessage>(this, OnAreaBoundJoinResponse);
        Mediator.Subscribe<ConnectedMessage>(this, OnConnected);
        Mediator.Subscribe<DisconnectedMessage>(this, OnDisconnected);
        Mediator.Subscribe<AreaBoundSyncshellConfigurationUpdateMessage>(this, OnAreaBoundSyncshellConfigurationUpdate);
        Mediator.Subscribe<UiServiceInitializedMessage>(this, OnUiServiceInitialized);
        
        _logger.LogDebug("AreaBoundSyncshellService initialized");
    }

    public int JoinedAreaSyncshellCount
    {
        get
        {
            _joinedSyncshellsLock.Enter();
            try
            {
                return _currentlyJoinedAreaSyncshells.Count;
            }
            finally
            {
                _joinedSyncshellsLock.Exit();
            }
        }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            _isEnabled = value;
            _logger.LogDebug("Area-bound syncshell service enabled: {Enabled}", _isEnabled);
        }
    }

    private async void CheckLocationChange(object? state)
    {
        if (!_isEnabled || !_apiController.IsConnected)
            return;

        if (Interlocked.Exchange(ref _locationCheckInProgress, 1) == 1)
            return;

        try
        {
            var currentLocation = await _dalamudUtilService.GetMapDataAsync().ConfigureAwait(false);
            
            if (_lastLocation == null || !LocationsMatch(_lastLocation.Value, currentLocation))
            {
                var oldLocation = _lastLocation;
                _lastLocation = currentLocation;
                
                _logger.LogDebug("Location changed from {OldLocation} to {NewLocation}", oldLocation, currentLocation);
                
                Mediator.Publish(new AreaBoundLocationChangedMessage(currentLocation, oldLocation));
                await HandleLocationChange(oldLocation, currentLocation).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking location change");
        }
        finally
        {
            Interlocked.Exchange(ref _locationCheckInProgress, 0);
        }
    }

    private async Task HandleLocationChange(LocationInfo? oldLocation, LocationInfo newLocation)
    {
        UpdateInteriorEntryBaseline(oldLocation, newLocation);

        // Only process area-bound syncshells when connected to server
        if (!_apiController.IsConnected)
        {
            _logger.LogDebug("Not connected to server, skipping area-bound syncshell processing");
            return;
        }
        
        if (oldLocation != null)
        {
            var syncshellsToLeave = new List<string>();
            
            foreach (var syncshellId in _currentlyJoinedAreaSyncshells)
            {
                if (_areaBoundSyncshells.TryGetValue(syncshellId, out var syncshell) && !IsLocationInBounds(syncshell, newLocation))
                {
                    var (decision, group) = await EvaluateAreaLeave(syncshellId).ConfigureAwait(false);
                    if (decision == AreaLeaveDecision.Leave)
                    {
                        syncshellsToLeave.Add(syncshellId);
                    }
                    else if (decision == AreaLeaveDecision.RetainAsStaff && group != null)
                    {
                        await SuspendAreaSync(group).ConfigureAwait(false);
                    }
                    else
                    {
                        _logger.LogDebug("Skipping auto-leave for syncshell {SyncshellId} - exempt membership", syncshellId);
                    }
                }
                else
                {
                    await ResumeAreaSync(syncshellId).ConfigureAwait(false);
                }
            }

            foreach (var syncshellId in syncshellsToLeave)
            {
                await LeaveSyncshell(syncshellId).ConfigureAwait(false);
                // Remove from notified list when leaving so we can notify again if we re-enter
                _notifiedSyncshells.Remove(syncshellId);
            }
        }
        
        // Join syncshells that are now applicable
        var syncshellsToJoin = _areaBoundSyncshells.Values
            .Where(syncshell => !_currentlyJoinedAreaSyncshells.Contains(syncshell.GID) && 
                               IsLocationInBounds(syncshell, newLocation))
            .ToList();

        if (syncshellsToJoin.Count == 0)
        {
            return; // No syncshells to join
        }

        if (!_uiServiceInitialized && _configService.Current.AutoShowAreaBoundSyncshellConsent)
        {
            _logger.LogDebug("UI service not initialized yet, deferring area-bound consent UI");
            foreach (var syncshell in syncshellsToJoin)
            {
                if (!_notifiedSyncshells.Contains(syncshell.GID))
                {
                    _notifiedSyncshells.Add(syncshell.GID);
                    SendAreaBoundNotification(syncshell);
                }
            }
            return;
        }

        // First, automatically join syncshells where user already has consent
        var (syncshellsWithConsent, syncshellsWithoutConsent) =
            await PartitionSyncshellsByConsentAsync(syncshellsToJoin).ConfigureAwait(false);
        await AutoJoinConsentedSyncshellsAsync(syncshellsWithConsent).ConfigureAwait(false);
        
        // Handle remaining syncshells without consent
        if (syncshellsWithoutConsent.Count == 0)
        {
            return; // All syncshells were auto-joined
        }

        // Check if automatic consent UI is enabled
        if (!_configService.Current.AutoShowAreaBoundSyncshellConsent)
        {
            _logger.LogDebug("Auto-show area syncshell consent is disabled, only notifying about available syncshells");
            
            // Only notify about available syncshells, don't show UI
            foreach (var syncshell in syncshellsWithoutConsent)
            {
                if (!_notifiedSyncshells.Contains(syncshell.GID))
                {
                    _notifiedSyncshells.Add(syncshell.GID);
                    SendAreaBoundNotification(syncshell);
                }
            }
            return;
        }

        // Check if multiple syncshells without consent are available
        if (syncshellsWithoutConsent.Count > 1)
        {
            // Show selection UI for multiple syncshells (only those without consent)
            _logger.LogDebug("Multiple area syncshells without consent available ({count}), showing selection UI", syncshellsWithoutConsent.Count);
            await PublishAreaSyncshellPromptAsync(syncshellsWithoutConsent).ConfigureAwait(false);

            // Notify about available area-bound syncshells if not already notified
            foreach (var syncshell in syncshellsWithoutConsent)
            {
                if (!_notifiedSyncshells.Contains(syncshell.GID))
                {
                    _notifiedSyncshells.Add(syncshell.GID);
                    SendAreaBoundNotification(syncshell);
                }
            }
            return;
        }

        // Single syncshell without consent - handle as before
        var singleSyncshell = syncshellsWithoutConsent[0];
        await PublishAreaSyncshellPromptAsync(syncshellsWithoutConsent).ConfigureAwait(false);

        // Notify about available area-bound syncshell if not already notified
        if (!_notifiedSyncshells.Contains(singleSyncshell.GID))
        {
            _notifiedSyncshells.Add(singleSyncshell.GID);
            SendAreaBoundNotification(singleSyncshell);
        }
    }

    private async Task<(List<AreaBoundSyncshellDto> WithConsent, List<AreaBoundSyncshellDto> WithoutConsent)> PartitionSyncshellsByConsentAsync(
        IEnumerable<AreaBoundSyncshellDto> syncshells)
    {
        var withConsent = new List<AreaBoundSyncshellDto>();
        var withoutConsent = new List<AreaBoundSyncshellDto>();

        foreach (var syncshell in syncshells)
        {
            try
            {
                if (syncshell.IsLocked)
                {
                    withoutConsent.Add(syncshell);
                    continue;
                }

                var hasValidConsent = await _apiController.GroupCheckAreaBoundConsent(syncshell.GID).ConfigureAwait(false);
                if (hasValidConsent)
                {
                    withConsent.Add(syncshell);
                }
                else
                {
                    withoutConsent.Add(syncshell);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking consent for syncshell {SyncshellId}, treating as no consent", syncshell.GID);
                withoutConsent.Add(syncshell);
            }
        }

        return (withConsent, withoutConsent);
    }

    private async Task AutoJoinConsentedSyncshellsAsync(List<AreaBoundSyncshellDto> syncshells)
    {
        foreach (var syncshell in syncshells)
        {
            try
            {
                if (syncshell.IsLocked)
                {
                    continue;
                }
                _logger.LogDebug("User has valid consent for syncshell {SyncshellId}, auto-joining", syncshell.GID);
                await JoinAreaBoundSyncshell(syncshell.GID, true, syncshell.Settings.RulesVersion).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error auto-joining syncshell {SyncshellId}", syncshell.GID);
            }
        }
    }

    private async Task PublishAreaSyncshellPromptAsync(List<AreaBoundSyncshellDto> syncshells)
    {
        if (syncshells.Count == 0) return;

        if (syncshells.Count > 1)
        {
            var selectionMessage = new AreaBoundSyncshellSelectionRequestMessage(syncshells);
            await _dalamudUtilService.RunOnFrameworkThread(() => _mediator.Publish(selectionMessage)).ConfigureAwait(false);
            return;
        }

        var syncshell = syncshells[0];
        var requiresRulesAcceptance = syncshell.Settings.RequireRulesAcceptance &&
                                     !string.IsNullOrEmpty(syncshell.Settings.JoinRules);
        var consentMessage = new AreaBoundSyncshellConsentRequestMessage(syncshell, requiresRulesAcceptance);
        await _dalamudUtilService.RunOnFrameworkThread(() => _mediator.Publish(consentMessage)).ConfigureAwait(false);
    }

    private enum AreaLeaveDecision
    {
        Leave,
        Retain,
        RetainAsStaff,
    }

    private async Task<(AreaLeaveDecision Decision, GroupFullInfoDto? Group)> EvaluateAreaLeave(string syncshellId)
    {
        try
        {
            var allGroups = await _apiController.GroupsGetAll().ConfigureAwait(false);
            var groupInfo = allGroups.FirstOrDefault(g => string.Equals(g.Group.GID, syncshellId, StringComparison.Ordinal));
            if (groupInfo == null)
            {
                return (AreaLeaveDecision.Leave, null);
            }
            return (await GetAreaExemption(groupInfo).ConfigureAwait(false), groupInfo);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error checking auto-leave exemption for syncshell {SyncshellId}, not leaving on uncertainty", syncshellId);
            return (AreaLeaveDecision.Retain, null);
        }
    }

    private async Task<AreaLeaveDecision> GetAreaExemption(GroupFullInfoDto groupInfo)
    {
        var isOwner = string.Equals(groupInfo.OwnerUID, _apiController.UID, StringComparison.Ordinal);
        if (isOwner || groupInfo.GroupUserInfo.IsModerator() || groupInfo.GroupUserInfo.IsPinned())
        {
            return AreaLeaveDecision.Retain;
        }
        return await IsAssignedStaffAsync(groupInfo).ConfigureAwait(false)
            ? AreaLeaveDecision.RetainAsStaff
            : AreaLeaveDecision.Leave;
    }

    /// <summary>Authoritative staff check. The server flags assigned staff on
    /// the GroupsGetAll payload; the community staff projection is the fallback
    /// for servers predating that flag (reachable while the pair still exists).</summary>
    private async Task<bool> IsAssignedStaffAsync(GroupFullInfoDto groupInfo)
    {
        if (groupInfo.GroupUserInfo.IsStaff())
        {
            return true;
        }
        if (groupInfo.GroupPairUserInfos.TryGetValue(_apiController.UID, out var info) && info.IsStaff())
        {
            return true;
        }
        try
        {
            var community = await _apiController.GroupGetCommunity(new GroupDto(groupInfo.Group)).ConfigureAwait(false);
            return community?.StaffAssignments?.Any(a =>
                string.Equals(a.UserUID, _apiController.UID, StringComparison.Ordinal)) == true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Staff assignment check failed for syncshell {SyncshellId}", groupInfo.Group.GID);
            return false;
        }
    }

    /// <summary>Suspends appearance sync for a retained staff shell while the
    /// user is outside its bounds. The pause rides the normal group preferred
    /// permissions, so it also severs sync for future joiners; it is tracked in
    /// config so a restart can restore it.</summary>
    private async Task SuspendAreaSync(GroupFullInfoDto groupInfo)
    {
        var syncshellId = groupInfo.Group.GID;
        try
        {
            var autoPaused = _configService.Current.AreaBoundAutoPausedSyncshells;
            if (autoPaused.Contains(syncshellId)) return;
            var group = _pairManager.Groups.Values.FirstOrDefault(g =>
                string.Equals(g.Group.GID, syncshellId, StringComparison.Ordinal));
            var current = group?.GroupUserPermissions ?? groupInfo.GroupUserPermissions;
            if (current.IsPaused())
            {
                _logger.LogDebug("Not auto-pausing {SyncshellId} - user paused the syncshell themselves", syncshellId);
                return;
            }
            current.SetPaused(true);
            await _apiController.SetBulkPermissions(new(new(StringComparer.Ordinal),
                new Dictionary<string, GroupUserPreferredPermissions>(StringComparer.Ordinal)
                { [syncshellId] = current })).ConfigureAwait(false);
            autoPaused.Add(syncshellId);
            _configService.Save();
            _logger.LogDebug("Suspended appearance sync for staff shell {SyncshellId} while outside bounds", syncshellId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to suspend area-bound sync for {SyncshellId}", syncshellId);
        }
    }

    /// <summary>Lifts a suspension this service created once the user re-enters
    /// the bound area or the shell stops being area-bound. User-initiated
    /// pauses are never touched.</summary>
    private async Task ResumeAreaSync(string syncshellId)
    {
        try
        {
            var autoPaused = _configService.Current.AreaBoundAutoPausedSyncshells;
            if (!autoPaused.Remove(syncshellId)) return;
            _configService.Save();
            var group = _pairManager.Groups.Values.FirstOrDefault(g =>
                string.Equals(g.Group.GID, syncshellId, StringComparison.Ordinal));
            if (group == null || !group.GroupUserPermissions.IsPaused()) return;
            var perms = group.GroupUserPermissions;
            perms.SetPaused(false);
            await _apiController.SetBulkPermissions(new(new(StringComparer.Ordinal),
                new Dictionary<string, GroupUserPreferredPermissions>(StringComparer.Ordinal)
                { [syncshellId] = perms })).ConfigureAwait(false);
            _logger.LogDebug("Resumed appearance sync for {SyncshellId} after re-entering bounds", syncshellId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resume area-bound sync for {SyncshellId}", syncshellId);
        }
    }

    public async Task JoinAreaBoundSyncshell(string syncshellId, bool acceptRules = false, int rulesVersion = 0)
    {
        try
        {
            if (_areaBoundSyncshells.TryGetValue(syncshellId, out var syncshell) && syncshell.IsLocked)
            {
                _logger.LogDebug("Skipping join for locked area-bound syncshell {SyncshellId}", syncshellId);
                SendAreaBoundNotification(syncshell);
                return;
            }

            _logger.LogDebug("Attempting to join area-bound syncshell {SyncshellId} with consent", syncshellId);
            
            // Set consent first
            var consentDto = new AreaBoundJoinConsentRequestDto
            {
                SyncshellGID = syncshellId,
                AcceptJoin = true,
                AcceptRules = acceptRules,
                RulesVersion = rulesVersion
            };
            
            var consentResult = await _apiController.GroupSetAreaBoundConsent(consentDto).ConfigureAwait(false);
            if (!consentResult)
            {
                _logger.LogWarning("Failed to set consent for area-bound syncshell {SyncshellId}", syncshellId);
                return;
            }
            
            // Now request to join
            await _apiController.AreaBoundJoinRequest(syncshellId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error joining area-bound syncshell {SyncshellId} with consent", syncshellId);
        }
    }

    /// <summary>Explicit leave (context menu, consent reset): drops the
    /// staff affiliation first so the user re-joins as a fresh member.
    /// Auto-leave on area exit goes through <see cref="LeaveSyncshell"/>
    /// directly and intentionally keeps the assignment.</summary>
    public async Task LeaveAreaSyncshell(string syncshellId)
    {
        try
        {
            await _apiController.GroupRevokeOwnStaffAffiliation(
                new GroupDto(new GroupData(syncshellId))).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Staff affiliation revoke failed for {SyncshellId} - leaving anyway", syncshellId);
        }
        await LeaveSyncshell(syncshellId).ConfigureAwait(false);
    }

    private async Task LeaveSyncshell(string syncshellId)
    {
        try
        {
            string joinedBefore;
            _joinedSyncshellsLock.Enter();
            try
            {
                joinedBefore = string.Join(", ", _currentlyJoinedAreaSyncshells);
            }
            finally
            {
                _joinedSyncshellsLock.Exit();
            }
            _logger.LogDebug("Leaving area-bound syncshell {SyncshellId}. Currently joined before removal: [{Joined}]", 
                syncshellId, joinedBefore);
            await _apiController.GroupLeave(new GroupDto(new GroupData(syncshellId))).ConfigureAwait(false);

            // Membership ended - drop any suspension bookkeeping for this shell.
            if (_configService.Current.AreaBoundAutoPausedSyncshells.Remove(syncshellId))
            {
                _configService.Save();
            }

            bool removed;
            _joinedSyncshellsLock.Enter();
            try
            {
                removed = _currentlyJoinedAreaSyncshells.Remove(syncshellId);
            }
            finally
            {
                _joinedSyncshellsLock.Exit();
            }
            string joinedAfter;
            _joinedSyncshellsLock.Enter();
            try
            {
                joinedAfter = string.Join(", ", _currentlyJoinedAreaSyncshells);
            }
            finally
            {
                _joinedSyncshellsLock.Exit();
            }
            _logger.LogDebug("Removed {SyncshellId} from joined list: {Removed}. Currently joined after removal: [{Joined}]", 
                syncshellId, removed, joinedAfter);
            
            // Publish leave event to notify UI components
            _mediator.Publish(new AreaBoundSyncshellLeftMessage(syncshellId));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error leaving area-bound syncshell {SyncshellId}", syncshellId);
        }
    }

    private bool IsLocationInBounds(AreaBoundSyncshellDto syncshell, LocationInfo location)
    {
        // Check if any of the syncshell's bound areas match the user's location
        foreach (var boundArea in syncshell.BoundAreas)
        {
            bool matches = true;

            // Check server match (if specified)
            if (boundArea.Location.ServerId != 0 && boundArea.Location.ServerId != location.ServerId)
                matches = false;

            // Check territory match (if specified)
            if (matches && boundArea.Location.TerritoryId != 0 && boundArea.Location.TerritoryId != location.TerritoryId)
                matches = false;

            if (!matches) continue;

            // Apply matching mode logic
            switch (boundArea.MatchingMode)
            {
                case AreaMatchingMode.ExactMatch:
                    matches = (boundArea.Location.MapId == 0 || boundArea.Location.MapId == location.MapId) &&
                             (boundArea.Location.DivisionId == 0 || boundArea.Location.DivisionId == location.DivisionId) &&
                             (boundArea.Location.WardId == 0 || boundArea.Location.WardId == location.WardId) &&
                             (boundArea.Location.HouseId == 0 || boundArea.Location.HouseId == location.HouseId) &&
                             (boundArea.Location.RoomId == 0 || boundArea.Location.RoomId == location.RoomId);
                    break;
                case AreaMatchingMode.TerritoryOnly:
                    // Already checked territory above
                    break;
                case AreaMatchingMode.ServerAndTerritory:
                    // Already checked server and territory above
                    break;
                case AreaMatchingMode.HousingWardOnly:
                    matches = boundArea.Location.WardId == 0 || boundArea.Location.WardId == location.WardId;
                    break;
                case AreaMatchingMode.HousingPlotOnly:
                    matches = (boundArea.Location.WardId == 0 || boundArea.Location.WardId == location.WardId) &&
                             (boundArea.Location.HouseId == 0 || boundArea.Location.HouseId == location.HouseId);
                    break;
                case AreaMatchingMode.HousingPlotOutdoor:
                    matches = (boundArea.Location.WardId == 0 || boundArea.Location.WardId == location.WardId) &&
                             (boundArea.Location.HouseId == 0 || boundArea.Location.HouseId == location.HouseId) &&
                             !location.IsIndoor; // Only match when player is outside
                    break;
                case AreaMatchingMode.HousingPlotIndoor:
                    matches = (boundArea.Location.WardId == 0 || boundArea.Location.WardId == location.WardId) &&
                             (boundArea.Location.HouseId == 0 || boundArea.Location.HouseId == location.HouseId) &&
                             location.IsIndoor; // Only match when player is inside
                    if (matches)
                    {
                        if (IsHouseInterior(location) && _currentInteriorEntryMapId != 0)
                        {
                            var key = GetInteriorPropertyKey(location);
                            if (string.Equals(key, _currentInteriorPropertyKey, StringComparison.Ordinal))
                            {
                                if (boundArea.Location.MapId == 0)
                                {
                                    matches = location.MapId == _currentInteriorEntryMapId;
                                }
                                else
                                {
                                    var delta = (int)location.MapId - (int)_currentInteriorEntryMapId;
                                    matches = boundArea.Location.MapId switch
                                    {
                                        HousingInteriorRelativeMapIds.Ground => delta == 0,
                                        HousingInteriorRelativeMapIds.Basement => delta == 1,
                                        HousingInteriorRelativeMapIds.Second => delta == 2,
                                        _ => boundArea.Location.MapId == location.MapId
                                    };
                                }
                            }
                            else
                            {
                                matches = boundArea.Location.MapId == 0 || boundArea.Location.MapId == location.MapId;
                            }
                        }
                        else
                        {
                            matches = boundArea.Location.MapId == 0 || boundArea.Location.MapId == location.MapId;
                        }
                        if (matches && boundArea.Location.RoomId != 0)
                        {
                            matches = location.RoomId == boundArea.Location.RoomId;
                        }
                    }
                    break;
            }

            if (matches)
            {
                return true;
            }
        }

        return false;
    }

    private void UpdateInteriorEntryBaseline(LocationInfo? oldLocation, LocationInfo newLocation)
    {
        if (!IsHouseInterior(newLocation))
        {
            _currentInteriorPropertyKey = null;
            _currentInteriorEntryMapId = 0;
            return;
        }

        var newKey = GetInteriorPropertyKey(newLocation);
        var isNewEntry = oldLocation == null
                         || !IsHouseInterior(oldLocation.Value)
                         || !string.Equals(GetInteriorPropertyKey(oldLocation.Value), newKey, StringComparison.Ordinal);

        if (isNewEntry || !string.Equals(_currentInteriorPropertyKey, newKey, StringComparison.Ordinal))
        {
            _currentInteriorPropertyKey = newKey;
            _currentInteriorEntryMapId = newLocation.MapId;
        }
    }

    private static bool IsHouseInterior(LocationInfo location)
    {
        return location.IsIndoor
               && location.RoomId == 0
               && location.WardId > 0
               && location.HouseId is >= 1 and <= 60
               && location.MapId != 0
               && location.TerritoryId != 0;
    }

    private static string GetInteriorPropertyKey(LocationInfo location)
    {
        return $"{location.ServerId}_{location.TerritoryId}_{location.WardId}_{location.HouseId}";
    }

    private static bool LocationsMatch(LocationInfo loc1, LocationInfo loc2)
    {
        return loc1.ServerId == loc2.ServerId &&
               loc1.TerritoryId == loc2.TerritoryId &&
               loc1.MapId == loc2.MapId &&
               loc1.WardId == loc2.WardId &&
               loc1.HouseId == loc2.HouseId &&
               loc1.RoomId == loc2.RoomId &&
               loc1.IsIndoor == loc2.IsIndoor;
    }

    private void OnAreaBoundJoinRequest(AreaBoundJoinRequestMessage message)
    {
        _logger.LogDebug("Processing area-bound join request for syncshell {SyncshellId}", message.JoinRequest.GID);
        
        // Automatically accept area-bound join requests
        _ = Task.Run(async () =>
        {
            try
            {
                var response = new AreaBoundJoinResponseDto(
                    message.JoinRequest.Group,
                    message.JoinRequest.User,
                    true,
                    string.Empty
                );
                
                await _apiController.GroupRespondToAreaBoundJoin(response).ConfigureAwait(false);
                _logger.LogDebug("Automatically accepted area-bound join request for syncshell {SyncshellId}", message.JoinRequest.GID);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to automatically accept area-bound join request for syncshell {SyncshellId}", message.JoinRequest.GID);
            }
        });
    }

    private void OnAreaBoundJoinResponse(AreaBoundJoinResponseMessage message)
    {
        if (message.JoinResponse.Accepted)
        {
            _joinedSyncshellsLock.Enter();
            try
            {
                _currentlyJoinedAreaSyncshells.Add(message.JoinResponse.Group.GID);
            }
            finally
            {
                _joinedSyncshellsLock.Exit();
            }
            _logger.LogDebug("Successfully joined area-bound syncshell {SyncshellId}", message.JoinResponse.Group.GID);
            
            // Check if there's a syncshell community page for this group that should be shown on area-bound join
            _ = Task.Run(async () =>
            {
                try
                {
                    var community = await _apiController.GroupGetCommunity(new GroupDto(message.JoinResponse.Group)).ConfigureAwait(false);
                     // Check whether the community popup should be shown
                if (community?.Profile is { IsEnabled: true, ShowOnAreaBoundJoin: true })
                {
                    // Check user preference for showing area-bound welcome messages
                    var config = _configService.Current;
                    if (config.ShowAreaBoundSyncshellWelcomeMessages)
                    {
                        // Wait for GroupFullInfo to arrive from server with retry mechanism
                        GroupFullInfoDto? groupFullInfo = null;
                        const int maxRetries = 10;
                        const int delayMs = 100;
                        
                        for (int retry = 0; retry < maxRetries; retry++)
                        {
                            groupFullInfo = _pairManager.Groups.Values.FirstOrDefault(g => string.Equals(g.Group.GID, message.JoinResponse.Group.GID, StringComparison.Ordinal));
                            if (groupFullInfo != null)
                            {
                                _logger.LogDebug("Found GroupFullInfo for GID: {GID} after {Retry} retries", message.JoinResponse.Group.GID, retry);
                                break;
                            }
                            
                            if (retry < maxRetries - 1)
                            {
                                await Task.Delay(delayMs).ConfigureAwait(false);
                            }
                        }
                        
                        if (groupFullInfo != null)
                        {
                            _logger.LogDebug("Publishing OpenSyncshellCommunityMessage with GroupFullInfo: {GroupAliasOrGID}", groupFullInfo.Group.AliasOrGID);
                            Mediator.Publish(new OpenSyncshellCommunityMessage(community, groupFullInfo, JoinPopup: true));
                        }
                        else
                        {
                            _logger.LogWarning("Could not find GroupFullInfo for GID: {GID} after {MaxRetries} retries, using fallback", message.JoinResponse.Group.GID, maxRetries);
                            // Fallback: create a minimal GroupFullInfoDto from message.JoinResponse
                            var fallbackGroupFullInfo = new GroupFullInfoDto(
                                message.JoinResponse.Group,
                                message.JoinResponse.User, // Use User as fallback for Owner
                                GroupPermissions.NoneSet, // Default permissions
                                GroupUserPreferredPermissions.NoneSet, // Default user permissions
                                new GroupPairUserInfo(), // Empty user info
                                new Dictionary<string, GroupPairUserInfo>(StringComparer.Ordinal) // Empty pair user infos
                            );
                            Mediator.Publish(new OpenSyncshellCommunityMessage(community, fallbackGroupFullInfo, JoinPopup: true));
                        }
                    }
                    else
                    {
                        _logger.LogDebug("Welcome message display disabled by user preference for area-bound syncshell {SyncshellId}", message.JoinResponse.Group.GID);
                    }
                }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to check welcome page for area-bound syncshell {SyncshellId}", message.JoinResponse.Group.GID);
                }
            });
            
            _ = Task.Run(async () => await RefreshPairsAfterAreaBoundJoin().ConfigureAwait(false));
        }
        else
        {
            _logger.LogWarning("Failed to join area-bound syncshell {SyncshellId}: {ErrorMessage}", message.JoinResponse.Group.GID, message.JoinResponse.Reason);
        }
    }

    private async Task RefreshPairsAfterAreaBoundJoin()
    {
        try
        {
            await Task.Delay(500).ConfigureAwait(false);

            var groups = await _apiController.GroupsGetAll().ConfigureAwait(false);
            foreach (var group in groups)
            {
                _pairManager.AddGroup(group);
            }

            var pairedUsers = await _apiController.UserGetPairedClients().ConfigureAwait(false);
            foreach (var pair in pairedUsers)
            {
                _pairManager.AddUserPair(pair);
            }

            var onlineUsers = await _apiController.UserGetOnlinePairs(null).ConfigureAwait(false);
            foreach (var online in onlineUsers)
            {
                _pairManager.MarkPairOnline(online, sendNotif: false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh pair state after area-bound join");
        }
    }

    private void OnConnected(ConnectedMessage message)
    {
        var shard = message.Connection.ServerInfo.ShardName ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(_lastConnectedShard) && !string.Equals(_lastConnectedShard, shard, StringComparison.Ordinal))
        {
            _logger.LogInformation("Area-bound syncshell state reset due to server switch: {oldShard} -> {newShard}", _lastConnectedShard, shard);
            ClearRuntimeState(clearLastLocation: true);
        }
        _lastConnectedShard = shard;
        _logger.LogDebug("Connected to server, refreshing area-bound syncshells");
        _hasRefreshedAreaSyncshells = false;
        // Add a small delay to ensure the connection is fully established
        _ = Task.Run(async () =>
        {
            await Task.Delay(1000).ConfigureAwait(false);
            await RefreshAreaBoundSyncshells().ConfigureAwait(false);
        });
    }

    private void OnDisconnected(DisconnectedMessage message)
    {
        _logger.LogDebug("Disconnected from server, clearing area-bound syncshells");
        ClearRuntimeState(clearLastLocation: true);
    }

    private void ClearRuntimeState(bool clearLastLocation)
    {
        _hasRefreshedAreaSyncshells = false;
        _areaBoundSyncshells.Clear();
        _currentlyJoinedAreaSyncshells.Clear();
        _notifiedSyncshells.Clear();
        if (clearLastLocation)
            _lastLocation = null;
    }

    private void OnAreaBoundSyncshellConfigurationUpdate(AreaBoundSyncshellConfigurationUpdateMessage message)
    {
        _logger.LogDebug("Received area-bound syncshell configuration update, refreshing syncshells");
        
        // Refresh area-bound syncshells in the background
        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshAreaBoundSyncshells().ConfigureAwait(false);
                _logger.LogDebug("Successfully refreshed area-bound syncshells after configuration update");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error refreshing area-bound syncshells after configuration update");
            }
        });
    }

    public async Task RefreshAreaBoundSyncshells()
    {
        try
        {
            // Check if we're in a valid state for API calls (same as CheckConnection in ApiController)
            if (_apiController.ServerState is not (ServerState.Connected or ServerState.Connecting or ServerState.Reconnecting))
            {
                _logger.LogDebug("Server not in valid state for API calls (State: {State}), skipping area-bound syncshells refresh", _apiController.ServerState);
                return;
            }

            var syncshells = await _apiController.GroupGetAreaBoundSyncshells().ConfigureAwait(false);
            _areaBoundSyncshells.Clear();
            
            foreach (var syncshell in syncshells)
            {
                _areaBoundSyncshells[syncshell.GID] = syncshell;
            }
            
            _logger.LogDebug("Refreshed {Count} area-bound syncshells", syncshells.Count);
            _hasRefreshedAreaSyncshells = true;

            await LeaveNoLongerAreaBoundSyncshells().ConfigureAwait(false);
            
            // After reconnection, check if we're still members of area-bound syncshells that are no longer valid for our location
            await ValidateCurrentAreaBoundMemberships().ConfigureAwait(false);
            
            // Check current location against new syncshells
            // Use current location as both old and new to properly handle leaving syncshells
            if (_lastLocation != null)
            {
                await HandleLocationChange(_lastLocation.Value, _lastLocation.Value).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refreshing area-bound syncshells: {Message}", ex.Message);
        }
    }

    private async Task LeaveNoLongerAreaBoundSyncshells()
    {
        HashSet<string> joined;
        _joinedSyncshellsLock.Enter();
        try
        {
            joined = new HashSet<string>(_currentlyJoinedAreaSyncshells, StringComparer.Ordinal);
        }
        finally
        {
            _joinedSyncshellsLock.Exit();
        }

        if (joined.Count == 0)
        {
            return;
        }

        foreach (var syncshellId in joined)
        {
            if (_areaBoundSyncshells.ContainsKey(syncshellId))
            {
                continue;
            }

            var (decision, _) = await EvaluateAreaLeave(syncshellId).ConfigureAwait(false);
            if (decision == AreaLeaveDecision.Leave)
            {
                await LeaveSyncshell(syncshellId).ConfigureAwait(false);
                _notifiedSyncshells.Remove(syncshellId);
                _logger.LogDebug("Left syncshell {SyncshellId} because it is no longer area-bound", syncshellId);
            }
            else
            {
                // The shell is a permanent shell now - lift a suspension we
                // placed for area-bound staff retention.
                if (decision == AreaLeaveDecision.RetainAsStaff)
                {
                    await ResumeAreaSync(syncshellId).ConfigureAwait(false);
                }
                _logger.LogDebug("Skipping auto-leave for syncshell {SyncshellId} - exempt membership", syncshellId);
            }
        }
    }

    private async Task ValidateCurrentAreaBoundMemberships()
    {
        try
        {
            // Get all current syncshell memberships from server
            var allGroups = await _apiController.GroupsGetAll().ConfigureAwait(false);
            var currentAreaBoundMemberships = allGroups
                .Where(group => _areaBoundSyncshells.ContainsKey(group.Group.GID))
                .ToList();

            _logger.LogDebug("Found {Count} current area-bound syncshell memberships to validate", currentAreaBoundMemberships.Count);

            var syncshellsToLeave = new List<string>();

            // Check each membership against current location
            if (_lastLocation != null)
            {
                foreach (var groupInfo in currentAreaBoundMemberships)
                {
                    if (!_areaBoundSyncshells.TryGetValue(groupInfo.Group.GID, out var syncshell))
                    {
                        continue;
                    }

                    if (!IsLocationInBounds(syncshell, _lastLocation.Value))
                    {
                        var decision = await GetAreaExemption(groupInfo).ConfigureAwait(false);
                        if (decision == AreaLeaveDecision.Leave)
                        {
                            syncshellsToLeave.Add(groupInfo.Group.GID);
                            _logger.LogDebug("User is no longer in valid area for syncshell {SyncshellId}, will leave", groupInfo.Group.GID);
                        }
                        else if (decision == AreaLeaveDecision.RetainAsStaff)
                        {
                            await SuspendAreaSync(groupInfo).ConfigureAwait(false);
                        }
                        else
                        {
                            _logger.LogDebug("Skipping auto-leave for syncshell {SyncshellId} after reconnection - exempt membership", groupInfo.Group.GID);
                        }
                    }
                    else
                    {
                        await ResumeAreaSync(groupInfo.Group.GID).ConfigureAwait(false);
                    }
                }

                // Leave invalid syncshells
                foreach (var syncshellId in syncshellsToLeave)
                {
                    await LeaveSyncshell(syncshellId).ConfigureAwait(false);
                    // Remove from notified list when leaving so we can notify again if we re-enter
                    _notifiedSyncshells.Remove(syncshellId);
                    _logger.LogDebug("Left area-bound syncshell {SyncshellId} due to invalid location after reconnection", syncshellId);
                }
            }

            // Update our local tracking with the validated memberships
            _joinedSyncshellsLock.Enter();
            try
            {
                _currentlyJoinedAreaSyncshells.Clear();
                var remainingMemberships = currentAreaBoundMemberships.Select(g => g.Group.GID).Except(syncshellsToLeave, StringComparer.Ordinal);
                _currentlyJoinedAreaSyncshells.UnionWith(remainingMemberships);
            }
            finally
            {
                _joinedSyncshellsLock.Exit();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error validating current area-bound memberships: {Message}", ex.Message);
        }
    }

    public bool IsAreaBoundSyncshell(string syncshellId)
    {
        return _areaBoundSyncshells.ContainsKey(syncshellId);
    }

    public async Task<bool> ResetAreaBoundConsent(string syncshellId)
    {
        try
        {
            _logger.LogDebug("Resetting area-bound consent for syncshell: {SyncshellId}", syncshellId);
            return await _apiController.GroupResetAreaBoundConsent(syncshellId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error resetting area-bound consent for syncshell {SyncshellId}: {Message}", syncshellId, ex.Message);
            return false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _locationCheckTimer?.Dispose();
        }
        base.Dispose(disposing);
    }

    public bool HasAvailableAreaSyncshells()
    {
        if (!_hasRefreshedAreaSyncshells || _lastLocation == null)
            return false;

        HashSet<string> joined;
        _joinedSyncshellsLock.Enter();
        try
        {
            joined = new HashSet<string>(_currentlyJoinedAreaSyncshells, StringComparer.Ordinal);
        }
        finally
        {
            _joinedSyncshellsLock.Exit();
        }

        // Check if there are any area syncshells available in the current location
        // that are not already joined
        var availableSyncshells = _areaBoundSyncshells.Values
            .Where(syncshell => !joined.Contains(syncshell.GID) &&
                               IsLocationInBounds(syncshell, _lastLocation.Value))
            .ToList();

        return availableSyncshells.Any();
    }

    public bool HasAnyAreaSyncshellsInCurrentLocation()
    {
        if (!_hasRefreshedAreaSyncshells || _lastLocation == null)
            return false;

        foreach (var syncshell in _areaBoundSyncshells.Values)
        {
            if (IsLocationInBounds(syncshell, _lastLocation.Value))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsInAreaSyncshellInCurrentLocation()
    {
        if (!_hasRefreshedAreaSyncshells || _lastLocation == null)
            return false;

        HashSet<string> joined;
        _joinedSyncshellsLock.Enter();
        try
        {
            joined = new HashSet<string>(_currentlyJoinedAreaSyncshells, StringComparer.Ordinal);
        }
        finally
        {
            _joinedSyncshellsLock.Exit();
        }

        foreach (var syncshell in _areaBoundSyncshells.Values)
        {
            if (joined.Contains(syncshell.GID) && IsLocationInBounds(syncshell, _lastLocation.Value))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Area-bound shells joinable right here - not joined yet and
    /// the current location falls inside their bounds.</summary>
    public List<AreaBoundSyncshellDto> GetAvailableAreaSyncshells()
    {
        if (!_hasRefreshedAreaSyncshells || _lastLocation == null)
        {
            return [];
        }
        return _areaBoundSyncshells.Values
            .Where(syncshell => !_currentlyJoinedAreaSyncshells.Contains(syncshell.GID)
                               && IsLocationInBounds(syncshell, _lastLocation.Value))
            .ToList();
    }

    public void TriggerAreaSyncshellSelection()
    {
        _logger.LogDebug("TriggerAreaSyncshellSelection called");
        if (Interlocked.Exchange(ref _selectionTriggerInProgress, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await TriggerAreaSyncshellSelectionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error triggering area syncshell selection");
            }
            finally
            {
                Interlocked.Exchange(ref _selectionTriggerInProgress, 0);
            }
        });
    }

    private async Task TriggerAreaSyncshellSelectionAsync()
    {
        if (!_apiController.IsConnected)
        {
            _logger.LogDebug("Not connected to server, cannot trigger area syncshell selection");
            return;
        }

        if (_lastLocation == null)
        {
            _logger.LogDebug("Cannot trigger area syncshell selection - no location available");
            return;
        }
        if (!_hasRefreshedAreaSyncshells)
        {
            _logger.LogDebug("Cannot trigger area syncshell selection - area syncshells not refreshed yet");
            return;
        }

        HashSet<string> joined;
        _joinedSyncshellsLock.Enter();
        try
        {
            joined = new HashSet<string>(_currentlyJoinedAreaSyncshells, StringComparer.Ordinal);
        }
        finally
        {
            _joinedSyncshellsLock.Exit();
        }

        var availableSyncshells = _areaBoundSyncshells.Values
            .Where(syncshell => !joined.Contains(syncshell.GID) &&
                               IsLocationInBounds(syncshell, _lastLocation.Value))
            .ToList();

        if (availableSyncshells.Count == 0)
        {
            _logger.LogDebug("No available area syncshells to show selection for");
            return;
        }

        var (syncshellsWithConsent, syncshellsWithoutConsent) =
            await PartitionSyncshellsByConsentAsync(availableSyncshells).ConfigureAwait(false);
        await AutoJoinConsentedSyncshellsAsync(syncshellsWithConsent).ConfigureAwait(false);

        if (syncshellsWithoutConsent.Count == 0)
        {
            return;
        }

        await PublishAreaSyncshellPromptAsync(syncshellsWithoutConsent).ConfigureAwait(false);
    }

    private void SendAreaBoundNotification(AreaBoundSyncshellDto syncshell)
    {
        _logger.LogDebug("SendAreaBoundNotification called for syncshell: {SyncshellId} ({Alias})", syncshell.GID, syncshell.Group.Alias);
        
        // Check if area-bound notifications are enabled
        if (_configService?.Current?.ShowAreaBoundSyncshellNotifications != true)
        {
            _logger.LogDebug("Area-bound notifications are disabled in config");
            return;
        }

        var notificationLocation = _configService.Current.AreaBoundSyncshellNotification;
        var title = "Area Syncshell Available";
        var message = syncshell.IsLocked
            ? $"Area-bound syncshell '{syncshell.Group.Alias}' is locked. Joining is currently disabled."
            : $"Area-bound syncshell '{syncshell.Group.Alias}' is now available in this area!";

        _logger.LogDebug("Publishing area-bound notification: {Title} - {Message} (Location: {Location})", title, message, notificationLocation);

        // Create a custom notification message for area-bound syncshells
        var notificationMessage = new AreaBoundSyncshellNotificationMessage(title, message, notificationLocation);
        _ = _dalamudUtilService.RunOnFrameworkThread(() => _mediator.Publish(notificationMessage));
        
        _logger.LogDebug("Area-bound notification published successfully");
    }

    private void OnUiServiceInitialized(UiServiceInitializedMessage message)
    {
        if (_uiServiceInitialized)
            return;

        _uiServiceInitialized = true;

        _ = Task.Run(async () =>
        {
            await Task.Delay(500).ConfigureAwait(false);

            if (!_apiController.IsConnected)
                return;

            if (!_hasRefreshedAreaSyncshells)
            {
                await RefreshAreaBoundSyncshells().ConfigureAwait(false);
                return;
            }

            try
            {
                var currentLocation = await _dalamudUtilService.GetMapDataAsync().ConfigureAwait(false);
                var oldLocation = _lastLocation;
                _lastLocation = currentLocation;
                await HandleLocationChange(oldLocation, currentLocation).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error evaluating area-bound syncshell state after UI initialization");
            }
        });
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("AreaBoundSyncshellService started");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("AreaBoundSyncshellService stopped");
        return Task.CompletedTask;
    }
}
