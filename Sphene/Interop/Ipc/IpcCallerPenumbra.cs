using Dalamud.Plugin;
using Sphene.SpheneConfiguration.Models;
using Sphene.PlayerData.Handlers;
using Sphene.Services;
using Sphene.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using System.Collections.Concurrent;

namespace Sphene.Interop.Ipc;

public sealed class IpcCallerPenumbra : DisposableMediatorSubscriberBase, IIpcCaller
{
    private readonly IDalamudPluginInterface _pi;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly SpheneMediator _spheneMediator;
    private readonly RedrawManager _redrawManager;
    private bool _shownPenumbraUnavailable = false;
    private string? _penumbraModDirectory;
    public string? ModDirectory
    {
        get => _penumbraModDirectory;
        private set
        {
            if (!string.Equals(_penumbraModDirectory, value, StringComparison.Ordinal))
            {
                _penumbraModDirectory = value;
                _spheneMediator.Publish(new PenumbraDirectoryChangedMessage(_penumbraModDirectory));
            }
        }
    }

    private CancellationTokenSource _debouncedRedrawCts = new();
    private readonly HashSet<Guid> _activeTemporaryCollections = new();
    private bool _isDisposed;

    private readonly IDisposable _penumbraDispose;
    private readonly IDisposable _penumbraGameObjectResourcePathResolved;
    private readonly IDisposable _penumbraInit;
    private readonly IDisposable _penumbraModSettingChanged;
    private readonly IDisposable _penumbraObjectIsRedrawn;

    private readonly AddTemporaryMod _penumbraAddTemporaryMod;
    private readonly AssignTemporaryCollection _penumbraAssignTemporaryCollection;
    private readonly ConvertTextureFile _penumbraConvertTextureFile;
    private readonly CreateTemporaryCollection _penumbraCreateNamedTemporaryCollection;
    private readonly GetEnabledState _penumbraEnabled;
    private readonly GetPlayerMetaManipulations _penumbraGetMetaManipulations;
    private readonly RedrawObject _penumbraRedraw;
    private readonly DeleteTemporaryCollection _penumbraRemoveTemporaryCollection;
    private readonly RemoveTemporaryMod _penumbraRemoveTemporaryMod;
    private readonly GetModDirectory _penumbraResolveModDir;
    private readonly ResolvePlayerPathsAsync _penumbraResolvePaths;
    private readonly ResolvePaths _penumbraResolveCollectionPaths;
    private readonly GetGameObjectResourcePaths _penumbraResourcePaths;
    private readonly GetGameObjectResourceTrees _penumbraResourceTrees;
    private readonly GetCollectionForObject _penumbraCollectionForObject;
    private readonly GetAllModSettings _penumbraAllModSettings;
    private readonly GetModList _penumbraModList;
    private readonly OpenMainWindow _penumbraOpenMainWindow;

