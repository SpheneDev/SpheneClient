using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Sphene.API.Data.Enum;
using Sphene.FileCache;
using Sphene.Interop.Ipc;
using Sphene.SpheneConfiguration.Models;
using Sphene.PlayerData.Data;
using Sphene.PlayerData.Handlers;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.Utils;
using Microsoft.Extensions.Logging;
using CharacterData = Sphene.PlayerData.Data.CharacterData;

namespace Sphene.PlayerData.Factories;

public class PlayerDataFactory
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly FileCacheManager _fileCacheManager;
    private readonly IpcManager _ipcManager;
    private readonly ILogger<PlayerDataFactory> _logger;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly XivDataAnalyzer _modelAnalyzer;
    private readonly SpheneMediator _spheneMediator;
    private readonly TransientResourceManager _transientResourceManager;

    public PlayerDataFactory(ILogger<PlayerDataFactory> logger, DalamudUtilService dalamudUtil, IpcManager ipcManager,
        TransientResourceManager transientResourceManager, FileCacheManager fileReplacementFactory,
        PerformanceCollectorService performanceCollector, XivDataAnalyzer modelAnalyzer, SpheneMediator spheneMediator)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _ipcManager = ipcManager;
        _transientResourceManager = transientResourceManager;
        _fileCacheManager = fileReplacementFactory;
        _performanceCollector = performanceCollector;
        _modelAnalyzer = modelAnalyzer;
        _spheneMediator = spheneMediator;
        _logger.LogTrace("Creating {this}", nameof(PlayerDataFactory));
    }

    public async Task<CharacterDataFragment?> BuildCharacterData(GameObjectHandler playerRelatedObject, CancellationToken token)
    {
        if (!_ipcManager.Initialized)
        {
            throw new InvalidOperationException("Penumbra or Glamourer is not connected");
        }

        if (playerRelatedObject == null) return null;

        bool pointerIsZero = true;
        try
        {
            pointerIsZero = playerRelatedObject.Address == IntPtr.Zero;
            try
            {
                pointerIsZero = await CheckForNullDrawObject(playerRelatedObject.Address).ConfigureAwait(false);
            }
            catch
            {
                pointerIsZero = true;
                _logger.LogDebug("NullRef for {object}", playerRelatedObject);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not create data for {object}", playerRelatedObject);
        }

        if (pointerIsZero)
        {
            _logger.LogTrace("Pointer was zero for {objectKind}", playerRelatedObject.ObjectKind);
            return null;
        }

        try
        {
            return await _performanceCollector.LogPerformance(this, $"CreateCharacterData>{playerRelatedObject.ObjectKind}", async () =>
            {
                return await CreateCharacterData(playerRelatedObject, token).ConfigureAwait(false);
            }).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Cancelled creating Character data for {object}", playerRelatedObject);
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to create {object} data", playerRelatedObject);
        }

        return null;
    }

    private async Task<bool> CheckForNullDrawObject(IntPtr playerPointer)
    {
        return await _dalamudUtil.RunOnFrameworkThread(() => CheckForNullDrawObjectUnsafe(playerPointer)).ConfigureAwait(false);
    }

    private static unsafe bool CheckForNullDrawObjectUnsafe(IntPtr playerPointer)
    {
        return ((Character*)playerPointer)->GameObject.DrawObject == null;
    }

    private async Task<CharacterDataFragment> CreateCharacterData(GameObjectHandler playerRelatedObject, CancellationToken ct)
    {
        var objectKind = playerRelatedObject.ObjectKind;
        CharacterDataFragment fragment = objectKind == ObjectKind.Player ? new CharacterDataFragmentPlayer() : new();

        _logger.LogDebug("Building character data for {obj}", playerRelatedObject);

        // wait until chara is not drawing and present so nothing spontaneously explodes
        await _dalamudUtil.WaitWhileCharacterIsDrawing(_logger, playerRelatedObject, Guid.NewGuid(), 30000, ct: ct).ConfigureAwait(false);
        int totalWaitTime = 10000;
        while (!await _dalamudUtil.IsObjectPresentAsync(await _dalamudUtil.CreateGameObjectAsync(playerRelatedObject.Address).ConfigureAwait(false)).ConfigureAwait(false) && totalWaitTime > 0)
        {
            _logger.LogTrace("Character is null but it shouldn't be, waiting");
            await Task.Delay(50, ct).ConfigureAwait(false);
            totalWaitTime -= 50;
        }

        ct.ThrowIfCancellationRequested();

        ushort minionOrMountModelId = 0;
        if (objectKind == ObjectKind.MinionOrMount)
        {
            var ownerPointer = await _dalamudUtil.RunOnFrameworkThread(() => _dalamudUtil.GetPlayerPtr()).ConfigureAwait(false);
            var typeIdentity = await _dalamudUtil.GetMinionMountTypeIdentityAsync(ownerPointer).ConfigureAwait(false);
            if (typeIdentity.HasValue)
            {
                fragment.MinionOrMountIsMount = typeIdentity.Value.IsMount;
                fragment.MinionOrMountTypeId = typeIdentity.Value.TypeId;
                minionOrMountModelId = typeIdentity.Value.ModelId;
                _logger.LogDebug("MinionOrMount type identity: {type} {id} model={model}", typeIdentity.Value.IsMount ? "mount" : "minion", typeIdentity.Value.TypeId, minionOrMountModelId);
            }
            else
            {
                _logger.LogDebug("MinionOrMount type identity unresolved for this capture");
            }
        }

        Dictionary<string, List<ushort>>? boneIndices =
            objectKind != ObjectKind.Player
            ? null
            : await _dalamudUtil.RunOnFrameworkThread(() => _modelAnalyzer.GetSkeletonBoneIndices(playerRelatedObject)).ConfigureAwait(false);

        DateTime start = DateTime.UtcNow;

        // penumbra call, it's currently broken
        Dictionary<string, HashSet<string>>? resolvedPaths;

        resolvedPaths = (await _ipcManager.Penumbra.GetCharacterData(_logger, playerRelatedObject).ConfigureAwait(false));
        if (resolvedPaths == null) throw new InvalidOperationException("Penumbra returned null data");

        ct.ThrowIfCancellationRequested();

        var activeUnresolvedGamePaths = resolvedPaths
            .SelectMany(kvp => kvp.Value.Where(gamePath => string.Equals(gamePath, kvp.Key, StringComparison.OrdinalIgnoreCase)))
            .Where(gamePath => CacheMonitor.AllowedFileExtensions.Any(ext => gamePath.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            .Select(gamePath => gamePath.Replace('\\', '/').ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // Create initial FileReplacements from resolved paths
        fragment.FileReplacements =
                new HashSet<FileReplacement>(resolvedPaths.Select(c => new FileReplacement([.. c.Value], c.Key, isActive: true)), FileReplacementComparer.Instance)
                .Where(p => p.HasFileReplacement).ToHashSet();
        fragment.FileReplacements.RemoveWhere(c => c.GamePaths.Any(g => !CacheMonitor.AllowedFileExtensions.Any(e => g.EndsWith(e, StringComparison.OrdinalIgnoreCase))));
        var activeStaticReplacements = fragment.FileReplacements.ToList();
        var cacheResolvedStatic = activeStaticReplacements.RemoveAll(f => !f.IsFileSwap
            && SenderResourceProvenance.IsCacheResolvedPath(f.ResolvedPath, _fileCacheManager.CacheFolder));
        if (cacheResolvedStatic > 0)
        {
            _logger.LogDebug("Rejected {count} cache-resolved static sender replacements for {kind}", cacheResolvedStatic, objectKind);
        }

        var objectAwareReplacements = await ResolveObjectAwareReplacements(playerRelatedObject, activeUnresolvedGamePaths, ct).ConfigureAwait(false);
        if (objectAwareReplacements.Count > 0)
        {
            activeStaticReplacements.AddRange(objectAwareReplacements);
            _logger.LogDebug("Object-aware resolution upgraded {count} pass-through paths for {kind}", objectAwareReplacements.Count, objectKind);
        }

        var stableUnionContextKey = CreateStableUnionContextKey(objectKind, playerRelatedObject, fragment);
        _transientResourceManager.SetStableUnionContext(objectKind, stableUnionContextKey, minionOrMountModelId);

        ct.ThrowIfCancellationRequested();

        _logger.LogDebug("== Static Replacements ==");
        foreach (var replacement in fragment.FileReplacements.Where(i => i.HasFileReplacement).OrderBy(i => i.GamePaths.First(), StringComparer.OrdinalIgnoreCase))
        {
            _logger.LogDebug("=> {repl}", replacement);
            ct.ThrowIfCancellationRequested();
        }

        await _transientResourceManager.WaitForRecording(ct).ConfigureAwait(false);

        // if it's pet then it's summoner, if it's summoner we actually want to keep all filereplacements alive at all times
        // or we get into redraw city for every change and nothing works properly
        if (objectKind == ObjectKind.Pet)
        {
            foreach (var item in fragment.FileReplacements.Where(i => i.HasFileReplacement).SelectMany(p => p.GamePaths))
            {
                if (_transientResourceManager.AddTransientResource(objectKind, item))
                {
                    _logger.LogDebug("Marking static {item} for Pet as transient", item);
                }
            }

            _logger.LogTrace("Clearing {count} Static Replacements for Pet", fragment.FileReplacements.Count);
            fragment.FileReplacements.Clear();
        }

        ct.ThrowIfCancellationRequested();

        _logger.LogDebug("Handling transient update for {obj}", playerRelatedObject);

        // capture lazy paths (scd/avfx/atex/...) visible in static resolution into the
        // transient cache before anything else: static coverage of those types vanishes
        // when the game unloads the resource, but the persisted cache keeps them flowing
        var staticGamePaths = activeStaticReplacements.SelectMany(c => c.GamePaths).ToList();
        _transientResourceManager.CaptureLazyPathsAsTransient(objectKind, staticGamePaths);

        // remove all potentially gathered paths from the transient resource manager that are resolved through static resolving
        _transientResourceManager.ClearTransientPaths(objectKind, staticGamePaths);

        await ReconcileStableUnionWithLiveResolutions(playerRelatedObject, objectKind, stableUnionContextKey, staticGamePaths, ct).ConfigureAwait(false);

        var stableUnionMerge = _transientResourceManager.MergeStableUnion(objectKind, stableUnionContextKey, activeStaticReplacements);
        fragment.FileReplacements = new HashSet<FileReplacement>(stableUnionMerge.Replacements, FileReplacementComparer.Instance);
        _logger.LogDebug("Stable union for {kind}: key={key} active={active} union={union} new={newly} conflicts={conflicts}",
            objectKind, stableUnionContextKey, stableUnionMerge.ActiveReplacementCount, stableUnionMerge.UnionEntryCount,
            stableUnionMerge.NewlyObservedCount, stableUnionMerge.ResolutionConflictCount);

        // get all remaining paths and resolve them
        var transientPaths = ManageSemiTransientData(objectKind);
        if (objectKind == ObjectKind.MinionOrMount && minionOrMountModelId != 0)
        {
            var unfilteredCount = transientPaths.Count;
            transientPaths = transientPaths.Where(path => IsMinionPathCompatibleWithModel(path, minionOrMountModelId)).ToHashSet(StringComparer.Ordinal);
            if (unfilteredCount != transientPaths.Count)
            {
                _logger.LogDebug("Filtered {count} foreign-model minion/mount semi-transient paths for model {model}", unfilteredCount - transientPaths.Count, minionOrMountModelId);
            }
        }
        var resolvedTransientPaths = await GetFileReplacementsFromPathsForObject(playerRelatedObject, transientPaths).ConfigureAwait(false);

        var unionGamePathSet = new HashSet<string>(fragment.FileReplacements.SelectMany(c => c.GamePaths), StringComparer.OrdinalIgnoreCase);
        var acceptedTransientReplacements = new List<FileReplacement>();
        _logger.LogDebug("== Transient Replacements ==");
        foreach (var replacement in resolvedTransientPaths.Select(c => new FileReplacement([.. c.Value], c.Key, isActive: false)).OrderBy(f => f.ResolvedPath, StringComparer.Ordinal))
        {
            if (!replacement.HasFileReplacement) continue;
            // stable union entries already carry these game paths; the semi-transient copy exists
            // only for paths the scan has not attributed to this object context yet.
            if (replacement.GamePaths.Any(unionGamePathSet.Contains)) continue;
            _logger.LogDebug("=> {repl}", replacement);
            fragment.FileReplacements.Add(replacement);
            acceptedTransientReplacements.Add(replacement);
        }

        var stableTransientObservations = _transientResourceManager.ObserveStableUnionReplacements(stableUnionContextKey, acceptedTransientReplacements);
        if (stableTransientObservations > 0)
        {
            _logger.LogDebug("Added {count} semi-transient resolutions to stable union for {kind}", stableTransientObservations, objectKind);
        }

        ct.ThrowIfCancellationRequested();

        var cacheResolvedRemoved = fragment.FileReplacements.RemoveWhere(f => !f.IsFileSwap
            && SenderResourceProvenance.IsCacheResolvedPath(f.ResolvedPath, _fileCacheManager.CacheFolder));
        if (cacheResolvedRemoved > 0)
        {
            _logger.LogDebug("Rejected {count} cache-resolved outgoing sender replacements for {kind}", cacheResolvedRemoved, objectKind);
        }

        // make sure we only return data that actually has file replacements
        fragment.FileReplacements = new HashSet<FileReplacement>(fragment.FileReplacements.Where(v => v.HasFileReplacement).OrderBy(v => v.ResolvedPath, StringComparer.Ordinal), FileReplacementComparer.Instance);
        _logger.LogDebug("Outgoing replacement composition for {kind}: {composition}", objectKind, BuildReplacementPathComposition(fragment.FileReplacements));

        // gather up data from ipc
        Task<string> getHeelsOffset = _ipcManager.Heels.GetOffsetAsync();
        Task<string> getGlamourerData = _ipcManager.Glamourer.GetCharacterCustomizationAsync(playerRelatedObject.Address);
        Task<string?> getCustomizeData = _ipcManager.CustomizePlus.GetScaleAsync(playerRelatedObject.Address);
        Task<string> getHonorificTitle = _ipcManager.Honorific.GetTitle();
        Task<string> getBypassEmoteData = _ipcManager.BypassEmote.GetStateForCharacterAsync(playerRelatedObject.Address);
        fragment.GlamourerString = await getGlamourerData.ConfigureAwait(false);
        _logger.LogDebug("Glamourer is now: {data}", fragment.GlamourerString);
        var customizeScale = await getCustomizeData.ConfigureAwait(false);
        fragment.CustomizePlusScale = customizeScale ?? string.Empty;
        _logger.LogDebug("Customize is now: {data}", fragment.CustomizePlusScale);

        if (objectKind == ObjectKind.Player)
        {
            var playerFragment = (fragment as CharacterDataFragmentPlayer)!;
            playerFragment.ManipulationString = _ipcManager.Penumbra.GetMetaManipulations();

            playerFragment!.HonorificData = await getHonorificTitle.ConfigureAwait(false);
            _logger.LogDebug("Honorific is now: {data}", playerFragment!.HonorificData);

            playerFragment!.HeelsData = await getHeelsOffset.ConfigureAwait(false);
            _logger.LogDebug("Heels is now: {heels}", playerFragment!.HeelsData);

            playerFragment!.MoodlesData = await _ipcManager.Moodles.GetStatusAsync(playerRelatedObject.Address).ConfigureAwait(false) ?? string.Empty;
            _logger.LogDebug("Moodles is now: {moodles}", playerFragment!.MoodlesData);

            playerFragment!.PetNamesData = _ipcManager.PetNames.GetLocalNames();
            _logger.LogDebug("Pet Nicknames is now: {petnames}", playerFragment!.PetNamesData);

            playerFragment!.BypassEmoteData = await getBypassEmoteData.ConfigureAwait(false);
            _logger.LogDebug("BypassEmote is now: {bypassEmote}", playerFragment!.BypassEmoteData);
        }

        ct.ThrowIfCancellationRequested();

        var toCompute = fragment.FileReplacements.Where(f => !f.IsFileSwap).ToArray();
        _logger.LogDebug("Getting Hashes for {amount} Files", toCompute.Length);
        var computedPaths = await _fileCacheManager.GetFileCachesByPathsAsync(toCompute.Select(c => c.ResolvedPath).ToArray()).ConfigureAwait(false);
        foreach (var file in toCompute)
        {
            ct.ThrowIfCancellationRequested();
            file.Hash = computedPaths[file.ResolvedPath]?.Hash ?? string.Empty;
        }
        var removed = fragment.FileReplacements.RemoveWhere(f => !f.IsFileSwap && string.IsNullOrEmpty(f.Hash));
        if (removed > 0)
        {
            _logger.LogDebug("Removed {amount} of invalid files", removed);
        }

        ct.ThrowIfCancellationRequested();

        if (objectKind == ObjectKind.Player)
        {
            try
            {
                await VerifyPlayerAnimationBones(boneIndices, (fragment as CharacterDataFragmentPlayer)!, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException e)
            {
                throw new OperationCanceledException("Cancelled during player animation verification", e);
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Failed to verify player animations, continuing without further verification");
            }
        }

        _logger.LogDebug("Building character data for {obj} took {time}ms", objectKind, TimeSpan.FromTicks(DateTime.UtcNow.Ticks - start.Ticks).TotalMilliseconds);

        return fragment;
    }

    private async Task<List<FileReplacement>> ResolveObjectAwareReplacements(GameObjectHandler playerRelatedObject, IEnumerable<string> unresolvedGamePaths, CancellationToken ct)
    {
        var paths = unresolvedGamePaths.ToHashSet(StringComparer.Ordinal);
        var resolvedPaths = await GetFileReplacementsFromPathsForObject(playerRelatedObject, paths).ConfigureAwait(false);
        var result = new List<FileReplacement>();
        foreach (var resolved in resolvedPaths.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var hasModdedGamePath = resolved.Value.Any(gamePath => !string.Equals(gamePath, resolved.Key, StringComparison.OrdinalIgnoreCase));
            if (!hasModdedGamePath || SenderResourceProvenance.IsCacheResolvedPath(resolved.Key, _fileCacheManager.CacheFolder))
            {
                continue;
            }

            result.Add(new FileReplacement([.. resolved.Value], resolved.Key, isActive: true));
        }

        return result;
    }

    // Union memory replays observation-time resolutions, but mod option changes do not produce
    // load events for lazy resources (sounds stream only while playing) and penumbra's object
    // resource tree carries no unloaded entries - so neither static enumeration nor memory can
    // reflect a resolution change on their own. Re-resolving the remembered game paths against
    // the object's live collection closes the gap: changed resolutions update, pass-through
    // resolutions (mod removed) drop the entry so removals propagate instead of replaying
    // stale redirects forever. Statically covered paths are already fresh and skipped.
    private async Task ReconcileStableUnionWithLiveResolutions(GameObjectHandler playerRelatedObject, ObjectKind objectKind, string stableUnionContextKey, List<string> staticGamePaths, CancellationToken ct)
    {
        var unionEntries = _transientResourceManager.GetStableUnionEntries(stableUnionContextKey);
        if (unionEntries.Count == 0) return;

        var staticGamePathSet = new HashSet<string>(staticGamePaths, StringComparer.OrdinalIgnoreCase);
        var memoryOnlyGamePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in unionEntries)
        {
            if (!staticGamePathSet.Contains(entry.GamePath))
            {
                memoryOnlyGamePaths.Add(entry.GamePath);
            }
        }

        if (memoryOnlyGamePaths.Count == 0) return;
        if (memoryOnlyGamePaths.Count > 1024)
        {
            _logger.LogWarning("Skipping stable union reconciliation for {kind}: {count} memory-only paths exceed the safety bound", objectKind, memoryOnlyGamePaths.Count);
            return;
        }

        ct.ThrowIfCancellationRequested();
        var resolutionCollectionId = Guid.Empty;
        var resolutionCollectionName = string.Empty;
        var liveResolutions = await GetFileReplacementsFromPathsForObject(playerRelatedObject, memoryOnlyGamePaths,
            (id, name) => { resolutionCollectionId = id; resolutionCollectionName = name; }).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var resolutionByGamePath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in liveResolutions)
        {
            foreach (var gamePath in kvp.Value)
            {
                resolutionByGamePath[gamePath] = kvp.Key;
            }
        }

        var cacheFolder = _fileCacheManager.CacheFolder;
        var resolutionUpdates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var passThroughGamePaths = new List<string>();
        var passThroughRemembered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var moddedConfirmedGamePaths = new List<string>();
        var missingResolution = 0;
        foreach (var entry in unionEntries)
        {
            if (!memoryOnlyGamePaths.Contains(entry.GamePath)) continue;
            if (!resolutionByGamePath.TryGetValue(entry.GamePath, out var liveResolvedPath) || liveResolvedPath.Length == 0)
            {
                missingResolution++;
                continue;
            }

            var normalizedLive = liveResolvedPath.Replace('\\', '/');
            if (string.Equals(normalizedLive, entry.GamePath, StringComparison.OrdinalIgnoreCase))
            {
                passThroughGamePaths.Add(entry.GamePath);
                passThroughRemembered[entry.GamePath] = entry.ResolvedPath;
                continue;
            }

            moddedConfirmedGamePaths.Add(entry.GamePath);
            if (SenderResourceProvenance.IsCacheResolvedPath(normalizedLive, cacheFolder)) continue;
            if (!string.Equals(normalizedLive, entry.ResolvedPath, StringComparison.OrdinalIgnoreCase))
            {
                resolutionUpdates[entry.GamePath] = normalizedLive;
            }
        }

        var reconciled = _transientResourceManager.ReconcileStableUnionResolutions(stableUnionContextKey, resolutionUpdates, passThroughGamePaths);
        _transientResourceManager.ConfirmStableUnionModdedResolutions(stableUnionContextKey, moddedConfirmedGamePaths);
        if (reconciled > 0 || missingResolution > 0)
        {
            _logger.LogDebug("Stable union live reconciliation for {kind}: key={key} memory={memory} updated={updated} passthrough={passThrough} missing={missing}",
                objectKind, stableUnionContextKey, memoryOnlyGamePaths.Count, resolutionUpdates.Count, passThroughGamePaths.Count, missingResolution);
        }

        LogPassThroughDiagnostics(objectKind, stableUnionContextKey, playerRelatedObject, passThroughGamePaths, passThroughRemembered, resolutionCollectionId, resolutionCollectionName);
    }

    // pass-through sightings are the flap investigation evidence: which path oscillates, how often
    // the streak broke (flap resets), what the union remembers, which collection answered the
    // resolution and whether a penumbra mod settings change correlates. a mod that only exists in
    // a different collection than the one answering here produces exactly this pattern, so the
    // collection identity is the decisive clue.
    private void LogPassThroughDiagnostics(ObjectKind objectKind, string stableUnionContextKey, GameObjectHandler playerRelatedObject,
        List<string> passThroughGamePaths, Dictionary<string, string> passThroughRemembered, Guid resolutionCollectionId, string resolutionCollectionName)
    {
        if (passThroughGamePaths.Count == 0) return;

        var diagnostics = _transientResourceManager.GetStableUnionPassThroughDiagnostics(stableUnionContextKey);
        var diagnosticsByPath = new Dictionary<string, (int Streak, int FlapResets)>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in diagnostics)
        {
            diagnosticsByPath[row.GamePath] = (row.Streak, row.FlapResets);
        }

        var modChangeUtc = _transientResourceManager.LastPenumbraModSettingChangeUtc;
        var secondsSinceModChange = modChangeUtc == DateTime.MinValue
            ? -1.0
            : (DateTime.UtcNow - modChangeUtc).TotalSeconds;

        foreach (var gamePath in passThroughGamePaths)
        {
            diagnosticsByPath.TryGetValue(gamePath, out var diag);
            passThroughRemembered.TryGetValue(gamePath, out var remembered);
            _logger.LogDebug("Stable union pass-through evidence for {kind}: path={path} streak={streak}/{threshold} flapResets={flaps} remembered={remembered} collection={collection}({collectionName}) object={object} secondsSinceModChange={sinceModChange:F1}",
                objectKind, gamePath, diag.Streak, 3, diag.FlapResets,
                remembered ?? "none", resolutionCollectionId, resolutionCollectionName,
                playerRelatedObject, secondsSinceModChange);
        }
    }

    private async Task<IReadOnlyDictionary<string, string[]>> GetFileReplacementsFromPathsForObject(GameObjectHandler playerRelatedObject, HashSet<string> forwardResolve, Action<Guid, string>? collectionCaptured = null)
    {
        var forwardPaths = forwardResolve.OrderBy(p => p, StringComparer.Ordinal).ToArray();
        if (forwardPaths.Length == 0)
        {
            return new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase).AsReadOnly();
        }

        var collection = await _ipcManager.Penumbra.GetCollectionForGameObjectAsync(playerRelatedObject).ConfigureAwait(false);
        if (!collection.Valid || collection.Id == Guid.Empty)
        {
            _logger.LogDebug("Object-aware path resolution unavailable for {obj}; no effective collection", playerRelatedObject);
            return new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase).AsReadOnly();
        }

        collectionCaptured?.Invoke(collection.Id, collection.Name ?? string.Empty);
        var (forward, _) = await _ipcManager.Penumbra.ResolveCollectionPathsAsync(collection.Id, forwardPaths, []).ConfigureAwait(false);
        Dictionary<string, List<string>> resolvedPaths = new(StringComparer.Ordinal);
        for (int i = 0; i < forwardPaths.Length; i++)
        {
            var filePath = forward[i].ToLowerInvariant();
            if (resolvedPaths.TryGetValue(filePath, out var list))
            {
                list.Add(forwardPaths[i].ToLowerInvariant());
            }
            else
            {
                resolvedPaths[filePath] = [forwardPaths[i].ToLowerInvariant()];
            }
        }

        return resolvedPaths.ToDictionary(k => k.Key, k => k.Value.ToArray(), StringComparer.OrdinalIgnoreCase).AsReadOnly();
    }

    private static bool IsMinionPathCompatibleWithModel(string gamePath, ushort modelId)
    {
        return !SenderResourceProvenance.IsForeignMonsterModelGamePath(gamePath, modelId);
    }

    private static string CreateStableUnionContextKey(ObjectKind objectKind, GameObjectHandler playerRelatedObject, CharacterDataFragment fragment)
    {
        if (objectKind == ObjectKind.MinionOrMount && fragment.MinionOrMountTypeId != 0)
        {
            return fragment.MinionOrMountIsMount
                ? "type:mount:" + fragment.MinionOrMountTypeId
                : "type:minion:" + fragment.MinionOrMountTypeId;
        }

        if (objectKind == ObjectKind.MinionOrMount)
        {
            return "minion:unknown:" + playerRelatedObject.Name + ":" + playerRelatedObject.GetVisualStateFingerprint();
        }

        return objectKind + ":visual:" + playerRelatedObject.GetVisualStateFingerprint();
    }

    private async Task VerifyPlayerAnimationBones(Dictionary<string, List<ushort>>? boneIndices, CharacterDataFragmentPlayer fragment, CancellationToken ct)
    {
        if (boneIndices == null) return;

        foreach (var kvp in boneIndices)
        {
            _logger.LogDebug("Found {skellyname} ({idx} bone indices) on player: {bones}", kvp.Key, kvp.Value.Any() ? kvp.Value.Max() : 0, string.Join(',', kvp.Value));
        }

        if (boneIndices.All(u => u.Value.Count == 0)) return;

        int noValidationFailed = 0;
        var failedAnimations = new List<(string path, int animationBones, int playerBones)>();
        int maxPlayerBones = boneIndices.SelectMany(b => b.Value).Max();
        
        foreach (var file in fragment.FileReplacements.Where(f => !f.IsFileSwap && f.GamePaths.First().EndsWith("pap", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            ct.ThrowIfCancellationRequested();

            var skeletonIndices = await _dalamudUtil.RunOnFrameworkThread(() => _modelAnalyzer.GetBoneIndicesFromPap(file.Hash)).ConfigureAwait(false);
            bool validationFailed = false;
            int maxAnimationBones = 0;
            
            if (skeletonIndices != null)
            {
                // 105 is the maximum vanilla skellington spoopy bone index
                if (skeletonIndices.All(k => k.Value.Max() <= 105))
                {
                    _logger.LogTrace("All indices of {path} are <= 105, ignoring", file.ResolvedPath);
                    continue;
                }

                _logger.LogDebug("Verifying bone indices for {path}, found {x} skeletons", file.ResolvedPath, skeletonIndices.Count);

                foreach (var boneCount in skeletonIndices.Select(k => k).ToList())
                {
                    maxAnimationBones = Math.Max(maxAnimationBones, boneCount.Value.Max());
                    if (boneCount.Value.Max() > maxPlayerBones)
                    {
                        _logger.LogWarning("Found more bone indices on the animation {path} skeleton {skl} (max indice {idx}) than on any player related skeleton (max indice {idx2})",
                            file.ResolvedPath, boneCount.Key, boneCount.Value.Max(), maxPlayerBones);
                        validationFailed = true;
                    }
                }
            }

            if (validationFailed)
            {
                noValidationFailed++;
                failedAnimations.Add((Path.GetFileName(file.ResolvedPath), maxAnimationBones, maxPlayerBones));
                _logger.LogDebug("Removing {file} from sent file replacements and transient data", file.ResolvedPath);
                fragment.FileReplacements.Remove(file);
                foreach (var gamePath in file.GamePaths)
                {
                    _transientResourceManager.RemoveTransientResource(ObjectKind.Player, gamePath);
                }
            }

        }

        if (noValidationFailed > 0)
        {
            var firstFailedAnimation = failedAnimations[0];
            string detailedMessage = $"Animation skeleton mismatch detected! The animation requires {firstFailedAnimation.animationBones} bones, " +
                $"but your current player skeleton only supports {firstFailedAnimation.playerBones} bones.\n\n" +
                $"This suggests an incorrect skeleton is loaded. Try the following:\n" +
                $"1. Open Penumbra\n" +
                $"2. Search the right skeleton and click on 'Self'\n" +
                $"3. Also, check for conflicts with other mods.\n" +
                $"(Check /xllog for more information)\n" +
                $"({noValidationFailed} animation{(noValidationFailed == 1 ? " was" : "s were")} affected and removed from sync data)";

            _spheneMediator.Publish(new NotificationMessage("Skeleton Bone Count Mismatch",
                detailedMessage,
                NotificationType.Warning, TimeSpan.FromSeconds(15), DiagnosticSource: "Character sync"));
        }
    }

    private HashSet<string> ManageSemiTransientData(ObjectKind objectKind)
    {
        _transientResourceManager.PersistTransientResources(objectKind);

        HashSet<string> pathsToResolve = new(StringComparer.Ordinal);
        var excludedMonsterPaths = 0;
        foreach (var path in _transientResourceManager.GetSemiTransientResources(objectKind).Where(path => !string.IsNullOrEmpty(path)))
        {
            if (objectKind == ObjectKind.Player && SenderResourceProvenance.IsMonsterModelGamePath(path))
            {
                excludedMonsterPaths++;
                continue;
            }
            pathsToResolve.Add(path);
        }

        if (excludedMonsterPaths > 0)
        {
            _logger.LogDebug("Excluded {count} monster-model paths from player semi-transient adoption", excludedMonsterPaths);
        }

        return pathsToResolve;
    }

    private static string BuildReplacementPathComposition(IReadOnlyCollection<FileReplacement> replacements)
    {
        var total = 0;
        var monster = 0;
        var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var monsterModels = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var replacement in replacements)
        {
            foreach (var gamePath in replacement.GamePaths)
            {
                total++;
                var segments = gamePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var group = segments.Length == 0
                    ? "unknown"
                    : segments.Length > 1 && string.Equals(segments[0], "chara", StringComparison.OrdinalIgnoreCase)
                        ? segments[0] + "/" + segments[1]
                        : segments[0];
                groups[group] = groups.TryGetValue(group, out var groupCount) ? groupCount + 1 : 1;
                if (!SenderResourceProvenance.TryGetMonsterModelId(gamePath, out var modelId)) continue;
                monster++;
                monsterModels[modelId] = monsterModels.TryGetValue(modelId, out var count) ? count + 1 : 1;
            }
        }

        var modelSummary = monsterModels.Count == 0
            ? "none"
            : string.Join(",", monsterModels.Select(kvp => "m" + kvp.Key + ":" + kvp.Value));
        var orderedGroups = groups.OrderByDescending(kvp => kvp.Value).ThenBy(kvp => kvp.Key, StringComparer.Ordinal).ToList();
        var shownGroups = orderedGroups.Take(10).Select(kvp => kvp.Key + ":" + kvp.Value).ToList();
        var hiddenPaths = orderedGroups.Skip(10).Sum(kvp => kvp.Value);
        if (hiddenPaths > 0)
        {
            shownGroups.Add("other:" + hiddenPaths);
        }
        return $"paths={total} monster={monster}[{modelSummary}] groups={string.Join(",", shownGroups)}";
    }


}
