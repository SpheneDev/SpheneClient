using Dalamud.Plugin.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.API.Data;
using Sphene.API.Dto.CharaData;
using Sphene.API.Dto.Group;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration;
using Sphene.WebAPI;
using Sphene.WebAPI.SignalR;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sphene.Services;

public class CitySyncshellService : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly ILogger<CitySyncshellService> _logger;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly IFramework _framework;
    private readonly SpheneConfigService _configService;
    private readonly ApiController _apiController;
    private readonly IServiceProvider _serviceProvider;
    private readonly AreaBoundSyncshellService _areaBoundSyncshellService;
    
    private LocationInfo? _lastLocation;
    private readonly Timer _locationCheckTimer;
    private readonly bool _isEnabled = true;
    private int _locationCheckInProgress = 0;
    
    // Define the main cities with their territory IDs
    private readonly Dictionary<uint, string> _mainCities = new()
    {
        { 128, "Limsa Lominsa" },
        { 129, "Limsa Lominsa" },
        { 132, "Gridania" },
        { 133, "Gridania" },
        { 130, "Ul'dah" },
        { 131, "Ul'dah" }
    };

    public CitySyncshellService(ILogger<CitySyncshellService> logger, 
        SpheneMediator mediator, 
        DalamudUtilService dalamudUtilService, 
        IFramework framework,
        SpheneConfigService configService,
        ApiController apiController,
        IServiceProvider serviceProvider,
        AreaBoundSyncshellService areaBoundSyncshellService) : base(logger, mediator)
    {
        _logger = logger;
        _dalamudUtilService = dalamudUtilService;
        _framework = framework;
        _configService = configService;
        _apiController = apiController;
        _serviceProvider = serviceProvider;
        _areaBoundSyncshellService = areaBoundSyncshellService;
        
        _locationCheckTimer = new Timer(CheckLocationChange, null, Timeout.Infinite, Timeout.Infinite);
        
        Mediator.Subscribe<CitySyncshellExplanationResponseMessage>(this, OnExplanationResponse);
        Mediator.Subscribe<ConnectedMessage>(this, _ =>
        {
            _lastLocation = null;
        });
        Mediator.Subscribe<SessionContentWipedMessage>(this, _ => _lastLocation = null);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting CitySyncshellService...");
        
        // Delay the start of location monitoring to allow UI components to initialize
        _locationCheckTimer.Change(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2));
        
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _locationCheckTimer.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    private async void CheckLocationChange(object? state)
    {
        if (!_isEnabled) 
        {
            return;
        }

        if (Interlocked.Exchange(ref _locationCheckInProgress, 1) == 1)
        {
            return;
        }

        try
        {
            var currentLocation = await _dalamudUtilService.GetMapDataAsync().ConfigureAwait(false);
            
            
            
            // Check if location changed
            if (_lastLocation == null || !LocationsEqual(_lastLocation.Value, currentLocation))
            {
                await HandleLocationChange(currentLocation).ConfigureAwait(false);
                _lastLocation = currentLocation;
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

    private async Task HandleLocationChange(LocationInfo newLocation)
    {
        // Check if we entered a major city
        if (_mainCities.TryGetValue(newLocation.TerritoryId, out var cityName))
        {
            // Only show city syncshell explanation and join requests when connected to server
            if (!_apiController.IsConnected)
            {
                _logger.LogDebug("Not connected to server, skipping city syncshell processing for {cityName}", cityName);
                return;
            }
            
            // With automatic prompts enabled, the consent dialog owns first-run
            // city onboarding so the player sees one combined window instead of
            // explanation plus consent side by side.
            if (!_configService.Current.HasSeenCitySyncshellExplanation
                && !_configService.Current.AutoShowAreaBoundSyncshellConsent)
            {
                await _framework.RunOnFrameworkThread(() =>
                {
                    // Get the UI instance and directly open it (don't use toggle)
                    var windows = _serviceProvider.GetServices<WindowMediatorSubscriberBase>();
                    var citySyncshellUI = windows.OfType<Sphene.UI.Syncshell.CitySyncshellExplanationUI>().FirstOrDefault();
                    if (citySyncshellUI != null)
                    {
                        citySyncshellUI.ShowForCity(cityName);
                    }
                    else
                    {
                        _logger.LogWarning("CitySyncshellExplanationUI not found in service collection");
                    }
                }).ConfigureAwait(false);
                return; // Don't proceed with join logic until explanation is handled
            }

            if (!_configService.Current.HasSeenCitySyncshellExplanation)
            {
                return;
            }
            
            if (!_configService.Current.EnableCitySyncshellJoinRequests)
            {
                return;
            }
            
            // Proceed with city syncshell join logic
            await HandleCitySyncshellJoin(cityName).ConfigureAwait(false);
        }
    }

    private void OnExplanationResponse(CitySyncshellExplanationResponseMessage message)
    {
        _logger.LogDebug("OnExplanationResponse called for city: {cityName}, ShouldJoin: {shouldJoin}", message.CityName, message.ShouldJoin);
        
        if (message.ShouldJoin)
        {
            _logger.LogDebug("Calling TriggerAreaSyncshellSelection from CitySyncshellService");
            // Trigger area syncshell selection instead of directly joining a specific city syncshell
            _areaBoundSyncshellService.TriggerAreaSyncshellSelection();
            _logger.LogDebug("TriggerAreaSyncshellSelection call completed");
        }
    }

    private async Task HandleCitySyncshellJoin(string cityName)
    {
        try
        {
            var (baseAlias, worldName) = await GetCityAliasComponentsAsync(cityName).ConfigureAwait(false);
            
            // Get all area-bound syncshells to find the city syncshell
            var areaBoundSyncshells = await _apiController.GroupGetAreaBoundSyncshells().ConfigureAwait(false);
            
            var candidates = new[]
            {
                $"{baseAlias} {worldName}",
                baseAlias,
                cityName,
                $"{cityName} {worldName}"
            }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

            AreaBoundSyncshellDto? citySyncshell = null;
            foreach (var c in candidates)
            {
                citySyncshell = areaBoundSyncshells.FirstOrDefault(s =>
                    string.Equals(s.Group.Alias, c, StringComparison.OrdinalIgnoreCase));
                if (citySyncshell != null)
                {
                    break;
                }
            }

            if (citySyncshell == null)
            {
                citySyncshell = areaBoundSyncshells.FirstOrDefault(s =>
                    !string.IsNullOrWhiteSpace(s.Group.Alias)
                    && s.Group.Alias.StartsWith(baseAlias, StringComparison.OrdinalIgnoreCase));
            }
            
            if (citySyncshell != null)
            {
                // Check if user consent is required
                bool requiresRulesAcceptance = citySyncshell.Settings.RequireRulesAcceptance && 
                                             !string.IsNullOrEmpty(citySyncshell.Settings.JoinRules);
                
                if (requiresRulesAcceptance)
                {
                    try
                    {
                        // Check if user already has valid consent
                        var hasValidConsent = await _apiController.GroupCheckAreaBoundConsent(citySyncshell.GID).ConfigureAwait(false);
                        
                        if (hasValidConsent)
                        {
                            // Auto-join without showing consent UI
                            await _apiController.AreaBoundJoinRequest(citySyncshell.GID).ConfigureAwait(false);
                            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error checking consent for city syncshell {SyncshellId}", citySyncshell.GID);
                    }
                    
                    // AreaBoundSyncshellService is the single owner of consent
                    // prompts. Publishing here as well can reset the same window
                    // while the player is reading or checking the rules.
                    
                }
                else
                {
                    // No rules acceptance required - join directly
                    _logger.LogDebug("No rules acceptance required for city syncshell {cityName}, joining directly", cityName);
                    await _apiController.AreaBoundJoinRequest(citySyncshell.GID).ConfigureAwait(false);
                }
            }
            else
            {
                _logger.LogWarning("Could not find city syncshell for {cityName}", cityName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error joining city syncshell for {cityName}", cityName);
        }
    }

    private async Task<(string BaseAlias, string WorldName)> GetCityAliasComponentsAsync(string cityName)
    {
        // Get the current world name
        var worldId = await _dalamudUtilService.GetWorldIdAsync().ConfigureAwait(false);
        var worldName = _dalamudUtilService.WorldData.Value.TryGetValue((ushort)worldId, out var name) ? name : $"World{worldId}";
        
        var baseAlias = cityName switch
        {
            var s when s.Contains("Limsa", StringComparison.OrdinalIgnoreCase) => "Limsa",
            var s when s.Contains("Gridania", StringComparison.OrdinalIgnoreCase) => "Gridania",
            var s when s.Contains("Ul", StringComparison.OrdinalIgnoreCase) => "Uldah",
            _ => cityName.Substring(0, Math.Min(10, cityName.Length)).Trim()
        };
        
        return (baseAlias, worldName);
    }

    private static bool LocationsEqual(LocationInfo loc1, LocationInfo loc2)
    {
        return loc1.ServerId == loc2.ServerId &&
               loc1.TerritoryId == loc2.TerritoryId &&
               loc1.MapId == loc2.MapId &&
               loc1.WardId == loc2.WardId &&
               loc1.HouseId == loc2.HouseId &&
               loc1.RoomId == loc2.RoomId &&
               loc1.IsIndoor == loc2.IsIndoor;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _locationCheckTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