    public IpcCallerPenumbra(ILogger<IpcCallerPenumbra> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil,
        SpheneMediator spheneMediator, RedrawManager redrawManager) : base(logger, spheneMediator)
    {
        _pi = pi;
        _dalamudUtil = dalamudUtil;
        _spheneMediator = spheneMediator;
        _redrawManager = redrawManager;
        _penumbraInit = Initialized.Subscriber(pi, PenumbraInit);
        _penumbraDispose = Disposed.Subscriber(pi, PenumbraDispose);
        _penumbraResolveModDir = new GetModDirectory(pi);
        _penumbraRedraw = new RedrawObject(pi);
        _penumbraObjectIsRedrawn = GameObjectRedrawn.Subscriber(pi, RedrawEvent);
        _penumbraGetMetaManipulations = new GetPlayerMetaManipulations(pi);
        _penumbraAddTemporaryMod = new AddTemporaryMod(pi);
        _penumbraCreateNamedTemporaryCollection = new CreateTemporaryCollection(pi);
        _penumbraRemoveTemporaryCollection = new DeleteTemporaryCollection(pi);
        _penumbraRemoveTemporaryMod = new RemoveTemporaryMod(pi);
        _penumbraAssignTemporaryCollection = new AssignTemporaryCollection(pi);
        _penumbraResolvePaths = new ResolvePlayerPathsAsync(pi);
        _penumbraResolveCollectionPaths = new ResolvePaths(pi);
        _penumbraEnabled = new GetEnabledState(pi);
        _penumbraModSettingChanged = ModSettingChanged.Subscriber(pi, (change, arg1, arg, b) =>
        {
            if (change is not ModSettingChange.TemporaryMod and not ModSettingChange.TemporarySetting)
                _spheneMediator.Publish(new PenumbraModSettingChangedMessage());
        });
        _penumbraConvertTextureFile = new ConvertTextureFile(pi);
        _penumbraResourcePaths = new GetGameObjectResourcePaths(pi);
        _penumbraResourceTrees = new GetGameObjectResourceTrees(pi);
        _penumbraCollectionForObject = new GetCollectionForObject(pi);
        _penumbraAllModSettings = new GetAllModSettings(pi);
        _penumbraModList = new GetModList(pi);
        _penumbraOpenMainWindow = new OpenMainWindow(pi);

        _penumbraGameObjectResourcePathResolved = GameObjectResourcePathResolved.Subscriber(pi, ResourceLoaded);

        CheckAPI();
        if (APIAvailable)
        {
            _ = Task.Run(async () => await CleanupAllTemporaryCollectionsAsync(Logger).ConfigureAwait(false));
        }
        CheckModDirectory();

        Mediator.Subscribe<PenumbraRedrawCharacterMessage>(this, (msg) =>
        {
            _penumbraRedraw.Invoke(msg.Character.ObjectIndex, RedrawType.AfterGPose);
        });

        Mediator.Subscribe<DalamudLoginMessage>(this, (msg) => _shownPenumbraUnavailable = false);

        Mediator.Subscribe<DalamudLogoutMessage>(this, (msg) =>
        {
            if (APIAvailable)
            {
                _ = Task.Run(async () => await CleanupAllTemporaryCollectionsAsync(Logger).ConfigureAwait(false));
            }
        });
    }

    public bool APIAvailable { get; private set; } = false;
    public string? ApiVersionDetail { get; private set; }

    public void CheckAPI()
    {
        bool penumbraAvailable = false;
        try
        {
            var penumbraVersion = (_pi.InstalledPlugins
                .FirstOrDefault(p => string.Equals(p.InternalName, "Penumbra", StringComparison.OrdinalIgnoreCase))
                ?.Version ?? new Version(0, 0, 0, 0));
            ApiVersionDetail = penumbraVersion.ToString();
            penumbraAvailable = penumbraVersion >= new Version(1, 2, 0, 22);
            try
            {
                penumbraAvailable &= _penumbraEnabled.Invoke();
            }
            catch
            {
                penumbraAvailable = false;
            }
            _shownPenumbraUnavailable = _shownPenumbraUnavailable && !penumbraAvailable;
            APIAvailable = penumbraAvailable;
        }
        catch
        {
            APIAvailable = penumbraAvailable;
        }
        finally
        {
            if (!penumbraAvailable && !_shownPenumbraUnavailable)
            {
                _shownPenumbraUnavailable = true;
                _spheneMediator.Publish(new NotificationMessage("Penumbra inactive",
                    "Your Penumbra installation is not active or out of date. Update Penumbra and/or the Enable Mods setting in Penumbra to continue to use Sphene. If you just updated Penumbra, ignore this message.",
                    NotificationType.Error, DiagnosticSource: "Penumbra"));
            }
        }
    }

    public void CheckModDirectory()
    {
        if (!APIAvailable)
        {
            ModDirectory = string.Empty;
        }
        else
        {
            ModDirectory = _penumbraResolveModDir!.Invoke().ToLowerInvariant();
        }
    }

