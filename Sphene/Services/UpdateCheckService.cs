using Microsoft.Extensions.Logging;
using System.Collections;
using System.Net.Http;
using System.Text.Json;
using System.Reflection;
using Sphene.Services.Mediator;
using Sphene.UI;
using Microsoft.Extensions.Hosting;
using Dalamud.Plugin;
using Sphene.SpheneConfiguration;

namespace Sphene.Services;

public class UpdateCheckService : IHostedService, IDisposable
{
    private readonly ILogger<UpdateCheckService> _logger;
    private readonly HttpClient _httpClient;
    private readonly SpheneMediator _mediator;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly SpheneConfigService _configService;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly bool _isTestBuildClient;
    private Timer? _updateCheckTimer;
    private object? _dalamudPluginManager;
    private Delegate? _dalamudAvailablePluginsChangedHandler;
    private int _dalamudEventCheckPending;
    private const string UPDATE_CHECK_URL = "https://raw.githubusercontent.com/SpheneDev/repo/refs/heads/main/plogonmaster.json";
    // Test builds publish to their own manifest as "SpheneTest" - the release
    // pipeline has not maintained plogonmaster's TestingAssemblyVersion since
    // the split, so watching the stable file never surfaces a test update.
    private const string TEST_UPDATE_CHECK_URL = "https://raw.githubusercontent.com/SpheneDev/repo/refs/heads/main/plogontest.json";
    private const int UPDATE_CHECK_INTERVAL_MINUTES = 5;

    public UpdateCheckService(ILogger<UpdateCheckService> logger, HttpClient httpClient, SpheneMediator mediator, DalamudUtilService dalamudUtilService, SpheneConfigService configService, IDalamudPluginInterface pluginInterface)
    {
        _logger = logger;
        _httpClient = httpClient;
        _mediator = mediator;
        _dalamudUtilService = dalamudUtilService;
        _configService = configService;
        _pluginInterface = pluginInterface;
        _isTestBuildClient = IsTestBuildClient();
    }
    
