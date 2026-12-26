using Sphene.API.Data.Enum;
using Sphene.SpheneConfiguration;
using Sphene.SpheneConfiguration.Configurations;
using Sphene.PlayerData.Data;
using Sphene.PlayerData.Handlers;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Sphene.FileCache;

public sealed class TransientResourceManager : DisposableMediatorSubscriberBase
{
    private readonly System.Threading.Lock _cacheAdditionLock = new();
    private readonly HashSet<string> _cachedHandledPaths = new(StringComparer.Ordinal);
    private readonly TransientConfigService _configurationService;
    private readonly SpheneConfigService _spheneConfiguration;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly StableResourceUnionStore _stableResourceUnion = new();
    private readonly ConcurrentDictionary<ObjectKind, string> _stableUnionContexts = new();
    private readonly ConcurrentDictionary<ObjectKind, ushort> _stableUnionMonsterModelIds = new();
    private readonly CompanionModelAttributionBuffer _companionModelAttribution = new();
    private readonly string[] _handledFileTypes = ["tmb", "pap", "avfx", "atex", "sklb", "eid", "phyb", "scd", "skp", "shpk"];
    private readonly string[] _handledRecordingFileTypes = ["tex", "mdl", "mtrl"];
    private readonly HashSet<GameObjectHandler> _playerRelatedPointers = [];
    private ConcurrentDictionary<IntPtr, ObjectKind> _cachedFrameAddresses = [];
    private ConcurrentDictionary<ObjectKind, HashSet<string>>? _semiTransientResources = null;
    private uint _lastClassJobId = uint.MaxValue;
    // Collects the burst of files an emote or appearance change loads before triggering
    // the data rebuild. Emote file bursts complete within fractions of a second (measured:
    // animation and sound load ~0.1s apart); late stragglers produce their own follow-up
    // change and the receiver-side retrigger debounce tolerates staged arrivals.
    private static readonly TimeSpan TransientSendDebounceDelay = TimeSpan.FromSeconds(2);

    public bool IsTransientRecording { get; private set; } = false;

    public TransientResourceManager(ILogger<TransientResourceManager> logger, TransientConfigService configurationService,
            SpheneConfigService spheneConfiguration, DalamudUtilService dalamudUtil, SpheneMediator mediator) : base(logger, mediator)
    {
        _configurationService = configurationService;
        _spheneConfiguration = spheneConfiguration;
        _dalamudUtil = dalamudUtil;

        Mediator.Subscribe<PenumbraResourceLoadMessage>(this, Manager_PenumbraResourceLoadEvent);
        Mediator.Subscribe<PenumbraModSettingChangedMessage>(this, (_) => Manager_PenumbraModSettingChanged());
        Mediator.Subscribe<PriorityFrameworkUpdateMessage>(this, (_) => DalamudUtil_FrameworkUpdate());
        Mediator.Subscribe<GameObjectHandlerCreatedMessage>(this, (msg) =>
        {
            if (!msg.OwnedObject) return;
            _playerRelatedPointers.Add(msg.GameObjectHandler);
        });
        Mediator.Subscribe<GameObjectHandlerDestroyedMessage>(this, (msg) =>
        {
            if (!msg.OwnedObject) return;
            _playerRelatedPointers.Remove(msg.GameObjectHandler);
        });
    }

    private TransientConfig.TransientPlayerConfig PlayerConfig
    {
        get
        {
            if (!_configurationService.Current.TransientConfigs.TryGetValue(PlayerPersistentDataKey, out var transientConfig))
            {
                _configurationService.Current.TransientConfigs[PlayerPersistentDataKey] = transientConfig = new();
            }

            return transientConfig;
        }
    }

