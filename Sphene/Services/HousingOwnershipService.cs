using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using Sphene.API.Data;
using Sphene.API.Dto.CharaData;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using Sphene.SpheneConfiguration;
using Sphene.SpheneConfiguration.Configurations;
using Sphene.SpheneConfiguration.Models;
using Sphene.WebAPI;

namespace Sphene.Services;

// Service to handle housing ownership verification for area syncshell creation
public partial class HousingOwnershipService
{
    private readonly ILogger<HousingOwnershipService> _logger;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly SpheneConfigService _configService;
    private readonly ApiController _apiController;
    private readonly ICondition _condition;
    private readonly SessionContentGate _sessionContentGate;
    
    // Cache of verified owned properties to avoid repeated checks
    private readonly Dictionary<string, DateTime> _verifiedOwnedProperties = new(StringComparer.Ordinal);
    private readonly TimeSpan _verificationCacheExpiry = TimeSpan.FromMinutes(30);
    
    // Server-side housing properties cache
    private List<UserHousingPropertyDto>? _serverHousingProperties = null;
    private DateTime _lastServerSync = DateTime.MinValue;
    private readonly TimeSpan _serverSyncInterval = TimeSpan.FromMinutes(5);
    
    public HousingOwnershipService(
        ILogger<HousingOwnershipService> logger,
        DalamudUtilService dalamudUtilService,
        SpheneConfigService configService,
        ApiController apiController,
        ICondition condition,
        SessionContentGate sessionContentGate)
    {
        _logger = logger;
        _dalamudUtilService = dalamudUtilService;
        _configService = configService;
        _apiController = apiController;
        _condition = condition;
        _sessionContentGate = sessionContentGate;
        sessionContentGate.RegisterWipe(nameof(HousingOwnershipService), ClearSessionState);
    }

    /// <summary>Per-account persisted verified properties - empty while no session is bound.</summary>
    private List<VerifiedHousingProperty> VerifiedConfig
    {
        get => _sessionContentGate.ContextData?.VerifiedOwnedHousingProperties ?? [];
        set
        {
            if (_sessionContentGate.ContextData is { } context) context.VerifiedOwnedHousingProperties = value;
        }
    }

    /// <summary>Per-account persisted owned properties - empty while no session is bound.</summary>
    private List<LocationInfo> OwnedConfig
    {
        get => _sessionContentGate.ContextData?.OwnedHousingProperties ?? [];
        set
        {
            if (_sessionContentGate.ContextData is { } context) context.OwnedHousingProperties = value;
        }
    }

    /// <summary>Per-account suspended area-bound locations - writes drop while no session is bound.</summary>
    private Dictionary<string, Dictionary<string, List<AreaBoundLocationDto>>> SuspendedConfig
        => _sessionContentGate.ContextData?.SuspendedAreaBoundLocationsByGroupAndProperty ?? new(StringComparer.Ordinal);

    /// <summary>Session-content wipe - server sync and verification caches belong to the account that fetched them.</summary>
    private void ClearSessionState()
    {
        _verifiedOwnedProperties.Clear();
        _serverHousingProperties = null;
        _lastServerSync = DateTime.MinValue;
    }
    
    // Check if the current player can create an area syncshell at the given location
    public async Task<OwnershipVerificationResult> VerifyOwnershipAsync(LocationInfo location)
    {
        try
        {
            // Non-housing areas are always allowed (no ownership restrictions)
            if (!IsHousingArea(location))
            {
                return new OwnershipVerificationResult(true, "Non-housing areas are unrestricted");
            }
            
            // Check persistent ownership verification first
            if (IsInVerifiedOwnedProperties(location))
            {
                return new OwnershipVerificationResult(true, "Ownership previously verified and cached");
            }
            
            // Check cache for temporary verification
            var locationKey = GetLocationKey(location);
            if (_verifiedOwnedProperties.TryGetValue(locationKey, out var cachedTime))
            {
                if (DateTime.UtcNow - cachedTime < _verificationCacheExpiry)
                {
                    return new OwnershipVerificationResult(true, "Ownership verified (session cache)");
                }
                else
                {
                    _verifiedOwnedProperties.Remove(locationKey);
                }
            }
            
            // Perform ownership verification
            var verificationResult = await PerformOwnershipVerificationAsync(location).ConfigureAwait(false);
            
            // Cache positive results in session cache
            if (verificationResult.IsOwner)
            {
                _verifiedOwnedProperties[locationKey] = DateTime.UtcNow;
            }
            
            return verificationResult;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error verifying ownership for location {Location}", location);
            return new OwnershipVerificationResult(false, "Error during ownership verification");
        }
    }
    