    public async Task<UpdateInfo?> CheckForUpdatesAsync(bool skipCombatCheck = false)
    {
        try
        {
            // Skip update check if player is in combat or performing, unless explicitly overridden
            if (!skipCombatCheck && _dalamudUtilService.IsInCombatOrPerforming)
            {
                _logger.LogDebug("Skipping update check - player is in combat or performing");
                return null;
            }
            
            var currentVersion = GetCurrentVersion();

            // Primary source: Dalamud's own pending-update list. When it is
            // readable its answer is authoritative - a notification only makes
            // sense once Dalamud can actually install the update, which is the
            // same moment UpdateSinglePluginAsync can run.
            var probe = ProbeDalamudUpdate(currentVersion, out var dalamudUpdate);
            if (probe == DalamudUpdateProbe.Available && dalamudUpdate != null)
            {
                _logger.LogInformation("Update available via Dalamud: {version}, TestBuildUpdate: {isTestBuildUpdate}", dalamudUpdate.LatestVersion, dalamudUpdate.IsTestBuildUpdate);
                _mediator.Publish(new ShowUpdateNotificationMessage(dalamudUpdate));
                return dalamudUpdate;
            }
            if (probe == DalamudUpdateProbe.NotListed)
            {
                _logger.LogDebug("Dalamud reports no pending update - authoritative, skipping manifest check");
                return new UpdateInfo
                {
                    CurrentVersion = currentVersion,
                    LatestVersion = currentVersion,
                    IsUpdateAvailable = false
                };
            }

            // Unknown - Dalamud internals moved or this is a dev install:
            // keep the legacy manifest-driven flow as the fallback.
            var latestVersion = new Version(0, 0, 0, 0);
            var isTestBuildUpdate = false;
            var downloadUrl = string.Empty;
            var changelog = string.Empty;
            var anyChannel = false;

            // Stable channel - every client watches it.
            var stableData = await FetchManifestEntry(UPDATE_CHECK_URL, "Sphene").ConfigureAwait(false);
            if (stableData != null && Version.TryParse(stableData.AssemblyVersion, out var stableVersion))
            {
                anyChannel = true;
                latestVersion = stableVersion;
                downloadUrl = stableData.DownloadLinkUpdate;
                changelog = stableData.Changelog;
            }

            // Test channel - test clients ALWAYS watch it (the display option
            // only gates stable clients opting in), stable clients opt in via
            // ShowTestBuildUpdates.
            if (ShouldCheckTestBuildUpdates())
            {
                var testData = await FetchManifestEntry(TEST_UPDATE_CHECK_URL, "SpheneTest").ConfigureAwait(false);
                if (testData != null && Version.TryParse(testData.AssemblyVersion, out var testingVersion))
                {
                    anyChannel = true;
                    if (testingVersion > latestVersion)
                    {
                        latestVersion = testingVersion;
                        isTestBuildUpdate = true;
                        downloadUrl = string.IsNullOrWhiteSpace(testData.DownloadLinkUpdate)
                            ? testData.DownloadLinkTesting : testData.DownloadLinkUpdate;
                        changelog = testData.Changelog;
                    }
                }
            }

            if (!anyChannel)
            {
                _logger.LogWarning("No update data found in any channel manifest");
                return null;
            }

            _logger.LogDebug("Current version: {current}, Latest version considered: {latest}, IsTestBuildUpdate: {isTestBuildUpdate}", currentVersion, latestVersion, isTestBuildUpdate);
            
            if (latestVersion > currentVersion)
            {
                _logger.LogInformation("Update available (manifest fallback): {version}, TestBuildUpdate: {isTestBuildUpdate}", latestVersion, isTestBuildUpdate);
                var updateInfo = new UpdateInfo
                {
                    CurrentVersion = currentVersion,
                    LatestVersion = latestVersion,
                    Changelog = changelog,
                    DownloadUrl = downloadUrl,
                    IsUpdateAvailable = true,
                    IsTestBuildUpdate = isTestBuildUpdate
                };
                
                // Publish update info; UI will show a banner and provide a button to open the popup
                _mediator.Publish(new ShowUpdateNotificationMessage(updateInfo));
                
                return updateInfo;
            }
            
            _logger.LogDebug("No update available");
            return new UpdateInfo
            {
                CurrentVersion = currentVersion,
                LatestVersion = latestVersion,
                IsUpdateAvailable = false
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to check for updates");
            return null;
        }
    }
    

    /// <summary>Fetches one plugin-repository manifest and returns the entry
    /// matching <paramref name="internalName"/> - null when the file or the
    /// entry is unreachable/unparseable, so one dead channel never silences
    /// the other.</summary>
    private async Task<UpdateData?> FetchManifestEntry(string url, string internalName)
    {
        try
        {
            _logger.LogDebug("Checking for updates from {url}", url);
            var response = await _httpClient.GetStringAsync(url).ConfigureAwait(false);
            var updateData = JsonSerializer.Deserialize<UpdateData[]>(response);
            var entry = updateData?.FirstOrDefault(x =>
                string.Equals(x.InternalName, internalName, StringComparison.Ordinal));
            if (entry == null)
            {
                _logger.LogWarning("{name} entry not found in {url}", internalName, url);
            }
            return entry;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Update manifest fetch failed for {url}", url);
            return null;
        }
    }

    private static Version GetCurrentVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var version = assembly.GetName().Version;
        return version ?? new Version(0, 0, 0, 0);
    }