    private string PlayerPersistentDataKey => _dalamudUtil.GetPlayerNameAsync().GetAwaiter().GetResult() + "_" + _dalamudUtil.GetHomeWorldIdAsync().GetAwaiter().GetResult();
    private ConcurrentDictionary<ObjectKind, HashSet<string>> SemiTransientResources
    {
        get
        {
            if (_semiTransientResources == null)
            {
                _semiTransientResources = new();
                PlayerConfig.JobSpecificCache.TryGetValue(_dalamudUtil.ClassJobId, out var jobSpecificData);
                _semiTransientResources[ObjectKind.Player] = PlayerConfig.GlobalPersistentCache.Concat(jobSpecificData ?? []).ToHashSet(StringComparer.Ordinal);
                PlayerConfig.JobSpecificPetCache.TryGetValue(_dalamudUtil.ClassJobId, out var petSpecificData);
                _semiTransientResources[ObjectKind.Pet] = [.. petSpecificData ?? []];
                _semiTransientResources[ObjectKind.MinionOrMount] = PlayerConfig.PersistentMinionMountCache.ToHashSet(StringComparer.Ordinal);
            }

            return _semiTransientResources;
        }
    }
    private ConcurrentDictionary<ObjectKind, HashSet<string>> TransientResources { get; } = new();

    public HashSet<string> GetSemiTransientResources(ObjectKind objectKind)
    {
        SemiTransientResources.TryGetValue(objectKind, out var result);

        return result ?? new HashSet<string>(StringComparer.Ordinal);
    }

