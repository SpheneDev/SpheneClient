using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Plugin;
using Microsoft.Extensions.Logging;
using Sphene.Interop.Ipc;
using Sphene.SpheneConfiguration.Models;
using Sphene.Services.Mediator;
using Sphene.UI.Design;

namespace Sphene.UI;

/// <summary>
/// Third-party plugin availability, installation and repository management.
/// Tracks which integration plugins are loaded (updated on the framework
/// thread) and installs/enables them through Dalamud internals via reflection
/// · Dalamud exposes no public API for this.
/// Also renders the plugin status rows for the setup flow.
/// </summary>
public sealed class PluginInstallerService : DisposableMediatorSubscriberBase
{
    private readonly IpcManager _ipcManager;
    private readonly IDalamudPluginInterface _pluginInterface;

    private bool _brioExists;
    private bool _bypassEmoteExists;
    private bool _customizePlusExists;
    private bool _glamourerExists;
    private bool _heelsExists;
    private bool _honorificExists;
    private bool _moodlesExists;
    private bool _penumbraExists;
    private bool _petNamesExists;

    public const string SeaOfStarsRepoUrl = "https://raw.githubusercontent.com/Ottermandias/SeaOfStars/main/repo.json";
    public const string BypassEmoteRepoUrl = "https://raw.githubusercontent.com/Aspher0/BypassEmote/refs/heads/main/repo.json";

    /// <summary>Internal name of this running plugin ("Sphene" / "SpheneTest") -
    /// used to match its own rows and pending updates in Dalamud's lists.</summary>
    public string SelfInternalName => _pluginInterface.InternalName;

    /// <summary>Penumbra/Glamourer IPC operational state - installed, loaded and API
    /// answering at a sufficient version. Updated on the framework thread; this is the
    /// truest readiness signal for guided setup gating, cheaper than reflection reads.</summary>
    public bool PenumbraOperational => _penumbraExists;
    public bool GlamourerOperational => _glamourerExists;

    public PluginInstallerService(ILogger<PluginInstallerService> logger,
        IpcManager ipcManager, IDalamudPluginInterface pluginInterface,
        SpheneMediator mediator) : base(logger, mediator)
    {
        _ipcManager = ipcManager;
        _pluginInterface = pluginInterface;

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, (_) =>
        {
            _penumbraExists = _ipcManager.Penumbra.APIAvailable;
            _glamourerExists = _ipcManager.Glamourer.APIAvailable;
            _customizePlusExists = _ipcManager.CustomizePlus.APIAvailable;
            _heelsExists = _ipcManager.Heels.APIAvailable;
            _honorificExists = _ipcManager.Honorific.APIAvailable;
            _moodlesExists = _ipcManager.Moodles.APIAvailable;
            _petNamesExists = _ipcManager.PetNames.APIAvailable;
            _brioExists = _ipcManager.Brio.APIAvailable;
            _bypassEmoteExists = _ipcManager.BypassEmote.APIAvailable;
        });