    // Method for one-time ownership verification - user enters housing menu to verify ownership
    public async Task<OwnershipVerificationResult> PerformOneTimeOwnershipVerificationAsync(LocationInfo location)
    {
        try
        {
            // Non-housing areas don't need verification
            if (!IsHousingArea(location))
            {
                return new OwnershipVerificationResult(true, "Non-housing areas are unrestricted");
            }
            
            // Check if already verified and stored persistently
            if (IsInVerifiedOwnedProperties(location))
            {
                return new OwnershipVerificationResult(true, "Ownership already verified and stored");
            }
            
            // Perform the verification process
            var verificationResult = await PerformOwnershipVerificationAsync(location).ConfigureAwait(false);
            
            // If verification successful, store it permanently
            if (verificationResult.IsOwner)
            {
                await AddVerifiedOwnedProperty(location).ConfigureAwait(false);
                _logger.LogInformation("Successfully verified and stored ownership for Ward {Ward}, House {House}, Room {Room}", 
                    location.WardId, location.HouseId, location.RoomId);
                return new OwnershipVerificationResult(true, "Ownership verified and stored permanently");
            }
            
            return verificationResult;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during one-time ownership verification for location {Location}", location);
            return new OwnershipVerificationResult(false, "Error during ownership verification");
        }
    }
    
    private async Task<OwnershipVerificationResult> PerformOwnershipVerificationAsync(LocationInfo location)
    {
        // Since direct ownership detection isn't available through Dalamud APIs, 
        // we use a strict multi-step verification approach to prevent abuse:
        
        // 1. Check if player is currently in the housing area they want to bind
        var currentLocation = await _dalamudUtilService.GetMapDataAsync().ConfigureAwait(false);
        if (!IsLocationInSameHousingArea(location, currentLocation))
        {
            return new OwnershipVerificationResult(false, 
                "You must be in the housing area you want to verify to perform ownership verification");
        }
        
        // 2. Check UsingHousingFunctions condition - only active when player owns or has permissions
        var housingFunctionsActive = _condition[ConditionFlag.UsingHousingFunctions];
        _logger.LogDebug("UsingHousingFunctions condition state: {IsActive}", housingFunctionsActive);

        var isOwnedByHouseId = await _dalamudUtilService.RunOnFrameworkThread(() => IsOwnedByLocalPlayerHouseId(location)).ConfigureAwait(false);
        if (isOwnedByHouseId)
        {
            _logger.LogInformation("Ownership verified via owned HouseId match (no housing menu required)");
            return new OwnershipVerificationResult(true, "Ownership verified via owned HouseId");
        }

        var locationMatches = true;
        if (location.IsIndoor && location.HouseId > 0)
        {
            locationMatches = currentLocation.IsIndoor
                              && currentLocation.HouseId == location.HouseId
                              && currentLocation.WardId == location.WardId
                              && currentLocation.RoomId == location.RoomId;
        }
        else if (!location.IsIndoor && location.HouseId > 0)
        {
            locationMatches = !currentLocation.IsIndoor
                              && currentLocation.HouseId == location.HouseId
                              && currentLocation.WardId == location.WardId;
        }

        if (!housingFunctionsActive)
        {
            if (!locationMatches)
            {
                _logger.LogDebug("UsingHousingFunctions inactive and location mismatch");
                return new OwnershipVerificationResult(false,
                    "You must stand at the exact property location to verify ownership without housing menu access.");
            }

            _logger.LogInformation("Ownership verified by strict location match fallback without housing menu");
            return new OwnershipVerificationResult(true,
                "Ownership verified by strict location match (housing menu was not required).");
        }

        _logger.LogDebug("UsingHousingFunctions condition is active - player has housing permissions");
        
        // 3. For indoor areas, apply strict validation
        if (location.IsIndoor && location.HouseId > 0)
        {
            // Player must be inside their own house to verify indoor ownership
            if (!currentLocation.IsIndoor)
            {
                return new OwnershipVerificationResult(false, 
                    "You must be inside the house to verify indoor ownership");
            }
            
            // Verify exact location match for indoor areas
            if (currentLocation.HouseId != location.HouseId || 
                currentLocation.WardId != location.WardId ||
                currentLocation.RoomId != location.RoomId)
            {
                return new OwnershipVerificationResult(false, 
                    "You must be in the exact room you want to verify");
            }
        }
        
        // 4. For outdoor plots, verify player is on the correct plot
        if (!location.IsIndoor && location.HouseId > 0 &&
            (currentLocation.HouseId != location.HouseId || currentLocation.WardId != location.WardId))
        {
            return new OwnershipVerificationResult(false, 
                "You must be on the specific plot you want to verify");
        }
        
        // 5. If UsingHousingFunctions is active and location checks pass, ownership is verified
        return new OwnershipVerificationResult(true, 
            "Ownership verified - housing functions are active and location matches");
    }