    private static bool IsTestBuildClient()
    {
        foreach (var metadata in Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(metadata.Key, "IsTestBuild", StringComparison.Ordinal) &&
                string.Equals(metadata.Value, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private bool ShouldCheckTestBuildUpdates()
    {
        return _isTestBuildClient || _configService.Current.ShowTestBuildUpdates;
    }
    
    private enum DalamudUpdateProbe
    {
        Available,   // Dalamud lists a pending update for this plugin
        NotListed,   // Dalamud's update list is readable and has nothing pending - authoritative
        Unknown      // internals moved or dev install - caller falls back to the manifest check
    }

    /// <summary>Reads Dalamud's <c>PluginManager.UpdatablePlugins</c> for this plugin's own
    /// pending update. A dev-installed plugin is never repo-updatable and reports
    /// <see cref="DalamudUpdateProbe.Unknown"/> so the manifest fallback keeps working.
    /// Version/changelog/download link come straight from the pending
    /// <c>AvailablePluginUpdate.UpdateManifest</c>.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "Accessing internal Dalamud methods for plugin management.")]
    private DalamudUpdateProbe ProbeDalamudUpdate(Version currentVersion, out UpdateInfo? updateInfo)
    {
        updateInfo = null;
        try
        {
            var assembly = typeof(IDalamudPluginInterface).Assembly;
            var serviceType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "Service`1", StringComparison.Ordinal) && t.IsGenericType);
            var pluginManagerType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "PluginManager", StringComparison.Ordinal));
            if (serviceType == null || pluginManagerType == null)
            {
                _logger.LogDebug("Dalamud update probe: Service<> or PluginManager type not found");
                return DalamudUpdateProbe.Unknown;
            }

            var pluginManager = serviceType.MakeGenericType(pluginManagerType)
                .GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?.Invoke(null, null);
            if (pluginManager == null)
            {
                _logger.LogDebug("Dalamud update probe: PluginManager instance unavailable");
                return DalamudUpdateProbe.Unknown;
            }

            var selfName = _pluginInterface.InternalName;
            var installedPlugins = pluginManagerType.GetProperty("InstalledPlugins", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(pluginManager) as IEnumerable;
            if (installedPlugins != null)
            {
                foreach (var plugin in installedPlugins)
                {
                    var name = plugin.GetType().GetProperty("InternalName")?.GetValue(plugin)?.ToString();
                    if (!string.Equals(name, selfName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (plugin.GetType().GetProperty("IsDev")?.GetValue(plugin) is true)
                    {
                        _logger.LogDebug("Dalamud update probe: dev install - using manifest fallback");
                        return DalamudUpdateProbe.Unknown;
                    }
                    break;
                }
            }

            // An empty UpdatablePlugins is only authoritative once Dalamud's
            // own repo refresh finished - while it is still running the list
            // is simply unpopulated (the manifest fallback covers that gap and
            // OnAvailablePluginsChanged re-triggers this probe afterwards).
            var reposReady = pluginManagerType.GetProperty("ReposReady", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(pluginManager);
            if (reposReady is not true)
            {
                _logger.LogDebug("Dalamud update probe: repo refresh still running (ReposReady={ready}) - using manifest fallback", reposReady);
                return DalamudUpdateProbe.Unknown;
            }

            var updatables = pluginManagerType.GetProperty("UpdatablePlugins", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(pluginManager) as IEnumerable;
            if (updatables == null)
            {
                _logger.LogDebug("Dalamud update probe: UpdatablePlugins member unavailable");
                return DalamudUpdateProbe.Unknown;
            }

            object? matchedUpdate = null;
            object? updateManifest = null;
            foreach (var update in updatables)
            {
                var updateType = update.GetType();
                var installed = updateType.GetProperty("InstalledPlugin")?.GetValue(update);
                var manifest = updateType.GetProperty("UpdateManifest")?.GetValue(update);
                var name = installed?.GetType().GetProperty("InternalName")?.GetValue(installed)?.ToString()
                           ?? manifest?.GetType().GetProperty("InternalName")?.GetValue(manifest)?.ToString();
                if (string.Equals(name, selfName, StringComparison.OrdinalIgnoreCase))
                {
                    matchedUpdate = update;
                    updateManifest = manifest;
                    break;
                }
            }
            if (matchedUpdate == null)
            {
                return DalamudUpdateProbe.NotListed;
            }

            var manifestType = updateManifest?.GetType();
            var useTesting = matchedUpdate.GetType().GetProperty("UseTesting")?.GetValue(matchedUpdate) is true;
            var versionText = manifestType?.GetProperty(useTesting ? "TestingAssemblyVersion" : "AssemblyVersion")
                    ?.GetValue(updateManifest)?.ToString()
                ?? manifestType?.GetProperty("AssemblyVersion")?.GetValue(updateManifest)?.ToString();
            if (!Version.TryParse(versionText, out var latestVersion) || latestVersion <= currentVersion)
            {
                return DalamudUpdateProbe.NotListed;
            }

            updateInfo = new UpdateInfo
            {
                CurrentVersion = currentVersion,
                LatestVersion = latestVersion,
                Changelog = manifestType?.GetProperty("Changelog")?.GetValue(updateManifest)?.ToString(),
                DownloadUrl = manifestType?.GetProperty("DownloadLinkUpdate")?.GetValue(updateManifest)?.ToString()
                              ?? manifestType?.GetProperty("DownloadLinkInstall")?.GetValue(updateManifest)?.ToString(),
                IsUpdateAvailable = true,
                IsTestBuildUpdate = _isTestBuildClient
            };
            return DalamudUpdateProbe.Available;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Dalamud update probe failed - falling back to manifest check");
            return DalamudUpdateProbe.Unknown;
        }
    }
    
    private void OnUpdateCheckTimer(object? state)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                _logger.LogDebug("Periodic update check triggered");
                await CheckForUpdatesAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during periodic update check");
            }
        });
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("UpdateCheckService started - will check for updates every {minutes} minutes", UPDATE_CHECK_INTERVAL_MINUTES);
        
        // Start the timer for periodic update checks
        _updateCheckTimer = new Timer(
            OnUpdateCheckTimer,
            null,
            TimeSpan.FromMinutes(1), // First check after 1 minute
            TimeSpan.FromMinutes(UPDATE_CHECK_INTERVAL_MINUTES) // Then every 5 minutes
        );

        SubscribeDalamudUpdateEvents();

        return Task.CompletedTask;
    }