        // Any UI surface can request the self update (hub title bar, compact
        // hint band) - the scoped installer runs the Dalamud update path.
        Mediator.Subscribe<SelfUpdateRequestedMessage>(this, _ => OnSelfUpdateRequested());
    }

    private void OnSelfUpdateRequested()
    {
        _ = Task.Run(async () =>
        {
            var success = false;
            try
            {
                success = await UpdatePluginViaReflectionAsync(SelfInternalName).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Self-update request failed");
            }
            Mediator.Publish(new SelfUpdateFinishedMessage(success));
        });
    }

    public enum RepoAddResult
    {
        NoChange,
        Added,
        Enabled
    }

    [StructLayout(LayoutKind.Auto)]
    public readonly record struct PluginInstallState(bool IsInstalled, bool IsEnabled, bool HasUpdate = false, string? UpdateVersion = null);

    /// <summary>Renders the mandatory/optional plugin checklist used by the intro flow.</summary>
    public bool DrawOtherPluginState()
    {
        SpheneUI.Text.Plain("Mandatory Plugins:");

        DrawPluginInstallStatus("Penumbra", _penumbraExists, "Penumbra", SeaOfStarsRepoUrl, "SeaOfStars Repo", 150);
        DrawPluginInstallStatus("Glamourer", _glamourerExists, "Glamourer", SeaOfStarsRepoUrl, "SeaOfStars Repo");

        SpheneUI.Text.Plain("Optional Plugins:");

        DrawPluginInstallStatus("SimpleHeels", _heelsExists, "SimpleHeels", SeaOfStarsRepoUrl, "SeaOfStars Repo", 150);
        DrawPluginInstallStatus("Customize+", _customizePlusExists, "CustomizePlus", SeaOfStarsRepoUrl, "SeaOfStars Repo");
        DrawPluginInstallStatus("Honorific", _honorificExists, "Honorific");
        DrawPluginInstallStatus("Moodles", _moodlesExists, "Moodles", SeaOfStarsRepoUrl, "SeaOfStars Repo");
        DrawPluginInstallStatus("PetNicknames", _petNamesExists, "PetRenamer");
        DrawPluginInstallStatus("Brio", _brioExists, "Brio", SeaOfStarsRepoUrl, "SeaOfStars Repo");
        DrawPluginInstallStatus("BypassEmote", _bypassEmoteExists, "BypassEmote", BypassEmoteRepoUrl, "BypassEmote Repo");

        if (!_penumbraExists || !_glamourerExists)
        {
            SpheneUI.Text.Colored("You need to install both Penumbra and Glamourer and keep them up to date to use Sphene.", ImGuiColors.DalamudRed);
            return false;
        }

        return true;
    }

    private void DrawPluginInstallStatus(string label, bool exists, string internalName, string? repoUrl = null, string? repoName = null, float? sameLineOffset = null)
    {
        if (sameLineOffset.HasValue)
            ImGui.SameLine(sameLineOffset.Value);
        else
            ImGui.SameLine();

        SpheneUI.Text.Colored(label, (exists ? ImGuiColors.ParsedGreen : ImGuiColors.DalamudRed));

        if (!exists)
        {
            if (ImGui.IsItemClicked())
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(repoUrl) && !string.IsNullOrEmpty(repoName))
                        {
                            Logger.LogDebug("Adding repo {RepoName} for {Plugin}...", repoName, internalName);
                            await AddRepoViaReflectionAsync(repoUrl, repoName).ConfigureAwait(false);
                            await Task.Delay(1000).ConfigureAwait(false);
                        }

                        Logger.LogDebug("Installing {Plugin}...", internalName);
                        await InstallPluginViaReflectionAsync(internalName).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError(ex, "Failed to install {Plugin}", internalName);
                        Mediator.Publish(new NotificationMessage("Error", $"Failed to install {label}. Check logs.", NotificationType.Error));
                    }
                });

                Mediator.Publish(new NotificationMessage(label, "Installation started...", NotificationType.Info));
            }
            SpheneUI.AttachTooltip($"{label} is unavailable. Click to install.");
        }
        else
        {
            SpheneUI.AttachTooltip($"{label} is available and up to date.");
        }
    }

    public void OpenPluginInstaller(string searchText)
    {
        try
        {
            _pluginInterface.OpenPluginInstallerTo(PluginInstallerOpenKind.AllPlugins, searchText);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to open plugin installer");
        }
    }

    private readonly Dictionary<string, string?> _updatablePluginVersions = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _updatablePluginsRefreshedAt = DateTime.MinValue;

    public PluginInstallState GetPluginInstallState(params string[] internalNames)
    {
        foreach (var internalName in internalNames)
        {
            var plugin = _pluginInterface.InstalledPlugins
                .FirstOrDefault(p => string.Equals(p.InternalName, internalName, StringComparison.OrdinalIgnoreCase));
            if (plugin == null) continue;

            var (hasUpdate, updateVersion) = GetUpdateInfo(internalName);

            var enabledProp = plugin.GetType().GetProperty("IsEnabled");
            if (enabledProp?.GetValue(plugin) is bool enabledValue)
            {
                return new PluginInstallState(true, enabledValue, hasUpdate, updateVersion);
            }

            var loadedProp = plugin.GetType().GetProperty("IsLoaded");
            if (loadedProp?.GetValue(plugin) is bool loadedValue)
            {
                return new PluginInstallState(true, loadedValue, hasUpdate, updateVersion);
            }

            return new PluginInstallState(true, true, hasUpdate, updateVersion);
        }

        return new PluginInstallState(false, false);
    }

    private (bool HasUpdate, string? UpdateVersion) GetUpdateInfo(string internalName)
    {
        RefreshUpdatablePluginsIfStale();
        return _updatablePluginVersions.TryGetValue(internalName, out var version)
            ? (true, version)
            : (false, null);
    }

    /// <summary>Reads Dalamud's <c>PluginManager.UpdatablePlugins</c> - updates
    /// Dalamud already found during its own repo refresh (which runs on a TTL,
    /// so a known update here is authoritative for the "update available"
    /// state). Refreshes at most every 5 seconds; presence-checked, a moved or
    /// renamed upstream member just leaves the cache empty.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "Accessing internal Dalamud methods for plugin management.")]
    private void RefreshUpdatablePluginsIfStale()
    {
        if (DateTime.UtcNow - _updatablePluginsRefreshedAt < TimeSpan.FromSeconds(5))
        {
            return;
        }
        _updatablePluginsRefreshedAt = DateTime.UtcNow;

        var found = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var assembly = typeof(IDalamudPluginInterface).Assembly;
            var serviceType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "Service`1", StringComparison.Ordinal) && t.IsGenericType);
            var pluginManagerType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "PluginManager", StringComparison.Ordinal));
            var pluginManager = serviceType?.MakeGenericType(pluginManagerType!)
                .GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?.Invoke(null, null);
            var updatables = pluginManager?.GetType().GetProperty("UpdatablePlugins")?.GetValue(pluginManager) as IEnumerable;
            if (updatables != null)
            {
                foreach (var update in updatables)
                {
                    var updateType = update.GetType();
                    var installed = updateType.GetProperty("InstalledPlugin")?.GetValue(update);
                    var manifest = updateType.GetProperty("UpdateManifest")?.GetValue(update);
                    var name = installed?.GetType().GetProperty("InternalName")?.GetValue(installed)?.ToString()
                               ?? manifest?.GetType().GetProperty("InternalName")?.GetValue(manifest)?.ToString();
                    if (string.IsNullOrEmpty(name))
                    {
                        continue;
                    }

                    var versionProperty = updateType.GetProperty("UseTesting")?.GetValue(update) is true
                        ? "TestingAssemblyVersion"
                        : "AssemblyVersion";
                    found[name] = manifest?.GetType().GetProperty(versionProperty)?.GetValue(manifest)?.ToString();
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Could not refresh the updatable plugin list");
        }

        _updatablePluginVersions.Clear();
        foreach (var entry in found)
        {
            _updatablePluginVersions[entry.Key] = entry.Value;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "Accessing internal Dalamud methods for plugin management.")]
    public async Task<RepoAddResult> AddRepoViaReflectionAsync(string url, string name)
    {
        try
        {
            Logger.LogDebug("Starting reflection-based repo addition...");

            var assembly = typeof(IDalamudPluginInterface).Assembly;
            var serviceType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "Service`1", StringComparison.Ordinal) && t.IsGenericType);
            var configType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "DalamudConfiguration", StringComparison.Ordinal));
            var pluginManagerType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "PluginManager", StringComparison.Ordinal));

            if (serviceType == null || configType == null || pluginManagerType == null)
            {
                Logger.LogError("Could not find Service<>, DalamudConfiguration, or PluginManager types.");
                return RepoAddResult.NoChange;
            }

            var configService = serviceType.MakeGenericType(configType);
            var configGetter = configService.GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

            if (configGetter == null)
            {
                Logger.LogError("Could not find Service.Get() method.");
                return RepoAddResult.NoChange;
            }

            var dalamudConfig = configGetter.Invoke(null, null);
            if (dalamudConfig == null)
            {
                Logger.LogError("Could not retrieve DalamudConfiguration instance.");
                return RepoAddResult.NoChange;
            }

            var repoListProp = configType.GetProperty("ThirdPartyRepositories", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? configType.GetProperty("ThirdRepoList", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            if (repoListProp == null)
            {
                Logger.LogError("Could not find ThirdPartyRepositories or ThirdRepoList property.");
                return RepoAddResult.NoChange;
            }

            var repoList = repoListProp.GetValue(dalamudConfig) as IList;
            if (repoList == null)
            {
                Logger.LogError("ThirdPartyRepositories is null or not an IList.");
                return RepoAddResult.NoChange;
            }

            // Check if already exists
            bool alreadyExists = false;
            bool wasEnabled = false;
            foreach (var repo in repoList)
            {
                var urlProp = repo.GetType().GetProperty("Url");
                var currentUrl = urlProp?.GetValue(repo)?.ToString();
                if (string.Equals(currentUrl, url, StringComparison.Ordinal))
                {
                    Logger.LogDebug("Repository already exists in runtime config.");
                    alreadyExists = true;
                    // Ensure it is enabled
                    var enabledProp = repo.GetType().GetProperty("IsEnabled");
                    if (enabledProp?.GetValue(repo) is bool isEnabled)
                    {
                        wasEnabled = isEnabled;
                        if (!isEnabled)
                        {
                            enabledProp.SetValue(repo, true);
                        }
                    }
                    break;
                }
            }

            var result = RepoAddResult.NoChange;

            if (!alreadyExists)
            {
                // Create new entry
                var repoType = repoList.GetType().GetGenericArguments()[0];
                var newRepo = Activator.CreateInstance(repoType);

                if (newRepo == null)
                {
                    Logger.LogError("Could not create ThirdPartyRepository instance.");
                    return RepoAddResult.NoChange;
                }

                repoType.GetProperty("Url")?.SetValue(newRepo, url);
                repoType.GetProperty("Name")?.SetValue(newRepo, name);
                repoType.GetProperty("IsEnabled")?.SetValue(newRepo, true);

                // Try to set IsThirdParty if it exists
                var isThirdPartyProp = repoType.GetProperty("IsThirdParty");
                if (isThirdPartyProp != null)
                {
                    isThirdPartyProp.SetValue(newRepo, true);
                }

                repoList.Add(newRepo);
                Logger.LogDebug("Added new repo to list.");
                result = RepoAddResult.Added;
            }
            else if (!wasEnabled)
            {
                Logger.LogDebug("Repository existed but was disabled. Enabled it.");
                result = RepoAddResult.Enabled;
            }

            if (result == RepoAddResult.NoChange)
            {
                return RepoAddResult.NoChange;
            }

            var queueSaveMethod = configType.GetMethod("QueueSave", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (queueSaveMethod != null)
            {
                queueSaveMethod.Invoke(dalamudConfig, null);
                Logger.LogDebug("Queued Dalamud configuration save.");
            }
            else
            {
                // Fallback to Save() if QueueSave() is missing (unlikely in recent Dalamud versions)
                var saveMethod = configType.GetMethod("Save", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (saveMethod != null)
                {
                    try
                    {
                        saveMethod.Invoke(dalamudConfig, null);
                        Logger.LogDebug("Saved Dalamud configuration.");
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError(ex, "Failed to Save() configuration (likely thread safety). Continuing...");
                    }
                }
            }

            Mediator.Publish(new NotificationMessage("BypassEmote", "Repository added to Dalamud Config.", NotificationType.Info));

            // Notify PluginManager to reload repos from config
            var pluginManagerService = serviceType.MakeGenericType(pluginManagerType);
            var pluginManagerGetter = pluginManagerService.GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (pluginManagerGetter != null)
            {
                var pluginManager = pluginManagerGetter.Invoke(null, null);
                if (pluginManager != null)
                {
                    var setReposMethod = pluginManagerType.GetMethod("SetPluginReposFromConfigAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (setReposMethod != null)
                    {
                        Logger.LogDebug("Calling SetPluginReposFromConfigAsync(true)...");
                        var task = setReposMethod.Invoke(pluginManager, new object[] { true }) as Task;
                        if (task != null) await task.ConfigureAwait(false);
                        Logger.LogDebug("SetPluginReposFromConfigAsync completed.");
                    }
                    else
                    {
                        Logger.LogError("Could not find SetPluginReposFromConfigAsync method.");
                    }
                }
            }
            return result;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to add repo via reflection.");
            return RepoAddResult.NoChange;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "Accessing internal Dalamud methods for plugin management.")]
    public async Task<bool> EnablePluginViaReflectionAsync(params string[] internalNames)
    {
        try
        {
            var assembly = typeof(IDalamudPluginInterface).Assembly;
            var serviceType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "Service`1", StringComparison.Ordinal) && t.IsGenericType);
            var pluginManagerType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "PluginManager", StringComparison.Ordinal));

            if (serviceType == null || pluginManagerType == null)
            {
                Logger.LogError("Could not find Service<> or PluginManager types.");
                return false;
            }

            var pluginManagerService = serviceType.MakeGenericType(pluginManagerType);
            var pluginManagerGetter = pluginManagerService.GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (pluginManagerGetter == null)
            {
                Logger.LogError("Could not find Service.Get() method for PluginManager.");
                return false;
            }

            var pluginManager = pluginManagerGetter.Invoke(null, null);
            if (pluginManager == null)
            {
                Logger.LogError("Could not retrieve PluginManager instance.");
                return false;
            }

            var installedPluginsProp = pluginManagerType.GetProperty("InstalledPlugins", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (installedPluginsProp == null)
            {
                Logger.LogError("Could not find InstalledPlugins property.");
                return false;
            }

            var installedPlugins = installedPluginsProp.GetValue(pluginManager) as IEnumerable;
            if (installedPlugins == null)
            {
                Logger.LogError("InstalledPlugins is null.");
                return false;
            }

            foreach (var internalName in internalNames)
            {
                foreach (var plugin in installedPlugins)
                {
                    var nameProp = plugin.GetType().GetProperty("InternalName");
                    var currentName = nameProp?.GetValue(plugin)?.ToString();
                    if (!string.Equals(currentName, internalName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var isLoadedProp = plugin.GetType().GetProperty("IsLoaded");
                    if (isLoadedProp?.GetValue(plugin) is bool isLoaded && isLoaded)
                    {
                        return true;
                    }

                    var loadMethod = plugin.GetType().GetMethod("LoadAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (loadMethod == null)
                    {
                        Logger.LogError("Could not find LoadAsync on LocalPlugin.");
                        return false;
                    }

                    await UpdateDefaultProfileWantStateAsync(assembly, plugin, internalName, true).ConfigureAwait(false);

                    var parameters = loadMethod.GetParameters();
                    object? result = parameters.Length switch
                    {
                        // (reason), (reason, reloading), (reason, reloading, cancellationToken)
                        1 => loadMethod.Invoke(plugin, new object[] { PluginLoadReason.Installer }),
                        2 => loadMethod.Invoke(plugin, new object[] { PluginLoadReason.Installer, false }),
                        3 => loadMethod.Invoke(plugin, new object[] { PluginLoadReason.Installer, false, CancellationToken.None }),
                        _ => null
                    };

                    if (result is Task task) await task.ConfigureAwait(false);
                    return result != null;
                }
            }

            Logger.LogDebug("EnablePluginViaReflectionAsync: plugin not found in InstalledPlugins.");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to enable plugin via reflection.");
        }

        return false;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "Accessing internal Dalamud methods for plugin management.")]
    public async Task<bool> DisablePluginViaReflectionAsync(params string[] internalNames)
    {
        try
        {
            var assembly = typeof(IDalamudPluginInterface).Assembly;
            var serviceType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "Service`1", StringComparison.Ordinal) && t.IsGenericType);
            var pluginManagerType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "PluginManager", StringComparison.Ordinal));

            if (serviceType == null || pluginManagerType == null)
            {
                Logger.LogError("Could not find Service<> or PluginManager types.");
                return false;
            }

            var pluginManagerService = serviceType.MakeGenericType(pluginManagerType);
            var pluginManagerGetter = pluginManagerService.GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (pluginManagerGetter == null)
            {
                Logger.LogError("Could not find Service.Get() method for PluginManager.");
                return false;
            }

            var pluginManager = pluginManagerGetter.Invoke(null, null);
            if (pluginManager == null)
            {
                Logger.LogError("Could not retrieve PluginManager instance.");
                return false;
            }

            var installedPluginsProp = pluginManagerType.GetProperty("InstalledPlugins", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (installedPluginsProp == null)
            {
                Logger.LogError("Could not find InstalledPlugins property.");
                return false;
            }

            var installedPlugins = installedPluginsProp.GetValue(pluginManager) as IEnumerable;
            if (installedPlugins == null)
            {
                Logger.LogError("InstalledPlugins is null.");
                return false;
            }

            foreach (var internalName in internalNames)
            {
                foreach (var plugin in installedPlugins)
                {
                    var nameProp = plugin.GetType().GetProperty("InternalName");
                    var currentName = nameProp?.GetValue(plugin)?.ToString();
                    if (!string.Equals(currentName, internalName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var isLoadedProp = plugin.GetType().GetProperty("IsLoaded");
                    if (isLoadedProp?.GetValue(plugin) is bool isLoaded && !isLoaded)
                    {
                        return true;
                    }

                    var unloadMethod = plugin.GetType().GetMethod("UnloadAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (unloadMethod == null)
                    {
                        Logger.LogError("Could not find UnloadAsync on LocalPlugin.");
                        return false;
                    }

                    object? result;
                    var parameters = unloadMethod.GetParameters();
                    if (parameters.Length == 0)
                    {
                        result = unloadMethod.Invoke(plugin, null);
                    }
                    else if (parameters.Length == 1)
                    {
                        var paramType = parameters[0].ParameterType;
                        object? paramValue = paramType.IsEnum
                            ? Enum.Parse(paramType, "WaitBeforeDispose")
                            : Activator.CreateInstance(paramType);
                        result = unloadMethod.Invoke(plugin, new[] { paramValue });
                    }
                    else
                    {
                        result = null;
                    }

                    if (result is Task task) await task.ConfigureAwait(false);
                    await UpdateDefaultProfileWantStateAsync(assembly, plugin, internalName, false).ConfigureAwait(false);
                    return result != null;
                }
            }

            Logger.LogDebug("DisablePluginViaReflectionAsync: plugin not found in InstalledPlugins.");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to disable plugin via reflection.");
        }

        return false;
    }

    /// <summary>Writes the plugin's wanted state into Dalamud's default profile.
    /// Enable/disable in current Dalamud versions is a profile concept - load or
    /// unload alone does not persist the user's choice across restarts. Mirrors
    /// the installer's own sequence (<c>Profile.AddOrUpdateAsync</c> with
    /// apply=false; the caller performs the actual load/unload itself).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "Accessing internal Dalamud methods for plugin management.")]
    private async Task<bool> UpdateDefaultProfileWantStateAsync(Assembly assembly, object plugin, string internalName, bool wanted)
    {
        try
        {
            var serviceType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "Service`1", StringComparison.Ordinal) && t.IsGenericType);
            var profileManagerType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "ProfileManager", StringComparison.Ordinal));
            if (serviceType == null || profileManagerType == null)
            {
                Logger.LogDebug("ProfileManager not found - want-state not persisted");
                return false;
            }

            var profileManager = serviceType.MakeGenericType(profileManagerType)
                .GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?.Invoke(null, null);
            var defaultProfile = profileManager?.GetType().GetProperty("DefaultProfile")?.GetValue(profileManager);
            var workingId = plugin.GetType().GetProperty("EffectiveWorkingPluginId")?.GetValue(plugin);
            var updateMethod = defaultProfile?.GetType()
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => string.Equals(m.Name, "AddOrUpdateAsync", StringComparison.Ordinal)
                                     && m.GetParameters().Length is >= 3 and <= 4);
            if (profileManager == null || defaultProfile == null || workingId == null || updateMethod == null)
            {
                Logger.LogDebug("Profile want-state update unavailable for {PluginName} - load state only", internalName);
                return false;
            }

            var args = updateMethod.GetParameters().Length == 3
                ? new object?[] { workingId, internalName, wanted }
                : new object?[] { workingId, internalName, wanted, false };
            if (updateMethod.Invoke(defaultProfile, args) is Task task) await task.ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Could not update the default-profile want state for {PluginName}", internalName);
            return false;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "Accessing internal Dalamud methods for plugin management.")]
    public async Task InstallPluginViaReflectionAsync(string pluginInternalName)
    {
        try
        {
            var assembly = typeof(IDalamudPluginInterface).Assembly;
            var serviceType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "Service`1", StringComparison.Ordinal) && t.IsGenericType);
            var pluginManagerType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "PluginManager", StringComparison.Ordinal));

            if (serviceType == null || pluginManagerType == null)
            {
                Logger.LogError("Could not find Service<> or PluginManager types.");
                return;
            }

            var pluginManagerService = serviceType.MakeGenericType(pluginManagerType);
            var pluginManagerGetter = pluginManagerService.GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

            if (pluginManagerGetter == null)
            {
                Logger.LogError("Could not find Service.Get() method for PluginManager.");
                return;
            }

            var pluginManager = pluginManagerGetter.Invoke(null, null);
            if (pluginManager == null)
            {
                Logger.LogError("Could not retrieve PluginManager instance.");
                return;
            }

            // Reload Plugin Masters
            var reloadMethod = pluginManagerType.GetMethod("ReloadPluginMastersAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (reloadMethod != null)
            {
                Logger.LogDebug("Reloading plugin masters...");
                var task = reloadMethod.Invoke(pluginManager, new object[] { true }) as Task;
                if (task != null) await task.ConfigureAwait(false);
            }

            // Get AvailablePlugins
            var availablePluginsProp = pluginManagerType.GetProperty("AvailablePlugins", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (availablePluginsProp == null)
            {
                Logger.LogError("Could not find AvailablePlugins property.");
                return;
            }

            var availablePlugins = availablePluginsProp.GetValue(pluginManager) as IEnumerable;
            if (availablePlugins == null)
            {
                Logger.LogError("AvailablePlugins is null.");
                return;
            }

            object? targetManifest = null;
            foreach (var manifest in availablePlugins)
            {
                var internalNameProp = manifest.GetType().GetProperty("InternalName");
                var internalName = internalNameProp?.GetValue(manifest)?.ToString();

                if (string.Equals(internalName, pluginInternalName, StringComparison.Ordinal))
                {
                    targetManifest = manifest;
                    break;
                }
            }

            if (targetManifest == null)
            {
                Logger.LogError("Could not find manifest for {PluginName}.", pluginInternalName);
                Mediator.Publish(new NotificationMessage("Installation Failed", $"Could not find {pluginInternalName} in available plugins.", NotificationType.Error));
                return;
            }

            Logger.LogDebug("Found manifest for {PluginName}. Installing...", pluginInternalName);

            // InstallPluginAsync - pick the overload whose first parameter is
            // the remote manifest; arity differs across Dalamud versions
            // (newer builds dropped the inheritedWorkingPluginId parameter).
            var installMethod = pluginManagerType
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(m => string.Equals(m.Name, "InstallPluginAsync", StringComparison.Ordinal))
                .OrderByDescending(m => m.GetParameters().Length)
                .FirstOrDefault(m => m.GetParameters() is [{ ParameterType.Name: "RemotePluginManifest" }, ..]);
            if (installMethod == null)
            {
                Logger.LogError("Could not find InstallPluginAsync method.");
                return;
            }

            // PluginLoadReason.Installer = 2
            var reasonEnumType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "PluginLoadReason", StringComparison.Ordinal));
            if (reasonEnumType == null)
            {
                Logger.LogError("Could not find PluginLoadReason enum.");
                return;
            }

            var reasonValue = Enum.ToObject(reasonEnumType, 2);

            // 3 params: manifest, useTesting, reason
            // 4 params: manifest, useTesting, reason, inheritedWorkingPluginId
            var parameters = installMethod.GetParameters().Length switch
            {
                3 => new object?[] { targetManifest, false, reasonValue },
                4 => new object?[] { targetManifest, false, reasonValue, null },
                _ => Array.Empty<object?>(),
            };
            if (parameters.Length == 0)
            {
                Logger.LogError("Unsupported InstallPluginAsync signature: {ParameterCount} parameters.",
                    installMethod.GetParameters().Length);
                return;
            }

            var installTask = installMethod.Invoke(pluginManager, parameters) as Task;
            if (installTask != null)
            {
                await installTask.ConfigureAwait(false);
                Logger.LogDebug("Installation task completed.");
                Mediator.Publish(new NotificationMessage(pluginInternalName, "Installation started successfully.", NotificationType.Success));
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error during reflection-based installation.");
        }
    }

    /// <summary>Applies a plugin update Dalamud already knows about through its
    /// own <c>PluginManager.UpdateSinglePluginAsync</c> - the same path the
    /// plugin installer's update button uses. The pending
    /// <c>AvailablePluginUpdate</c> is matched out of <c>UpdatablePlugins</c>
    /// by internal name; presence-checked throughout so upstream member moves
    /// degrade to a debug log instead of a crash.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "Accessing internal Dalamud methods for plugin management.")]
    public async Task<bool> UpdatePluginViaReflectionAsync(string pluginInternalName)
    {
        try
        {
            // Updating this very plugin unloads it mid-call - yield off the
            // invoking (draw) thread first so the current frame finishes
            // before Dalamud tears the plugin down.
            if (string.Equals(pluginInternalName, _pluginInterface.InternalName, StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(400).ConfigureAwait(false);
            }

            var assembly = typeof(IDalamudPluginInterface).Assembly;
            var serviceType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "Service`1", StringComparison.Ordinal) && t.IsGenericType);
            var pluginManagerType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "PluginManager", StringComparison.Ordinal));
            if (serviceType == null || pluginManagerType == null)
            {
                Logger.LogError("Could not find Service<> or PluginManager types.");
                return false;
            }

            var pluginManager = serviceType.MakeGenericType(pluginManagerType)
                .GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?.Invoke(null, null);
            if (pluginManager == null)
            {
                Logger.LogError("Could not retrieve PluginManager instance.");
                return false;
            }

            var updatables = pluginManagerType.GetProperty("UpdatablePlugins", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(pluginManager) as IEnumerable;
            object? targetUpdate = null;
            if (updatables != null)
            {
                foreach (var update in updatables)
                {
                    var updateType = update.GetType();
                    var installed = updateType.GetProperty("InstalledPlugin")?.GetValue(update);
                    var manifest = updateType.GetProperty("UpdateManifest")?.GetValue(update);
                    var name = installed?.GetType().GetProperty("InternalName")?.GetValue(installed)?.ToString()
                               ?? manifest?.GetType().GetProperty("InternalName")?.GetValue(manifest)?.ToString();
                    if (string.Equals(name, pluginInternalName, StringComparison.OrdinalIgnoreCase))
                    {
                        targetUpdate = update;
                        break;
                    }
                }
            }

            if (targetUpdate == null)
            {
                Logger.LogDebug("No pending update for {PluginName} in UpdatablePlugins.", pluginInternalName);
                Mediator.Publish(new NotificationMessage(pluginInternalName,
                    "No pending update found - Dalamud's plugin list may not have refreshed yet.", NotificationType.Info));
                return false;
            }

            var updateMethod = pluginManagerType
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(m => string.Equals(m.Name, "UpdateSinglePluginAsync", StringComparison.Ordinal))
                .OrderByDescending(m => m.GetParameters().Length)
                .FirstOrDefault(m => m.GetParameters() is [{ } first, ..]
                                     && first.ParameterType.IsInstanceOfType(targetUpdate));
            if (updateMethod == null)
            {
                Logger.LogError("Could not find UpdateSinglePluginAsync on PluginManager.");
                return false;
            }

            // 3 params: metadata, notify, dryRun
            var parameters = updateMethod.GetParameters().Length switch
            {
                1 => new object?[] { targetUpdate },
                2 => new object?[] { targetUpdate, true },
                3 => new object?[] { targetUpdate, true, false },
                _ => Array.Empty<object?>(),
            };
            if (parameters.Length == 0)
            {
                Logger.LogError("Unsupported UpdateSinglePluginAsync signature: {ParameterCount} parameters.",
                    updateMethod.GetParameters().Length);
                return false;
            }

            if (updateMethod.Invoke(pluginManager, parameters) is not Task task)
            {
                return false;
            }
            await task.ConfigureAwait(false);

            var status = task.GetType().GetProperty("Result")?.GetValue(task);
            var statusKind = status?.GetType().GetProperty("Status")?.GetValue(status)?.ToString();
            var succeeded = string.Equals(statusKind, "Success", StringComparison.Ordinal)
                            || string.Equals(statusKind, "AlreadyUpToDate", StringComparison.Ordinal);

            _updatablePluginsRefreshedAt = DateTime.MinValue;
            Mediator.Publish(new NotificationMessage(pluginInternalName,
                succeeded ? "Plugin updated." : $"Update failed ({statusKind ?? "unknown"}). Check logs.",
                succeeded ? NotificationType.Success : NotificationType.Error));
            return succeeded;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to update {PluginName} via reflection.", pluginInternalName);
            Mediator.Publish(new NotificationMessage(pluginInternalName, "Update failed. Check logs.", NotificationType.Error));
            return false;
        }
    }
}