    private static bool IsOwnedByLocalPlayerHouseId(LocationInfo location)
    {
        if (location.WardId <= 0 || location.HouseId <= 0)
        {
            return false;
        }

        var ownedHouseIds = GetOwnedHouseIds();
        foreach (var owned in ownedHouseIds)
        {
            if (OwnedHouseIdMatchesLocation(owned, location))
            {
                return true;
            }
        }

        return false;
    }

    private static List<HouseId> GetOwnedHouseIds()
    {
        var result = new List<HouseId>(8);

        AddIfNonZero(result, HousingManager.GetOwnedHouseId(EstateType.FreeCompanyEstate));
        AddIfNonZero(result, HousingManager.GetOwnedHouseId(EstateType.PersonalChambers));
        AddIfNonZero(result, HousingManager.GetOwnedHouseId(EstateType.PersonalEstate));
        AddIfNonZero(result, HousingManager.GetOwnedHouseId(EstateType.SharedEstate, 0));
        AddIfNonZero(result, HousingManager.GetOwnedHouseId(EstateType.SharedEstate, 1));
        AddIfNonZero(result, HousingManager.GetOwnedHouseId(EstateType.ApartmentRoom));

        return result;
    }

    private static void AddIfNonZero(List<HouseId> list, HouseId houseId)
    {
        if (houseId.Id != 0)
        {
            list.Add(houseId);
        }
    }

    private static bool OwnedHouseIdMatchesLocation(HouseId houseId, LocationInfo location)
    {
        if (houseId.Id == 0)
        {
            return false;
        }

        var wardId = houseId.WardIndex + 1;
        if (location.WardId != wardId)
        {
            return false;
        }

        if (houseId.IsApartment)
        {
            if (location.HouseId != 100)
            {
                return false;
            }

            if (location.DivisionId != 0 && location.DivisionId != houseId.ApartmentDivision)
            {
                return false;
            }

            if (!houseId.IsWorkshop && location.RoomId > 0 && location.RoomId != houseId.RoomNumber)
            {
                return false;
            }

            return true;
        }

        var plotId = houseId.PlotIndex + 1;
        if (location.HouseId != plotId)
        {
            return false;
        }

        if (!houseId.IsWorkshop && houseId.RoomNumber > 0 && location.RoomId > 0 && location.RoomId != houseId.RoomNumber)
        {
            return false;
        }

        return true;
    }
    
    public static bool IsHousingArea(LocationInfo location)
    {
        return location.WardId > 0;
    }
    
    private static bool IsLocationInSameHousingArea(LocationInfo targetLocation, LocationInfo currentLocation)
    {
        // Only allow area syncshells in housing areas
        if (!IsHousingArea(targetLocation))
        {
            return false; // Non-housing areas are not allowed for area syncshells
        }
        
        // Player must also be in a housing area to create area syncshells
        if (!IsHousingArea(currentLocation))
        {
            return false;
        }
        
        // Same server and territory
        if (targetLocation.ServerId != currentLocation.ServerId || 
            targetLocation.TerritoryId != currentLocation.TerritoryId)
        {
            return false;
        }
        
        // Same ward
        if (targetLocation.WardId != currentLocation.WardId)
        {
            return false;
        }
        
        // If targeting a specific house, must be in that house area
        if (targetLocation.HouseId > 0)
        {
            return currentLocation.HouseId == targetLocation.HouseId;
        }
        
        return true;
    }
    
    private bool IsInVerifiedOwnedProperties(LocationInfo location)
    {
        // First check server-side properties
        if (_serverHousingProperties != null)
        {
            var serverProperty = _serverHousingProperties.FirstOrDefault(p => LocationsMatch(p.Location, location));
            if (serverProperty != null)
            {
                return true;
            }
        }
        
        // Fallback to local config for backward compatibility
        var verifiedProperties = VerifiedConfig ?? new List<VerifiedHousingProperty>();
        return verifiedProperties.Any(owned => LocationsMatch(owned.Location, location));
    }
    
    
    
    private static bool LocationsMatch(LocationInfo loc1, LocationInfo loc2)
    {
        return loc1.ServerId == loc2.ServerId &&
               loc1.TerritoryId == loc2.TerritoryId &&
               loc1.WardId == loc2.WardId &&
               loc1.HouseId == loc2.HouseId &&
               loc1.RoomId == loc2.RoomId;
    }
    