    /// <summary>Subscribes to <c>PluginManager.OnAvailablePluginsChanged</c> so a
    /// completed Dalamud update check re-triggers the probe immediately instead of
    /// waiting for the next periodic tick (startup race: our first check usually
    /// runs before Dalamud's repo refresh finished).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "Accessing internal Dalamud methods for plugin management.")]
    private void SubscribeDalamudUpdateEvents()
    {
        try
        {
            var assembly = typeof(IDalamudPluginInterface).Assembly;
            var serviceType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "Service`1", StringComparison.Ordinal) && t.IsGenericType);
            var pluginManagerType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "PluginManager", StringComparison.Ordinal));
            var pluginManager = serviceType?.MakeGenericType(pluginManagerType!)
                .GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?.Invoke(null, null);
            var evt = pluginManagerType?.GetEvent("OnAvailablePluginsChanged", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (pluginManager == null || evt?.EventHandlerType == null)
            {
                _logger.LogDebug("Dalamud update events unavailable - periodic checks only");
                return;
            }

            var handler = Delegate.CreateDelegate(evt.EventHandlerType, this,
                typeof(UpdateCheckService).GetMethod(nameof(OnDalamudAvailablePluginsChanged), BindingFlags.Instance | BindingFlags.NonPublic)!);
            evt.AddEventHandler(pluginManager, handler);
            _dalamudPluginManager = pluginManager;
            _dalamudAvailablePluginsChangedHandler = handler;
            _logger.LogDebug("Subscribed to Dalamud OnAvailablePluginsChanged for update detection");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Dalamud update event subscription failed - periodic checks only");
        }
    }

    private void OnDalamudAvailablePluginsChanged()
    {
        if (Interlocked.Exchange(ref _dalamudEventCheckPending, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await CheckForUpdatesAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during Dalamud-triggered update check");
            }
            finally
            {
                Interlocked.Exchange(ref _dalamudEventCheckPending, 0);
            }
        });
    }
    
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("UpdateCheckService stopping");
        _updateCheckTimer?.Change(Timeout.Infinite, 0);
        return Task.CompletedTask;
    }
    
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _updateCheckTimer?.Dispose();
            _updateCheckTimer = null;
            UnsubscribeDalamudUpdateEvents();
        }
    }

    private void UnsubscribeDalamudUpdateEvents()
    {
        if (_dalamudPluginManager == null || _dalamudAvailablePluginsChangedHandler == null) return;
        try
        {
            _dalamudPluginManager.GetType()
                .GetEvent("OnAvailablePluginsChanged", BindingFlags.Instance | BindingFlags.Public)
                ?.RemoveEventHandler(_dalamudPluginManager, _dalamudAvailablePluginsChangedHandler);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Dalamud update event unsubscribe failed");
        }
        _dalamudPluginManager = null;
        _dalamudAvailablePluginsChangedHandler = null;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