    public HashSet<string> GetTransientResourcesSnapshot(ObjectKind objectKind)
    {
        if (TransientResources.TryGetValue(objectKind, out var result) && result != null)
            return new HashSet<string>(result, StringComparer.OrdinalIgnoreCase);
        return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public void PersistTransientResources(ObjectKind objectKind)
    {
        if (!SemiTransientResources.TryGetValue(objectKind, out HashSet<string>? semiTransientResources))
        {
            SemiTransientResources[objectKind] = semiTransientResources = new(StringComparer.Ordinal);
        }

        if (!TransientResources.TryGetValue(objectKind, out var resources))
        {
            return;
        }

        var transientResources = resources.ToList();
        List<string> newlyAddedGamePaths = resources.Except(semiTransientResources, StringComparer.Ordinal).ToList();
        Logger.LogDebug("Persisting {count} pending transient resources for {kind} (new={newCount}, alreadyPresent={presentCount}, semiTotalBefore={semiTotal})",
            transientResources.Count, objectKind, newlyAddedGamePaths.Count, transientResources.Count - newlyAddedGamePaths.Count, semiTransientResources.Count);
        foreach (var gamePath in transientResources)
        {
            semiTransientResources.Add(gamePath);
        }

        bool saveConfig = false;
        if (objectKind == ObjectKind.Player && newlyAddedGamePaths.Count != 0)
        {
            saveConfig = true;
            foreach (var item in newlyAddedGamePaths.Where(f => !string.IsNullOrEmpty(f)))
            {
                PlayerConfig.AddOrElevate(_dalamudUtil.ClassJobId, item);
            }
        }
        else if (objectKind == ObjectKind.Pet && newlyAddedGamePaths.Count != 0)
        {
            saveConfig = true;

            if (!PlayerConfig.JobSpecificPetCache.TryGetValue(_dalamudUtil.ClassJobId, out var petPerma))
            {
                PlayerConfig.JobSpecificPetCache[_dalamudUtil.ClassJobId] = petPerma = [];
            }

            foreach (var item in newlyAddedGamePaths.Where(f => !string.IsNullOrEmpty(f)))
            {
                petPerma.Add(item);
            }
        }
        else if (objectKind == ObjectKind.MinionOrMount && newlyAddedGamePaths.Count != 0)
        {
            foreach (var item in newlyAddedGamePaths.Where(f => !string.IsNullOrEmpty(f)))
            {
                if (!PlayerConfig.PersistentMinionMountCache.Contains(item, StringComparer.Ordinal))
                {
                    PlayerConfig.PersistentMinionMountCache.Add(item);
                    saveConfig = true;
                }
            }
        }

        if (saveConfig)
        {
            Logger.LogTrace("Saving transient.json from {method}", nameof(PersistTransientResources));
            _configurationService.Save();
        }

        TransientResources[objectKind].Clear();
    }

    internal void SetStableUnionContext(ObjectKind objectKind, string contextKey, ushort expectedMonsterModelId = 0)
    {
        if (string.IsNullOrWhiteSpace(contextKey)) return;
        _stableUnionContexts.TryGetValue(objectKind, out var previousContextKey);
        _stableUnionContexts[objectKind] = contextKey;
        if (objectKind == ObjectKind.Player
            && !string.IsNullOrWhiteSpace(previousContextKey)
            && !string.Equals(previousContextKey, contextKey, StringComparison.Ordinal))
        {
            var seeded = _stableResourceUnion.CopyMatchingEntries(previousContextKey, contextKey, PlaybackResourcePaths.IsPlaybackLazyType, DateTime.UtcNow);
            if (seeded > 0)
            {
                Logger.LogDebug("Seeded {count} portable playback resources into new stable union context for {kind}", seeded, objectKind);
            }
        }

        if (objectKind == ObjectKind.MinionOrMount && expectedMonsterModelId != 0)
        {
            _stableUnionMonsterModelIds[objectKind] = expectedMonsterModelId;
        }
        else
        {
            _stableUnionMonsterModelIds.TryRemove(objectKind, out _);
        }
    }

    internal StableResourceUnionMergeResult MergeStableUnion(ObjectKind objectKind, string contextKey, IEnumerable<FileReplacement> activeReplacements)
    {
        var cacheFolder = _spheneConfiguration.Current.CacheFolder;
        var trustedReplacements = new List<FileReplacement>();
        var rejected = 0;
        foreach (var replacement in activeReplacements)
        {
            if (SenderResourceProvenance.IsCacheResolvedPath(replacement.ResolvedPath, cacheFolder))
            {
                rejected++;
                continue;
            }
            trustedReplacements.Add(replacement);
        }

        if (rejected > 0)
        {
            Logger.LogDebug("Rejected {count} cache-resolved sender replacements for {kind}", rejected, objectKind);
        }

        return _stableResourceUnion.MergeObserved(contextKey, trustedReplacements, DateTime.UtcNow);
    }

    internal IReadOnlyList<(string GamePath, string ResolvedPath)> GetStableUnionEntries(string contextKey)
    {
        return _stableResourceUnion.GetEntriesSnapshot(contextKey);
    }

    internal int ReconcileStableUnionResolutions(string contextKey, IReadOnlyDictionary<string, string> resolutionUpdates, IReadOnlyCollection<string> passThroughGamePaths)
    {
        return _stableResourceUnion.ReconcileResolutions(contextKey, resolutionUpdates, passThroughGamePaths, DateTime.UtcNow);
    }

    internal void ConfirmStableUnionModdedResolutions(string contextKey, IReadOnlyCollection<string> moddedGamePaths)
    {
        _stableResourceUnion.ConfirmModdedResolutions(contextKey, moddedGamePaths);
    }

    internal IReadOnlyList<(string GamePath, int Streak, int FlapResets)> GetStableUnionPassThroughDiagnostics(string contextKey)
    {
        return _stableResourceUnion.GetPassThroughDiagnostics(contextKey);
    }

    internal int ObserveStableUnionReplacements(string contextKey, IEnumerable<FileReplacement> replacements)
    {
        var cacheFolder = _spheneConfiguration.Current.CacheFolder;
        var observed = 0;
        foreach (var replacement in replacements)
        {
            if (!replacement.HasFileReplacement || SenderResourceProvenance.IsCacheResolvedPath(replacement.ResolvedPath, cacheFolder)) continue;
            foreach (var gamePath in replacement.GamePaths)
            {
                if (_stableResourceUnion.Observe(contextKey, gamePath, replacement.ResolvedPath, DateTime.UtcNow)) observed++;
            }
        }
        return observed;
    }

    public void RemoveTransientResource(ObjectKind objectKind, string path)
    {
        if (SemiTransientResources.TryGetValue(objectKind, out var resources))
        {
            resources.RemoveWhere(f => string.Equals(path, f, StringComparison.Ordinal));
            if (objectKind == ObjectKind.Player || objectKind == ObjectKind.MinionOrMount)
            {
                PlayerConfig.RemovePath(path, objectKind);
                Logger.LogTrace("Saving transient.json from {method}", nameof(RemoveTransientResource));
                _configurationService.Save();
            }
        }
    }

    internal bool AddTransientResource(ObjectKind objectKind, string item)
    {
        if (SemiTransientResources.TryGetValue(objectKind, out var semiTransient) && semiTransient != null && semiTransient.Contains(item))
            return false;

        if (!TransientResources.TryGetValue(objectKind, out HashSet<string>? transientResource))
        {
            transientResource = new HashSet<string>(StringComparer.Ordinal);
            TransientResources[objectKind] = transientResource;
        }

        return transientResource.Add(item.ToLowerInvariant());
    }

    // Static resolution only sees lazy resources while the game keeps them loaded. Capturing
    // them here makes a single observation permanent: once persisted as semi-transient, the
    // build resolves them through penumbra regardless of current load state, so unloaded
    // sounds/vfx keep flowing to the receivers.
    internal int CaptureLazyPathsAsTransient(ObjectKind objectKind, IEnumerable<string> gamePaths)
    {
        int captured = 0;
        foreach (var path in gamePaths)
        {
            if (!_handledFileTypes.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (AddTransientResource(objectKind, path))
                captured++;
        }
        if (captured > 0)
        {
            Logger.LogDebug("Captured {captured} lazy static paths as transient for {kind}", captured, objectKind);
        }
        return captured;
    }

    internal void ClearTransientPaths(ObjectKind objectKind, List<string> list)
    {
        // ignore all recording only datatypes
        int recordingOnlyRemoved = list.RemoveAll(entry => _handledRecordingFileTypes.Any(ext => entry.EndsWith(ext, StringComparison.OrdinalIgnoreCase)));
        if (recordingOnlyRemoved > 0)
        {
            Logger.LogTrace("Ignored {0} game paths when clearing transients", recordingOnlyRemoved);
        }

        // lazy datatypes (scd/avfx/atex/tmb/pap/...) must never be purged on static coverage:
        // their static resolution only exists while the game keeps the resource loaded. Entries
        // that resolve pass-through in the current object context can belong to another job,
        // appearance or minion type, so pass-through alone is not evidence of a removed mod.
        int lazyRemoved = list.RemoveAll(entry => _handledFileTypes.Any(ext => entry.EndsWith(ext, StringComparison.OrdinalIgnoreCase)));
        if (lazyRemoved > 0)
        {
            Logger.LogTrace("Protected {0} lazy game paths from static-coverage purge", lazyRemoved);
        }

        if (TransientResources.TryGetValue(objectKind, out var set))
        {
            foreach (var file in set.Where(p => list.Contains(p, StringComparer.OrdinalIgnoreCase)))
            {
                Logger.LogTrace("Removing From Transient: {file}", file);
            }

            int removed = set.RemoveWhere(p => list.Contains(p, StringComparer.OrdinalIgnoreCase));
            Logger.LogDebug("Removed {removed} previously existing transient paths", removed);
        }

        bool reloadSemiTransient = false;
        if (objectKind == ObjectKind.Player && SemiTransientResources.TryGetValue(objectKind, out var semiset))
        {
            foreach (var file in semiset.Where(p => list.Contains(p, StringComparer.OrdinalIgnoreCase)))
            {
                Logger.LogTrace("Removing From SemiTransient: {file}", file);
                PlayerConfig.RemovePath(file, objectKind);
            }

            int removed = semiset.RemoveWhere(p => list.Contains(p, StringComparer.OrdinalIgnoreCase));
            Logger.LogDebug("Removed {removed} previously existing semi transient paths", removed);
            if (removed > 0)
            {
                reloadSemiTransient = true;
                Logger.LogTrace("Saving transient.json from {method}", nameof(ClearTransientPaths));
                _configurationService.Save();
            }
        }

        if (reloadSemiTransient)
            _semiTransientResources = null;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        TransientResources.Clear();
        SemiTransientResources.Clear();
    }

    private void DalamudUtil_FrameworkUpdate()
    {
        _cachedFrameAddresses = new(_playerRelatedPointers.Where(k => k.Address != nint.Zero).ToDictionary(c => c.Address, c => c.ObjectKind));
        _cacheAdditionLock.Enter();
        try
        {
            _cachedHandledPaths.Clear();
        }
        finally
        {
            _cacheAdditionLock.Exit();
        }

        if (_lastClassJobId != _dalamudUtil.ClassJobId)
        {
            _lastClassJobId = _dalamudUtil.ClassJobId;
            if (SemiTransientResources.TryGetValue(ObjectKind.Pet, out HashSet<string>? value))
            {
                value?.Clear();
            }

            // reload config for current new classjob
            PlayerConfig.JobSpecificCache.TryGetValue(_dalamudUtil.ClassJobId, out var jobSpecificData);
            SemiTransientResources[ObjectKind.Player] = PlayerConfig.GlobalPersistentCache.Concat(jobSpecificData ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            PlayerConfig.JobSpecificPetCache.TryGetValue(_dalamudUtil.ClassJobId, out var petSpecificData);
            SemiTransientResources[ObjectKind.Pet] = [.. petSpecificData ?? []];
        }

        foreach (var kind in Enum.GetValues(typeof(ObjectKind)))
        {
            if (_cachedFrameAddresses.Any(k => k.Value == (ObjectKind)kind))
                continue;

            // promote before wiping: lazily loaded files (vfx/sound) are rarely re-detected because
            // the game caches loaded resources, so losing the detection here means losing them for
            // the rest of the session even though nothing about the mod actually changed.
            if (TransientResources.TryGetValue((ObjectKind)kind, out var pending) && pending.Count > 0)
            {
                Logger.LogDebug("Persisting {count} transient resources for {kind} before absence wipe", pending.Count, kind.ToString());
                PersistTransientResources((ObjectKind)kind);
            }

            if (TransientResources.Remove((ObjectKind)kind, out _))
            {
                Logger.LogDebug("Object not present anymore: {kind}", kind.ToString());
            }
            _stableUnionContexts.TryRemove((ObjectKind)kind, out _);
            _stableUnionMonsterModelIds.TryRemove((ObjectKind)kind, out _);
        }

        RefreshCompanionModelAttribution();
    }

    // the stable union's expected companion model is only re-established during data builds,
    // which lag a type switch by seconds while the new model's resources stream in immediately.
    // reading the type identity here keeps the attribution expectation within a frame of the
    // truth, and re-evaluates deferred mismatches against it: matches enter the capture pipeline
    // late instead of never, non-matches expire as the genuinely foreign residue they are.
    // deferred releases skip the stable union observe on purpose: the union context is keyed by
    // type and may still belong to the previous type at this point, while the build-time observe
    // picks the same paths up from the transient capture with correct context attribution.
    private void RefreshCompanionModelAttribution()
    {
        if (!_cachedFrameAddresses.Any(kvp => kvp.Value == ObjectKind.MinionOrMount))
        {
            return;
        }

        // a failure here must never propagate into the framework update chain; the next tick retries.
        try
        {
            var playerPtr = _dalamudUtil.GetPlayerPtr();
            if (playerPtr != IntPtr.Zero)
            {
                var identity = _dalamudUtil.GetMinionMountTypeIdentity(playerPtr);
                _stableUnionMonsterModelIds.TryGetValue(ObjectKind.MinionOrMount, out var previous);
                if (identity is { ModelId: not 0 } typedIdentity && previous != typedIdentity.ModelId)
                {
                    _stableUnionMonsterModelIds[ObjectKind.MinionOrMount] = typedIdentity.ModelId;
                    Logger.LogDebug("Companion model expectation refreshed: {previous} -> {model} (type {typeId}, mount={isMount}, deferred={deferred})",
                        previous, typedIdentity.ModelId, typedIdentity.TypeId, typedIdentity.IsMount, _companionModelAttribution.Count);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogTrace(ex, "Companion model identity refresh failed this frame");
        }

        if (_companionModelAttribution.Count == 0) return;
        _stableUnionMonsterModelIds.TryGetValue(ObjectKind.MinionOrMount, out var currentExpectation);
        var released = _companionModelAttribution.Reevaluate(currentExpectation, DateTime.UtcNow, out var expiredCount);
        var handledTypes = _handledRecordingFileTypes.Concat(_handledFileTypes).ToArray();
        foreach (var entry in released)
        {
            if (!handledTypes.Any(type => entry.GamePath.EndsWith(type, StringComparison.OrdinalIgnoreCase)))
                continue;
            Logger.LogDebug("Releasing deferred companion resource after model match: {gamePath} => {filePath}", entry.GamePath, entry.ResolvedPath);
            CaptureTransientObservation(ObjectKind.MinionOrMount, entry.GameObjectAddress, entry.GamePath, entry.ResolvedPath);
        }
        if (expiredCount > 0)
        {
            Logger.LogDebug("Expired {count} deferred companion resources as genuinely foreign", expiredCount);
        }
    }

    internal DateTime LastPenumbraModSettingChangeUtc { get; private set; } = DateTime.MinValue;

    private void Manager_PenumbraModSettingChanged()
    {
        LastPenumbraModSettingChangeUtc = DateTime.UtcNow;
        _ = Task.Run(() =>
        {
            Logger.LogDebug("Penumbra Mod Settings changed, verifying SemiTransientResources");
            foreach (var item in _playerRelatedPointers)
            {
                Mediator.Publish(new TransientResourceChangedMessage(item.Address));
            }
        });
    }

    public void RebuildSemiTransientResources()
    {
        _semiTransientResources = null;
        _stableResourceUnion.Clear();
    }

    private void Manager_PenumbraResourceLoadEvent(PenumbraResourceLoadMessage msg)
    {
        var gamePath = msg.GamePath.ToLowerInvariant();
        var gameObjectAddress = msg.GameObject;
        var filePath = msg.FilePath;

        // ignore files already processed this frame
        if (_cachedHandledPaths.Contains(gamePath)) return;

        _cacheAdditionLock.Enter();
        try
        {
            _cachedHandledPaths.Add(gamePath);
        }
        finally
        {
            _cacheAdditionLock.Exit();
        }

        // replace individual mtrl stuff
        if (filePath.StartsWith("|", StringComparison.OrdinalIgnoreCase))
        {
            filePath = filePath.Split("|")[2];
        }
        // replace filepath
        filePath = filePath.ToLowerInvariant().Replace("\\", "/", StringComparison.OrdinalIgnoreCase);

        // ignore files that are the same
        var replacedGamePath = gamePath.ToLowerInvariant().Replace("\\", "/", StringComparison.OrdinalIgnoreCase);
        if (string.Equals(filePath, replacedGamePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // ignore files not belonging to anything player related - resolved before the type
        // filter because the handled type set depends on the owning object kind.
        if (!_cachedFrameAddresses.TryGetValue(gameObjectAddress, out var objectKind))
        {
            _cacheAdditionLock.Enter();
            try
            {
                _cachedHandledPaths.Add(gamePath);
            }
            finally
            {
                _cacheAdditionLock.Exit();
            }
            return;
        }

        if (objectKind == ObjectKind.Player && SenderResourceProvenance.IsMonsterModelGamePath(replacedGamePath))
        {
            Logger.LogDebug("Ignoring monster-model resource in player provenance: {gamePath} => {filePath}", replacedGamePath, filePath);
            return;
        }

        // a mismatch against the expected model is not proof of foreign provenance: during a type
        // switch the stable identity lags behind the object while the new model's resources already
        // stream in, and lazy one-shot loads (avfx/scd) never re-request once dropped. deferring
        // re-evaluates them against the eagerly refreshed identity instead of deciding on stale data.
        if (objectKind == ObjectKind.MinionOrMount
            && _stableUnionMonsterModelIds.TryGetValue(objectKind, out var expectedMonsterModelId)
            && SenderResourceProvenance.IsForeignMonsterModelGamePath(replacedGamePath, expectedMonsterModelId))
        {
            if (_companionModelAttribution.Defer(replacedGamePath, filePath, gameObjectAddress, DateTime.UtcNow))
            {
                Logger.LogDebug("Deferring model-mismatched companion resource for expected model {expectedModel}: {gamePath} => {filePath}",
                    expectedMonsterModelId, replacedGamePath, filePath);
            }
            return;
        }

        if (CacheMonitor.AllowedFileExtensions.Any(ext => gamePath.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            && _stableUnionContexts.TryGetValue(objectKind, out var stableUnionContext)
            && !SenderResourceProvenance.IsCacheResolvedPath(filePath, _spheneConfiguration.Current.CacheFolder))
        {
            var observeResult = _stableResourceUnion.ObserveWithResult(stableUnionContext, replacedGamePath, filePath, DateTime.UtcNow);
            if (observeResult == StableResourceUnionStore.StableResourceObserveResultValue.Added)
            {
                Logger.LogDebug("Stable union observed {gamePath} for {kind} => {filePath}", replacedGamePath, objectKind, filePath);
            }
            else if (observeResult == StableResourceUnionStore.StableResourceObserveResultValue.ConflictingResolution)
            {
                Logger.LogDebug("Stable union resolution conflict on reloaded {gamePath} for {kind} => {filePath}; triggering reconciliation scan", replacedGamePath, objectKind, filePath);
                SendTransients(gameObjectAddress, objectKind);
            }
        }

        // recording types (tex/mdl/mtrl) are captured outside recordings only for companion
        // objects: their models stream in late and unload aggressively, so static enumeration
        // alone misses them in the exact window where a fresh summon needs them in the data,
        // and once captured they persist semi-transiently and future summons carry them from
        // the start. player equipment stays recording-only - static enumeration covers it
        // continuously and capturing it here would leak every worn item into the persistent cache.
        var captureRecordingTypes = IsTransientRecording || objectKind != ObjectKind.Player;
        var handledTypes = captureRecordingTypes ? _handledRecordingFileTypes.Concat(_handledFileTypes) : _handledFileTypes;
        if (!handledTypes.Any(type => gamePath.EndsWith(type, StringComparison.OrdinalIgnoreCase)))
        {
            _cacheAdditionLock.Enter();
            try
            {
                _cachedHandledPaths.Add(gamePath);
            }
            finally
            {
                _cacheAdditionLock.Exit();
            }
            return;
        }

        // ^ all of the code above is just to sanitize the data

        CaptureTransientObservation(objectKind, gameObjectAddress, replacedGamePath, filePath);
    }

    private void CaptureTransientObservation(ObjectKind objectKind, nint gameObjectAddress, string replacedGamePath, string filePath)
    {
        if (!TransientResources.TryGetValue(objectKind, out HashSet<string>? transientResources))
        {
            transientResources = new(StringComparer.OrdinalIgnoreCase);
            TransientResources[objectKind] = transientResources;
        }

        var owner = _playerRelatedPointers.FirstOrDefault(f => f.Address == gameObjectAddress);
        bool alreadyTransient = false;

        bool transientContains = transientResources.Contains(replacedGamePath);
        bool semiTransientContains = SemiTransientResources.SelectMany(k => k.Value).Any(f => string.Equals(f, replacedGamePath, StringComparison.OrdinalIgnoreCase));
        if (transientContains || semiTransientContains)
        {
            alreadyTransient = true;
        }
        else
        {
            if (!IsTransientRecording)
            {
                bool isAdded = transientResources.Add(replacedGamePath);
                if (isAdded)
                {
                    Logger.LogDebug("Adding {replacedGamePath} for {gameObject} ({filePath})", replacedGamePath, owner?.ToString() ?? gameObjectAddress.ToString("X"), filePath);
                    SendTransients(gameObjectAddress, objectKind);
                    Mediator.Publish(new TransientFilesDetectedMessage([filePath]));
                }
            }
        }

        if (owner != null && IsTransientRecording)
        {
            _recordedTransients.Add(new TransientRecord(owner, replacedGamePath, filePath, alreadyTransient) { AddTransient = !alreadyTransient });
        }
    }

    private void SendTransients(nint gameObject, ObjectKind objectKind)
    {
        _ = Task.Run(async () =>
        {
            _sendTransientCts?.Cancel();
            _sendTransientCts?.Dispose();
            _sendTransientCts = new();
            var token = _sendTransientCts.Token;
            await Task.Delay(TransientSendDebounceDelay, token).ConfigureAwait(false);
            foreach (var kvp in TransientResources)
            {
                if (TransientResources.TryGetValue(objectKind, out var values) && values.Any())
                {
                    Logger.LogTrace("Sending Transients for {kind}", objectKind);
                    Mediator.Publish(new TransientResourceChangedMessage(gameObject));
                }
            }
        });
    }

    public void StartRecording(CancellationToken token)
    {
        if (IsTransientRecording) return;
        _recordedTransients.Clear();
        IsTransientRecording = true;
        RecordTimeRemaining.Value = TimeSpan.FromSeconds(150);
        _ = Task.Run(async () =>
        {
            try
            {
                while (RecordTimeRemaining.Value > TimeSpan.Zero && !token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                    RecordTimeRemaining.Value = RecordTimeRemaining.Value.Subtract(TimeSpan.FromSeconds(1));
                }
            }
            finally
            {
                IsTransientRecording = false;
            }
        });
    }

    public async Task WaitForRecording(CancellationToken token)
    {
        while (IsTransientRecording)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
        }
    }

    internal void SaveRecording()
    {
        HashSet<nint> addedTransients = [];
        foreach (var item in _recordedTransients)
        {
            if (!item.AddTransient || item.AlreadyTransient) continue;
            if (!TransientResources.TryGetValue(item.Owner.ObjectKind, out var transient))
            {
                TransientResources[item.Owner.ObjectKind] = transient = [];
            }

            Logger.LogTrace("Adding recorded: {gamePath} => {filePath}", item.GamePath, item.FilePath);

            transient.Add(item.GamePath);
            addedTransients.Add(item.Owner.Address);
        }

        _recordedTransients.Clear();

        foreach (var item in addedTransients)
        {
            Mediator.Publish(new TransientResourceChangedMessage(item));
        }
    }

    private readonly HashSet<TransientRecord> _recordedTransients = [];
    public IReadOnlySet<TransientRecord> RecordedTransients => _recordedTransients;

    public ValueProgress<TimeSpan> RecordTimeRemaining { get; } = new();
    private CancellationTokenSource _sendTransientCts = new();

    public record TransientRecord(GameObjectHandler Owner, string GamePath, string FilePath, bool AlreadyTransient)
    {
        public bool AddTransient { get; set; }
    }
}