    private static string GetLocationKey(LocationInfo location)
    {
        return $"{location.ServerId}_{location.TerritoryId}_{location.WardId}_{location.HouseId}_{location.RoomId}";
    }
    
    // Add a verified property to the persistent storage
    private async Task AddVerifiedOwnedProperty(LocationInfo location, bool allowOutdoor = true, bool allowIndoor = true, bool preferOutdoorSyncshells = true, bool preferIndoorSyncshells = true)
    {
        try
        {
            var result = await _apiController.UserSetHousingProperty(new UserHousingPropertyUpdateDto
            {
                Location = location,
                AllowOutdoor = allowOutdoor,
                AllowIndoor = allowIndoor,
                PreferOutdoorSyncshells = preferOutdoorSyncshells,
                PreferIndoorSyncshells = preferIndoorSyncshells
            }).ConfigureAwait(false);

            if (result != null)
            {
                _logger.LogDebug("Successfully saved housing property to server: {location}", location);
                await SyncWithServer().ConfigureAwait(false);
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save housing property to server: {location}", location);
        }
        
        // Fallback to local storage
        var verifiedProperties = VerifiedConfig?.ToList() ?? new List<VerifiedHousingProperty>();
        
        if (!verifiedProperties.Any(owned => LocationsMatch(owned.Location, location)))
        {
            verifiedProperties.Add(new VerifiedHousingProperty(location, allowOutdoor, allowIndoor, preferOutdoorSyncshells, preferIndoorSyncshells));
            VerifiedConfig = verifiedProperties;
            _configService.Save();
            
            _logger.LogInformation("Added verified owned property locally: Ward {Ward}, House {House}, Room {Room}, Outdoor: {Outdoor}, Indoor: {Indoor}", 
                location.WardId, location.HouseId, location.RoomId, allowOutdoor, allowIndoor);
        }
    }
    
    // Add a verified room to the persistent storage without outdoor/indoor preferences
    private async Task AddVerifiedOwnedPropertyForRoom(LocationInfo location)
    {
        // Use server-first approach for rooms - rooms are always indoor, so set AllowIndoor to true
        await AddVerifiedOwnedProperty(location, false, true, true, true).ConfigureAwait(false);
        
        _logger.LogInformation("Added verified owned room: Ward {Ward}, House {House}, Room {Room} (indoor only)", 
            location.WardId, location.HouseId, location.RoomId);
    }
    
    // Add a property to the user's owned properties list (legacy method)
    public void AddOwnedProperty(LocationInfo location)
    {
        var ownedProperties = OwnedConfig?.ToList() ?? new List<LocationInfo>();
        
        if (!ownedProperties.Any(owned => LocationsMatch(owned, location)))
        {
            ownedProperties.Add(location);
            OwnedConfig = ownedProperties;
            _configService.Save();
            
            _logger.LogInformation("Added owned property: Ward {Ward}, House {House}, Room {Room}", 
                location.WardId, location.HouseId, location.RoomId);
        }
    }
    
    // Remove a verified property from persistent storage
    public async Task RemoveVerifiedOwnedProperty(LocationInfo location)
    {
        try
        {
            // Try to remove from server first
            var success = await _apiController.UserDeleteHousingProperty(location).ConfigureAwait(false);
            if (success)
            {
                // Update local cache
                await SyncWithServer().ConfigureAwait(false);
                
                // Also clear from session cache
                var locationKey = GetLocationKey(location);
                _verifiedOwnedProperties.Remove(locationKey);
                
                _logger.LogInformation("Removed verified owned property from server: Ward {Ward}, House {House}, Room {Room}", 
                    location.WardId, location.HouseId, location.RoomId);
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to remove housing property from server, falling back to local removal");
        }
        
        // Fallback to local removal
        var verifiedProperties = VerifiedConfig?.ToList() ?? new List<VerifiedHousingProperty>();
        var toRemove = verifiedProperties.FirstOrDefault(owned => LocationsMatch(owned.Location, location));
        
        if (toRemove != null)
        {
            verifiedProperties.Remove(toRemove);
            VerifiedConfig = verifiedProperties;
            _configService.Save();
            
            // Also clear from session cache
            var locationKey = GetLocationKey(location);
            _verifiedOwnedProperties.Remove(locationKey);
            
            _logger.LogInformation("Removed verified owned property locally: Ward {Ward}, House {House}, Room {Room}", 
                location.WardId, location.HouseId, location.RoomId);
        }
    }
    
    // Remove a property from the user's owned properties list (legacy method)
    public void RemoveOwnedProperty(LocationInfo location)
    {
        var ownedProperties = OwnedConfig?.ToList() ?? new List<LocationInfo>();
        var index = ownedProperties.FindIndex(owned => LocationsMatch(owned, location));
        
        if (index >= 0)
        {
            ownedProperties.RemoveAt(index);
            OwnedConfig = ownedProperties;
            _configService.Save();
            
            // Also clear from cache
            var locationKey = GetLocationKey(location);
            _verifiedOwnedProperties.Remove(locationKey);
            
            _logger.LogInformation("Removed owned property: Ward {Ward}, House {House}, Room {Room}", 
                location.WardId, location.HouseId, location.RoomId);
        }
    }
    
    // Clear the verification cache (useful when ownership changes)
    public void ClearVerificationCache()
    {
        _verifiedOwnedProperties.Clear();
        _logger.LogDebug("Cleared housing ownership verification cache");
    }
    
    // Clear all verified properties (for testing or if user wants to re-verify)
    public async Task ClearAllVerifiedProperties()
    {
        try
        {
            // Clear from server first
            var serverProperties = await GetVerifiedOwnedPropertiesAsync().ConfigureAwait(false);
            foreach (var property in serverProperties)
            {
                await _apiController.UserDeleteHousingProperty(property.Location).ConfigureAwait(false);
            }
            
            _logger.LogInformation("Cleared all verified properties from server");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clear properties from server, clearing local cache only");
        }
        
        // Clear local cache and config
        VerifiedConfig = new List<VerifiedHousingProperty>();
        _configService.Save();
        ClearVerificationCache();
        _logger.LogInformation("Cleared all verified owned properties");
    }
    
    internal bool ServerHousingPropertiesLoaded => _serverHousingProperties != null;

    internal DateTime LastServerSyncUtc => _lastServerSync;

    // Get the list of verified owned properties for UI display
    public async Task<List<VerifiedHousingProperty>> GetVerifiedOwnedPropertiesAsync()
    {
        // Sync with server if needed
        await SyncWithServer().ConfigureAwait(false);
        
        var result = new List<VerifiedHousingProperty>();
        
        // Add server-side properties
        if (_serverHousingProperties != null)
        {
            result.AddRange(_serverHousingProperties.Select(p => new VerifiedHousingProperty(p.Location, p.AllowOutdoor, p.AllowIndoor, p.PreferOutdoorSyncshells, p.PreferIndoorSyncshells)));
        }
        
        // Add local properties that aren't already in server list (for backward compatibility)
        var localProperties = VerifiedConfig ?? new List<VerifiedHousingProperty>();
        foreach (var localProp in localProperties)
        {
            if (!result.Any(r => LocationsMatch(r.Location, localProp.Location)))
            {
                result.Add(localProp);
            }
        }
        
        return result;
    }
    
    // Synchronous version for backward compatibility
    public List<VerifiedHousingProperty> GetVerifiedOwnedProperties()
    {
        // Return cached server properties if available, otherwise local properties
        if (_serverHousingProperties != null)
        {
            var result = _serverHousingProperties.Select(p => new VerifiedHousingProperty(p.Location, p.AllowOutdoor, p.AllowIndoor, p.PreferOutdoorSyncshells, p.PreferIndoorSyncshells)).ToList();
            
            // Add local properties that aren't in server list
            var localProperties = VerifiedConfig ?? new List<VerifiedHousingProperty>();
            foreach (var localProp in localProperties)
            {
                if (!result.Any(r => LocationsMatch(r.Location, localProp.Location)))
                {
                    result.Add(localProp);
                }
            }
            
            return result;
        }
        
        return VerifiedConfig?.ToList() ?? new List<VerifiedHousingProperty>();
    }
    
    // Sync housing properties with server
    public async Task SyncWithServer()
    {
        try
        {
            if (DateTime.UtcNow - _lastServerSync < _serverSyncInterval)
            {
                return; // Skip if synced recently
            }

            var generation = _sessionContentGate.Generation;
            var properties = await _apiController.UserGetHousingProperties().ConfigureAwait(false);
            if (generation != _sessionContentGate.Generation) return;
            _serverHousingProperties = properties;
            _lastServerSync = DateTime.UtcNow;
            
            _logger.LogDebug("Synced {Count} housing properties from server", _serverHousingProperties?.Count ?? 0);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to sync housing properties from server");
        }
    }
    
    // Get the list of owned properties for UI display (legacy)
    public List<LocationInfo> GetOwnedProperties()
    {
        return OwnedConfig?.ToList() ?? new List<LocationInfo>();
    }
}