    /// <summary>Opens Penumbra's main window on the settings tab so users can
    /// configure the mod directory during guided setup. Returns false when the
    /// API is unavailable or the call fails.</summary>
    public bool OpenSettingsWindow()
    {
        if (!APIAvailable)
        {
            return false;
        }

        try
        {
            return _penumbraOpenMainWindow.Invoke(TabType.Settings, string.Empty, string.Empty) == PenumbraApiEc.Success;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to open the Penumbra settings window through IPC");
            return false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        _isDisposed = true;
        base.Dispose(disposing);

        _redrawManager.Cancel();

        if (APIAvailable)
        {
            try
            {
                // Wait for cleanup with a short timeout - don't block indefinitely
                var cleanupTask = CleanupAllTemporaryCollectionsAsync(Logger);
                if (!cleanupTask.Wait(TimeSpan.FromSeconds(2)))
                {
                    Logger.LogDebug("CleanupAllTemporaryCollectionsAsync timed out during dispose");
                }
            }
            catch (TimeoutException ex)
            {
                Logger.LogDebug(ex, "Timeout cleaning up temporary collections during dispose");
            }
            catch (InvalidOperationException ex)
            {
                Logger.LogDebug(ex, "Invalid operation cleaning up temporary collections during dispose");
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed to clean up temporary collections during dispose");
            }
        }

        _penumbraModSettingChanged.Dispose();
        _penumbraGameObjectResourcePathResolved.Dispose();
        _penumbraDispose.Dispose();
        _penumbraInit.Dispose();
        _penumbraObjectIsRedrawn.Dispose();
    }

    public async Task<(bool Valid, bool Individual, Guid Id, string Name)> GetCollectionForObjectAsync(int objectIndex)
    {
        if (!APIAvailable) return (false, false, Guid.Empty, string.Empty);
        try
        {
            return await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                var result = _penumbraCollectionForObject.Invoke(objectIndex);
                return (result.ObjectValid, result.IndividualSet, result.EffectiveCollection.Id, result.EffectiveCollection.Name);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to query Penumbra collection for object");
            return (false, false, Guid.Empty, string.Empty);
        }
    }

    public async Task<(bool Valid, bool Individual, Guid Id, string Name)> GetCollectionForGameObjectAsync(GameObjectHandler gameObjectHandler)
    {
        if (!APIAvailable || gameObjectHandler.Address == nint.Zero) return (false, false, Guid.Empty, string.Empty);

        var objectIndex = await _dalamudUtil.RunOnFrameworkThread<int?>(() =>
        {
            var gameObject = _dalamudUtil.CreateGameObject(gameObjectHandler.Address);
            if (!_dalamudUtil.IsObjectPresent(gameObject) || gameObject == null || gameObject.Address != gameObjectHandler.Address)
            {
                return null;
            }

            return gameObject.ObjectIndex;
        }).ConfigureAwait(false);
        if (!objectIndex.HasValue) return (false, false, Guid.Empty, string.Empty);

        return await GetCollectionForObjectAsync(objectIndex.Value).ConfigureAwait(false);
    }

    public async Task<Penumbra.Api.ResourceTreeDto?> GetResourceTreeAsync(int objectIndex)
    {
        if (!APIAvailable || objectIndex < 0 || objectIndex > ushort.MaxValue) return null;
        try
        {
            return await _dalamudUtil.RunOnFrameworkThread(() =>
                _penumbraResourceTrees.Invoke(true, (ushort)objectIndex).FirstOrDefault()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to query Penumbra resource tree");
            return null;
        }
    }

    public async Task<Dictionary<string, string>> GetModListAsync()
    {
        if (!APIAvailable) return [];
        try
        {
            return await _dalamudUtil.RunOnFrameworkThread(() => _penumbraModList.Invoke()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to query Penumbra mod list");
            return [];
        }
    }

    public async Task<Dictionary<string, (bool Enabled, int Priority, Dictionary<string, List<string>> Options, bool Inherited, bool Temporary)>> GetAllModSettingsAsync(Guid collectionId)
    {
        if (!APIAvailable || collectionId == Guid.Empty) return [];
        try
        {
            return await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                var (ec, settings) = _penumbraAllModSettings.Invoke(collectionId);
                return ec != PenumbraApiEc.Success || settings == null
                    ? []
                    : settings;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to query Penumbra collection mod settings");
            return [];
        }
    }

    public async Task AssignTemporaryCollectionAsync(ILogger logger, Guid collName, int idx)
    {
        if (!APIAvailable) return;

        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            var retAssign = _penumbraAssignTemporaryCollection.Invoke(collName, idx, forceAssignment: true);
            if (retAssign is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
                logger.LogWarning("Assigning Temp Collection {collName} to index {idx} failed: {ret}", collName, idx, retAssign);
            return collName;
        }).ConfigureAwait(false);
    }

    public async Task ConvertTextureFiles(ILogger logger, Dictionary<string, string[]> textures, IProgress<(string, int)> progress, CancellationToken token)
    {
        if (!APIAvailable) return;

        _spheneMediator.Publish(new HaltScanMessage(nameof(ConvertTextureFiles)));
        int currentTexture = 0;
        foreach (var texture in textures)
        {
            if (token.IsCancellationRequested) break;

            progress.Report((texture.Key, ++currentTexture));

            logger.LogInformation("Converting Texture {path} to {type}", texture.Key, TextureType.Bc7Tex);
            var convertTask = _penumbraConvertTextureFile.Invoke(texture.Key, texture.Key, TextureType.Bc7Tex, mipMaps: true);
            await convertTask.ConfigureAwait(false);
            if (convertTask.IsCompletedSuccessfully && texture.Value.Any())
            {
                foreach (var duplicatedTexture in texture.Value)
                {
                    logger.LogInformation("Migrating duplicate {dup}", duplicatedTexture);
                    try
                    {
                        File.Copy(texture.Key, duplicatedTexture, overwrite: true);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Failed to copy duplicate {dup}", duplicatedTexture);
                        _spheneMediator.Publish(new DebugLogEventMessage(LogLevel.Error, "IPC",
                            "Penumbra texture duplicate copy failed",
                            Details: ex.ToString()));
                    }
                }
            }
        }
        _spheneMediator.Publish(new ResumeScanMessage(nameof(ConvertTextureFiles)));

        await RedrawPlayerAsync().ConfigureAwait(false);
    }

    private void ScheduleDebouncedRedraw(int delayMs = 600)
    {
        try { _debouncedRedrawCts.Cancel(); } catch (Exception ex) { Logger.LogDebug(ex, "Failed to cancel debounced redraw CTS"); }
        try { _debouncedRedrawCts.Dispose(); } catch (Exception ex) { Logger.LogDebug(ex, "Failed to dispose debounced redraw CTS"); }
        _debouncedRedrawCts = new CancellationTokenSource();
        var token = _debouncedRedrawCts.Token;

        _ = Task.Run(async () =>
        {
            try { await Task.Delay(delayMs, token).ConfigureAwait(false); }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Debounced redraw delay failed or cancelled");
                _spheneMediator.Publish(new DebugLogEventMessage(LogLevel.Debug, "IPC",
                    "Penumbra debounced redraw delay failed/cancelled",
                    Details: ex.ToString()));
                return;
            }
            if (token.IsCancellationRequested) return;

            try
            {
                await _dalamudUtil.RunOnFrameworkThread(async () =>
                {
                    var gameObject = await _dalamudUtil.CreateGameObjectAsync(await _dalamudUtil.GetPlayerPointerAsync().ConfigureAwait(false)).ConfigureAwait(false);
                    _penumbraRedraw.Invoke(gameObject!.ObjectIndex, setting: RedrawType.Redraw);
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Debounced redraw failed");
                _spheneMediator.Publish(new DebugLogEventMessage(LogLevel.Warning, "IPC",
                    "Penumbra debounced redraw failed",
                    Details: ex.ToString()));
            }
        }, token);
    }

    public async Task<Guid> CreateTemporaryCollectionAsync(ILogger logger, string uid, string? collectionPurpose = null)
    {
        if (!APIAvailable || _isDisposed) return Guid.Empty;

        return await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            var collName = "Sphene_" + uid + (string.IsNullOrEmpty(collectionPurpose) ? string.Empty : "_" + collectionPurpose);
            _penumbraCreateNamedTemporaryCollection.Invoke("Sphene", collName, out var actualCollId);
            logger.LogTrace("Creating Temp Collection {collName}, GUID: {collId}", collName, actualCollId);
            if (actualCollId != Guid.Empty)
            {
                lock (_activeTemporaryCollections)
                {
                    _activeTemporaryCollections.Add(actualCollId);
                }
            }
            return actualCollId;

        }).ConfigureAwait(false);
    }

    public async Task<Dictionary<string, HashSet<string>>?> GetCharacterData(ILogger logger, GameObjectHandler handler)
    {
        if (!APIAvailable) return null;

        return await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            var idx = handler.GetGameObject()?.ObjectIndex;
            if (idx == null) return null;
            return _penumbraResourcePaths.Invoke(idx.Value)[0];
        }).ConfigureAwait(false);
    }

    public string GetMetaManipulations()
    {
        if (!APIAvailable) return string.Empty;
        return _penumbraGetMetaManipulations.Invoke();
    }

    public async Task RedrawAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, CancellationToken token, bool forceRedrawIfDisabled = false)
    {
        if (!APIAvailable || _dalamudUtil.IsZoning) return;
        // The wait must stay outside the try: when it is cancelled the semaphore was never
        // acquired, and releasing in the finally would corrupt the count for every later caller.
        await _redrawManager.RedrawSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _redrawManager.PenumbraRedrawInternalAsync(logger, handler, applicationId, (chara) =>
            {
                logger.LogDebug("[{appid}] Calling on IPC: PenumbraRedraw", applicationId);
                _penumbraRedraw!.Invoke(chara.ObjectIndex, setting: RedrawType.Redraw);

            }, token).ConfigureAwait(false);
        }
        finally
        {
            _redrawManager.RedrawSemaphore.Release();
        }
    }

    public async Task RemoveTemporaryCollectionAsync(ILogger logger, Guid applicationId, Guid collId)
    {
        if (!APIAvailable) return;
        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            logger.LogTrace("[{applicationId}] Removing temp collection for {collId}", applicationId, collId);
            var ret2 = _penumbraRemoveTemporaryCollection.Invoke(collId);
            logger.LogTrace("[{applicationId}] RemoveTemporaryCollection: {ret2}", applicationId, ret2);
            lock (_activeTemporaryCollections)
            {
                _activeTemporaryCollections.Remove(collId);
            }
        }).ConfigureAwait(false);
    }

    public async Task CleanupAllTemporaryCollectionsAsync(ILogger logger)
    {
        if (!APIAvailable) return;
        Guid[] collectionsToRemove;
        lock (_activeTemporaryCollections)
        {
            collectionsToRemove = _activeTemporaryCollections.ToArray();
            _activeTemporaryCollections.Clear();
        }

        foreach (var collId in collectionsToRemove)
        {
            try
            {
                logger.LogDebug("Cleaning up orphaned temporary collection {collId}", collId);
                await _dalamudUtil.RunOnFrameworkThread(() =>
                {
                    _penumbraRemoveTemporaryCollection.Invoke(collId);
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to remove orphaned temporary collection {collId}", collId);
            }
        }
    }

    public async Task<(string[] forward, string[][] reverse)> ResolveCollectionPathsAsync(Guid collectionId, string[] forward, string[] reverse)
    {
        if (!APIAvailable || collectionId == Guid.Empty)
        {
            return (forward, reverse.Select(p => new[] { p }).ToArray());
        }

        try
        {
            return await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                var result = _penumbraResolveCollectionPaths.Invoke(collectionId, forward, reverse, out var resolvedForward, out var resolvedReverse);
                if (result != PenumbraApiEc.Success)
                {
                    Logger.LogDebug("Collection path resolution failed for {collection}: {result}", collectionId, result);
                    return (forward, reverse.Select(p => new[] { p }).ToArray());
                }

                return (resolvedForward, resolvedReverse);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Collection path resolution failed for {collection}", collectionId);
            return (forward, reverse.Select(p => new[] { p }).ToArray());
        }
    }

    public async Task<(string[] forward, string[][] reverse)> ResolvePathsAsync(string[] forward, string[] reverse)
    {
        return await _penumbraResolvePaths.Invoke(forward, reverse).ConfigureAwait(false);
    }

    public Task RedrawPlayerAsync(int delayMs = 600, bool forceRedrawIfDisabled = false)
    {
        if (!APIAvailable || _dalamudUtil.IsZoning) return Task.CompletedTask;

        ScheduleDebouncedRedraw(delayMs);
        return Task.CompletedTask;
    }

    public async Task SetManipulationDataAsync(ILogger logger, Guid applicationId, Guid collId, string manipulationData)
    {
        if (!APIAvailable) return;

        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            logger.LogTrace("[{applicationId}] Manip: {data}", applicationId, manipulationData);
            var retAdd = _penumbraAddTemporaryMod.Invoke("SpheneChara_Meta", collId, [], manipulationData, 0);
            logger.LogTrace("[{applicationId}] Setting temp meta mod for {collId}, Success: {ret}", applicationId, collId, retAdd);
        }).ConfigureAwait(false);
    }

    public async Task SetTemporaryModsAsync(ILogger logger, Guid applicationId, Guid collId, Dictionary<string, string> modPaths, string tag = "SpheneChara_Files")
    {
        if (!APIAvailable) return;

        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            foreach (var mod in modPaths)
            {
                logger.LogTrace("[{applicationId}] Change: {from} => {to}", applicationId, mod.Key, mod.Value);
            }
            var retAdd = _penumbraAddTemporaryMod.Invoke(tag, collId, modPaths, string.Empty, 0);
            logger.LogTrace("[{applicationId}] Setting temp files mod {tag} for {collId}, Success: {ret}", applicationId, tag, collId, retAdd);
        }).ConfigureAwait(false);
    }

    public async Task<PenumbraApiEc> RemoveTemporaryModAsync(ILogger logger, Guid collectionId, string tag, int priority = 0)
    {
        if (!APIAvailable) return PenumbraApiEc.UnknownError;

        return await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            var result = _penumbraRemoveTemporaryMod.Invoke(tag, collectionId, priority);
            logger.LogTrace("Removing temp mod {tag} for {collId}, Success: {ret}", tag, collectionId, result);
            return result;
        }).ConfigureAwait(false);
    }

    private void RedrawEvent(IntPtr objectAddress, int objectTableIndex)
    {
        var wasRequested = _redrawManager.TryConsumeRequestedRedraw(objectAddress);
        _redrawManager.NotifyGameObjectRedrawn(objectAddress, objectTableIndex);
        if (!wasRequested)
        {
            _spheneMediator.PublishIfSubscribers(new PenumbraRedrawMessage(objectAddress, objectTableIndex, WasRequested: false));
        }
    }

    private void ResourceLoaded(IntPtr ptr, string arg1, string arg2)
    {
        if (_isDisposed) return;
        if (ptr == IntPtr.Zero) return;

        // Always publish SCD files to allow minion sound overrides to hook in even if currently unmodded (Default collection)
        if (arg1.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)
            || string.Compare(arg1, arg2, ignoreCase: true, System.Globalization.CultureInfo.InvariantCulture) != 0)
        {
            _spheneMediator.PublishIfSubscribers(new PenumbraResourceLoadMessage(ptr, arg1, arg2));
        }
    }

    private void PenumbraDispose()
    {
        _redrawManager.Cancel();
        _spheneMediator.Publish(new PenumbraDisposedMessage());
    }

    private void PenumbraInit()
    {
        APIAvailable = true;
        ModDirectory = _penumbraResolveModDir.Invoke();
        _ = Task.Run(async () => await CleanupAllTemporaryCollectionsAsync(Logger).ConfigureAwait(false));
        _spheneMediator.Publish(new PenumbraInitializedMessage());
        _penumbraRedraw!.Invoke(0, setting: RedrawType.Redraw);
    }
}
