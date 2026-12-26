using Sphene.API.Data;
using Sphene.FileCache;
using Sphene.Interop.Ipc;
using Sphene.PlayerData.Factories;
using Sphene.PlayerData.Pairs;
using Sphene.Services;
using Sphene.Services.Events;
using Sphene.Services.Mediator;
using Sphene.Services.ServerConfiguration;
using Sphene.SpheneConfiguration;
using Sphene.SpheneConfiguration.Configurations;
using Sphene.Utils;
using Sphene.WebAPI.Files;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading;
using ObjectKind = Sphene.API.Data.Enum.ObjectKind;
using System.Numerics;

namespace Sphene.PlayerData.Handlers;

public sealed class PairHandler : DisposableMediatorSubscriberBase
{
    private sealed record CombatData(Guid ApplicationId, CharacterData CharacterData, bool Forced);

    private const string SyncProgressTag = "[SyncProgress]";
    private const string CharacterLegacyShpkToken = "characterlegacy.shpk";
    private const string CompanionCollectionTempModTag = "SpheneChara_Companion_Files";
    private readonly DalamudUtilService _dalamudUtil;
    private readonly FileDownloadManager _downloadManager;
    private readonly FileCacheManager _fileDbManager;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly IpcManager _ipcManager;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly ServerConfigurationManager _serverConfigManager;
    private readonly SpheneConfigService _configService;
    private readonly PairCharacterCacheConfigService _pairCharacterCacheConfigService;
    private volatile bool _localVisibilityGateActive = false;
    private readonly PluginWarningNotificationService _pluginWarningNotificationManager;
    private CancellationTokenSource? _applicationCancellationTokenSource = new();
    private Guid _applicationId;
    private Task? _applicationTask;
    private Task? _applyPipelineTask;
    private CharacterData? _cachedData = null;
    private CharacterData? _lastKnownMinionData = null;
    private int _lastTempModWriteEntries;
    private bool _lastTempModWriteHadScd;
    private DateTime? _lastTempModWriteUtc;
    private string? _lastMinionWriteBlockReason;
    private DateTime? _lastMinionWriteBlockUtc;
    private DateTime? _lastMinionModFilesPassUtc;
    private bool _lastMinionModFilesPassHadData;
    private DateTime? _lastScdLoadUtc;
    private string? _lastScdLoadGamePath;
    private bool _lastScdLoadResolvedToMod;
    private bool _lastScdLoadWasPlayerAttributed;
    private readonly List<global::Sphene.Services.MinionSync.MinionScdLoadObservation> _recentScdLoads = new();
    // entries are distinct per (game path, object) since object identity decides whether a row is
    // valid convergence evidence - the shared vfx sound bank alone can occupy several rows when
    // multiple objects play effects, so the cap must leave room for the minion-attributed rows.
    private const int MaxTrackedScdLoadEntries = 12;
    private readonly System.Threading.Lock _recentScdLoadsLock = new();
    private readonly Dictionary<string, CharacterData> _minionDataByObservedName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CharacterData> _minionDataByTypeKey = new(StringComparer.Ordinal);
    private string? _lastObservedMinionTypeKey;
    private string? _lastLoggedTypeExactMinionSelection;
    private readonly ConcurrentDictionary<string, string> _lastKnownMinionFileOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _lastKnownMinionScdOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _lastLoadedCollectionPaths = new(StringComparer.OrdinalIgnoreCase);
    private Guid _lastLoadedCollectionPathsCollection = Guid.Empty;
    private readonly ConcurrentDictionary<string, string> _lastLoadedCompanionCollectionPaths = new(StringComparer.OrdinalIgnoreCase);
    private Guid _lastLoadedCompanionCollectionPathsCollection = Guid.Empty;
    private readonly ConcurrentDictionary<string, string> _lastLoadedMinionCollectionPaths = new(StringComparer.OrdinalIgnoreCase);
    private Guid _lastLoadedMinionCollectionPathsCollection = Guid.Empty;
    private string? _lastKnownMinionOverrideHash;
    private readonly PlayerObjectResourceTracker _playerObjectResourceTracker = new();
    private bool _deferMinionRedrawForGlamourer;
    private nint _pendingDeferredMinionRedrawAddress;
    private GameObjectHandler? _charaHandler;
    private readonly Dictionary<ObjectKind, Guid?> _customizeIds = [];
    private CombatData? _dataReceivedInDowntime;
    private CancellationTokenSource? _downloadCancellationTokenSource = new();
    private bool _forceApplyMods = false;
    private bool _isVisible;
    private Guid _penumbraCollection;
    private Guid _penumbraMinionCollection;
    private bool _redrawOnNextApplication = false;
    private bool _forceRedrawAfterCurrentApplication = false;
    private string? _inProgressPipelineDataHash;
    private readonly System.Threading.Lock _coalesceLock = new();
    private CharacterData? _pendingCoalescedData;
    private bool _pendingCoalescedForceApply;
    private bool _pendingCoalescedForceRedrawIfDisabled;
    private bool _pendingCoalescedForceRedrawApplication;
    private Guid _pendingCoalescedApplicationBase;
    private MinionReceiptContext? _pendingCoalescedReceiptContext;
    private string? _lastAppliedBypassEmoteData;
    private nint _lastAppliedBypassEmoteAddress = nint.Zero;
    private DateTime _lastAppliedBypassEmoteTime = DateTime.MinValue;
    private string? _lastSuccessfullyAppliedPenumbraHash;
    private string? _lastSuccessfullyAppliedGlamourerHash;
    private string? _lastSuccessfullyAppliedRestHash;
    private string? _lastSuccessfullyAppliedDataHash;
    private nint _lastSuccessfullyAppliedCharacterAddress = nint.Zero;
    private nint _lastBoundMinionAddress = nint.Zero;
    private nint _lastAppliedMinionAddress = nint.Zero;
    private nint _lastSuccessfullyAppliedMinionAddress = nint.Zero;
    private string _lastSuccessfullyAppliedMinionName = string.Empty;
    private string? _lastSuccessfullyAppliedMinionContentHash;
    private string _lastObservedMinionName = string.Empty;
    private nint _observedMinionObjectAddress = nint.Zero;
    private DateTime _observedMinionObjectSinceUtc = DateTime.MinValue;
    private readonly MinionTypeDataWaitState _minionTypeDataWait = new();
    private DateTime _minionPositionWatchStartUtc = DateTime.MinValue;
    private DateTime _lastMinionPositionWatchLogUtc = DateTime.MinValue;
    private Vector3? _lastMinionPositionWatchPosition;
    private string _minionPositionWatchName = string.Empty;
    private bool _minionReapplyInProgress = false;
    private int _persistentMinionCacheLoadStarted;
    private const int MaxPersistentMinionTypesPerPair = 24;
    private bool _initIdentMissingLogged = false;
    private readonly PairProximityReporter _proximityReporter = new();
    private bool _forceHonorificReapply = false;
    private bool _pendingPenumbraReapply = false;
    private DateTime _lastFrameworkUpdateError = DateTime.MinValue;
    private DateTime _lastMinionReapplyAttempt = DateTime.MinValue;
    private DateTime _lastMinionCollectionBindAttempt = DateTime.MinValue;
    private DateTime _lastPlayerCollectionBindAttempt = DateTime.MinValue;
    private DateTime _lastMinionScdOverrideAttempt = DateTime.MinValue;
    private DateTime _lastMinionTempModsApplyAttempt = DateTime.MinValue;
    private nint _lastMinionTempModsAddress = nint.Zero;
    private int _lastMinionTempModsHash;
    private Guid _lastMinionTempModsCollection = Guid.Empty;
    private DateTime _lastMinionRelevantContentWriteUtc = DateTime.MinValue;
    private int _minionValidationRedrawCount;
    private readonly SemaphoreSlim _minionTempModsApplyLock = new(1, 1);
    private readonly SemaphoreSlim _playerCollectionWriteLock = new(1, 1);
    private readonly ConcurrentDictionary<string, long> _minionLogThrottle = new(StringComparer.Ordinal);
    private const int MinionReapplyRetryDelayMs = 500;
    private const int MinionCollectionBindRetryDelayMs = 1500;
    private const int MinionTempModsCooldownMs = 2000;
    private const int MinionFastBindRetryDelayMs = 250;
    private nint _lastMinionFastBindAttemptAddress = nint.Zero;
    private DateTime _lastMinionFastBindAttemptUtc = DateTime.MinValue;
    private readonly ConcurrentDictionary<Guid, byte> _soundRepairCollections = new();
    private readonly ConcurrentDictionary<string, string> _soundRepairOverrides = new(StringComparer.OrdinalIgnoreCase);
    private int _soundRepairConsecutiveFailures;
    private DateTime _soundRepairLastFailureUtc = DateTime.MinValue;
    private const int SoundRepairFailureBackoffCount = 3;
    private static readonly TimeSpan SoundRepairFailureBackoffSpan = TimeSpan.FromMinutes(5);
    private Guid _lastStagedSoundRepairCollection = Guid.Empty;
    private int _lastStagedSoundRepairHash;
    private volatile bool _minionOverrideRemovalPendingRedraw;
    private DateTime _minionOverrideRemovalPendingRedrawSinceUtc = DateTime.MinValue;
    private volatile bool _minionConvergenceWriteInProgress;
    private DateTime _lastMinionConvergenceCheckUtc = DateTime.MinValue;
    private int _minionConvergenceRedrawCount;
    private readonly System.Collections.Generic.Queue<DateTime> _minionConvergenceRedrawWindow = new();
    private const int MinionConvergenceRedrawWindowMaxCount = 2;
    private static readonly TimeSpan MinionConvergenceRedrawWindowSpan = TimeSpan.FromMinutes(10);
    private nint _boneDeformerWatchObjectAddress;
    private DateTime _boneDeformerWatchSinceUtc = DateTime.MinValue;
    private DateTime _boneDeformerPositiveLoadUtc = DateTime.MinValue;
    private DateTime _boneDeformerVanillaLoadUtc = DateTime.MinValue;
    private DateTime _boneDeformerLastEvaluationUtc = DateTime.MinValue;
    private bool _boneDeformerCorrectiveRedrawUsed;
    private bool _boneDeformerWatchExhaustedLogged;
    private DateTime _boneDeformerLastCorrectiveRedrawUtc = DateTime.MinValue;
    private volatile bool _boneDeformerVerificationInProgress;
    private int _boneDeformerCorrectiveRedrawSessionCount;
    private const string BoneDeformerGamePath = "chara/xls/bonedeformer/human.pbd";

    private string SoundRepairTempModTag => "SpheneSound_" + Pair.UserData.UID;

    private bool ShouldDestroyTemporaryCollectionOnInvisible()
        => !Pair.IsDirectlyPaired || Pair.IsOneSidedPair;

    private bool ShouldLogMinionReapplyDebug(string key)
        // Per-key throttling: the reapply loop alternates between keys (waiting/skip), which
        // a single-memory throttle would re-arm on every iteration (observed: ~10 log pairs/sec).
        => ShouldLogMinionThrottled("reapply-debug:" + key, TimeSpan.FromSeconds(5));

    private void PublishMinionDebug(string message, string? details = null)
    {
        Mediator.Publish(new DebugLogEventMessage(LogLevel.Debug, "MINION", message, Uid: Pair.UserData.UID, Details: details));
    }

    private void PublishMinionScdDebug(string message, string? details = null)
    {
        Mediator.Publish(new DebugLogEventMessage(LogLevel.Debug, "MINION_SCD", message, Uid: Pair.UserData.UID, Details: details));
    }

    private bool ShouldLogMinionThrottled(string key, TimeSpan minInterval)
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        if (_minionLogThrottle.TryGetValue(key, out var lastTicks)
            && nowTicks - lastTicks < minInterval.Ticks)
        {
            return false;
        }

        _minionLogThrottle[key] = nowTicks;
        return true;
    }

    private void TryDestroyTemporaryCollectionOnInvisible(string reason)
    {
        if (!ShouldDestroyTemporaryCollectionOnInvisible())
            return;

        RemoveOwnedTemporaryCollections($"invisible:{reason}");
    }

    public PairHandler(ILogger<PairHandler> logger, Pair pair,
        GameObjectHandlerFactory gameObjectHandlerFactory,
        IpcManager ipcManager, FileDownloadManager transferManager,
        PluginWarningNotificationService pluginWarningNotificationManager,
        DalamudUtilService dalamudUtil, IHostApplicationLifetime lifetime,
        FileCacheManager fileDbManager, SpheneMediator mediator,
        PlayerPerformanceService playerPerformanceService,
        ServerConfigurationManager serverConfigManager,
        SpheneConfigService configService,
        VisibilityGateService visibilityGateService,
        PairCharacterCacheConfigService pairCharacterCacheConfigService) : base(logger, mediator)
    {
        Pair = pair;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _ipcManager = ipcManager;
        _downloadManager = transferManager;
        _pluginWarningNotificationManager = pluginWarningNotificationManager;
        _dalamudUtil = dalamudUtil;
        _lifetime = lifetime;
        _fileDbManager = fileDbManager;
        _playerPerformanceService = playerPerformanceService;
        _serverConfigManager = serverConfigManager;
        _configService = configService;
        _pairCharacterCacheConfigService = pairCharacterCacheConfigService;
        _localVisibilityGateActive = visibilityGateService.IsGateActive;
        // Initialize Penumbra collection asynchronously to avoid blocking constructor
        _ = Task.Run(async () => 
        {
            try
            {
                _penumbraCollection = await _ipcManager.Penumbra.CreateTemporaryCollectionAsync(logger, Pair.UserData.UID).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Failed to create Penumbra collection for {uid}", Pair.UserData.UID);
            }
        });

        Mediator.Subscribe<FrameworkUpdateMessage>(this, (_) => FrameworkUpdate());
        Mediator.Subscribe<PenumbraResourceLoadMessage>(this, msg => _ = OnPenumbraResourceLoadAsync(msg));
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, (_) =>
        {
            _localVisibilityGateActive = true;
            _downloadCancellationTokenSource?.CancelDispose();
            CancelApplicationTokenSource(true);
            _charaHandler?.Invalidate();
            _lastAppliedBypassEmoteAddress = nint.Zero;
            if (IsVisible)
            {
                IsVisible = false;
                Pair.ReportVisibility(false);
            }
            _proximityReporter.OnZoneSwitchStart();
        });
        Mediator.Subscribe<ZoneSwitchEndMessage>(this, (_) =>
        {
            _localVisibilityGateActive = false;
            // Ensure we will re-report proximity when encountering the player after zoning
            _proximityReporter.OnZoneSwitchEnd(DateTime.UtcNow);
            _forceHonorificReapply = true;
        });
        Mediator.Subscribe<CutsceneStartMessage>(this, (_) =>
        {
            _localVisibilityGateActive = true;
            _downloadCancellationTokenSource?.CancelDispose();
            CancelApplicationTokenSource(true);
            _charaHandler?.Invalidate();
            _lastAppliedBypassEmoteAddress = nint.Zero;
            if (IsVisible)
            {
                IsVisible = false;
                Pair.ReportVisibility(false);
            }
            _proximityReporter.Reset();
        });
        Mediator.Subscribe<CutsceneEndMessage>(this, (_) =>
        {
            _localVisibilityGateActive = false;
            if (IsVisible
                && _pendingPenumbraReapply
                && _cachedData != null
                && !_dalamudUtil.IsInCutscene
                && !_dalamudUtil.IsInGpose
                && _ipcManager.Penumbra.APIAvailable
                && _ipcManager.Glamourer.APIAvailable)
            {
                _pendingPenumbraReapply = false;
                ApplyCharacterData(Guid.NewGuid(), _cachedData, forceApplyCustomization: true);
            }
        });
        Mediator.Subscribe<GposeEndMessage>(this, (_) =>
        {
            if (IsVisible
                && _pendingPenumbraReapply
                && _cachedData != null
                && !_dalamudUtil.IsInCutscene
                && !_dalamudUtil.IsInGpose
                && _ipcManager.Penumbra.APIAvailable
                && _ipcManager.Glamourer.APIAvailable)
            {
                _pendingPenumbraReapply = false;
                ApplyCharacterData(Guid.NewGuid(), _cachedData, forceApplyCustomization: true);
            }
        });
        Mediator.Subscribe<PenumbraInitializedMessage>(this, msg =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    _penumbraCollection = await _ipcManager.Penumbra.CreateTemporaryCollectionAsync(logger, Pair.UserData.UID).ConfigureAwait(false);
                    _penumbraMinionCollection = Guid.Empty;
                    InvalidateLoadedCollectionPathStates();
                    if (!IsVisible && _charaHandler != null)
                    {
                        PlayerName = string.Empty;
                        _charaHandler.Dispose();
                        _charaHandler = null;
                    }
                    else if (IsVisible && _cachedData != null && _charaHandler != null && _charaHandler.Address != nint.Zero)
                    {
                        ApplyCharacterData(Guid.NewGuid(), _cachedData, forceApplyCustomization: true);
                        _pendingPenumbraReapply = false;
                    }
                    else if (_cachedData != null)
                    {
                        _pendingPenumbraReapply = true;
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Failed to recreate Penumbra collection for {uid}", Pair.UserData.UID);
                }
            });
        });
        Mediator.Subscribe<PenumbraDisposedMessage>(this, _ =>
        {
            _pendingPenumbraReapply = true;
            _penumbraCollection = Guid.Empty;
            _penumbraMinionCollection = Guid.Empty;
            InvalidateLoadedCollectionPathStates();
            _lastMinionTempModsCollection = Guid.Empty;
            _lastMinionTempModsAddress = nint.Zero;
            _lastMinionTempModsHash = 0;
            _soundRepairCollections.Clear();
            _lastStagedSoundRepairCollection = Guid.Empty;
            _lastStagedSoundRepairHash = 0;
        });
        Mediator.Subscribe<ClassJobChangedMessage>(this, (msg) =>
        {
            if (msg.GameObjectHandler == _charaHandler)
            {
                _redrawOnNextApplication = true;
            }
        });
        Mediator.Subscribe<CombatOrPerformanceEndMessage>(this, (msg) =>
        {
            if (IsVisible && _dataReceivedInDowntime != null)
            {
                ApplyCharacterData(_dataReceivedInDowntime.ApplicationId,
                    _dataReceivedInDowntime.CharacterData, _dataReceivedInDowntime.Forced);
                _dataReceivedInDowntime = null;
            }
        });
        Mediator.Subscribe<CombatOrPerformanceStartMessage>(this, _ =>
        {
            _downloadCancellationTokenSource = _downloadCancellationTokenSource?.CancelRecreate();
            if (_applyPipelineTask != null && !_applyPipelineTask.IsCompleted)
            {
                _applicationCancellationTokenSource?.Cancel();
            }
            else
            {
                _applicationCancellationTokenSource = _applicationCancellationTokenSource?.CancelRecreate();
            }
        });

        LastAppliedDataBytes = -1;
    }

    internal Guid GetPenumbraCollectionId()
    {
        return _penumbraCollection;
    }

    internal void ResetSpheneDataToVanilla()
    {
        Logger.LogDebug("Resetting Sphene data to vanilla for {user}", Pair.UserData.AliasOrUID);

        // Clear honorific title
        if (_ipcManager.Honorific.APIAvailable && PlayerCharacter != nint.Zero)
        {
            Logger.LogDebug("Clearing Honorific title for {user}", Pair.UserData.AliasOrUID);
            ObserveCleanupTaskErrors(_ipcManager.Honorific.ClearTitleAsync(PlayerCharacter), "honorific-clear");
        }

        // Clear BypassEmote state
        if (_ipcManager.BypassEmote.APIAvailable && PlayerCharacter != nint.Zero)
        {
            Logger.LogDebug("Clearing BypassEmote state for {user}", Pair.UserData.AliasOrUID);
            ObserveCleanupTaskErrors(_ipcManager.BypassEmote.SetStateForCharacterAsync(PlayerCharacter, string.Empty), "bypassemote-clear");
        }

        // Revert Glamourer
        if (_ipcManager.Glamourer.APIAvailable && !string.IsNullOrEmpty(PlayerName))
        {
            Logger.LogDebug("Reverting Glamourer for {user}", Pair.UserData.AliasOrUID);
            var applicationId = Guid.NewGuid();
            ObserveCleanupTaskErrors(_ipcManager.Glamourer.RevertByNameAsync(Logger, PlayerName, applicationId), "glamourer-revert");
        }

        RemoveOwnedTemporaryCollections("reset-to-vanilla");
    }

    private void ObserveCleanupTaskErrors(Task task, string operation)
    {
        _ = task.ContinueWith(t =>
        {
            Logger.LogDebug(t.Exception, "Vanilla cleanup {operation} failed for {user}", operation, Pair.UserData.AliasOrUID);
        }, TaskContinuationOptions.OnlyOnFaulted);
    }

    private void RemoveOwnedTemporaryCollections(string reason, bool waitForCompletion = false)
    {
        var collectionToRemove = _penumbraCollection;
        var minionCollectionToRemove = _penumbraMinionCollection;
        var soundRepairCollections = _soundRepairCollections.Keys.ToArray();
        _soundRepairCollections.Clear();
        _lastStagedSoundRepairCollection = Guid.Empty;
        _lastStagedSoundRepairHash = 0;
        _penumbraCollection = Guid.Empty;
        _penumbraMinionCollection = Guid.Empty;
        InvalidateLoadedCollectionPathStates();
        _lastMinionTempModsCollection = Guid.Empty;
        _lastMinionTempModsAddress = nint.Zero;
        _lastMinionTempModsHash = 0;

        if (collectionToRemove == Guid.Empty && minionCollectionToRemove == Guid.Empty && soundRepairCollections.Length == 0)
            return;

        if (!_ipcManager.Penumbra.APIAvailable)
            return;

        var applicationId = Guid.NewGuid();
        Logger.LogDebug("[{applicationId}] Removing temporary Penumbra collections for {user} ({reason})", applicationId, Pair.UserData.AliasOrUID, reason);
        var removalTask = Task.Run(async () =>
        {
            try
            {
                foreach (var soundRepairCollection in soundRepairCollections)
                {
                    if (soundRepairCollection == collectionToRemove || soundRepairCollection == minionCollectionToRemove) continue;
                    await _ipcManager.Penumbra.RemoveTemporaryModAsync(Logger, soundRepairCollection, SoundRepairTempModTag).ConfigureAwait(false);
                }
                if (collectionToRemove != Guid.Empty)
                {
                    await _ipcManager.Penumbra.RemoveTemporaryCollectionAsync(Logger, applicationId, collectionToRemove).ConfigureAwait(false);
                }
                if (minionCollectionToRemove != Guid.Empty)
                {
                    await _ipcManager.Penumbra.RemoveTemporaryCollectionAsync(Logger, applicationId, minionCollectionToRemove).ConfigureAwait(false);
                }

                await RedrawObjectsAfterCollectionRemovalAsync(applicationId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "[{applicationId}] Failed removing temporary Penumbra collections for {user} ({reason})", applicationId, Pair.UserData.AliasOrUID, reason);
            }
        });

        if (waitForCompletion)
        {
            try
            {
                removalTask.Wait(TimeSpan.FromSeconds(3));
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "[{applicationId}] Timed out waiting for collection removal for {user} ({reason})", applicationId, Pair.UserData.AliasOrUID, reason);
            }
        }
    }

    private async Task RedrawObjectsAfterCollectionRemovalAsync(Guid applicationId)
    {
        // Penumbra redirects only resolve at load/redraw time: deleting the collections alone leaves
        // the already-loaded modded resources active. The objects must be redrawn after removal or
        // they stay visually modded even though nothing is assigned anymore.
        if (!_ipcManager.Penumbra.APIAvailable || _dalamudUtil.IsZoning || _dalamudUtil.IsInCutscene)
            return;

        var address = _dalamudUtil.GetPlayerCharacterFromCachedTableByIdent(Pair.Ident);
        if (address == nint.Zero)
            return;

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var playerHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Player, () => address, isWatched: false).ConfigureAwait(false);
            using (playerHandler)
            {
                await _ipcManager.Penumbra.RedrawAsync(Logger, playerHandler, applicationId, timeoutCts.Token).ConfigureAwait(false);
            }
            Logger.LogDebug("[{applicationId}] Redrew player object after collection removal for {user}", applicationId, Pair.UserData.AliasOrUID);

            var minionHandler = await _gameObjectHandlerFactory.Create(ObjectKind.MinionOrMount, () => _dalamudUtil.GetMinionOrMountPtr(address), isWatched: false).ConfigureAwait(false);
            using (minionHandler)
            {
                if (minionHandler.Address != nint.Zero)
                {
                    await _ipcManager.Penumbra.RedrawAsync(Logger, minionHandler, applicationId, timeoutCts.Token).ConfigureAwait(false);
                    Logger.LogDebug("[{applicationId}] Redrew minion/mount object after collection removal for {user}", applicationId, Pair.UserData.AliasOrUID);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[{applicationId}] Redraw after collection removal failed for {user}", applicationId, Pair.UserData.AliasOrUID);
        }
    }

    internal IReadOnlyDictionary<string, string> GetLastLoadedCollectionPathsSnapshot()
    {
        var result = _lastLoadedCollectionPaths.ToDictionary(k => k.Key, k => k.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var item in _lastLoadedCompanionCollectionPaths)
        {
            result[item.Key] = item.Value;
        }
        return result;
    }

    internal async Task<IReadOnlyDictionary<string, string>> GetCurrentPenumbraActivePathsByGamePathAsync()
    {
        if (_charaHandler == null || _charaHandler.Address == nint.Zero || !IsVisible)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var resolvedPaths = await _ipcManager.Penumbra.GetCharacterData(Logger, _charaHandler).ConfigureAwait(false);
        if (resolvedPaths == null || resolvedPaths.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        Dictionary<string, string> activeByGamePath = new(StringComparer.OrdinalIgnoreCase);
        foreach (var resolvedPath in resolvedPaths)
        {
            foreach (var gamePath in resolvedPath.Value)
            {
                if (!string.IsNullOrEmpty(gamePath))
                {
                    activeByGamePath[gamePath.Replace('\\', '/').ToLowerInvariant()] = resolvedPath.Key;
                }
            }
        }

        return activeByGamePath;
    }

    internal async Task<IReadOnlyDictionary<string, string>> GetMinionOrMountActivePathsByGamePathAsync()
    {
        if (_charaHandler == null || _charaHandler.Address == nint.Zero || !IsVisible)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var minionAddress = await _dalamudUtil.RunOnFrameworkThread(() => _dalamudUtil.GetMinionOrMountPtr(PlayerCharacter)).ConfigureAwait(false);
        if (minionAddress == nint.Zero)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        using var minionHandler = await _gameObjectHandlerFactory.Create(ObjectKind.MinionOrMount, () => minionAddress, isWatched: false).ConfigureAwait(false);
        if (minionHandler.Address == nint.Zero)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var resolvedPaths = await _ipcManager.Penumbra.GetCharacterData(Logger, minionHandler).ConfigureAwait(false);
        if (resolvedPaths == null || resolvedPaths.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        Dictionary<string, string> activeByGamePath = new(StringComparer.OrdinalIgnoreCase);
        foreach (var resolvedPath in resolvedPaths)
        {
            foreach (var gamePath in resolvedPath.Value)
            {
                if (!string.IsNullOrEmpty(gamePath))
                {
                    activeByGamePath[gamePath.Replace('\\', '/').ToLowerInvariant()] = resolvedPath.Key;
                }
            }
        }

        return activeByGamePath;
    }

    internal async Task<IReadOnlyDictionary<string, string>> GetPetActivePathsByGamePathAsync()
    {
        if (_charaHandler == null || _charaHandler.Address == nint.Zero || !IsVisible)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var petAddress = _dalamudUtil.GetPetPtr(PlayerCharacter);
        if (petAddress == nint.Zero)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        using var petHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Pet, () => petAddress, isWatched: false).ConfigureAwait(false);
        if (petHandler.Address == nint.Zero)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var resolvedPaths = await _ipcManager.Penumbra.GetCharacterData(Logger, petHandler).ConfigureAwait(false);
        if (resolvedPaths == null || resolvedPaths.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        Dictionary<string, string> activeByGamePath = new(StringComparer.OrdinalIgnoreCase);
        foreach (var resolvedPath in resolvedPaths)
        {
            foreach (var gamePath in resolvedPath.Value)
            {
                if (!string.IsNullOrEmpty(gamePath))
                {
                    activeByGamePath[gamePath.Replace('\\', '/').ToLowerInvariant()] = resolvedPath.Key;
                }
            }
        }

        return activeByGamePath;
    }

    public bool IsVisible
    {
        get => _isVisible;
        private set
        {
            if (_isVisible != value)
            {
                _isVisible = value;
                string text = "User Visibility Changed, now: " + (_isVisible ? "Is Visible" : "Is not Visible");
                Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairHandler),
                    EventSeverity.Informational, text)));
                Mediator.Publish(new StructuralRefreshUiMessage());
            }
        }
    }

    public long LastAppliedDataBytes { get; private set; }
    public Pair Pair { get; private set; }
    public nint PlayerCharacter => _charaHandler?.Address ?? nint.Zero;
    public unsafe uint PlayerCharacterId => (_charaHandler?.Address ?? nint.Zero) == nint.Zero
        ? uint.MaxValue
        : ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)_charaHandler!.Address)->EntityId;
    public string? PlayerName { get; private set; }
    public string PlayerNameHash => Pair.Ident;

    internal bool IsCharacterDataAppliedForCurrentCharacter(CharacterData data)
    {
        if (_charaHandler == null || _charaHandler.Address == nint.Zero)
        {
            return false;
        }

        if (_lastSuccessfullyAppliedCharacterAddress != _charaHandler.Address)
        {
            return false;
        }

        var hasComponentHashes = !string.IsNullOrEmpty(_lastSuccessfullyAppliedPenumbraHash)
            && !string.IsNullOrEmpty(_lastSuccessfullyAppliedGlamourerHash)
            && !string.IsNullOrEmpty(_lastSuccessfullyAppliedRestHash);

        if (hasComponentHashes
            && string.Equals(_lastSuccessfullyAppliedPenumbraHash, data.PenumbraHash.Value, StringComparison.Ordinal)
            && string.Equals(_lastSuccessfullyAppliedGlamourerHash, data.GlamourerHash.Value, StringComparison.Ordinal)
            && string.Equals(_lastSuccessfullyAppliedRestHash, data.RestHash.Value, StringComparison.Ordinal))
        {
            return true;
        }

        return AreDataHashesEqual(data, _lastSuccessfullyAppliedDataHash);
    }

    internal bool IsApplyPipelineRunningForHash(string? dataHash)
    {
        if (string.IsNullOrEmpty(dataHash))
        {
            return false;
        }

        if (_applyPipelineTask == null || _applyPipelineTask.IsCompleted)
        {
            return false;
        }

        return string.Equals(_inProgressPipelineDataHash, dataHash, StringComparison.Ordinal);
    }

    private void CancelApplicationTokenSource(bool dispose)
    {
        var cts = _applicationCancellationTokenSource;
        _applicationCancellationTokenSource = null;
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException ex)
        {
            Logger.LogDebug(ex, "CancelApplicationTokenSource: CTS already disposed (cancel)");
        }

        if (!dispose)
        {
            return;
        }

        try
        {
            cts.Dispose();
        }
        catch (ObjectDisposedException ex)
        {
            Logger.LogDebug(ex, "CancelApplicationTokenSource: CTS already disposed (dispose)");
        }
    }

    public async Task ApplyBypassEmoteDataAsync(string data)
    {
        if (_charaHandler == null || _charaHandler.Address == nint.Zero) return;

        try
        {
            var (cleanData, hasTimestamp, senderTicks) = ParseBypassEmoteEnvelope(data);
            Logger.LogDebug("BypassEmote fast-path payload parsed. rawLen={rawLen}, cleanLen={cleanLen}, hasTimestamp={hasTimestamp}",
                data.Length, cleanData.Length, hasTimestamp);
            
            if (hasTimestamp)
            {
                var latency = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - senderTicks).TotalMilliseconds;
                Logger.LogInformation("Applying BypassEmote data. Latency from sender to application: {latency:F2} ms", latency);
            }
            else 
            {
                Logger.LogDebug("Applying bypass emote fast path: {data} (No timestamp)", data);
            }

            var startApply = DateTime.UtcNow;
            
            // Check if we already applied this data
            // We compare the FULL data string (including timestamp) to distinguish repeated emotes from duplicate packets
            if (string.Equals(data, _lastAppliedBypassEmoteData, StringComparison.Ordinal) && _charaHandler.Address == _lastAppliedBypassEmoteAddress)
            {
                // If it has a timestamp, it's a unique event ID, so strict equality means it's a duplicate packet -> Skip
                if (hasTimestamp)
                {
                    Logger.LogDebug("Skipping BypassEmote fast path application (already applied unique event): {data}", data);
                    return;
                }
                
                // If no timestamp, we use a timeout to allow re-application after 2 seconds
                if ((DateTime.UtcNow - _lastAppliedBypassEmoteTime).TotalSeconds < 2.0)
                {
                    Logger.LogDebug("Skipping BypassEmote fast path application (duplicate within cooldown): {data}", data);
                    return;
                }
            }

            await _ipcManager.BypassEmote.SetStateForCharacterAsync(_charaHandler.Address, cleanData).ConfigureAwait(false);
            Logger.LogDebug("BypassEmote fast-path apply completed. addr={addr}, cleanLen={cleanLen}, apiAvailable={apiAvailable}",
                _charaHandler.Address, cleanData.Length, _ipcManager.BypassEmote.APIAvailable);
            _lastAppliedBypassEmoteData = data;
            _lastAppliedBypassEmoteAddress = _charaHandler.Address;
            _lastAppliedBypassEmoteTime = DateTime.UtcNow;

            var applyDuration = (DateTime.UtcNow - startApply).TotalMilliseconds;
            if (applyDuration > 100)
            {
                 Logger.LogWarning("BypassEmote IPC application took {Duration:F2} ms", applyDuration);
            }
            else
            {
                 Logger.LogTrace("BypassEmote IPC application took {Duration:F2} ms", applyDuration);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to apply bypass emote data (fast path)");
        }
    }

    private bool IsDutyCombatNoRedrawModeActive()
        => _configService.Current.EnableDutyCombatSyncWithoutRedraw
           && (_dalamudUtil.IsInCombatOrPerforming || _dalamudUtil.IsInDuty);

    internal void ApplyCharacterData(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization = false, bool forceRedrawIfDisabled = false, bool forceRedrawApplication = false, MinionReceiptContext? receiptContextOverride = null)
    {
        // Capture the observed minion/mount type at the earliest receiver-side point. The
        // application pipeline can outlast the object type it applies to, so attributing
        // data at completion time misfiles type-specific data whenever the type changes
        // mid-application. Coalesced pushes re-capture per push so the newest data pairs
        // with the type observed when that data arrived.
        var receiptContext = receiptContextOverride ?? new MinionReceiptContext(_lastObservedMinionName, DateTime.UtcNow);
        _redrawOnNextApplication |= forceRedrawApplication;

        if (_dalamudUtil.IsInCombatOrPerforming && !IsDutyCombatNoRedrawModeActive())
        {
            Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairHandler), EventSeverity.Warning,
                "Cannot apply character data: you are in combat or performing music, deferring application")));
            Logger.LogDebug("[BASE-{appBase}] Received data but player is in combat or performing", applicationBase);
            _dataReceivedInDowntime = new(applicationBase, characterData, forceApplyCustomization);
            SetUploading(isUploading: false);
            return;
        }

        if (_charaHandler == null || (PlayerCharacter == IntPtr.Zero))
        {
            Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairHandler), EventSeverity.Warning,
                "Cannot apply character data: Receiving Player is in an invalid state, deferring application")));
            Logger.LogDebug("[BASE-{appBase}] Received data but player was in invalid state, charaHandlerIsNull: {charaIsNull}, playerPointerIsNull: {ptrIsNull}",
                applicationBase, _charaHandler == null, PlayerCharacter == IntPtr.Zero);
            var hasDiffMods = characterData.CheckUpdatedData(applicationBase, _cachedData, Logger,
                this, forceApplyCustomization, forceApplyMods: false)
                .Any(p => p.Value.Contains(PlayerChanges.ModManip) || p.Value.Contains(PlayerChanges.ModFiles));
            _forceApplyMods = hasDiffMods || _forceApplyMods || (PlayerCharacter == IntPtr.Zero && _cachedData == null);
            _cachedData = GetEffectiveCharacterData(characterData);
            RememberTypedMinionData(_cachedData, "receipt-deferred-state");
            Logger.LogDebug("[BASE-{appBase}] Setting data: {hash}, forceApplyMods: {force}", applicationBase, _cachedData.DataHash.Value, _forceApplyMods);
            return;
        }

        SetUploading(isUploading: false);

        characterData = GetEffectiveCharacterData(characterData);
        Logger.LogDebug("[BASE-{appbase}] Applying data for {player}, forceApplyCustomization: {forced}, forceApplyMods: {forceMods}, forceRedrawApplication: {forceRedraw}",
            applicationBase, this, forceApplyCustomization, _forceApplyMods, forceRedrawApplication);
        Logger.LogDebug("[BASE-{appbase}] Hash for data is {newHash}, current cache hash is {oldHash}", applicationBase, characterData.DataHash.Value, _cachedData?.DataHash.Value ?? "NODATA");

        if (_applyPipelineTask != null && !_applyPipelineTask.IsCompleted)
        {
            lock (_coalesceLock)
            {
                _pendingCoalescedData = characterData.DeepClone();
                _pendingCoalescedForceApply = forceApplyCustomization || _pendingCoalescedForceApply;
                _pendingCoalescedForceRedrawIfDisabled = forceRedrawIfDisabled || _pendingCoalescedForceRedrawIfDisabled;
                _pendingCoalescedForceRedrawApplication = forceRedrawApplication || _pendingCoalescedForceRedrawApplication;
                _pendingCoalescedApplicationBase = applicationBase;
                _pendingCoalescedReceiptContext = receiptContext;
            }

            if (!string.IsNullOrEmpty(characterData.DataHash?.Value))
            {
                var shortHash = characterData.DataHash.Value[..Math.Min(8, characterData.DataHash.Value.Length)];
                Logger.LogDebug("{tag} Acking coalesced hash as superseded: hash={hash}", SyncProgressTag, shortHash);
                Mediator.Publish(new CharacterDataApplicationCompletedMessage(
                    PlayerName ?? string.Empty,
                    Pair.UserData.UID,
                    Guid.Empty,
                    true,
                    characterData.DataHash.Value,
                    Sphene.API.Dto.User.AcknowledgmentErrorCode.None,
                    "Coalesced into newer pending apply"));
            }

            Logger.LogDebug("{tag} Apply coalesced into pending: user={user} hash={hash}",
                SyncProgressTag, Pair.UserData.AliasOrUID, characterData.DataHash?.Value ?? "null");
            return;
        }

        var hashesAreEqual = AreComponentHashesEqual(characterData, _cachedData) || AreDataHashesEqual(characterData, _cachedData);
        var hasNewCharacterAddress = _charaHandler != null && _charaHandler.Address != _lastSuccessfullyAppliedCharacterAddress;
        if (hashesAreEqual && !forceApplyCustomization && !_forceApplyMods && !_redrawOnNextApplication && !hasNewCharacterAddress)
        {
            Logger.LogTrace("[BASE-{appbase}] Skipping application - hash unchanged and no forced customization", applicationBase);
            return;
        }
        if (hashesAreEqual && hasNewCharacterAddress && !forceApplyCustomization)
        {
            Logger.LogDebug("[BASE-{appbase}] Reapplying customization for new character address", applicationBase);
            forceApplyCustomization = true;
        }
        
        // Log when we're applying despite same hash (due to forced application)
        if (hashesAreEqual && forceApplyCustomization)
        {
            Logger.LogDebug("[BASE-{appbase}] Applying despite same hash due to forced customization", applicationBase);
        }

        if (_dalamudUtil.IsInCutscene || _dalamudUtil.IsInGpose || !_ipcManager.Penumbra.APIAvailable || !_ipcManager.Glamourer.APIAvailable)
        {
            Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairHandler), EventSeverity.Warning,
                "Cannot apply character data: you are in GPose, a Cutscene or Penumbra/Glamourer is not available")));
            Logger.LogInformation("[BASE-{appbase}] Application of data for {player} while in cutscene/gpose or Penumbra/Glamourer unavailable, returning", applicationBase, this);
            _cachedData = characterData;
            RememberTypedMinionData(characterData, "receipt-deferred-cutscene");
            _pendingPenumbraReapply = true;
            return;
        }

        Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairHandler), EventSeverity.Informational,
            "Applying Character Data")));

        _forceApplyMods |= forceApplyCustomization;

        _inProgressPipelineDataHash = characterData.DataHash?.Value;

        var charaDataToUpdate = characterData.CheckUpdatedData(applicationBase, _cachedData?.DeepClone() ?? new(), Logger, this, forceApplyCustomization, _forceApplyMods);

        if (_charaHandler != null && _forceApplyMods)
        {
            _forceApplyMods = false;
        }

        if (_redrawOnNextApplication && charaDataToUpdate.TryGetValue(ObjectKind.Player, out var player))
        {
            player.Add(PlayerChanges.ForcedRedraw);
            _redrawOnNextApplication = false;
        }

        if (charaDataToUpdate.TryGetValue(ObjectKind.Player, out var playerChanges))
        {
            _pluginWarningNotificationManager.NotifyForMissingPlugins(Pair.UserData, PlayerName!, playerChanges);
        }

        Logger.LogDebug("[BASE-{appbase}] Downloading and applying character for {name}", applicationBase, this);

        _applyPipelineTask = DownloadAndApplyCharacter(applicationBase, characterData.DeepClone(), charaDataToUpdate, forceApplyCustomization, forceRedrawIfDisabled, receiptContext);
    }



    public override string ToString()
    {
        return Pair == null
            ? base.ToString() ?? string.Empty
            : Pair.UserData.AliasOrUID + ":" + PlayerName + ":" + (PlayerCharacter != nint.Zero ? "HasChar" : "NoChar");
    }

    internal void SetUploading(bool isUploading = true)
    {
        Logger.LogTrace("Setting {this} uploading {uploading}", this, isUploading);
        if (_charaHandler != null)
        {
            Mediator.Publish(new PlayerUploadingMessage(_charaHandler, isUploading));
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        SetUploading(isUploading: false);
        var name = PlayerName;
        Logger.LogDebug("Disposing {name} ({user})", name, Pair);
        try
        {
            _applicationCancellationTokenSource?.Cancel();
            _applicationCancellationTokenSource?.Dispose();
            _applicationCancellationTokenSource = null;
            _downloadCancellationTokenSource?.Cancel();
            _downloadCancellationTokenSource?.Dispose();
            _downloadCancellationTokenSource = null;
            _downloadManager.Dispose();
            _charaHandler?.Dispose();
            _charaHandler = null;
            _lastAppliedBypassEmoteAddress = nint.Zero;

            // Wait for any pending character data application tasks to complete or timeout
            // before proceeding with IPC cleanup to avoid race conditions
            try
            {
                _applicationTask?.Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Application task wait timed out or failed during disposal for {name}", name);
            }

            try
            {
                _applyPipelineTask?.Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Apply pipeline task wait timed out or failed during disposal for {name}", name);
            }

            if (!string.IsNullOrEmpty(name) && !_lifetime.ApplicationStopping.IsCancellationRequested)
            {
                Mediator.Publish(new EventMessage(new Event(name, Pair.UserData, nameof(PairHandler), EventSeverity.Informational, "Disposing User")));
            }

            RestoreVanillaState();

            // The handler owns its temporary Penumbra collections - removal must not depend on the
            // player object still being spawned or on zoning state, otherwise orphaned collections
            // accumulate in Penumbra until the plugin unloads. Disposal waits for completion so the
            // post-removal redraw actually runs before the plugin teardown proceeds - except on the
            // framework thread itself, where waiting would deadlock the marshalled IPC calls.
            RemoveOwnedTemporaryCollections("dispose", waitForCompletion: !_dalamudUtil.IsOnFrameworkThread);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Disposal cleanup encountered an issue for {name}", name);
        }
        finally
        {
            PlayerName = null;
            _cachedData = null;
        Pair.ReportVisibility(false);
        Logger.LogDebug("Disposing {name} complete", name);
        }
    }

    public void RestoreVanillaState()
    {
        var name = PlayerName;
        if (string.IsNullOrEmpty(name)) return;

        if (_dalamudUtil is not { IsZoning: false, IsInCutscene: false }) return;

        // Restore vanilla state synchronously with short timeouts to complete before players despawn
        Logger.LogDebug("Starting vanilla state restoration for {name}", name);
        nint address = _dalamudUtil.GetPlayerCharacterFromCachedTableByIdent(Pair.Ident);
        if (address == nint.Zero)
        {
            Logger.LogDebug("Player address is zero for {name}, skipping vanilla restore", name);
            return;
        }

        Logger.LogDebug("Restoring vanilla state for {name} at address {address}", name, address);

        // Restore Glamourer (synchronous with short timeout)
        try
        {
            using GameObjectHandler tempHandler = _gameObjectHandlerFactory.Create(ObjectKind.Player, () => address, isWatched: false).GetAwaiter().GetResult();
            tempHandler.CompareNameAndThrow(name);
            var applicationId = Guid.NewGuid();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            _ipcManager.Glamourer.RevertAsync(Logger, tempHandler, applicationId, cts.Token).GetAwaiter().GetResult();
            Logger.LogDebug("Restored Glamourer for {name}", name);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to restore Glamourer for {name}", name);
        }

        // Restore Minion/Mount Glamourer (synchronous with short timeout) - the minion object keeps
        // whatever customization was applied to it unless it is explicitly reverted, and it does not
        // despawn just because the pair went offline or the connection dropped.
        try
        {
            using GameObjectHandler minionHandler = _gameObjectHandlerFactory.Create(ObjectKind.MinionOrMount, () => _dalamudUtil.GetMinionOrMountPtr(address), isWatched: false).GetAwaiter().GetResult();
            if (minionHandler.Address != nint.Zero)
            {
                var minionApplicationId = Guid.NewGuid();
                using var minionCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
                minionCts.CancelAfter(TimeSpan.FromSeconds(2));
                _ipcManager.Glamourer.RevertAsync(Logger, minionHandler, minionApplicationId, minionCts.Token).GetAwaiter().GetResult();
                Logger.LogDebug("Restored Glamourer for {name} MinionOrMount", name);
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to restore Glamourer for {name} MinionOrMount", name);
        }

        // Restore Heels (synchronous with short timeout)
        try
        {
            _ipcManager.Heels.RestoreOffsetForPlayerAsync(address).GetAwaiter().GetResult();
            Logger.LogDebug("Restored Heels for {name}", name);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to restore Heels for {name}", name);
        }

        // Restore Customize+ (if customizeIds exist)
        var customizeIdsCopy = _customizeIds.ToDictionary();
        foreach (var (objectKind, customizeId) in customizeIdsCopy)
        {
            try
            {
                _ipcManager.CustomizePlus.RevertByIdAsync(customizeId).GetAwaiter().GetResult();
                Logger.LogDebug("Restored Customize+ for {name} {objectKind}", name, objectKind);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed to restore Customize+ for {name} {objectKind}", name, objectKind);
            }
        }

        // Restore Honorific (synchronous with short timeout)
        try
        {
            _ipcManager.Honorific.ClearTitleAsync(address).GetAwaiter().GetResult();
            Logger.LogDebug("Restored Honorific for {name}", name);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to restore Honorific for {name}", name);
        }

        // Restore Moodles (synchronous with short timeout)
        try
        {
            _ipcManager.Moodles.RevertStatusAsync(address).GetAwaiter().GetResult();
            Logger.LogDebug("Restored Moodles for {name}", name);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to restore Moodles for {name}", name);
        }

        // Restore Pet Nicknames (synchronous with short timeout)
        try
        {
            _ipcManager.PetNames.ClearPlayerData(address).GetAwaiter().GetResult();
            Logger.LogDebug("Restored Pet Nicknames for {name}", name);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to restore Pet Nicknames for {name}", name);
        }

        // Restore BypassEmote (synchronous with short timeout)
        try
        {
            _ipcManager.BypassEmote.SetStateForCharacterAsync(address, string.Empty).GetAwaiter().GetResult();
            Logger.LogDebug("Restored BypassEmote for {name}", name);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to restore BypassEmote for {name}", name);
        }

        // Note: Redraw removed - doesn't work during disposal as players are despawning
        // Penumbra collections are cleaned up by IpcCallerPenumbra.Dispose instead

        Logger.LogDebug("Completed vanilla state restoration for {name}", name);
    }

    private async Task ApplyCustomizationDataAsync(Guid applicationId, KeyValuePair<ObjectKind, HashSet<PlayerChanges>> changes, CharacterData charaData, RedrawTracking redrawTracking, bool forceRedrawIfDisabled, CancellationToken token)
    {
        if (PlayerCharacter == nint.Zero) return;
        var ptr = PlayerCharacter;

        var handler = changes.Key switch
        {
            ObjectKind.Player => _charaHandler!,
            ObjectKind.Companion => await _gameObjectHandlerFactory.Create(changes.Key, () => _dalamudUtil.GetCompanionPtr(ptr), isWatched: false).ConfigureAwait(false),
            ObjectKind.MinionOrMount => await _gameObjectHandlerFactory.Create(changes.Key, () => _dalamudUtil.GetMinionOrMountPtr(ptr), isWatched: false).ConfigureAwait(false),
            ObjectKind.Pet => await _gameObjectHandlerFactory.Create(changes.Key, () => _dalamudUtil.GetPetPtr(ptr), isWatched: false).ConfigureAwait(false),
            _ => throw new NotSupportedException("ObjectKind not supported: " + changes.Key)
        };

        try
        {
            if (handler.Address == nint.Zero)
            {
                if (changes.Key == ObjectKind.MinionOrMount)
                {
                    _lastMinionWriteBlockReason = "minion object not resolvable";
                    _lastMinionWriteBlockUtc = DateTime.UtcNow;
                    if (ShouldLogMinionReapplyDebug("minion-pipeline:no-object"))
                    {
                        Logger.LogDebug("{tag} Minion application skipped for {user}: object not resolvable yet (changes={changes})",
                            SyncProgressTag, Pair.UserData.AliasOrUID, string.Join(",", changes.Value));
                        PublishMinionDebug("Minion application skipped (object not resolvable)", $"changes={string.Join(",", changes.Value)}");
                    }
                }
                return;
            }

            if (changes.Key == ObjectKind.MinionOrMount)
            {
                // Never apply data that is wire-attributed to a different minion/mount type than the
                // one currently spawned. Unresolvable live identity does not block application -
                // the spawn reapply chain converges once the type can be read.
                var dataTypeKey = GetTypeKeyForData(charaData);
                if (dataTypeKey != null)
                {
                    var liveIdentity = await _dalamudUtil.GetMinionMountTypeIdentityAsync(ptr).ConfigureAwait(false);
                    string? liveTypeKey = null;
                    if (liveIdentity.HasValue && liveIdentity.Value.TypeId != 0)
                    {
                        liveTypeKey = (liveIdentity.Value.IsMount ? "type:mount:" : "type:minion:") + liveIdentity.Value.TypeId;
                    }

                    if (liveTypeKey != null && !string.Equals(liveTypeKey, dataTypeKey, StringComparison.Ordinal))
                    {
                        Logger.LogDebug("{tag} Skipping wrong-type minion customization for {user}: dataTypeKey={dataTypeKey} liveTypeKey={liveTypeKey} address={address:X}",
                            SyncProgressTag, Pair.UserData.AliasOrUID, dataTypeKey, liveTypeKey, handler.Address);
                        PublishMinionDebug("Skipping wrong-type minion customization",
                            $"dataTypeKey={dataTypeKey} liveTypeKey={liveTypeKey} address={handler.Address:X}");
                        return;
                    }
                }
            }

            if (changes.Key == ObjectKind.MinionOrMount
                && IsMinionApplicationAlreadyCurrent(handler.Address, handler.Name, charaData, out var appliedMinionContentHash))
            {
                Logger.LogDebug("{tag} Skipping duplicate minion customization application for {user}: name={name} contentHash={contentHash} address={address:X}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, handler.Name, appliedMinionContentHash ?? "none", handler.Address);
                PublishMinionDebug("Skipping duplicate minion customization application",
                    $"name={handler.Name} contentHash={appliedMinionContentHash ?? "none"} address={handler.Address:X}");
                return;
            }

            Logger.LogDebug("[{applicationId}] Applying Customization Data for {handler}", applicationId, handler);
            if (handler.ObjectKind != ObjectKind.MinionOrMount)
            {
                await _dalamudUtil.WaitWhileCharacterIsDrawing(Logger, handler, applicationId, 30000, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();

            // Minion/mount file replacements must be written to the isolated collection
            // whenever updated data arrives - including for an already spawned object. The
            // spawn reapply chain only covers new object addresses, and the sender's file
            // detection fills in lazily after the first summon, so without this the minion
            // keeps the initial incomplete file set until it is manually re-summoned.
            var skipForcedRedraw = false;
            var filesApplied = false;
            if (changes.Key == ObjectKind.MinionOrMount
                && (changes.Value.Contains(PlayerChanges.ModFiles) || changes.Value.Contains(PlayerChanges.ForcedRedraw)))
            {
                _lastMinionModFilesPassUtc = DateTime.UtcNow;
                _lastMinionModFilesPassHadData = charaData.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var passMinionCheck)
                    && passMinionCheck.Count > 0;
                if (!_lastMinionModFilesPassHadData)
                {
                    _lastMinionWriteBlockReason = "modfiles pass without minion file data";
                    _lastMinionWriteBlockUtc = DateTime.UtcNow;
                }
            }
            if (changes.Key == ObjectKind.MinionOrMount
                && (changes.Value.Contains(PlayerChanges.ModFiles) || changes.Value.Contains(PlayerChanges.ForcedRedraw))
                && charaData.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var pipelineMinionReplacements)
                && pipelineMinionReplacements.Count > 0)
            {
                // glamourer runs later in the same change loop. when it recreates the object, an
                // explicit activation redraw in this pre-pass would be a second recreation for the
                // same outcome - defer it and decide from the draw-object delta after the apply.
                _deferMinionRedrawForGlamourer = changes.Value.Contains(PlayerChanges.Glamourer);
                _pendingDeferredMinionRedrawAddress = nint.Zero;
                filesApplied = await TryApplyMinionFileReplacementsAsync(handler.Address, charaData, token).ConfigureAwait(false);
                // The temp mod application already redraws exactly when the written content
                // changed or validation fails - a second forced redraw in the same pass
                // would only add flicker.
                skipForcedRedraw = filesApplied;
                if (filesApplied && ShouldLogMinionReapplyDebug("minion-files:pipeline-applied"))
                {
                    Logger.LogDebug("{tag} Minion file replacements applied through main pipeline for {user}: address={address:X} entries={entries}",
                        SyncProgressTag, Pair.UserData.AliasOrUID, handler.Address, pipelineMinionReplacements.Count);
                    PublishMinionDebug("Minion file replacements applied through main pipeline",
                        $"address={handler.Address:X} entries={pipelineMinionReplacements.Count}");
                }
            }

            foreach (var change in changes.Value.OrderBy(p => (int)p))
            {
                if (skipForcedRedraw && change == PlayerChanges.ForcedRedraw)
                {
                    continue;
                }

                Logger.LogDebug("[{applicationId}] Processing {change} for {handler}", applicationId, change, handler);
                switch (change)
                {
                    case PlayerChanges.Customize:
                        if (charaData.CustomizePlusData.TryGetValue(changes.Key, out var customizePlusData))
                        {
                            _customizeIds[changes.Key] = await _ipcManager.CustomizePlus.SetBodyScaleAsync(handler.Address, customizePlusData).ConfigureAwait(false);
                        }
                        else if (_customizeIds.TryGetValue(changes.Key, out var customizeId))
                        {
                            await _ipcManager.CustomizePlus.RevertByIdAsync(customizeId).ConfigureAwait(false);
                            _customizeIds.Remove(changes.Key);
                        }
                        break;

                    case PlayerChanges.Heels:
                        await _ipcManager.Heels.SetOffsetForPlayerAsync(handler.Address, charaData.HeelsData).ConfigureAwait(false);
                        break;

                    case PlayerChanges.Honorific:
                        await _ipcManager.Honorific.SetTitleAsync(handler.Address, charaData.HonorificData).ConfigureAwait(false);
                        break;

                    case PlayerChanges.Glamourer:
                        if (charaData.GlamourerData.TryGetValue(changes.Key, out var glamourerData))
                        {
                            if (changes.Key == ObjectKind.MinionOrMount
                                && _penumbraCollection != Guid.Empty
                                && charaData.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var minionFileReplacements)
                                && minionFileReplacements.Count > 0)
                            {
                                await EnsureMinionCollectionBindingsAsync(handler.Address).ConfigureAwait(false);
                            }
                            var glamHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(glamourerData ?? string.Empty)))[..8];
                            Logger.LogDebug("[GlamRx] [{applicationId}] Applying glamourer for {user} {kind}: len={len} hash={hash}",
                                applicationId, Pair.UserData.AliasOrUID, changes.Key, glamourerData?.Length ?? 0, glamHash);
                            Mediator.Publish(new DebugLogEventMessage(LogLevel.Debug, "GLAM", $"Applying glamourer: {changes.Key}",
                                Uid: Pair.UserData.UID, Details: $"len={glamourerData?.Length ?? 0} hash={glamHash}"));
                            var minionDrawObjectBefore = changes.Key == ObjectKind.MinionOrMount
                                ? await GetDrawObjectAddressAsync(handler.Address).ConfigureAwait(false)
                                : nint.Zero;
                            await _ipcManager.Glamourer.ApplyAllAsync(Logger, handler, glamourerData, applicationId, token).ConfigureAwait(false);
                            if (changes.Key == ObjectKind.MinionOrMount)
                            {
                                await ResolveDeferredMinionRedrawAsync(handler, applicationId, minionDrawObjectBefore, token).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            Logger.LogDebug("[GlamRx] [{applicationId}] Glamourer change flagged for {user} {kind} but no glamourer data present",
                                applicationId, Pair.UserData.AliasOrUID, changes.Key);
                            Mediator.Publish(new DebugLogEventMessage(LogLevel.Debug, "GLAM", $"Glamourer change but no data: {changes.Key}",
                                Uid: Pair.UserData.UID));
                            if (changes.Key == ObjectKind.MinionOrMount && _pendingDeferredMinionRedrawAddress != nint.Zero)
                            {
                                await ResolveDeferredMinionRedrawAsync(handler, applicationId, nint.Zero, token).ConfigureAwait(false);
                            }
                        }
                        break;

                    case PlayerChanges.Moodles:
                        await _ipcManager.Moodles.SetStatusAsync(handler.Address, charaData.MoodlesData).ConfigureAwait(false);
                        break;

                    case PlayerChanges.PetNames:
                        await _ipcManager.PetNames.SetPlayerData(handler.Address, charaData.PetNamesData).ConfigureAwait(false);
                        break;

                    case PlayerChanges.BypassEmote:
                        // BypassEmote is ONLY applied via fast-path (BypassEmoteUpdateMessage)
                        // Never apply from stored character data to prevent re-execution on reload
                        Logger.LogDebug("Skipping BypassEmote slow-path apply - only fast-path is allowed");
                        break;

                    case PlayerChanges.ForcedRedraw:
                        if (changes.Key is ObjectKind.MinionOrMount or ObjectKind.Pet or ObjectKind.Companion
                            && ShouldLogMinionReapplyDebug($"forced-redraw:{changes.Key}"))
                        {
                            var hasFiles = charaData.FileReplacements.TryGetValue(changes.Key, out var replacements) && replacements.Count > 0;
                            Logger.LogDebug("{tag} Forced redraw for {user} {objectKind} (hasFileReplacements={hasFiles}, collection={collection})",
                                SyncProgressTag, Pair.UserData.AliasOrUID, changes.Key, hasFiles, _penumbraCollection);
                            PublishMinionDebug($"Forced redraw: {changes.Key}", $"hasFileReplacements={hasFiles} collection={_penumbraCollection}");
                        }
                        if (changes.Key == ObjectKind.MinionOrMount
                            && _penumbraCollection != Guid.Empty
                            && charaData.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var minionReplacements)
                            && minionReplacements.Count > 0)
                        {
                            await EnsureMinionCollectionBindingsAsync(handler.Address).ConfigureAwait(false);
                        }
                        redrawTracking.MarkRequested();
                        if (IsDutyCombatNoRedrawModeActive())
                        {
                            redrawTracking.MarkSuppressed();
                        }
                        else
                        {
                            await _ipcManager.Penumbra.RedrawAsync(Logger, handler, applicationId, token, forceRedrawIfDisabled).ConfigureAwait(false);
                            redrawTracking.MarkTriggered();
                            if (changes.Key == ObjectKind.Player)
                            {
                                redrawTracking.MarkPlayerObjectRedrawn();
                            }
                        }
                        break;

                    default:
                        break;
                }
                token.ThrowIfCancellationRequested();
            }

            if (changes.Key == ObjectKind.MinionOrMount)
            {
                // The visible state matches the data when the file replacements are either absent,
                // were (re)written this pass, or did not change in this push - unchanged files keep
                // the previously written temp mods, which are keyed by game path and content.
                var hasMinionFiles = charaData.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var appliedReplacements)
                    && appliedReplacements.Count > 0;
                var filesStateConsistent = !hasMinionFiles
                    || filesApplied
                    || !changes.Value.Contains(PlayerChanges.ModFiles);
                if (filesStateConsistent)
                {
                    MarkMinionApplicationCurrent(handler.Address, handler.Name, charaData,
                        filesApplied ? "application-files" : "application");
                }
            }

        }
        finally
        {
            if (handler != _charaHandler) handler.Dispose();
        }
    }

    private static bool AreComponentHashesEqual(CharacterData newData, CharacterData? cachedData)
    {
        if (cachedData == null) return false;
        return string.Equals(newData.PenumbraHash.Value, cachedData.PenumbraHash.Value, StringComparison.Ordinal)
            && string.Equals(newData.GlamourerHash.Value, cachedData.GlamourerHash.Value, StringComparison.Ordinal)
            && string.Equals(newData.RestHash.Value, cachedData.RestHash.Value, StringComparison.Ordinal);
    }

    private static bool ArePenumbraHashesEqual(CharacterData newData, CharacterData? cachedData)
    {
        if (cachedData == null) return false;
        return string.Equals(newData.PenumbraHash.Value, cachedData.PenumbraHash.Value, StringComparison.Ordinal);
    }

    private static bool HasPenumbraModData(CharacterData data)
    {
        if (!string.IsNullOrEmpty(data.ManipulationData)) return true;
        foreach (var replacements in data.FileReplacements.Values)
        {
            if (replacements.Count > 0) return true;
        }
        return false;
    }

    private static bool AreDataHashesEqual(CharacterData newData, CharacterData? cachedData)
    {
        if (cachedData == null) return false;
        var newHash = newData.DataHash?.Value;
        var oldHash = cachedData.DataHash?.Value;
        if (string.IsNullOrEmpty(newHash) || string.IsNullOrEmpty(oldHash))
        {
            return false;
        }

        return string.Equals(newHash, oldHash, StringComparison.Ordinal);
    }

    private static bool AreDataHashesEqual(CharacterData newData, string? dataHash)
    {
        if (string.IsNullOrEmpty(dataHash))
        {
            return false;
        }

        var newHash = newData.DataHash?.Value;
        if (string.IsNullOrEmpty(newHash))
        {
            return false;
        }

        return string.Equals(newHash, dataHash, StringComparison.Ordinal);
    }

    private static bool HasMinionData(CharacterData data)
    {
        if (data.CustomizePlusData.TryGetValue(ObjectKind.MinionOrMount, out var customizeData) && !string.IsNullOrEmpty(customizeData))
        {
            return true;
        }

        if (data.GlamourerData.TryGetValue(ObjectKind.MinionOrMount, out var glamourerData) && !string.IsNullOrEmpty(glamourerData))
        {
            return true;
        }

        if (data.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var replacements) && replacements.Count > 0)
        {
            return true;
        }

        return false;
    }

    private void UpdateLastKnownMinionData(CharacterData data)
    {
        if (HasMinionData(data))
        {
            _lastKnownMinionData = data;
            RefreshMinionFileOverrides(data);
        }
    }

    private void RefreshMinionFileOverrides(CharacterData data)
    {
        if (!data.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var minionReplacements) || minionReplacements.Count == 0)
        {
            _lastKnownMinionOverrideHash = null;
            _lastKnownMinionFileOverrides.Clear();
            _lastKnownMinionScdOverrides.Clear();
            _soundRepairOverrides.Clear();
            return;
        }

        var minionHash = ComputeMinionDataHash(minionReplacements);
        if (string.Equals(_lastKnownMinionOverrideHash, minionHash, StringComparison.Ordinal)
            && !_lastKnownMinionFileOverrides.IsEmpty)
        {
            return;
        }

        _lastKnownMinionOverrideHash = minionHash;
        _lastKnownMinionFileOverrides.Clear();
        _lastKnownMinionScdOverrides.Clear();
        _soundRepairOverrides.Clear();

        var missingFiles = TryCalculateModdedDictionary(Guid.NewGuid(), data, out var moddedPaths, CancellationToken.None);
        if (missingFiles.Count > 0 || moddedPaths.Count == 0)
        {
            return;
        }

        RegisterMinionFileOverrideEntries(data, moddedPaths);

        if (_ipcManager.Penumbra.APIAvailable && !_dalamudUtil.IsInCutscene && !_dalamudUtil.IsInGpose)
        {
            var tempMods = new Dictionary<string, string>(_lastKnownMinionFileOverrides, StringComparer.Ordinal);
            _ = Task.Run(async () =>
            {
                try
                {
                    await ApplyMinionTempModsToCollectionAsync(tempMods).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "Minion temp mods preapply failed for {this}", this);
                }
            });
        }
    }

    // sound loads are not reliably attributed to the minion object on the sender side -
    // depending on load context the same scd can arrive inside the player file replacements.
    // on the receiver the game resolves those loads in the pair minion's context though,
    // so the redirect is needed in the minion collection regardless of which object kind carried it.
    private static bool ShouldIncludeInMinionOverrides(string normalizedGamePath, HashSet<string> minionGamePaths, HashSet<string> playerGamePaths)
    {
        if (minionGamePaths.Contains(normalizedGamePath)) return true;
        return normalizedGamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)
            && playerGamePaths.Contains(normalizedGamePath);
    }

    private void RegisterMinionFileOverrideEntries(CharacterData data, Dictionary<(string GamePath, string? Hash), string> moddedPaths)
    {
        var minionGamePaths = GetNormalizedGamePathsForObjectKind(data, ObjectKind.MinionOrMount);
        var playerGamePaths = GetNormalizedGamePathsForObjectKind(data, ObjectKind.Player);
        foreach (var entry in moddedPaths)
        {
            var normalizedGamePath = entry.Key.GamePath.Replace('\\', '/').ToLowerInvariant();
            if (!ShouldIncludeInMinionOverrides(normalizedGamePath, minionGamePaths, playerGamePaths))
                continue;
            _lastKnownMinionFileOverrides[normalizedGamePath] = entry.Value;
            if (normalizedGamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
            {
                _lastKnownMinionScdOverrides[normalizedGamePath] = entry.Value;
            }
        }
    }

    private static string ComputeMinionDataHash(List<FileReplacementData> minionReplacements)
    {
        if (minionReplacements == null || minionReplacements.Count == 0) return string.Empty;
        var builder = new System.Text.StringBuilder();
        foreach (var item in minionReplacements.OrderBy(x => x.Hash, StringComparer.Ordinal))
        {
            builder.Append(item.Hash).Append('\u001f');
            if (item.GamePaths != null)
            {
                foreach (var path in item.GamePaths.OrderBy(x => x, StringComparer.Ordinal))
                {
                    builder.Append(path).Append('\u001e');
                }
            }
            builder.Append(item.FileSwapPath).Append('\u001d');
        }
        return ComputeStableContentHash(builder.ToString());
    }

    private static string ComputeStableContentHash(string content)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes);
    }

    private static HashSet<string> GetNormalizedGamePathsForObjectKind(CharacterData data, ObjectKind objectKind)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!data.FileReplacements.TryGetValue(objectKind, out var replacements))
        {
            return result;
        }

        foreach (var replacement in replacements)
        {
            if (replacement.GamePaths == null) continue;
            foreach (var gamePath in replacement.GamePaths)
            {
                if (!string.IsNullOrEmpty(gamePath))
                {
                    result.Add(gamePath.Replace('\\', '/').ToLowerInvariant());
                }
            }
        }
        return result;
    }

    private static string? ComputeMinionContentHash(CharacterData? data)
    {
        if (data == null || !HasMinionData(data))
        {
            return null;
        }

        var builder = new System.Text.StringBuilder();
        if (data.GlamourerData.TryGetValue(ObjectKind.MinionOrMount, out var glamourerData))
        {
            builder.Append(glamourerData ?? string.Empty).Append('\u001f');
        }
        if (data.CustomizePlusData.TryGetValue(ObjectKind.MinionOrMount, out var customizeData))
        {
            builder.Append(customizeData ?? string.Empty).Append('\u001f');
        }
        if (data.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var replacements))
        {
            builder.Append(ComputeMinionDataHash(replacements));
        }
        return ComputeStableContentHash(builder.ToString());
    }

    private bool IsMinionApplicationAlreadyCurrent(nint address, string observedName, CharacterData data, out string? contentHash)
    {
        contentHash = ComputeMinionContentHash(data);
        if (contentHash == null
            || address == nint.Zero
            || address != _lastSuccessfullyAppliedMinionAddress
            || !string.Equals(contentHash, _lastSuccessfullyAppliedMinionContentHash, StringComparison.Ordinal))
        {
            return false;
        }

        var effectiveName = !string.IsNullOrEmpty(observedName) ? observedName : _lastObservedMinionName;
        return string.Equals(effectiveName, _lastSuccessfullyAppliedMinionName, StringComparison.Ordinal);
    }

    private void MarkMinionApplicationCurrent(nint address, string observedName, CharacterData data, string reason)
    {
        var contentHash = ComputeMinionContentHash(data);
        var effectiveName = !string.IsNullOrEmpty(observedName) ? observedName : _lastObservedMinionName;
        if (contentHash == null || address == nint.Zero || string.IsNullOrEmpty(effectiveName))
        {
            return;
        }

        _lastSuccessfullyAppliedMinionAddress = address;
        _lastSuccessfullyAppliedMinionName = effectiveName;
        _lastSuccessfullyAppliedMinionContentHash = contentHash;
        if (ShouldLogMinionReapplyDebug("minion-application-current:" + reason))
        {
            Logger.LogDebug("{tag} Minion application marked current for {user}: name={name} contentHash={contentHash} reason={reason} address={address:X}",
                SyncProgressTag, Pair.UserData.AliasOrUID, effectiveName, contentHash, reason, address);
            PublishMinionDebug("Minion application marked current",
                $"name={effectiveName} contentHash={contentHash} reason={reason} address={address:X}");
        }
    }

    private async Task<string> GetPersistentMinionCacheOwnerKeyAsync()
    {
        return await _dalamudUtil.RunOnFrameworkThread(() =>
            _dalamudUtil.GetPlayerName() + "_" + _dalamudUtil.GetHomeWorldId().ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
    }

    private bool ArePersistentMinionFilesAvailable(CharacterData data)
    {
        if (!data.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var replacements) || replacements.Count == 0)
        {
            return true;
        }

        foreach (var replacement in replacements)
        {
            if (!string.IsNullOrEmpty(replacement.Hash)
                && _fileDbManager.GetFileCacheByHash(replacement.Hash) == null)
            {
                return false;
            }
        }

        return true;
    }

    private void StartPersistentMinionCacheLoad()
    {
        if (Interlocked.Exchange(ref _persistentMinionCacheLoadStarted, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var ownerKey = await GetPersistentMinionCacheOwnerKeyAsync().ConfigureAwait(false);
                var storedEntries = await _dalamudUtil.RunOnFrameworkThread(() =>
                {
                    if (!_pairCharacterCacheConfigService.Current.PairMinionMountDataCache.TryGetValue(ownerKey, out var ownerCache)
                        || !ownerCache.TryGetValue(Pair.UserData.UID, out var typedCache))
                    {
                        return null;
                    }

                    return typedCache.ToList();
                }).ConfigureAwait(false);
                if (storedEntries == null)
                {
                    return;
                }

                var loaded = 0;
                var skippedMissingFiles = 0;
                foreach (var entry in storedEntries)
                {
                    if (string.IsNullOrEmpty(entry.Key)
                        || entry.Key.StartsWith("object:", StringComparison.Ordinal)
                        || entry.Value.CharacterData == null
                        || !HasMinionData(entry.Value.CharacterData))
                    {
                        continue;
                    }

                    if (!ArePersistentMinionFilesAvailable(entry.Value.CharacterData))
                    {
                        skippedMissingFiles++;
                        continue;
                    }

                    if (entry.Key.StartsWith("type:", StringComparison.Ordinal))
                    {
                        _minionDataByTypeKey[entry.Key] = CreateMinionOnlyPersistentSnapshot(entry.Value.CharacterData);
                    }
                    else
                    {
                        _minionDataByObservedName[entry.Key] = CreateMinionOnlyPersistentSnapshot(entry.Value.CharacterData);
                    }
                    loaded++;
                }

                Logger.LogDebug("{tag} Persistent minion/mount cache loaded for {user}: loaded={loaded} skippedMissingFiles={skipped} stored={stored}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, loaded, skippedMissingFiles, storedEntries.Count);
                PublishMinionDebug("Persistent minion/mount cache loaded",
                    $"loaded={loaded} skippedMissingFiles={skippedMissingFiles} stored={storedEntries.Count}");
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Persistent minion/mount cache load failed for {user}", Pair.UserData.AliasOrUID);
            }
        });
    }

    private static CharacterData CreateMinionOnlyPersistentSnapshot(CharacterData data)
    {
        var snapshot = data.DeepClone();
        foreach (var key in snapshot.CustomizePlusData.Keys.Where(k => k != ObjectKind.MinionOrMount).ToList())
        {
            snapshot.CustomizePlusData.Remove(key);
        }
        foreach (var key in snapshot.GlamourerData.Keys.Where(k => k != ObjectKind.MinionOrMount).ToList())
        {
            snapshot.GlamourerData.Remove(key);
        }
        foreach (var key in snapshot.FileReplacements.Keys.Where(k => k != ObjectKind.MinionOrMount).ToList())
        {
            snapshot.FileReplacements.Remove(key);
        }

        snapshot.HeelsData = string.Empty;
        snapshot.HonorificData = string.Empty;
        snapshot.MoodlesData = string.Empty;
        snapshot.PetNamesData = string.Empty;
        snapshot.HasBypassEmote = false;
        return snapshot;
    }

    private static bool IsMinionOnlyPersistentSnapshot(CharacterData data)
    {
        return SnapshotKeysAreMinionOnly(data);

        static bool SnapshotKeysAreMinionOnly(CharacterData snapshot)
        {
            return snapshot.CustomizePlusData.Keys.All(k => k == ObjectKind.MinionOrMount)
                && snapshot.GlamourerData.Keys.All(k => k == ObjectKind.MinionOrMount)
                && snapshot.FileReplacements.Keys.All(k => k == ObjectKind.MinionOrMount)
                && string.IsNullOrEmpty(snapshot.HeelsData)
                && string.IsNullOrEmpty(snapshot.HonorificData)
                && string.IsNullOrEmpty(snapshot.MoodlesData)
                && string.IsNullOrEmpty(snapshot.PetNamesData)
                && !snapshot.HasBypassEmote;
        }
    }

    private enum PersistentMinionCacheStoreStatus
    {
        Stored,
        Unchanged,
        Outdated
    }

    private void PersistObservedMinionData(string minionName, CharacterData data)
    {
        if (string.IsNullOrEmpty(minionName)
            || minionName.StartsWith("object:", StringComparison.Ordinal))
        {
            return;
        }

        if (!HasMinionData(data))
        {
            // mod-free wire truth must evict any stale modded snapshot from the persistent
            // cache: it would re-seed the type cache with removed mods after every restart
            // or zoning and reapply content the sender no longer carries.
            RemovePersistentMinionData(minionName);
            return;
        }

        var contentHash = ComputeMinionContentHash(data);
        if (contentHash == null)
        {
            return;
        }

        var snapshot = CreateMinionOnlyPersistentSnapshot(data);
        var confirmedAtUtc = DateTimeOffset.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                var ownerKey = await GetPersistentMinionCacheOwnerKeyAsync().ConfigureAwait(false);
                var result = await _dalamudUtil.RunOnFrameworkThread(() =>
                {
                    var root = _pairCharacterCacheConfigService.Current.PairMinionMountDataCache;
                    if (!root.TryGetValue(ownerKey, out var ownerCache))
                    {
                        root[ownerKey] = ownerCache = new Dictionary<string, Dictionary<string, PairCharacterCacheConfig.CachedMinionMountData>>(StringComparer.Ordinal);
                    }
                    if (!ownerCache.TryGetValue(Pair.UserData.UID, out var typedCache))
                    {
                        ownerCache[Pair.UserData.UID] = typedCache = new Dictionary<string, PairCharacterCacheConfig.CachedMinionMountData>(StringComparer.Ordinal);
                    }

                    if (typedCache.TryGetValue(minionName, out var existing))
                    {
                        if (string.Equals(existing.ContentHash, contentHash, StringComparison.Ordinal)
                            && existing.CharacterData != null
                            && IsMinionOnlyPersistentSnapshot(existing.CharacterData))
                        {
                            return (PersistentMinionCacheStoreStatus.Unchanged, typedCache.Count);
                        }

                        if (existing.LastConfirmedUtc > confirmedAtUtc)
                        {
                            return (PersistentMinionCacheStoreStatus.Outdated, typedCache.Count);
                        }
                    }

                    typedCache[minionName] = new PairCharacterCacheConfig.CachedMinionMountData
                    {
                        CharacterData = snapshot,
                        ContentHash = contentHash,
                        LastConfirmedUtc = confirmedAtUtc
                    };

                    if (typedCache.Count > MaxPersistentMinionTypesPerPair)
                    {
                        foreach (var key in typedCache.OrderBy(kvp => kvp.Value.LastConfirmedUtc).Take(typedCache.Count - MaxPersistentMinionTypesPerPair).Select(kvp => kvp.Key).ToList())
                        {
                            typedCache.Remove(key);
                        }
                    }

                    return (PersistentMinionCacheStoreStatus.Stored, typedCache.Count);
                }).ConfigureAwait(false);

                if (result.Item1 == PersistentMinionCacheStoreStatus.Unchanged)
                {
                    if (ShouldLogMinionReapplyDebug("minion-persistent-cache:unchanged"))
                    {
                        Logger.LogDebug("{tag} Persistent minion/mount cache unchanged for {user}: name={name} contentHash={contentHash}",
                            SyncProgressTag, Pair.UserData.AliasOrUID, minionName, contentHash);
                        PublishMinionDebug("Persistent minion/mount cache unchanged", $"name={minionName} contentHash={contentHash}");
                    }
                    return;
                }

                if (result.Item1 == PersistentMinionCacheStoreStatus.Outdated)
                {
                    Logger.LogDebug("{tag} Persistent minion/mount cache store skipped for {user}: name={name} contentHash={contentHash} newerEntryExists=true",
                        SyncProgressTag, Pair.UserData.AliasOrUID, minionName, contentHash);
                    return;
                }

                _pairCharacterCacheConfigService.Save();
                Logger.LogDebug("{tag} Persistent minion/mount cache stored for {user}: name={name} contentHash={contentHash} entries={entries}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, minionName, contentHash, result.Item2);
                PublishMinionDebug("Persistent minion/mount cache stored", $"name={minionName} contentHash={contentHash} entries={result.Item2}");
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Persistent minion/mount cache store failed for {user}", Pair.UserData.AliasOrUID);
            }
        });
    }

    private void RemovePersistentMinionData(string minionName)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var ownerKey = await GetPersistentMinionCacheOwnerKeyAsync().ConfigureAwait(false);
                var removed = await _dalamudUtil.RunOnFrameworkThread(() =>
                {
                    var root = _pairCharacterCacheConfigService.Current.PairMinionMountDataCache;
                    if (!root.TryGetValue(ownerKey, out var ownerCache)
                        || !ownerCache.TryGetValue(Pair.UserData.UID, out var typedCache))
                    {
                        return false;
                    }
                    return typedCache.Remove(minionName);
                }).ConfigureAwait(false);

                if (removed)
                {
                    _pairCharacterCacheConfigService.Save();
                    Logger.LogDebug("{tag} Persistent minion/mount cache entry evicted for {user}: name={name} reason=mod-free-wire-state",
                        SyncProgressTag, Pair.UserData.AliasOrUID, minionName);
                    PublishMinionDebug("Persistent minion/mount cache entry evicted (mod-free wire state)", $"name={minionName}");
                }
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Persistent minion/mount cache eviction failed for {user}", Pair.UserData.AliasOrUID);
            }
        });
    }

    private static string? GetTypeKeyForData(CharacterData? data)
    {
        if (data == null || data.MinionOrMountTypeId == 0)
        {
            return null;
        }

        return data.MinionOrMountIsMount
            ? "type:mount:" + data.MinionOrMountTypeId
            : "type:minion:" + data.MinionOrMountTypeId;
    }

    private string? ComputeCurrentMinionTypeKey()
    {
        if (PlayerCharacter == nint.Zero)
        {
            return null;
        }

        var identity = _dalamudUtil.GetMinionMountTypeIdentity(PlayerCharacter);
        if (!identity.HasValue || identity.Value.TypeId == 0)
        {
            return null;
        }

        return identity.Value.IsMount
            ? "type:mount:" + identity.Value.TypeId
            : "type:minion:" + identity.Value.TypeId;
    }

    private void RememberTypedMinionData(CharacterData data, string reason)
    {
        var typeKey = GetTypeKeyForData(data);
        if (typeKey == null)
        {
            return;
        }

        // The type cache must track the current truth in both directions: a mod-free snapshot
        // is meaningful state ("this companion type is currently unmodded") and has to overwrite
        // a previously modded entry. Gating on HasMinionData here stranded the stale modded
        // snapshot forever, so the next summon reapplied mods the sender had already removed.
        _minionDataByTypeKey[typeKey] = CreateMinionOnlyPersistentSnapshot(data);
        PersistObservedMinionData(typeKey, data);
        if (ShouldLogMinionReapplyDebug("minion-reapply-data:typed-remember-" + reason))
        {
            Logger.LogDebug("{tag} Remembered typed minion data for {user}: typeKey={typeKey} hash={hash} reason={reason} entries={entries}",
                SyncProgressTag, Pair.UserData.AliasOrUID, typeKey, data.DataHash?.Value ?? "none", reason, _minionDataByTypeKey.Count);
            PublishMinionDebug("Remembered typed minion data", $"typeKey={typeKey} hash={data.DataHash?.Value ?? "none"} reason={reason} entries={_minionDataByTypeKey.Count}");
        }
    }

    /// <summary>
    /// Immutable debug snapshot of the minion/mount correlation state for the diagnostics UI.
    /// Derives the status classification once here so the UI never re-implements correlation logic.
    /// </summary>
    internal global::Sphene.Services.MinionSync.MinionMountPairDebugInfo GetMinionMountDebugSnapshot()
    {
        var objectName = _lastObservedMinionName;
        var objectTypeKey = _lastObservedMinionTypeKey;
        var objectLive = !string.IsNullOrEmpty(objectName);
        var newestDataTypeKey = GetTypeKeyForData(_cachedData);
        var hasAnyMinionData = (_cachedData != null && HasMinionData(_cachedData))
            || (_lastKnownMinionData != null && HasMinionData(_lastKnownMinionData))
            || _minionDataByTypeKey.Count > 0;

        string? desiredHash = null;
        if (objectTypeKey != null
            && _minionDataByTypeKey.TryGetValue(objectTypeKey, out var typedData)
            && HasMinionData(typedData))
        {
            desiredHash = ComputeMinionContentHash(typedData);
        }

        var appliedHash = _lastSuccessfullyAppliedMinionContentHash;
        var awaitingTypeData = _minionTypeDataWait.AwaitingTypeData;

        string status;
        bool mismatch;
        if (!objectLive)
        {
            status = "no object";
            mismatch = false;
        }
        else if (desiredHash != null)
        {
            if (string.Equals(appliedHash, desiredHash, StringComparison.Ordinal))
            {
                status = "in sync";
                mismatch = false;
            }
            else if (_minionReapplyInProgress)
            {
                status = "applying";
                mismatch = true;
            }
            else
            {
                status = "MISMATCH";
                mismatch = true;
            }
        }
        else if ((objectTypeKey != null && newestDataTypeKey != null
            && !string.Equals(objectTypeKey, newestDataTypeKey, StringComparison.Ordinal))
            || awaitingTypeData)
        {
            status = "waiting for typed data";
            mismatch = false;
        }
        else if (!hasAnyMinionData)
        {
            status = "no data";
            mismatch = false;
        }
        else if (newestDataTypeKey == null)
        {
            status = "legacy sender";
            mismatch = false;
        }
        else
        {
            status = "no typed data for object";
            mismatch = false;
        }

        var dataMinionVfxCount = 0;
        var dataMinionHasScd = false;
        if (_cachedData != null && _cachedData.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var minionFileData))
        {
            foreach (var entry in minionFileData)
            {
                if (entry.GamePaths == null) continue;
                foreach (var gamePath in entry.GamePaths)
                {
                    if (gamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)
                        || gamePath.EndsWith(".atex", StringComparison.OrdinalIgnoreCase))
                    {
                        dataMinionVfxCount++;
                        break;
                    }
                    if (gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
                    {
                        dataMinionHasScd = true;
                        break;
                    }
                }
            }
        }
        var dataPlayerHasScd = false;
        if (_cachedData != null && _cachedData.FileReplacements.TryGetValue(ObjectKind.Player, out var playerFileData))
        {
            dataPlayerHasScd = playerFileData.Any(entry
                => entry.GamePaths != null && entry.GamePaths.Any(p => p.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)));
        }
        return new global::Sphene.Services.MinionSync.MinionMountPairDebugInfo(
            Pair.UserData.UID,
            objectLive,
            objectTypeKey,
            objectName ?? string.Empty,
            _minionDataByTypeKey.Count > 0,
            newestDataTypeKey,
            desiredHash,
            appliedHash,
            _lastSuccessfullyAppliedMinionName ?? string.Empty,
            _minionReapplyInProgress,
            awaitingTypeData,
            hasAnyMinionData,
            mismatch,
            status,
            dataMinionVfxCount,
            dataMinionHasScd,
            dataPlayerHasScd,
            _lastKnownMinionFileOverrides.Count,
            !_lastKnownMinionScdOverrides.IsEmpty,
            _lastTempModWriteEntries,
            _lastTempModWriteHadScd,
            _lastTempModWriteUtc,
            _lastMinionWriteBlockReason,
            _lastMinionWriteBlockUtc,
            _lastMinionModFilesPassUtc,
            _lastMinionModFilesPassHadData,
            _lastScdLoadUtc,
            _lastScdLoadResolvedToMod,
            _lastScdLoadWasPlayerAttributed,
            _lastScdLoadGamePath,
            SnapshotRecentScdLoads());
    }

    private List<global::Sphene.Services.MinionSync.MinionScdLoadObservation> SnapshotRecentScdLoads()
    {
        lock (_recentScdLoadsLock)
        {
            return new List<global::Sphene.Services.MinionSync.MinionScdLoadObservation>(_recentScdLoads);
        }
    }

    private bool IsReapplySnapshotSuperseded(CharacterData reapplyData)
    {
        var reapplyTypeKey = GetTypeKeyForData(reapplyData);
        if (reapplyTypeKey == null || !string.Equals(GetTypeKeyForData(_cachedData), reapplyTypeKey, StringComparison.Ordinal))
        {
            return false;
        }

        var wireContentHash = ComputeMinionContentHash(_cachedData);
        var reapplyContentHash = ComputeMinionContentHash(reapplyData);
        return wireContentHash != null
            && reapplyContentHash != null
            && !string.Equals(wireContentHash, reapplyContentHash, StringComparison.Ordinal);
    }

    private void RememberObservedMinionData(CharacterData data, string reason, string minionName, DateTime receiptUtc)
    {
        if (string.IsNullOrEmpty(minionName) || !HasMinionData(data))
        {
            return;
        }

        var contentHash = ComputeMinionContentHash(data);
        if (!_minionTypeDataWait.ShouldStoreObservedData(contentHash, receiptUtc))
        {
            if (ShouldLogMinionReapplyDebug("minion-reapply-data:skip-stale-store"))
            {
                Logger.LogDebug("{tag} Not storing possibly stale minion data for {user}: name={name} hash={hash} reason={reason}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, minionName, data.DataHash?.Value ?? "none", reason);
                PublishMinionDebug("Skipping possibly stale minion data store", $"name={minionName} hash={data.DataHash?.Value ?? "none"} reason={reason}");
            }
            return;
        }

        _minionDataByObservedName[minionName] = CreateMinionOnlyPersistentSnapshot(data);
        PersistObservedMinionData(minionName, data);
        _minionTypeDataWait.OnDataStored();
        if (ShouldLogMinionReapplyDebug("minion-reapply-data:remember-" + reason))
        {
            Logger.LogDebug("{tag} Remembered minion data for {user}: name={name} hash={hash} reason={reason} entries={entries}",
                SyncProgressTag, Pair.UserData.AliasOrUID, minionName, data.DataHash?.Value ?? "none", reason, _minionDataByObservedName.Count);
            PublishMinionDebug("Remembered minion data", $"name={minionName} hash={data.DataHash?.Value ?? "none"} reason={reason} entries={_minionDataByObservedName.Count}");
        }
    }

    private CharacterData? GetMinionReapplyData(string minionName)
    {
        // Type-exact resolution takes precedence: wire-attributed data is self-describing and
        // never requires observation or hash guessing. A wrong-type application is worse than
        // a temporary vanilla appearance, so when the newest data is proven to belong to a
        // different type the lookup waits for the matching push instead of falling back.
        var typeKey = _lastObservedMinionTypeKey;
        if (typeKey != null)
        {
            if (_minionDataByTypeKey.TryGetValue(typeKey, out var exactTypedData) && HasMinionData(exactTypedData))
            {
                var selectionKey = typeKey + "|" + (exactTypedData.DataHash?.Value ?? "none");
                if (!string.Equals(_lastLoggedTypeExactMinionSelection, selectionKey, StringComparison.Ordinal))
                {
                    _lastLoggedTypeExactMinionSelection = selectionKey;
                    Logger.LogDebug("{tag} Using type-exact minion data for {user}: typeKey={typeKey} hash={hash}",
                        SyncProgressTag, Pair.UserData.AliasOrUID, typeKey, exactTypedData.DataHash?.Value ?? "none");
                    PublishMinionDebug("Using type-exact minion data", $"typeKey={typeKey} hash={exactTypedData.DataHash?.Value ?? "none"}");
                }
                return exactTypedData;
            }

            var cachedTypeKey = GetTypeKeyForData(_cachedData);
            if (cachedTypeKey != null && !string.Equals(cachedTypeKey, typeKey, StringComparison.Ordinal))
            {
                if (ShouldLogMinionReapplyDebug("minion-reapply-data:waiting-typed-push"))
                {
                    Logger.LogDebug("{tag} Waiting for type-matching minion data push for {user}: typeKey={typeKey} dataTypeKey={dataTypeKey}",
                        SyncProgressTag, Pair.UserData.AliasOrUID, typeKey, cachedTypeKey);
                    PublishMinionDebug("Waiting for type-matching minion data push", $"typeKey={typeKey} dataTypeKey={cachedTypeKey}");
                }
                return null;
            }

            if (cachedTypeKey != null && _cachedData != null && HasMinionData(_cachedData))
            {
                return _cachedData;
            }
        }

        if (!string.IsNullOrEmpty(minionName)
            && _minionDataByObservedName.TryGetValue(minionName, out var typedData)
            && HasMinionData(typedData))
        {
            if (ShouldLogMinionReapplyDebug("minion-reapply-data:typed-cache"))
            {
                Logger.LogDebug("{tag} Using typed minion data cache for {user}: name={name} hash={hash}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, minionName, typedData.DataHash?.Value ?? "none");
                PublishMinionDebug("Using typed minion data cache", $"name={minionName} hash={typedData.DataHash?.Value ?? "none"}");
            }
            return typedData;
        }

        if (_minionTypeDataWait.AwaitingTypeData)
        {
            var currentContentHash = ComputeMinionContentHash(_cachedData);
            if (_minionTypeDataWait.ShouldWaitForTypeData(DateTime.UtcNow, currentContentHash))
            {
                if (ShouldLogMinionReapplyDebug("minion-reapply-data:waiting-type-data"))
                {
                    Logger.LogDebug("{tag} Waiting for type-matching minion data for {user}: name={name} currentHash={hash}",
                        SyncProgressTag, Pair.UserData.AliasOrUID, minionName, _cachedData?.DataHash?.Value ?? "none");
                    PublishMinionDebug("Waiting for type-matching minion data", $"name={minionName} currentHash={_cachedData?.DataHash?.Value ?? "none"}");
                }
                return null;
            }

            if (_minionTypeDataWait.TryMarkWaitTimedOut(DateTime.UtcNow, currentContentHash))
            {
                // The awaiting state intentionally survives the timeout: the fallback below is
                // only a transient best-effort application. Its content is still unproven for
                // the new type and must never be stored as type-specific data.
                Logger.LogWarning("{tag} No type-matching minion data for {user}: name={name} currentHash={hash}; using unproven fallback data (appearance may be vanilla or wrong type)",
                    SyncProgressTag, Pair.UserData.AliasOrUID, minionName, _cachedData?.DataHash?.Value ?? "none");
                PublishMinionDebug("Type-matching minion data wait timed out", $"name={minionName} currentHash={_cachedData?.DataHash?.Value ?? "none"}");
            }
        }

        if (_cachedData != null && HasMinionData(_cachedData))
        {
            if (ShouldLogMinionReapplyDebug("minion-reapply-data:current-cache"))
            {
                Logger.LogDebug("{tag} Using current character data as minion reapply data for {user}: name={name} hash={hash}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, minionName, _cachedData.DataHash?.Value ?? "none");
                PublishMinionDebug("Using current character data for minion", $"name={minionName} hash={_cachedData.DataHash?.Value ?? "none"}");
            }
            return _cachedData;
        }

        if (_lastKnownMinionData != null && HasMinionData(_lastKnownMinionData))
        {
            if (ShouldLogMinionReapplyDebug("minion-reapply-data:last-known"))
            {
                Logger.LogDebug("{tag} Using last-known minion data for {user}: name={name} hash={hash}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, minionName, _lastKnownMinionData.DataHash?.Value ?? "none");
                PublishMinionDebug("Using last-known minion data", $"name={minionName} hash={_lastKnownMinionData.DataHash?.Value ?? "none"}");
            }
            return _lastKnownMinionData;
        }

        return null;
    }

    // Companion model resources stream in late on the sender - observed in live logs: vfx enter
    // the build seconds before mdl/mtrl/tex do (visibility-dependent loading). the first
    // application for an object can therefore run on data that still lacks the resident set, and
    // resident resources never re-request while the object lives, so without a follow-up write
    // pass the object keeps the vanilla model forever. the written collection state grows
    // monotonically, so this gate closes for good once the follow-up pass landed - flapping
    // lazy content never reopens it.
    private bool HasUnappliedResidentMinionPaths(string minionName)
    {
        var data = GetMinionReapplyData(minionName);
        if (data != null && data.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var replacements))
        {
            foreach (var replacement in replacements)
            {
                if (replacement.GamePaths == null) continue;
                foreach (var gamePath in replacement.GamePaths)
                {
                    if (string.IsNullOrEmpty(gamePath) || IsLazyLoadLeafType(gamePath)) continue;
                    if (!_lastLoadedMinionCollectionPaths.ContainsKey(NormalizeCollectionGamePath(gamePath)))
                    {
                        return true;
                    }
                }
            }
        }

        // the override registry is the accumulated write input across receipts and types - a
        // resident path sitting there unwritten is the same convergence gap even when the
        // current receipt snapshot does not carry it (sender-side content can fluctuate while
        // companion resources stream in and out).
        foreach (var registered in _lastKnownMinionFileOverrides.Keys)
        {
            if (IsLazyLoadLeafType(registered)) continue;
            if (!_lastLoadedMinionCollectionPaths.ContainsKey(registered))
            {
                return true;
            }
        }

        return false;
    }

    private Task DownloadAndApplyCharacter(Guid applicationBase, CharacterData charaData, Dictionary<ObjectKind, HashSet<PlayerChanges>> updatedData, bool forceApplyCustomization, bool forceRedrawIfDisabled, MinionReceiptContext receiptContext)
    {
        if (!updatedData.Any())
        {
            if (forceApplyCustomization && _charaHandler != null)
            {
                Logger.LogDebug("[BASE-{appBase}] No diff updates but forceApplyCustomization=true, injecting ForcedRedraw for {obj}", applicationBase, this);
                updatedData[ObjectKind.Player] = [PlayerChanges.ForcedRedraw];
            }
            else
            {
                Logger.LogDebug("[BASE-{appBase}] Nothing to update for {obj}", applicationBase, this);
                _cachedData = charaData;
                UpdateLastKnownMinionData(charaData);
                RememberTypedMinionData(charaData, "receipt-no-update");
                if (_charaHandler != null)
                {
                    _lastSuccessfullyAppliedPenumbraHash = charaData.PenumbraHash.Value;
                    _lastSuccessfullyAppliedGlamourerHash = charaData.GlamourerHash.Value;
                    _lastSuccessfullyAppliedRestHash = charaData.RestHash.Value;
                _lastSuccessfullyAppliedDataHash = charaData.DataHash?.Value;
                    _lastSuccessfullyAppliedCharacterAddress = _charaHandler.Address;
                }
                Mediator.Publish(new CharacterDataApplicationCompletedMessage(PlayerName ?? string.Empty, Pair.UserData.UID, applicationBase, true, charaData.DataHash?.Value));
                return Task.CompletedTask;
            }
        }

        if (_dalamudUtil.IsInCombatOrPerforming && !IsDutyCombatNoRedrawModeActive())
        {
            Logger.LogDebug("{tag} Apply deferred: user={user} hash={hash} reason=combat",
                SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null");
            _dataReceivedInDowntime = new(applicationBase, charaData, forceApplyCustomization);
            return Task.CompletedTask;
        }

        var updateModdedPaths = updatedData.Values.Any(v => v.Any(p => p == PlayerChanges.ModFiles));
        var updateManip = updatedData.Values.Any(v => v.Any(p => p == PlayerChanges.ModManip));
        Logger.LogDebug("{tag} Apply pipeline start: user={user} hash={hash} updates={updates} modFiles={modFiles} manip={manip}",
            SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null", updatedData.Count, updateModdedPaths, updateManip);

        _downloadCancellationTokenSource = _downloadCancellationTokenSource?.CancelRecreate() ?? new CancellationTokenSource();
        var downloadToken = _downloadCancellationTokenSource.Token;

        Task? pipelineTask = null;
        pipelineTask = Task.Run(async () =>
        {
            try
            {
                await DownloadAndApplyCharacterAsync(applicationBase, charaData, updatedData, updateModdedPaths, updateManip, forceApplyCustomization, forceRedrawIfDisabled, downloadToken, receiptContext).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Logger.LogDebug("{tag} Apply pipeline cancelled: user={user} hash={hash}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null");
                Logger.LogDebug("DownloadAndApplyCharacterAsync was cancelled for {obj}", this);
            }
            catch (Exception ex)
            {
                Logger.LogDebug("{tag} Apply pipeline failed: user={user} hash={hash} type={type} message={message}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null", ex.GetType().Name, ex.Message);
                Logger.LogWarning(ex, "Error in DownloadAndApplyCharacterAsync for {obj}: {message}", this, ex.Message);
                Mediator.Publish(new DebugLogEventMessage(LogLevel.Error, "APPLY",
                    "Apply pipeline failed",
                    Uid: Pair.UserData.UID,
                    Details: ex.ToString()));
                
                // Publish failure message to notify other components
                Mediator.Publish(new CharacterDataApplicationCompletedMessage(PlayerName ?? string.Empty, Pair.UserData.UID, applicationBase, false, charaData.DataHash?.Value,
                    Sphene.API.Dto.User.AcknowledgmentErrorCode.ApplyFailed, ex.Message));
            }
            finally
            {
                ProcessPendingCoalescedApply();
                if (ReferenceEquals(_applyPipelineTask, pipelineTask))
                {
                    _applyPipelineTask = null;
                    _inProgressPipelineDataHash = null;
                }
            }
        });
        return pipelineTask;
    }

    private Task? _pairDownloadTask;

    private async Task DownloadAndApplyCharacterAsync(Guid applicationBase, CharacterData charaData, Dictionary<ObjectKind, HashSet<PlayerChanges>> updatedData,
        bool updateModdedPaths, bool updateManip, bool forceApplyCustomization, bool forceRedrawIfDisabled, CancellationToken downloadToken, MinionReceiptContext receiptContext)
    {
        Logger.LogDebug("{tag} Apply pipeline enter: user={user} hash={hash} modFiles={modFiles} manip={manip}",
            SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null", updateModdedPaths, updateManip);
        Dictionary<(string GamePath, string? Hash), string> moddedPaths = [];

        List<FileReplacementData> toDownloadReplacements = [];
        if (updateModdedPaths)
        {
            int attempts = 0;
            toDownloadReplacements = TryCalculateModdedDictionary(applicationBase, charaData, out moddedPaths, downloadToken);
            Logger.LogDebug("{tag} Modded paths calculated: user={user} hash={hash} missingFiles={missing} paths={paths}",
                SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null", toDownloadReplacements.Count, moddedPaths.Count);

            while (toDownloadReplacements.Count > 0 && attempts++ <= 10 && !downloadToken.IsCancellationRequested)
            {
                if (_pairDownloadTask != null && !_pairDownloadTask.IsCompleted)
                {
                    Logger.LogDebug("[BASE-{appBase}] Finishing prior running download task for player {name}, {kind}", applicationBase, PlayerName, updatedData);
                    await _pairDownloadTask.ConfigureAwait(false);
                }

                Logger.LogDebug("[BASE-{appBase}] Downloading missing files for player {name}, {kind}", applicationBase, PlayerName, updatedData);

                Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairHandler), EventSeverity.Informational,
                    $"Starting download for {toDownloadReplacements.Count} files")));
                Mediator.Publish(new DebugLogEventMessage(LogLevel.Information, "DL",
                    $"Starting download batch (files={toDownloadReplacements.Count})",
                    Uid: Pair.UserData.UID,
                    Details: $"applicationBase={applicationBase}"));
                var toDownloadFiles = await _downloadManager.InitiateDownloadList(_charaHandler!, toDownloadReplacements, downloadToken).ConfigureAwait(false);
                Logger.LogDebug("{tag} Download batch: user={user} hash={hash} missingFiles={count}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null", toDownloadFiles.Count);

                if (!_playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(this, charaData, toDownloadFiles))
                {
                    Logger.LogDebug("{tag} Download paused: user={user} hash={hash} reason=performance",
                        SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null");
                    Mediator.Publish(new DebugLogEventMessage(LogLevel.Warning, "DL",
                        "Download paused (performance thresholds)",
                        Uid: Pair.UserData.UID,
                        Details: $"applicationBase={applicationBase}"));
                    _downloadManager.ClearDownload();
                    return;
                }

                _pairDownloadTask = Task.Run(async () => await _downloadManager.DownloadFiles(_charaHandler!, toDownloadReplacements, downloadToken).ConfigureAwait(false));

                await _pairDownloadTask.ConfigureAwait(false);
                Mediator.Publish(new DebugLogEventMessage(LogLevel.Information, "DL",
                    "Download batch completed",
                    Uid: Pair.UserData.UID,
                    Details: $"applicationBase={applicationBase}"));

                if (downloadToken.IsCancellationRequested)
                {
                    Logger.LogTrace("[BASE-{appBase}] Detected cancellation", applicationBase);
                    return;
                }

                toDownloadReplacements = TryCalculateModdedDictionary(applicationBase, charaData, out moddedPaths, downloadToken);

                if (toDownloadReplacements.TrueForAll(c => _downloadManager.ForbiddenTransfers.Exists(f => string.Equals(f.Hash, c.Hash, StringComparison.Ordinal))))
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromSeconds(2), downloadToken).ConfigureAwait(false);
            }

            if (toDownloadReplacements.Count > 0)
            {
                var missingSummary = BuildMissingFilesSummary(charaData, toDownloadReplacements);
                Mediator.Publish(new RequestRemoteCharacterDataRefreshMessage(Pair.UserData, charaData.DataHash?.Value, missingSummary.Summary));
                if (missingSummary.HasPlayerMissing)
                {
                    Logger.LogWarning("[BASE-{appBase}] Missing {count} files after download attempts for player {name}, {kind}", applicationBase, toDownloadReplacements.Count, PlayerName, updatedData);
                    Logger.LogDebug("{tag} Download failed: user={user} hash={hash} missingFiles={count}",
                        SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null", toDownloadReplacements.Count);
                    Mediator.Publish(new DebugLogEventMessage(LogLevel.Warning, "DL",
                        $"Download failed (missing files={toDownloadReplacements.Count})",
                        Uid: Pair.UserData.UID,
                        Details: $"applicationBase={applicationBase} {missingSummary.Summary}{Environment.NewLine}{missingSummary.Details}"));
                    Mediator.Publish(new CharacterDataApplicationCompletedMessage(PlayerName ?? string.Empty, Pair.UserData.UID, applicationBase, false, charaData.DataHash?.Value,
                        Sphene.API.Dto.User.AcknowledgmentErrorCode.DownloadFailed, $"Missing player files after download attempts: {toDownloadReplacements.Count}"));
                    return;
                }

                Logger.LogWarning("[BASE-{appBase}] Missing {count} non-player files after download attempts for player {name}. Continuing with partial apply.", applicationBase, toDownloadReplacements.Count, PlayerName);
                Mediator.Publish(new DebugLogEventMessage(LogLevel.Warning, "DL",
                    $"Download incomplete (missing non-player files={toDownloadReplacements.Count})",
                    Uid: Pair.UserData.UID,
                    Details: $"applicationBase={applicationBase} {missingSummary.Summary}{Environment.NewLine}{missingSummary.Details}"));
                _downloadManager.ClearDownload();
            }

            if (toDownloadReplacements.Count == 0)
            {
                Logger.LogDebug("{tag} Download skipped: user={user} hash={hash} missingFiles=0",
                    SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null");
            }

            try
            {
                if (!await _playerPerformanceService.CheckBothThresholds(this, charaData).ConfigureAwait(false))
                {
                    Logger.LogDebug("{tag} Apply aborted: user={user} hash={hash} reason=performance",
                        SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null");
                    return;
                }
            }
            catch (Exception ex)
            {
                Logger.LogDebug("{tag} Apply performance check failed: user={user} hash={hash} type={type} message={message}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null", ex.GetType().Name, ex.Message);
                Logger.LogWarning(ex, "{tag} Apply performance check failed", SyncProgressTag);
            }
        }

        downloadToken.ThrowIfCancellationRequested();

        CancellationToken appToken;
        try
        {
            appToken = _applicationCancellationTokenSource?.Token ?? CancellationToken.None;
        }
        catch (ObjectDisposedException)
        {
            Logger.LogDebug("{tag} Apply aborted: user={user} hash={hash} reason=appTokenDisposed",
                SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null");
            return;
        }
        while ((!_applicationTask?.IsCompleted ?? false)
               && !downloadToken.IsCancellationRequested
               && !appToken.IsCancellationRequested)
        {
            // block until current application is done
            Logger.LogDebug("[BASE-{appBase}] Waiting for current data application (Id: {id}) for player ({handler}) to finish", applicationBase, _applicationId, PlayerName);
            Logger.LogDebug("{tag} Apply waiting: user={user} hash={hash} appId={appId}",
                SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null", _applicationId);
            await Task.Delay(250).ConfigureAwait(false);
        }

        if (downloadToken.IsCancellationRequested || appToken.IsCancellationRequested)
        {
            Logger.LogDebug("{tag} Apply aborted: user={user} hash={hash} reason=cancellation",
                SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null");
            return;
        }

        // The registry must follow the wire state in both directions: additions AND removals.
        // Previously the refresh was gated on non-empty replacements, so a mod removal never
        // cleared the registry and the merge below resurrected the stale redirects into every
        // later write - the receiver kept the removed mod forever. An empty replacement list
        // is meaningful wire truth: the companion is currently unmodded.
        if (updateModdedPaths && charaData.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var minionRepls))
        {
            var minionHash = ComputeMinionDataHash(minionRepls);
            if (!string.Equals(_lastKnownMinionOverrideHash, minionHash, StringComparison.Ordinal))
            {
                var previousKeys = new HashSet<string>(_lastKnownMinionFileOverrides.Keys, StringComparer.OrdinalIgnoreCase);
                _lastKnownMinionFileOverrides.Clear();
                _lastKnownMinionScdOverrides.Clear();
                _soundRepairOverrides.Clear();
                if (minionRepls.Count > 0 && moddedPaths.Count > 0)
                {
                    RegisterMinionFileOverrideEntries(charaData, moddedPaths);
                }
                _lastKnownMinionOverrideHash = minionHash;
                foreach (var key in _lastKnownMinionFileOverrides.Keys)
                {
                    previousKeys.Remove(key);
                }
                var removedResidentKeys = 0;
                foreach (var key in previousKeys)
                {
                    // runtime-resolved leaf types (scd/avfx/atex) converge through their natural
                    // retrigger once the redirect is gone - reconstructing the object for them
                    // only restarts sounds and flickers companions. resident resources (mdl/tex/
                    // material) never re-request while the object lives, so their removal keeps
                    // the modded content visible until one reconstruction.
                    if (!IsRuntimeResolvedLeafType(key))
                    {
                        removedResidentKeys++;
                    }
                }
                if (removedResidentKeys > 0)
                {
                    // at least one previously active resident override vanished from the wire state:
                    // the rewrite drops the redirect, but already-loaded resources keep the
                    // modded content in memory until the object reconstructs.
                    _minionOverrideRemovalPendingRedraw = true;
                    _minionOverrideRemovalPendingRedrawSinceUtc = DateTime.UtcNow;
                    Logger.LogDebug("{tag} Minion override removal detected for {user}: removedKeys={removed} resident={resident} remaining={remaining}",
                        SyncProgressTag, Pair.UserData.AliasOrUID, previousKeys.Count, removedResidentKeys, _lastKnownMinionFileOverrides.Count);
                }
            }
        }

        if (_dalamudUtil.IsInCombatOrPerforming)
        {
            Logger.LogDebug("{tag} Apply deferred: user={user} hash={hash} reason=combat",
                SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null");
            _dataReceivedInDowntime = new(applicationBase, charaData, forceApplyCustomization);
            return;
        }

        if (_dalamudUtil.IsInCutscene || _dalamudUtil.IsInGpose || !_ipcManager.Penumbra.APIAvailable || !_ipcManager.Glamourer.APIAvailable)
        {
            Logger.LogDebug("{tag} Apply deferred: user={user} hash={hash} reason=stateOrApi",
                SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null");
            _cachedData = charaData;
            RememberTypedMinionData(charaData, "receipt-deferred-apply");
            _pendingPenumbraReapply = true;
            return;
        }

        _applicationCancellationTokenSource?.Dispose();
        _applicationCancellationTokenSource = new CancellationTokenSource();
        var token = _applicationCancellationTokenSource.Token;

        Logger.LogDebug("{tag} Apply start: user={user} hash={hash} applicationBase={appBase}",
            SyncProgressTag, Pair.UserData.AliasOrUID, charaData.DataHash?.Value ?? "null", applicationBase);
        _applicationTask = ApplyCharacterDataAsync(applicationBase, charaData, updatedData, updateModdedPaths, updateManip, moddedPaths, forceRedrawIfDisabled, token, receiptContext);
    }

    private sealed class RedrawTracking
    {
        public bool Requested { get; private set; }
        public bool Triggered { get; private set; }
        public bool Suppressed { get; private set; }
        public bool PlayerObjectRedrawn { get; private set; }

        public void MarkPlayerObjectRedrawn() => PlayerObjectRedrawn = true;

        public void MarkRequested() => Requested = true;
        public void MarkTriggered()
        {
            Requested = true;
            Triggered = true;
        }

        public void MarkSuppressed()
        {
            Requested = true;
            Suppressed = true;
        }
    }

    private async Task ApplyCharacterDataAsync(Guid applicationBase, CharacterData charaData, Dictionary<ObjectKind, HashSet<PlayerChanges>> updatedData, bool updateModdedPaths, bool updateManip,
        Dictionary<(string GamePath, string? Hash), string> moddedPaths, bool forceRedrawIfDisabled, CancellationToken token, MinionReceiptContext? receiptContext = null)
    {
        try
        {
            var previousHash = _cachedData?.DataHash?.Value;
            var isDataChange = !(AreComponentHashesEqual(charaData, _cachedData) || AreDataHashesEqual(charaData, _cachedData));
            var isModDataChange = isDataChange
                && (updateModdedPaths || updateManip)
                && HasPenumbraModData(charaData)
                && !ArePenumbraHashesEqual(charaData, _cachedData);
            var redrawTracking = new RedrawTracking();
            _applicationId = Guid.NewGuid();
            Logger.LogDebug("[BASE-{applicationId}] Starting application task for {this}: {appId}", applicationBase, this, _applicationId);

            Logger.LogDebug("{tag} Apply wait draw start: appId={appId} handler={handler}", SyncProgressTag, _applicationId, _charaHandler?.Address ?? nint.Zero);
            await _dalamudUtil.WaitWhileCharacterIsDrawing(Logger, _charaHandler!, _applicationId, 30000, token).ConfigureAwait(false);
            Logger.LogDebug("{tag} Apply wait draw done: appId={appId}", SyncProgressTag, _applicationId);

            token.ThrowIfCancellationRequested();

            var modFileChangesAffectOnlyCompanions = false;
            var playbackRelevantLazyContentChanged = false;

            if (updateModdedPaths)
            {
                // ensure collection is set
                var objIndex = await _dalamudUtil.RunOnFrameworkThread(() => _charaHandler!.GetGameObject()!.ObjectIndex).ConfigureAwait(false);
                await _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, _penumbraCollection, objIndex).ConfigureAwait(false);

                PlayerCollectionPathPartitioner.Partition(charaData, moddedPaths, out var playerCollectionPaths, out var companionCollectionPaths);
                var collectionPaths = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var item in playerCollectionPaths)
                {
                    collectionPaths[item.Key] = item.Value;
                }
                foreach (var item in companionCollectionPaths)
                {
                    collectionPaths[item.Key] = item.Value;
                }

                var changedGamePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var changedCompanionGamePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var addedPlayerGamePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var contentChangedPlayerGamePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var removedPlayerGamePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var playerCollectionWritePerformed = false;
                var playerCollectionAlreadyCurrent = false;
                await _playerCollectionWriteLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (companionCollectionPaths.Count > 0)
                    {
                        if (!LoadedCompanionCollectionMatches(companionCollectionPaths))
                        {
                            changedCompanionGamePaths = ComputeChangedCompanionCollectionKeys(companionCollectionPaths);
                            var companionScdEntries = 0;
                            foreach (var key in companionCollectionPaths.Keys)
                            {
                                if (key.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)) companionScdEntries++;
                            }
                            Logger.LogDebug("{tag} Companion collection write for {user}: entries={entries} scdEntries={scd} changed={changed} collection={collection}",
                                SyncProgressTag, Pair.UserData.AliasOrUID, companionCollectionPaths.Count, companionScdEntries, changedCompanionGamePaths.Count, _penumbraCollection);
                            await _ipcManager.Penumbra.SetTemporaryModsAsync(Logger, _applicationId, _penumbraCollection, companionCollectionPaths, CompanionCollectionTempModTag).ConfigureAwait(false);
                            StoreLoadedCompanionCollectionPaths(companionCollectionPaths);
                        }
                    }
                    else if (!_lastLoadedCompanionCollectionPaths.IsEmpty
                        && _lastLoadedCompanionCollectionPathsCollection == _penumbraCollection)
                    {
                        await _ipcManager.Penumbra.RemoveTemporaryModAsync(Logger, _penumbraCollection, CompanionCollectionTempModTag).ConfigureAwait(false);
                        StoreLoadedCompanionCollectionPaths(companionCollectionPaths);
                        Logger.LogDebug("{tag} Companion collection redirects removed for {user}: collection={collection}",
                            SyncProgressTag, Pair.UserData.AliasOrUID, _penumbraCollection);
                    }

                    if (!LoadedCollectionMatches(playerCollectionPaths))
                    {
                        playerCollectionWritePerformed = true;
                        ComputePlayerCollectionDiff(playerCollectionPaths, out addedPlayerGamePaths, out contentChangedPlayerGamePaths, out removedPlayerGamePaths);
                        changedGamePaths = new HashSet<string>(addedPlayerGamePaths, StringComparer.OrdinalIgnoreCase);
                        changedGamePaths.UnionWith(contentChangedPlayerGamePaths);
                        changedGamePaths.UnionWith(removedPlayerGamePaths);
                        var playerScdEntries = 0;
                        foreach (var key in playerCollectionPaths.Keys)
                        {
                            if (key.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)) playerScdEntries++;
                        }
                        Logger.LogDebug("{tag} Player collection write for {user}: entries={entries} scdEntries={scd} changed={changed}",
                            SyncProgressTag, Pair.UserData.AliasOrUID, playerCollectionPaths.Count, playerScdEntries, changedGamePaths.Count);
                        await _ipcManager.Penumbra.SetTemporaryModsAsync(Logger, _applicationId, _penumbraCollection, playerCollectionPaths).ConfigureAwait(false);
                        StoreLoadedCollectionPaths(playerCollectionPaths);
                    }
                    else
                    {
                        playerCollectionAlreadyCurrent = true;
                        Logger.LogDebug("{tag} Player collection already current for {user}; skipping rewrite (entries={entries} collection={collection})",
                            SyncProgressTag, Pair.UserData.AliasOrUID, playerCollectionPaths.Count, _penumbraCollection);
                    }
                }
                finally
                {
                    _playerCollectionWriteLock.Release();
                }

                if (playerCollectionWritePerformed)
                {
                    // the companion partition now lives in a separate temporary mod inside the same
                    // collection. Penumbra reloads a temporary mod by removing and re-adding every
                    // path it contains, so redraw relevance must be computed only from the player
                    // partition; unchanged companion redirects are no longer touched as collateral.
                    modFileChangesAffectOnlyCompanions = changedGamePaths.Count == 0
                        || AllChangedPathsAreCompanionExclusive(changedGamePaths, charaData);
                    var impactDiagnostic = string.Empty;
                    if (modFileChangesAffectOnlyCompanions)
                    {
                        Logger.LogDebug("{tag} Mod file changes for {user} affect only companion/lazy-load paths or nothing redraw-worthy; player redraw will be suppressed (paths={paths})",
                            SyncProgressTag, Pair.UserData.AliasOrUID, changedGamePaths.Count);
                    }
                    else if (PlayerPartitionChangesLackObjectImpact(addedPlayerGamePaths, contentChangedPlayerGamePaths, removedPlayerGamePaths, out impactDiagnostic))
                    {
                        // none of the changed player-partition paths was ever requested by the live
                        // object (or only in already-modded form): the write cannot alter what the
                        // object displays, so the redraw would be pure flicker.
                        modFileChangesAffectOnlyCompanions = true;
                        Logger.LogDebug("{tag} Player redraw suppressed for {user}: changed paths have no live object impact ({detail})",
                            SyncProgressTag, Pair.UserData.AliasOrUID, impactDiagnostic);
                    }
                    else
                    {
                        Logger.LogDebug("{tag} Player redraw relevance for {user}: live object impact confirmed ({detail})",
                            SyncProgressTag, Pair.UserData.AliasOrUID, impactDiagnostic);
                    }
                }
                else if (playerCollectionAlreadyCurrent)
                {
                    // nothing reached the player collection write at all - a redraw could not change
                    // what the object resolves, so mod files alone must not trigger one.
                    modFileChangesAffectOnlyCompanions = true;
                }

                foreach (var changedPath in changedGamePaths)
                {
                    if (IsPlaybackLazyType(changedPath))
                    {
                        playbackRelevantLazyContentChanged = true;
                        break;
                    }
                }
                if (!playbackRelevantLazyContentChanged)
                {
                    foreach (var changedPath in changedCompanionGamePaths)
                    {
                        if (IsPlaybackLazyType(changedPath))
                        {
                            playbackRelevantLazyContentChanged = true;
                            break;
                        }
                    }
                }
                LastAppliedDataBytes = -1;
                foreach (var path in collectionPaths.Values.Distinct(StringComparer.OrdinalIgnoreCase).Select(v => new FileInfo(v)).Where(p => p.Exists))
                {
                    if (LastAppliedDataBytes == -1) LastAppliedDataBytes = 0;

                    LastAppliedDataBytes += path.Length;
                }
            }

            if (updateManip)
            {
                await _ipcManager.Penumbra.SetManipulationDataAsync(Logger, _applicationId, _penumbraCollection, charaData.ManipulationData).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();

            foreach (var kind in updatedData)
            {
                await ApplyCustomizationDataAsync(_applicationId, kind, charaData, redrawTracking, forceRedrawIfDisabled, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }

            var shouldRedrawPlayerForModFiles = false;
            var hasPlayerModFileChanges = false;
            if (_charaHandler != null && updatedData.TryGetValue(ObjectKind.Player, out var playerChanges))
            {
                hasPlayerModFileChanges = playerChanges.Contains(PlayerChanges.ModFiles);
                shouldRedrawPlayerForModFiles = PlayerModRedrawPolicy.ShouldRedraw(
                    hasPlayerModFileChanges,
                    playerChanges.Contains(PlayerChanges.ForcedRedraw),
                    modFileChangesAffectOnlyCompanions,
                    IsDutyCombatNoRedrawModeActive());
            }

            if (shouldRedrawPlayerForModFiles && _charaHandler != null)
            {
                redrawTracking.MarkRequested();
                await _ipcManager.Penumbra.RedrawAsync(Logger, _charaHandler, _applicationId, token, forceRedrawIfDisabled).ConfigureAwait(false);
                redrawTracking.MarkTriggered();
                redrawTracking.MarkPlayerObjectRedrawn();
            }
            else if (modFileChangesAffectOnlyCompanions && hasPlayerModFileChanges)
            {
                Logger.LogDebug("{tag} Player redraw suppressed for {user}: mod file changes affect only companion or lazy-load paths - redirects apply at load time without flickering the pair",
                    SyncProgressTag, Pair.UserData.AliasOrUID);
            }

            if (_forceRedrawAfterCurrentApplication
                && _charaHandler != null
                && (!updatedData.TryGetValue(ObjectKind.Player, out var playerUpdates)
                    || (!playerUpdates.Contains(PlayerChanges.ForcedRedraw) && !playerUpdates.Contains(PlayerChanges.ModFiles))))
            {
                _forceRedrawAfterCurrentApplication = false;
                redrawTracking.MarkRequested();
                if (IsDutyCombatNoRedrawModeActive())
                {
                    redrawTracking.MarkSuppressed();
                }
                else
                {
                    await _ipcManager.Penumbra.RedrawAsync(Logger, _charaHandler, _applicationId, token, forceRedrawIfDisabled).ConfigureAwait(false);
                    redrawTracking.MarkTriggered();
                    redrawTracking.MarkPlayerObjectRedrawn();
                }
            }
            else
            {
                _forceRedrawAfterCurrentApplication = false;
            }

            _cachedData = charaData;
            UpdateLastKnownMinionData(charaData);
            RememberTypedMinionData(charaData, "application");
            if (receiptContext != null)
            {
                RememberObservedMinionData(charaData, "application", receiptContext.ObservedName, receiptContext.ReceiptUtc);
            }
            _lastSuccessfullyAppliedPenumbraHash = charaData.PenumbraHash.Value;
            _lastSuccessfullyAppliedGlamourerHash = charaData.GlamourerHash.Value;
            _lastSuccessfullyAppliedRestHash = charaData.RestHash.Value;
            _lastSuccessfullyAppliedDataHash = charaData.DataHash?.Value;
            _lastSuccessfullyAppliedCharacterAddress = _charaHandler?.Address ?? nint.Zero;

            Logger.LogDebug("[{applicationId}] Application finished", _applicationId);

            var newHash = charaData.DataHash?.Value;
            var changeText = string.Join("; ",
                updatedData
                    .Where(k => k.Value.Count > 0)
                    .OrderBy(k => (int)k.Key)
                    .Select(k => $"{k.Key}=[{string.Join(",", k.Value.OrderBy(v => (int)v))}]"));
            var redrawText = $"requested={redrawTracking.Requested} triggered={redrawTracking.Triggered} suppressed={redrawTracking.Suppressed}";
            var flagsText = $"updateMods={updateModdedPaths} updateManip={updateManip} forceRedrawIfDisabled={forceRedrawIfDisabled}";
            var hashText = $"prev={previousHash ?? "NONE"} new={newHash ?? "NONE"}";
            Mediator.Publish(new DebugLogEventMessage(LogLevel.Information, "APPLY",
                $"Applied hash={(string.IsNullOrEmpty(newHash) ? "NONE" : newHash[..Math.Min(8, newHash.Length)])}",
                Uid: Pair.UserData.UID,
                Details: $"{hashText} redraw({redrawText}) {flagsText} changes={changeText}"));
            Mediator.Publish(new PairCharacterDataAppliedMessage(PlayerCharacter, Pair.UserData.UID, isDataChange, isModDataChange, changeText, playbackRelevantLazyContentChanged, redrawTracking.PlayerObjectRedrawn));

            // Publish message that character data application is completed
            Mediator.Publish(new CharacterDataApplicationCompletedMessage(PlayerName ?? string.Empty, Pair.UserData.UID, _applicationId, true, charaData.DataHash?.Value));
        }
        catch (OperationCanceledException ex)
        {
            Logger.LogDebug("{tag} Apply cancelled: appId={appId} message={message}", SyncProgressTag, _applicationId, ex.Message);
            Mediator.Publish(new CharacterDataApplicationCompletedMessage(PlayerName ?? string.Empty, Pair.UserData.UID, _applicationId, false, charaData.DataHash?.Value,
                Sphene.API.Dto.User.AcknowledgmentErrorCode.Timeout, ex.Message));
        }
        catch (Exception ex)
        {
            if (ex is AggregateException aggr && aggr.InnerExceptions.Any(e => e is ArgumentNullException))
            {
                IsVisible = false;
                _forceApplyMods = true;
                _cachedData = charaData;
                Logger.LogDebug("{tag} Apply failed: player null during application appId={appId}",
                    SyncProgressTag, _applicationId);
            }
            else
            {
                Logger.LogDebug("{tag} Apply failed: appId={appId} type={type} message={message}",
                    SyncProgressTag, _applicationId, ex.GetType().Name, ex.Message);
                Logger.LogWarning(ex, "{tag} Apply failed: appId={appId}", SyncProgressTag, _applicationId);
            }
            
            // Publish message that character data application failed
            Mediator.Publish(new CharacterDataApplicationCompletedMessage(PlayerName ?? string.Empty, Pair.UserData.UID, _applicationId, false, charaData.DataHash?.Value,
                Sphene.API.Dto.User.AcknowledgmentErrorCode.ApplyFailed, ex.Message));
        }
    }

    private void FrameworkUpdate()
    {
        try
        {
            if (string.IsNullOrEmpty(PlayerName))
            {
                var pc = _dalamudUtil.FindPlayerByNameHash(Pair.Ident);
                if (pc == default((string, nint)))
                {
                    if (!_initIdentMissingLogged)
                    {
                        _initIdentMissingLogged = true;
                        Logger.LogDebug("Initialize deferred for {alias} - ident not found in cache: {ident}", Pair.UserData.AliasOrUID, Pair.Ident);
                    }
                    return;
                }
                Logger.LogDebug("One-Time Initializing {this}", this);
                Initialize(pc.Name);
                Logger.LogDebug("One-Time Initialized {this}", this);
                Mediator.Publish(new EventMessage(new Event(PlayerName, Pair.UserData, nameof(PairHandler), EventSeverity.Informational,
                    $"Initializing User For Character {pc.Name}")));
            }

            if (_charaHandler?.Address != nint.Zero)
            {
                var gameObj = _charaHandler!.GetGameObject();
                var self = _dalamudUtil.GetPlayerCharacter();
                bool inSameParty = _dalamudUtil.IsPlayerInParty(PlayerName ?? string.Empty);
                var currentLocation = _dalamudUtil.GetMapData();
                float maxRange = _dalamudUtil.GetDynamicAroundRangeMetersForLocation(currentLocation);
                var selfPos = self?.Position ?? Vector3.Zero;
                var gamePos = gameObj?.Position ?? Vector3.Zero;
                float distance = Vector3.Distance(selfPos, gamePos);
                bool withinPartyRange = !inSameParty || distance <= maxRange;

                // Proximity visibility reporting is delegated to PairProximityReporter so the
                // client continues to reaffirm visibility after the post-zone window expires,
                // preventing the deadlock where a player remains invisible after a teleport.
                var visibilityAction = _proximityReporter.OnFrameworkUpdate(
                    charaHandlerValid: _charaHandler?.Address != nint.Zero,
                    withinPartyRange: withinPartyRange,
                    isMutuallyVisible: Pair.IsMutuallyVisible,
                    localVisibilityGateActive: _localVisibilityGateActive,
                    isCurrentlyVisible: IsVisible,
                    now: DateTime.UtcNow);

                if (visibilityAction == VisibilityReportAction.ReportVisible)
                {
                    Pair.ReportVisibility(true);
                }
                else if (visibilityAction == VisibilityReportAction.ReportNotVisible
                         && !_dalamudUtil.IsInGpose)
                {
                    Pair.ReportVisibility(false);
                }

                bool allowed = Pair.IsMutuallyVisible && withinPartyRange;

                if (allowed && !IsVisible)
                {
                    Guid appData = Guid.NewGuid();
                    IsVisible = true;
                    if (_cachedData != null)
                    {
                        var currentAddress = _charaHandler!.Address;
                        if (!string.IsNullOrEmpty(_cachedData.HonorificData))
                        {
                            _ = _ipcManager.Honorific.SetTitleAsync(currentAddress, _cachedData.HonorificData).ConfigureAwait(false);
                        }
                        var alreadyApplied = _cachedData != null && IsCharacterDataAppliedForCurrentCharacter(_cachedData);

                        if (!alreadyApplied)
                        {
                            Logger.LogDebug("[BASE-{appBase}] {this} visibility changed (mutual), cached data exists", appData, this);
                            _ = Task.Run(() =>
                            {
                                ApplyCharacterData(appData, _cachedData!, forceApplyCustomization: false);
                            });
                        }
                    }
                    else
                    {
                        Logger.LogDebug("{this} visibility changed (mutual), no cached data exists", this);
                    }
                }
                else if (!allowed && IsVisible)
                {
                    IsVisible = false;
                    _downloadCancellationTokenSource?.CancelDispose();
                    _downloadCancellationTokenSource = null;
                    CancelApplicationTokenSource(true);
                    Pair.ReportVisibility(false);
                    _proximityReporter.Reset();
                    TryDestroyTemporaryCollectionOnInvisible("visibility-not-mutual");
                    Logger.LogDebug("{this} visibility changed (not mutual), now: {visi}", this, IsVisible);
                }

                if (allowed
                    && IsVisible
                    && _pendingPenumbraReapply
                    && _cachedData != null
                    && !_dalamudUtil.IsInCutscene
                    && !_dalamudUtil.IsInGpose
                    && _ipcManager.Penumbra.APIAvailable
                    && _ipcManager.Glamourer.APIAvailable)
                {
                    _pendingPenumbraReapply = false;
                    ApplyCharacterData(Guid.NewGuid(), _cachedData, forceApplyCustomization: true);
                }

                if (allowed && IsVisible)
                {
                    if (!_dalamudUtil.IsInCutscene
                        && !_dalamudUtil.IsInGpose
                        && _ipcManager.Penumbra.APIAvailable
                        && DateTime.UtcNow - _lastPlayerCollectionBindAttempt > TimeSpan.FromMilliseconds(MinionCollectionBindRetryDelayMs))
                    {
                        _lastPlayerCollectionBindAttempt = DateTime.UtcNow;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await EnsurePenumbraCollectionAsync().ConfigureAwait(false);
                                if (_penumbraCollection == Guid.Empty || _charaHandler == null || _charaHandler.Address == nint.Zero)
                                {
                                    return;
                                }

                                var playerIndex = await _dalamudUtil.RunOnFrameworkThread(() => _charaHandler.GetGameObject()?.ObjectIndex).ConfigureAwait(false);
                                if (playerIndex.HasValue)
                                {
                                    await _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, _penumbraCollection, playerIndex.Value).ConfigureAwait(false);

                                    // The companion object (minion/mount) always spawns at playerIndex + 1.
                                    // Pre-binding the isolated minion collection to that slot while it is
                                    // still empty means a later spawning minion/mount resolves modded files
                                    // from its very first frame instead of loading vanilla first.
                                    if (_penumbraMinionCollection != Guid.Empty
                                        && _lastLoadedMinionCollectionPathsCollection == _penumbraMinionCollection
                                        && _lastLoadedMinionCollectionPaths.Count > 0)
                                    {
                                        await _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, _penumbraMinionCollection, playerIndex.Value + 1).ConfigureAwait(false);
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                Logger.LogDebug(ex, "Player collection binding failed for {this}", this);
                            }
                        });
                    }

                    UpdateMinionPositionWatch();
                    TryQueueMinionReapply();
                    RunMinionRedirectConvergenceCheck();
                    RunBoneDeformerCreationWatch();
                }

                if (allowed && IsVisible && _forceHonorificReapply && !string.IsNullOrEmpty(_cachedData?.HonorificData))
                {
                    _forceHonorificReapply = false;
                    _ = _ipcManager.Honorific.SetTitleAsync(PlayerCharacter, _cachedData.HonorificData).ConfigureAwait(false);
                }
            }
            else if (_charaHandler != null && _charaHandler.Address == nint.Zero && IsVisible)
            {
                IsVisible = false;
                _charaHandler.Invalidate();
                _downloadCancellationTokenSource?.CancelDispose();
                _downloadCancellationTokenSource = null;
                CancelApplicationTokenSource(true);
                Pair.ReportVisibility(false);
                _proximityReporter.Reset();
                TryDestroyTemporaryCollectionOnInvisible("character-address-zero");
                Logger.LogTrace("{this} visibility changed, now: {visi}", this, IsVisible);
            }
        }
        catch (Exception ex)
        {
            if (_lastFrameworkUpdateError.AddSeconds(10) <= DateTime.UtcNow)
            {
                Logger.LogDebug(ex, "Error during FrameworkUpdate for {this}", this);
                _lastFrameworkUpdateError = DateTime.UtcNow;
            }
        }
    }

    private void Initialize(string name)
    {
        PlayerName = name;
        _charaHandler = _gameObjectHandlerFactory.Create(ObjectKind.Player, () => _dalamudUtil.GetPlayerCharacterFromCachedTableByIdent(Pair.Ident), isWatched: false).GetAwaiter().GetResult();

        Logger.LogDebug("Initialized PairHandler for {alias} with name={name} ident={ident}", Pair.UserData.AliasOrUID, name, Pair.Ident);

        _serverConfigManager.AutoPopulateNoteForUid(Pair.UserData.UID, name);
        if (!_localVisibilityGateActive)
        {
            Pair.ReportVisibility(true);
            _proximityReporter.Reset();
        }

        Mediator.Subscribe<ConnectedMessage>(this, (_) =>
        {
            // Reaffirm visibility once the hub is connected; UID becomes available then
            Logger.LogDebug("ConnectedMessage received - reaffirming visibility for {alias}", Pair.UserData.AliasOrUID);
            if (!_localVisibilityGateActive)
            {
                Pair.ReportVisibility(true);
                _proximityReporter.Reset();
            }
        });

        Mediator.Subscribe<HubReconnectedMessage>(this, (_) =>
        {
            // Server reconnected after outage; reaffirm local proximity visibility
            Logger.LogDebug("HubReconnectedMessage received - reaffirming visibility for {alias}", Pair.UserData.AliasOrUID);
            if (!_localVisibilityGateActive)
            {
                Pair.ReportVisibility(true);
                _proximityReporter.Reset();
            }
        });

        Mediator.Subscribe<DalamudLoginMessage>(this, (_) =>
        {
            // Client relogged; if player is locally present, reaffirm visibility
            if (_charaHandler?.Address != nint.Zero)
            {
                Logger.LogDebug("DalamudLoginMessage received - reaffirming visibility for {alias}", Pair.UserData.AliasOrUID);
                if (!_localVisibilityGateActive)
                {
                    Pair.ReportVisibility(true);
                    _proximityReporter.Reset();
                }
            }
        });

        Mediator.Subscribe<HonorificReadyMessage>(this, msg =>
        {
            if (string.IsNullOrEmpty(_cachedData?.HonorificData)) return;
            Logger.LogTrace("Reapplying Honorific data for {this}", this);
            _ = _ipcManager.Honorific.SetTitleAsync(PlayerCharacter, _cachedData.HonorificData).ConfigureAwait(false);
        });

        Mediator.Subscribe<PetNamesReadyMessage>(this, msg =>
        {
            if (string.IsNullOrEmpty(_cachedData?.PetNamesData)) return;
            Logger.LogTrace("Reapplying Pet Names data for {this}", this);
            _ = _ipcManager.PetNames.SetPlayerData(PlayerCharacter, _cachedData.PetNamesData).ConfigureAwait(false);
        });

        // BypassEmote is NOT reapplied on ready - only applied via fast-path (BypassEmoteUpdateMessage)

        _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, _penumbraCollection, _charaHandler.GetGameObject()!.ObjectIndex).GetAwaiter().GetResult();
    }

    private unsafe string GetMinionOrMountTypeIdentity(nint address)
    {
        var gameObject = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)address;
        var objectName = gameObject->NameString;
        if (!string.IsNullOrEmpty(objectName))
        {
            return objectName;
        }

        if (PlayerCharacter != nint.Zero)
        {
            var owner = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)PlayerCharacter;
            var mountId = owner->Mount.MountId;
            var mountObject = (nint)owner->Mount.MountObject;
            var childObject = (nint)owner->ChildObject;
            if (mountId != 0 && (mountObject == address || childObject == address))
            {
                return "mount:" + mountId;
            }
        }

        return $"object:{gameObject->GetNameId()}:{gameObject->BaseId}:{(byte)gameObject->ObjectKind}:{gameObject->SubKind}";
    }

    private static unsafe Vector3 GetObjectPosition(nint address)
    {
        if (address == nint.Zero)
        {
            return Vector3.Zero;
        }

        return ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)address)->Position;
    }

    private void BeginMinionPositionWatch(nint address, string minionName, string reason)
    {
        var position = GetObjectPosition(address);
        _minionPositionWatchStartUtc = DateTime.UtcNow;
        _lastMinionPositionWatchLogUtc = DateTime.MinValue;
        _lastMinionPositionWatchPosition = position;
        _minionPositionWatchName = minionName;
        Logger.LogDebug("{tag} Minion position watch start for {user}: name={name} reason={reason} pos=({x:F3},{y:F3},{z:F3})",
            SyncProgressTag, Pair.UserData.AliasOrUID, minionName, reason, position.X, position.Y, position.Z);
        PublishMinionDebug("Minion position watch start",
            $"name={minionName} reason={reason} pos=({position.X:F3},{position.Y:F3},{position.Z:F3})");
    }

    private void UpdateMinionPositionWatch()
    {
        if (_minionPositionWatchStartUtc == DateTime.MinValue)
        {
            return;
        }

        var minionAddress = PlayerCharacter == nint.Zero ? nint.Zero : _dalamudUtil.GetMinionOrMountPtr(PlayerCharacter);
        if (minionAddress == nint.Zero)
        {
            _minionPositionWatchStartUtc = DateTime.MinValue;
            _lastMinionPositionWatchPosition = null;
            _minionPositionWatchName = string.Empty;
            return;
        }

        var now = DateTime.UtcNow;
        var elapsed = now - _minionPositionWatchStartUtc;
        if (elapsed > TimeSpan.FromSeconds(4))
        {
            _minionPositionWatchStartUtc = DateTime.MinValue;
            _lastMinionPositionWatchPosition = null;
            _minionPositionWatchName = string.Empty;
            return;
        }

        if (now - _lastMinionPositionWatchLogUtc < TimeSpan.FromMilliseconds(250))
        {
            return;
        }

        var position = GetObjectPosition(minionAddress);
        var delta = _lastMinionPositionWatchPosition.HasValue
            ? Vector3.Distance(_lastMinionPositionWatchPosition.Value, position)
            : 0f;
        _lastMinionPositionWatchLogUtc = now;
        _lastMinionPositionWatchPosition = position;
        Logger.LogDebug("{tag} Minion position watch for {user}: name={name} elapsedMs={elapsed} pos=({x:F3},{y:F3},{z:F3}) delta={delta:F3} awaiting={awaiting} reapply={reapply} applied={applied:X}",
            SyncProgressTag, Pair.UserData.AliasOrUID, _minionPositionWatchName, (int)elapsed.TotalMilliseconds,
            position.X, position.Y, position.Z, delta, _minionTypeDataWait.AwaitingTypeData, _minionReapplyInProgress, _lastAppliedMinionAddress);
    }

    /// <summary>
    /// Binds the isolated minion collection to a freshly spawned minion/mount object index
    /// within the first frames after spawn. The modded files are already on disk and the
    /// collection already holds them from the original application, so this single early
    /// assignment is the difference between the object loading modded resources on its very
    /// first render and the vanilla model becoming visible until the throttled reapply chain
    /// finishes and forces a corrective redraw. Runs before every other minion work because
    /// model loading starts immediately after object creation.
    /// </summary>
    private static unsafe int GetObjectIndexUnsafe(nint address)
        => ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)address)->ObjectIndex;

    private void TryFastBindMinionCollection(nint minionAddress)
    {
        if (_penumbraMinionCollection == Guid.Empty) return;
        if (_lastLoadedMinionCollectionPathsCollection != _penumbraMinionCollection) return;
        if (_lastLoadedMinionCollectionPaths.Count == 0) return;
        if (minionAddress == _lastBoundMinionAddress) return;
        if (!_ipcManager.Penumbra.APIAvailable) return;
        if (_dalamudUtil.IsInCutscene || _dalamudUtil.IsInGpose) return;

        if (minionAddress == _lastMinionFastBindAttemptAddress
            && DateTime.UtcNow - _lastMinionFastBindAttemptUtc < TimeSpan.FromMilliseconds(MinionFastBindRetryDelayMs))
        {
            return;
        }

        var objectIndex = GetObjectIndexUnsafe(minionAddress);

        _lastMinionFastBindAttemptAddress = minionAddress;
        _lastMinionFastBindAttemptUtc = DateTime.UtcNow;

        _ = Task.Run(async () =>
        {
            try
            {
                await _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, _penumbraMinionCollection, objectIndex).ConfigureAwait(false);
                if (minionAddress != _lastBoundMinionAddress)
                {
                    _lastBoundMinionAddress = minionAddress;
                    Logger.LogDebug("{tag} Minion fast bind for {user}: index={index} address={address:X} collection={collection}",
                        SyncProgressTag, Pair.UserData.AliasOrUID, objectIndex, minionAddress, _penumbraMinionCollection);
                    PublishMinionDebug("Minion fast bind on spawn",
                        $"index={objectIndex} address={minionAddress:X} collection={_penumbraMinionCollection}");
                }
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Minion fast bind failed for {this}", this);
            }
        });
    }

    /// <summary>
    /// Self-healing convergence monitor for companion redirects. Registration into the override
    /// registry is file-availability dependent, so entries whose downloads finished after the
    /// initial data application never reach any collection write - the redirect then stays
    /// unwritten forever while the data is fully present. This monitor re-registers late-arriving
    /// files, rewrites collections when the staged state diverges from the desired state, and
    /// escalates to one corrective redraw when sound loads keep resolving vanilla even though
    /// the redirects verifiably exist. All escalation is bounded per data epoch.
    /// </summary>
    // creation-time verification for bone deformers. the enumeration-based mismatch measurement
    // cannot distinguish a perfectly applied redirect (file legitimately released after the
    // creation read) from a genuinely missed one (object constructed before staging), because
    // both end with the file absent from the active set. what actually distinguishes them is the
    // resolution of the creation-time read itself, so this watch evaluates load evidence inside
    // the generation window and escalates exactly once per generation when the object verifiably
    // baked in vanilla deformers while modded data expects otherwise. no evidence at all triggers
    // one object-scoped active-path query before any redraw - a false positive costs an emote
    // restart, so the redraw must be earned by proof, not by absence of proof.
    private void RunBoneDeformerCreationWatch()
    {
        var now = DateTime.UtcNow;
        var address = _charaHandler?.Address ?? nint.Zero;
        if (address == nint.Zero || !IsVisible)
        {
            if (_boneDeformerWatchObjectAddress != nint.Zero)
            {
                _boneDeformerWatchObjectAddress = nint.Zero;
                _boneDeformerWatchSinceUtc = DateTime.MinValue;
                _boneDeformerCorrectiveRedrawSessionCount = 0;
            }
            return;
        }

        if (address != _boneDeformerWatchObjectAddress)
        {
            _boneDeformerWatchObjectAddress = address;
            _boneDeformerWatchSinceUtc = now;
            _boneDeformerCorrectiveRedrawUsed = false;
            _boneDeformerWatchExhaustedLogged = false;
            Logger.LogDebug("{tag} Bone deformer creation watch started for {user}: object={address:X}",
                SyncProgressTag, Pair.UserData.AliasOrUID, address);
        }

        if (_boneDeformerWatchSinceUtc == DateTime.MinValue
            || now - _boneDeformerLastEvaluationUtc < TimeSpan.FromSeconds(3))
        {
            return;
        }
        _boneDeformerLastEvaluationUtc = now;

        if (_cachedData == null
            || !_ipcManager.Penumbra.APIAvailable
            || _dalamudUtil.IsInCombatOrPerforming
            || _dalamudUtil.IsInCutscene
            || _dalamudUtil.IsInGpose)
        {
            return;
        }

        var generationStart = _boneDeformerWatchSinceUtc;

        // satisfied terminal state: a modded resolution was observed at or after creation.
        if (_boneDeformerPositiveLoadUtc >= generationStart)
        {
            return;
        }

        // is a non-vanilla bone deformer even expected? entries can be modded files or fileswaps
        // and both count because either means the pair is not supposed to wear vanilla deformers.
        var expected = false;
        foreach (var kind in _cachedData.FileReplacements.Keys)
        {
            foreach (var entry in _cachedData.FileReplacements[kind])
            {
                if (entry.GamePaths == null) continue;
                for (var i = 0; i < entry.GamePaths.Length; i++)
                {
                    if (string.Equals(entry.GamePaths[i].Replace('\\', '/').ToLowerInvariant(), BoneDeformerGamePath, StringComparison.OrdinalIgnoreCase))
                    {
                        expected = true;
                        break;
                    }
                }
                if (expected) break;
            }
            if (expected) break;
        }

        if (!expected)
        {
            return;
        }

        // creation + staging need room to settle before any judgement is possible.
        if (now - generationStart < TimeSpan.FromSeconds(6))
        {
            return;
        }

        // an in-flight application redraws on its own - the watch must not race it.
        if (!_applicationTask?.IsCompleted ?? false)
        {
            return;
        }

        // never escalate while the redirect is not even written: the redraw would re-read the
        // same vanilla table and burn the one corrective attempt for nothing. staging problems
        // belong to the write convergence path, not to object recreation.
        var staged = _lastLoadedCollectionPaths.ContainsKey(BoneDeformerGamePath);
        if (!staged)
        {
            if (now - generationStart > TimeSpan.FromSeconds(60) && !_boneDeformerWatchExhaustedLogged)
            {
                _boneDeformerWatchExhaustedLogged = true;
                Logger.LogDebug("{tag} Bone deformer watch for {user}: redirect never staged within 60s of generation start - diagnostic only, no redraw (object={address:X})",
                    SyncProgressTag, Pair.UserData.AliasOrUID, address);
            }
            return;
        }

        if (_boneDeformerCorrectiveRedrawUsed)
        {
            return;
        }

        if (now - _boneDeformerLastCorrectiveRedrawUtc < TimeSpan.FromSeconds(20))
        {
            return;
        }

        var vanillaEvidence = _boneDeformerVanillaLoadUtc >= generationStart;
        if (vanillaEvidence)
        {
            // conclusive proof: the creation-time read resolved to the vanilla game path while
            // modded data was staged and expected. the object is deformed until recreated.
            FireBoneDeformerCorrectiveRedraw(address, "vanilla-resolution-proven");
            return;
        }

        // no evidence either way: the creation read may have resolved correctly without leaving
        // a captured event (attribution gaps, frame drops). verify once through the object-scoped
        // active resource set - the file stays enumerable for 20-30s after a correct creation read.
        if (now - generationStart < TimeSpan.FromSeconds(25) && !_boneDeformerVerificationInProgress)
        {
            _boneDeformerVerificationInProgress = true;
            var watchGeneration = generationStart;
            _ = Task.Run(async () =>
            {
                try
                {
                    var activePaths = await GetCurrentPenumbraActivePathsByGamePathAsync().ConfigureAwait(false);
                    if (activePaths.TryGetValue(BoneDeformerGamePath, out var activeSource) && !string.IsNullOrEmpty(activeSource))
                    {
                        var normalizedSource = activeSource.Replace('\\', '/');
                        if (!string.Equals(normalizedSource, BoneDeformerGamePath, StringComparison.OrdinalIgnoreCase))
                        {
                            _boneDeformerPositiveLoadUtc = DateTime.UtcNow;
                            Logger.LogDebug("{tag} Bone deformer watch satisfied for {user}: active resolution {resolved} (object={address:X})",
                                SyncProgressTag, Pair.UserData.AliasOrUID, normalizedSource, address);
                            return;
                        }
                    }

                    if (_boneDeformerWatchSinceUtc == watchGeneration
                        && !_boneDeformerCorrectiveRedrawUsed
                        && _boneDeformerPositiveLoadUtc < watchGeneration)
                    {
                        Logger.LogDebug("{tag} Bone deformer watch verification for {user}: no modded resolution active after creation window (object={address:X})",
                            SyncProgressTag, Pair.UserData.AliasOrUID, address);
                        FireBoneDeformerCorrectiveRedraw(address, "no-modded-resolution-in-window");
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "Bone deformer watch verification failed for {this}", this);
                }
                finally
                {
                    _boneDeformerVerificationInProgress = false;
                }
            });
        }
    }

    private void FireBoneDeformerCorrectiveRedraw(nint address, string reason)
    {
        if (_boneDeformerCorrectiveRedrawSessionCount >= 2)
        {
            if (!_boneDeformerWatchExhaustedLogged)
            {
                _boneDeformerWatchExhaustedLogged = true;
                Logger.LogDebug("{tag} Bone deformer corrective redraw budget exhausted for {user} this visibility session - diagnostic only (object={address:X})",
                    SyncProgressTag, Pair.UserData.AliasOrUID, address);
            }
            return;
        }

        _boneDeformerCorrectiveRedrawUsed = true;
        _boneDeformerCorrectiveRedrawSessionCount++;
        _boneDeformerLastCorrectiveRedrawUtc = DateTime.UtcNow;
        Logger.LogDebug("{tag} Bone deformer corrective redraw for {user}: {reason} (object={address:X})",
            SyncProgressTag, Pair.UserData.AliasOrUID, reason, address);
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await _ipcManager.Penumbra.RedrawAsync(Logger, _charaHandler!, Guid.NewGuid(), timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Bone deformer corrective redraw failed for {this}", this);
            }
        });
    }

    private void RunMinionRedirectConvergenceCheck()
    {
        if (DateTime.UtcNow - _lastMinionConvergenceCheckUtc < TimeSpan.FromSeconds(4))
        {
            return;
        }
        _lastMinionConvergenceCheckUtc = DateTime.UtcNow;

        if (_cachedData == null
            || _dalamudUtil.IsInCombatOrPerforming
            || _dalamudUtil.IsInCutscene
            || _dalamudUtil.IsInGpose
            || !_ipcManager.Penumbra.APIAvailable)
        {
            return;
        }

        var hasAnyMinionState = _lastKnownMinionFileOverrides.Count > 0
            || !_lastLoadedMinionCollectionPaths.IsEmpty
            || _minionOverrideRemovalPendingRedraw
            || HasMinionData(_cachedData);
        if (!hasAnyMinionState)
        {
            return;
        }

        var addedEntries = ReconcileMinionOverrideRegistration(_cachedData);
        if (addedEntries > 0)
        {
            Logger.LogDebug("{tag} Minion convergence re-registered {count} late file entries for {user}",
                SyncProgressTag, addedEntries, Pair.UserData.AliasOrUID);
        }

        var desired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _lastKnownMinionFileOverrides)
        {
            if (IsEnforceableOverrideValue(item.Value))
            {
                desired[item.Key] = item.Value;
            }
        }

        var writeNeeded = !LoadedMinionCollectionMatches(desired);
        var minionAddress = _dalamudUtil.GetMinionOrMountPtr(PlayerCharacter);

        if (writeNeeded && minionAddress != nint.Zero && !_minionConvergenceWriteInProgress)
        {
            _minionConvergenceWriteInProgress = true;
            var writeContent = desired;
            Logger.LogDebug("{tag} Minion convergence rewrite for {user}: desiredEntries={entries} loadedEntries={loaded} registrySize={registry}",
                SyncProgressTag, Pair.UserData.AliasOrUID, desired.Count, _lastLoadedMinionCollectionPaths.Count, _lastKnownMinionFileOverrides.Count);
            _ = Task.Run(async () =>
            {
                try
                {
                    await ApplyMinionTempModsAsync(minionAddress, writeContent, CancellationToken.None, forceRewrite: true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "Minion convergence rewrite failed for {this}", this);
                }
                finally
                {
                    _minionConvergenceWriteInProgress = false;
                }
            });
            return;
        }

        if (writeNeeded || minionAddress == nint.Zero)
        {
            return;
        }

        if (_minionOverrideRemovalPendingRedraw)
        {
            _minionOverrideRemovalPendingRedraw = false;
            // an object that first appeared after the removal was registered already constructed
            // itself without the stale redirects - redrawing it would only flicker a correct
            // vanilla companion. only objects older than the removal carry modded resources
            // in memory and need the reconstruction.
            if (_observedMinionObjectSinceUtc != DateTime.MinValue
                && _observedMinionObjectSinceUtc > _minionOverrideRemovalPendingRedrawSinceUtc)
            {
                Logger.LogDebug("{tag} Minion convergence: override removal converged without redraw for {user} - object spawned after the removal and is already vanilla",
                    SyncProgressTag, Pair.UserData.AliasOrUID);
                return;
            }
            Logger.LogDebug("{tag} Minion convergence redraw for {user}: override removal now converged, reconstructing object to drop stale resources",
                SyncProgressTag, Pair.UserData.AliasOrUID);
            RedrawMinionForConvergence(minionAddress, "override-removal");
            return;
        }

        EvaluateVanillaResolutionEscalation(minionAddress);
    }

    private int ReconcileMinionOverrideRegistration(CharacterData data)
    {
        var addedEntries = 0;
        var minionGamePaths = GetNormalizedGamePathsForObjectKind(data, ObjectKind.MinionOrMount);
        var playerGamePaths = GetNormalizedGamePathsForObjectKind(data, ObjectKind.Player);
        foreach (var kind in data.FileReplacements.Keys)
        {
            foreach (var entry in data.FileReplacements[kind])
            {
                if (entry.GamePaths == null || string.IsNullOrEmpty(entry.Hash) || !string.IsNullOrEmpty(entry.FileSwapPath))
                {
                    continue;
                }

                string? resolved = null;
                var resolvedChecked = false;
                foreach (var gamePath in entry.GamePaths)
                {
                    var normalized = gamePath.Replace('\\', '/').ToLowerInvariant();
                    if (!ShouldIncludeInMinionOverrides(normalized, minionGamePaths, playerGamePaths)
                        || _lastKnownMinionFileOverrides.ContainsKey(normalized))
                    {
                        continue;
                    }

                    if (!resolvedChecked)
                    {
                        resolvedChecked = true;
                        var fileCache = _fileDbManager.GetFileCacheByHash(entry.Hash);
                        var candidate = fileCache?.ResolvedFilepath;
                        if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
                        {
                            resolved = candidate;
                        }
                    }

                    if (resolved == null)
                    {
                        break;
                    }

                    _lastKnownMinionFileOverrides[normalized] = resolved;
                    if (normalized.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
                    {
                        _lastKnownMinionScdOverrides[normalized] = resolved;
                    }
                    addedEntries++;
                }
            }
        }
        return addedEntries;
    }

    private void EvaluateVanillaResolutionEscalation(nint minionAddress)
    {
        if (!_lastTempModWriteHadScd
            || _lastTempModWriteUtc == DateTime.MinValue
            || DateTime.UtcNow - _lastTempModWriteUtc < TimeSpan.FromSeconds(4))
        {
            return;
        }

        // only loads attributed to the live minion object itself are convergence evidence.
        // the shared vfx sound bank loads through every object that plays effects - pair players,
        // foreign players, npcs - and all of those correctly resolve vanilla because the redirect
        // is staged in the companion collection only. counting them produced a permanent false-positive
        // redraw loop (proven in live logs: the pair player object itself was the dominant "failure"
        // source). when the sound genuinely routes through a non-minion object, a minion redraw
        // cannot fix the resolution either, so there is no useful evidence outside the minion object.
        var vanillaPath = string.Empty;
        var foreignEvidenceIgnored = 0;
        lock (_recentScdLoadsLock)
        {
            foreach (var entry in _recentScdLoads)
            {
                if (entry.ResolvedToMod
                    || entry.LoadUtc < _lastTempModWriteUtc
                    || !_lastKnownMinionScdOverrides.ContainsKey(entry.GamePath))
                {
                    continue;
                }
                if (entry.ObjectAddress != minionAddress)
                {
                    foreignEvidenceIgnored++;
                    continue;
                }
                vanillaPath = entry.GamePath;
                break;
            }
        }

        if (vanillaPath.Length == 0)
        {
            if (foreignEvidenceIgnored > 0 && ShouldLogMinionReapplyDebug("minion-convergence:foreign-evidence-ignored"))
            {
                Logger.LogDebug("{tag} Minion convergence for {user}: ignoring {count} vanilla sound load(s) attributed to objects other than the live minion - not convergence evidence",
                    SyncProgressTag, Pair.UserData.AliasOrUID, foreignEvidenceIgnored);
            }
            return;
        }

        // sliding-window budget: the previous per-override-hash epoch re-armed on every data hash
        // flap and turned the cap into an endless redraw loop. two redraws per ten minutes bound
        // the damage regardless of hash churn while still covering the genuine case (object created
        // before staging) because a re-summon reconstructs the object without any redraw anyway.
        var nowUtc = DateTime.UtcNow;
        while (_minionConvergenceRedrawWindow.Count > 0
            && nowUtc - _minionConvergenceRedrawWindow.Peek() > MinionConvergenceRedrawWindowSpan)
        {
            _minionConvergenceRedrawWindow.Dequeue();
        }

        if (_minionConvergenceRedrawWindow.Count >= MinionConvergenceRedrawWindowMaxCount)
        {
            if (ShouldLogMinionReapplyDebug("minion-convergence:vanilla-budget-exhausted"))
            {
                Logger.LogDebug("{tag} Minion convergence for {user}: minion-attributed sound load still resolves vanilla for {path} but corrective redraw budget is exhausted ({count} redraws in the last {minutes}min) - redirects are staged, likely a resolution attribution outside the covered collections",
                    SyncProgressTag, Pair.UserData.AliasOrUID, vanillaPath, _minionConvergenceRedrawWindow.Count, (int)MinionConvergenceRedrawWindowSpan.TotalMinutes);
                PublishMinionDebug("Minion convergence: vanilla resolution persists (redraw budget exhausted)",
                    $"gamePath={vanillaPath}");
            }
            return;
        }

        _minionConvergenceRedrawWindow.Enqueue(nowUtc);
        _minionConvergenceRedrawCount++;
        Logger.LogDebug("{tag} Minion convergence corrective redraw for {user}: minion-attributed sound load resolves vanilla despite staged redirects (path={path} attempt={attempt} windowCount={windowCount})",
            SyncProgressTag, Pair.UserData.AliasOrUID, vanillaPath, _minionConvergenceRedrawCount, _minionConvergenceRedrawWindow.Count);
        PublishMinionDebug("Minion convergence: corrective redraw for vanilla sound resolution",
            $"gamePath={vanillaPath} attempt={_minionConvergenceRedrawCount}");
        RedrawMinionForConvergence(minionAddress, "vanilla-resolution");
    }

    private void RedrawMinionForConvergence(nint minionAddress, string reason)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var minionHandler = await _gameObjectHandlerFactory.Create(ObjectKind.MinionOrMount, () => minionAddress, isWatched: false).ConfigureAwait(false);
                await _ipcManager.Penumbra.RedrawAsync(Logger, minionHandler, Guid.NewGuid(), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Minion convergence redraw ({reason}) failed for {this}", reason, this);
            }
        });
    }

    private void TryQueueMinionReapply()
    {
        if (_minionReapplyInProgress || _charaHandler == null || _charaHandler.Address == nint.Zero)
        {
            return;
        }

        if (_dalamudUtil.IsInCutscene || _dalamudUtil.IsInGpose || !_ipcManager.Penumbra.APIAvailable || !_ipcManager.Glamourer.APIAvailable)
        {
            return;
        }

        var minionAddress = _dalamudUtil.GetMinionOrMountPtr(PlayerCharacter);
        if (minionAddress == nint.Zero)
        {
            _lastAppliedMinionAddress = nint.Zero;
            _lastSuccessfullyAppliedMinionAddress = nint.Zero;
            _lastSuccessfullyAppliedMinionName = string.Empty;
            _lastSuccessfullyAppliedMinionContentHash = null;
            _lastBoundMinionAddress = nint.Zero;
            _lastObservedMinionName = string.Empty;
            _observedMinionObjectAddress = nint.Zero;
            _observedMinionObjectSinceUtc = DateTime.MinValue;
            _lastObservedMinionTypeKey = null;
            _minionTypeDataWait.Reset();
            _minionPositionWatchStartUtc = DateTime.MinValue;
            _lastMinionPositionWatchPosition = null;
            _minionPositionWatchName = string.Empty;
            return;
        }

        if (minionAddress != _observedMinionObjectAddress)
        {
            _observedMinionObjectAddress = minionAddress;
            _observedMinionObjectSinceUtc = DateTime.UtcNow;
        }

        TryFastBindMinionCollection(minionAddress);

        StartPersistentMinionCacheLoad();
        var minionName = GetMinionOrMountTypeIdentity(minionAddress);
        if (minionName.StartsWith("object:", StringComparison.Ordinal))
        {
            if (ShouldLogMinionReapplyDebug("minion-reapply-unresolved-object"))
            {
                Logger.LogDebug("{tag} Ignoring unresolved minion/mount transition object for {user}: identity={identity} address={address:X}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, minionName, minionAddress);
                PublishMinionDebug("Ignoring unresolved minion/mount transition object", $"identity={minionName} address={minionAddress:X}");
            }
            return;
        }

        if (_lastObservedMinionTypeKey == null)
        {
            _lastObservedMinionTypeKey = ComputeCurrentMinionTypeKey();
        }

        if (!string.Equals(minionName, _lastObservedMinionName, StringComparison.Ordinal))
        {
            _lastObservedMinionTypeKey = ComputeCurrentMinionTypeKey();
            _minionTypeDataWait.BeginTypeChange(ComputeMinionContentHash(_cachedData), DateTime.UtcNow, !string.IsNullOrEmpty(_lastObservedMinionName));

            if (ShouldLogMinionReapplyDebug("minion-reapply-type-change"))
            {
                Logger.LogDebug("{tag} Minion type changed for {user}: previous={previous} current={current} awaitingTypeData={awaiting} staleContentHash={staleHash}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, _lastObservedMinionName, minionName, _minionTypeDataWait.AwaitingTypeData, _minionTypeDataWait.ContentHashAtTypeChange ?? "none");
                PublishMinionDebug("Minion type changed", $"previous={_lastObservedMinionName} current={minionName} awaitingTypeData={_minionTypeDataWait.AwaitingTypeData} staleContentHash={_minionTypeDataWait.ContentHashAtTypeChange ?? "none"}");
            }

            BeginMinionPositionWatch(minionAddress, minionName, "type-change");
            _lastAppliedMinionAddress = nint.Zero;
            _lastSuccessfullyAppliedMinionAddress = nint.Zero;
            _lastSuccessfullyAppliedMinionName = string.Empty;
            _lastSuccessfullyAppliedMinionContentHash = null;
            _lastBoundMinionAddress = nint.Zero;
            // the game reuses the companion object address across type changes, so the temp
            // mods state must reset with the identity change: otherwise the first application
            // for the new type neither counts as a first application (same address) nor shows
            // a write diff (the merged collection grows monotonically), and no redraw ever
            // fires even though the retyped object reloaded everything vanilla.
            _lastMinionTempModsAddress = nint.Zero;
            _lastMinionTempModsHash = 0;
            _lastObservedMinionName = minionName;
        }

        if (minionAddress == _lastAppliedMinionAddress && !HasUnappliedResidentMinionPaths(minionName))
        {
            return;
        }

        if (DateTime.UtcNow - _lastMinionReapplyAttempt < TimeSpan.FromMilliseconds(MinionReapplyRetryDelayMs))
        {
            return;
        }

        // Count every attempt, not only successful queues: while the receiver waits for
        // type-matching data the skip paths below would otherwise retry unthrottled on
        // every framework tick (observed: ~23 loops/sec during the type-change window).
        _lastMinionReapplyAttempt = DateTime.UtcNow;

        var minionData = GetMinionReapplyData(minionName);
        if (minionData == null)
        {
            if (ShouldLogMinionReapplyDebug("minion-reapply-skip:no-data"))
            {
                Logger.LogDebug("{tag} Minion reapply skipped for {user} (no cached/known minion data) address={address:X}", SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress);
                PublishMinionDebug("Minion reapply skipped (no data)", $"address={minionAddress:X}");
            }
            return;
        }

        if (!TryGetMinionReapplyChanges(minionData, out var changes, out var hasCustomize, out var hasGlamourer, out var hasFileReplacements))
        {
            if (ShouldLogMinionReapplyDebug("minion-reapply-skip:no-changes"))
            {
                Logger.LogDebug("{tag} Minion reapply skipped for {user} (no minion changes) address={address:X}", SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress);
                PublishMinionDebug("Minion reapply skipped (no changes)", $"address={minionAddress:X}");
            }
            return;
        }

        if (DateTime.UtcNow - _lastMinionCollectionBindAttempt > TimeSpan.FromMilliseconds(MinionCollectionBindRetryDelayMs))
        {
            _lastMinionCollectionBindAttempt = DateTime.UtcNow;
            _ = Task.Run(async () =>
            {
                try
                {
                    await EnsureMinionCollectionBindingsAsync(minionAddress).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "Minion collection binding failed for {this}", this);
                }
            });
        }

        if (minionAddress != _lastBoundMinionAddress && hasFileReplacements)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    _deferMinionRedrawForGlamourer = false;
                    _pendingDeferredMinionRedrawAddress = nint.Zero;
                    var bound = await TryApplyMinionFileReplacementsAsync(minionAddress, minionData, CancellationToken.None).ConfigureAwait(false);
                    if (bound)
                    {
                        _lastBoundMinionAddress = minionAddress;
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "Early minion bind failed for {this}", this);
                }
            });
        }

        if (ShouldLogMinionReapplyDebug("minion-reapply-queued"))
        {
            Logger.LogDebug("{tag} Queueing minion reapply for {user} address={address:X} lastApplied={lastApplied:X} lastBound={lastBound:X} (customize={customize}, glamourer={glamourer}, files={files}, collection={collection})",
                SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress, _lastAppliedMinionAddress, _lastBoundMinionAddress, hasCustomize, hasGlamourer, hasFileReplacements, _penumbraCollection);
            PublishMinionDebug("Minion reapply queued",
                $"address={minionAddress:X} name={minionName} lastApplied={_lastAppliedMinionAddress:X} lastBound={_lastBoundMinionAddress:X} customize={hasCustomize} glamourer={hasGlamourer} files={hasFileReplacements} collection={_penumbraCollection}");
        }

        _minionReapplyInProgress = true;
        _lastMinionReapplyAttempt = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                if (ShouldLogMinionReapplyDebug("minion-reapply-start"))
                {
                    Logger.LogDebug("{tag} Reapplying minion data for {user} address={address:X}", SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress);
                    PublishMinionDebug("Minion reapply start", $"address={minionAddress:X}");
                }
                var localChanges = new HashSet<PlayerChanges>(changes);
                var appliedFiles = false;
                if (hasFileReplacements)
                {
                    _deferMinionRedrawForGlamourer = false;
                    _pendingDeferredMinionRedrawAddress = nint.Zero;
                    appliedFiles = await TryApplyMinionFileReplacementsAsync(minionAddress, minionData, CancellationToken.None).ConfigureAwait(false);
                    if (appliedFiles)
                    {
                        localChanges.Remove(PlayerChanges.ForcedRedraw);
                    }
                }

                await ApplyCustomizationDataAsync(Guid.NewGuid(),
                    new KeyValuePair<ObjectKind, HashSet<PlayerChanges>>(ObjectKind.MinionOrMount, localChanges),
                    minionData,
                    new RedrawTracking(),
                    false,
                    CancellationToken.None).ConfigureAwait(false);

                if (appliedFiles)
                {
                    _lastBoundMinionAddress = minionAddress;
                }

                if (!hasFileReplacements || appliedFiles)
                {
                    _lastAppliedMinionAddress = minionAddress;
                    MarkMinionApplicationCurrent(minionAddress, minionName, minionData, "reapply");
                    if (IsReapplySnapshotSuperseded(minionData))
                    {
                        if (ShouldLogMinionReapplyDebug("minion-reapply-data:skip-superseded-wire"))
                        {
                            Logger.LogDebug("{tag} Not storing superseded minion reapply data for {user}: hash={hash}",
                                SyncProgressTag, Pair.UserData.AliasOrUID, minionData.DataHash?.Value ?? "none");
                            PublishMinionDebug("Skipping superseded minion reapply data store", $"hash={minionData.DataHash?.Value ?? "none"}");
                        }
                    }
                    else
                    {
                        RememberTypedMinionData(minionData, "reapply");
                        if (!string.IsNullOrEmpty(minionName))
                        {
                            RememberObservedMinionData(minionData, "reapply", minionName, DateTime.UtcNow);
                        }
                    }
                }
                else if (ShouldLogMinionReapplyDebug("minion-reapply-result:files-failed"))
                {
                    Logger.LogDebug("{tag} Minion reapply finished for {user} but file replacements were not applied; will retry (address={address:X} collection={collection})",
                        SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress, _penumbraCollection);
                    PublishMinionDebug("Minion reapply finished (files not applied; will retry)",
                        $"address={minionAddress:X} collection={_penumbraCollection}");
                }
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Minion reapply failed for {this}", this);
                PublishMinionDebug("Minion reapply failed", ex.ToString());
            }
            finally
            {
                _minionReapplyInProgress = false;
            }
        });
    }

    private static (string CleanData, bool HasTimestamp, long SenderTicks) ParseBypassEmoteEnvelope(string data)
    {
        if (string.IsNullOrEmpty(data))
        {
            return (string.Empty, false, 0);
        }

        var separatorIndex = data.LastIndexOf('|');
        if (separatorIndex < 0 || separatorIndex >= data.Length - 1)
        {
            return (data, false, 0);
        }

        var suffix = data[(separatorIndex + 1)..];
        if (!long.TryParse(suffix, out var ticks))
        {
            return (data, false, 0);
        }

        var payload = data[..separatorIndex];
        return (payload, true, ticks);
    }

    private static CharacterData GetEffectiveCharacterData(CharacterData data)
    {
        return data;
    }

    private async Task<bool> TryApplyMinionFileReplacementsAsync(nint minionAddress, CharacterData minionData, CancellationToken token)
    {
        var hasCollection = await EnsureMinionCollectionBindingsAsync(minionAddress).ConfigureAwait(false);
        if (!hasCollection)
        {
            _lastMinionWriteBlockReason = "collection binding failed";
            _lastMinionWriteBlockUtc = DateTime.UtcNow;
            if (ShouldLogMinionReapplyDebug("minion-files:bind-failed"))
            {
                Logger.LogDebug("{tag} Minion file replacements not applied for {user}: collection binding failed (address={address:X} collection={collection})",
                    SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress, _penumbraCollection);
                PublishMinionDebug("Minion file replacements not applied (collection binding failed)",
                    $"address={minionAddress:X} collection={_penumbraCollection}");
            }
            return false;
        }

        if (_penumbraCollection == Guid.Empty)
        {
            _lastMinionWriteBlockReason = "penumbra collection empty";
            _lastMinionWriteBlockUtc = DateTime.UtcNow;
            if (ShouldLogMinionReapplyDebug("minion-files:no-collection"))
            {
                Logger.LogDebug("{tag} Minion file replacements not applied for {user}: Penumbra collection is empty (address={address:X})",
                    SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress);
                PublishMinionDebug("Minion file replacements not applied (collection empty)", $"address={minionAddress:X}");
            }
            return false;
        }

        var missingFiles = TryCalculateModdedDictionary(Guid.NewGuid(), minionData, out var moddedPaths, token);
        if (missingFiles.Count > 0 || moddedPaths.Count == 0)
        {
            _lastMinionWriteBlockReason = missingFiles.Count > 0 ? $"missing {missingFiles.Count} files in cache" : "no modded paths resolved";
            _lastMinionWriteBlockUtc = DateTime.UtcNow;
            if (ShouldLogMinionReapplyDebug("minion-files:missing-or-empty"))
            {
                var firstMissingHash = missingFiles.Count > 0 ? (missingFiles[0]?.Hash ?? string.Empty) : string.Empty;
                Logger.LogDebug("{tag} Minion file replacements not applied for {user}: missingFiles={missing} firstMissingHash={hash} moddedPaths={paths} (address={address:X})",
                    SyncProgressTag, Pair.UserData.AliasOrUID, missingFiles.Count, firstMissingHash, moddedPaths.Count, minionAddress);
                PublishMinionDebug("Minion file replacements not applied (missing files or empty paths)",
                    $"address={minionAddress:X} missingFiles={missingFiles.Count} firstMissingHash={firstMissingHash} moddedPaths={moddedPaths.Count}");
            }
            return false;
        }

        var validMinionGamePaths = GetNormalizedGamePathsForObjectKind(minionData, ObjectKind.MinionOrMount);
        var playerGamePaths = GetNormalizedGamePathsForObjectKind(minionData, ObjectKind.Player);
        var tempMods = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in moddedPaths)
        {
            var normalizedGamePath = entry.Key.GamePath.Replace('\\', '/').ToLowerInvariant();
            if (!ShouldIncludeInMinionOverrides(normalizedGamePath, validMinionGamePaths, playerGamePaths)) continue;
            tempMods[normalizedGamePath] = entry.Value;
        }
        // type-exact reapplies run on minion-only snapshots where the player file replacements are
        // stripped by design - sound redirects that arrived inside the player data are invisible to
        // the gate above. the override registry is curated from full-data applications though, so
        // merge it in: it is the authoritative cross-object-kind sound/vfx state for this pair.
        foreach (var registered in _lastKnownMinionFileOverrides)
        {
            if (!tempMods.ContainsKey(registered.Key) && IsEnforceableOverrideValue(registered.Value))
            {
                tempMods[registered.Key] = registered.Value;
            }
        }
        var scdEntries = 0;
        foreach (var key in tempMods.Keys)
        {
            if (key.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)) scdEntries++;
        }
        Logger.LogDebug("{tag} Minion temp mods write for {user}: entries={entries} scdEntries={scd} registrySize={registry}",
            SyncProgressTag, Pair.UserData.AliasOrUID, tempMods.Count, scdEntries, _lastKnownMinionFileOverrides.Count);
        var applied = await ApplyMinionTempModsAsync(minionAddress, tempMods, token, GetMinionValidationPaths(minionData), minionData.ManipulationData).ConfigureAwait(false);
        if (applied)
        {
            _lastMinionWriteBlockReason = null;
        }
        else
        {
            _lastMinionWriteBlockReason = "temp mods apply returned false";
            _lastMinionWriteBlockUtc = DateTime.UtcNow;
        }
        if (!applied && ShouldLogMinionReapplyDebug("minion-files:tempmods-failed"))
        {
            Logger.LogDebug("{tag} Minion file replacements not applied for {user}: temp mods apply failed (address={address:X} entries={entries} collection={collection})",
                SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress, tempMods.Count, _penumbraCollection);
            PublishMinionDebug("Minion file replacements not applied (temp mods apply failed)",
                $"address={minionAddress:X} entries={tempMods.Count} collection={_penumbraCollection}");
        }

        return applied;
    }

    private async Task EnsureMinionPlaybackRedirectsInPlayerCollectionAsync(Dictionary<string, string> tempMods, CancellationToken token)
    {
        var hasPlaybackEntries = false;
        foreach (var key in tempMods.Keys)
        {
            if (IsPlaybackLazyType(key))
            {
                hasPlaybackEntries = true;
                break;
            }
        }

        if (!hasPlaybackEntries || _penumbraCollection == Guid.Empty)
        {
            return;
        }

        await _playerCollectionWriteLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var desiredCompanionPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in _lastLoadedCompanionCollectionPaths)
            {
                desiredCompanionPaths[item.Key] = item.Value;
            }

            var playbackEntries = 0;
            foreach (var item in tempMods)
            {
                if (!IsPlaybackLazyType(item.Key)) continue;
                desiredCompanionPaths[NormalizeCollectionGamePath(item.Key)] = item.Value;
                playbackEntries++;
            }

            if (playbackEntries == 0 || LoadedCompanionCollectionMatches(desiredCompanionPaths))
            {
                return;
            }

            await _ipcManager.Penumbra.SetTemporaryModsAsync(Logger, Guid.NewGuid(), _penumbraCollection, desiredCompanionPaths, CompanionCollectionTempModTag).ConfigureAwait(false);
            StoreLoadedCompanionCollectionPaths(desiredCompanionPaths);
            Logger.LogDebug("{tag} Staged minion playback redirects in player collection for {user}: playbackEntries={playback} totalEntries={entries} collection={collection}",
                SyncProgressTag, Pair.UserData.AliasOrUID, playbackEntries, desiredCompanionPaths.Count, _penumbraCollection);
            PublishMinionDebug("Minion playback redirects staged in player collection",
                $"playbackEntries={playbackEntries} totalEntries={desiredCompanionPaths.Count} collection={_penumbraCollection}");
        }
        finally
        {
            _playerCollectionWriteLock.Release();
        }
    }

    private async Task RemoveStagedSoundRepairRedirectsAsync()
    {
        if (_soundRepairCollections.IsEmpty && _lastStagedSoundRepairCollection == Guid.Empty)
        {
            return;
        }

        foreach (var collectionId in _soundRepairCollections.Keys)
        {
            try
            {
                await _ipcManager.Penumbra.RemoveTemporaryModAsync(Logger, collectionId, SoundRepairTempModTag).ConfigureAwait(false);
                Logger.LogDebug("{tag} Removed staged minion sound redirects for {user}: collection={collection}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, collectionId);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "{tag} Failed to remove staged sound redirects for {user}: collection={collection}",
                    SyncProgressTag, Pair.UserData.AliasOrUID, collectionId);
            }
        }
        _soundRepairCollections.Clear();
        _lastStagedSoundRepairCollection = Guid.Empty;
        _lastStagedSoundRepairHash = 0;
        PublishMinionDebug("Staged minion sound redirects removed (companion unmodded)", string.Empty);
    }

    private async Task EnsureMinionSoundRedirectsInLocalSoundCollectionAsync(Dictionary<string, string> tempMods)
    {
        // the scd override registry is the authoritative cross-kind sound state. repair overrides
        // are reconciled against it on every pass: entries the registry no longer covers are
        // dropped (mod removal must propagate), entries it covers are re-added even when an
        // in-flight registry rebuild temporarily cleared the accumulation. write-pass content
        // counts as in-flight data whose registration has not converged yet.
        var coveredSoundPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _lastKnownMinionScdOverrides)
        {
            if (!IsEnforceableOverrideValue(item.Value)) continue;
            var normalized = NormalizeCollectionGamePath(item.Key);
            coveredSoundPaths.Add(normalized);
            _soundRepairOverrides[normalized] = item.Value;
        }

        foreach (var item in tempMods)
        {
            if (!item.Key.EndsWith(".scd", StringComparison.OrdinalIgnoreCase) || !IsEnforceableOverrideValue(item.Value)) continue;
            var normalized = NormalizeCollectionGamePath(item.Key);
            coveredSoundPaths.Add(normalized);
            _soundRepairOverrides[normalized] = item.Value;
        }

        foreach (var key in _soundRepairOverrides.Keys)
        {
            if (!coveredSoundPaths.Contains(key))
            {
                _soundRepairOverrides.TryRemove(key, out _);
            }
        }

        // reconcile in both directions: when the override registry lost every sound entry
        // (mod removal), the staged redirects in the local collection must be removed instead
        // of leaking the modded sound resolution forever.
        if (_soundRepairOverrides.Count == 0)
        {
            await RemoveStagedSoundRepairRedirectsAsync().ConfigureAwait(false);
            return;
        }

        var objectIndex = await _dalamudUtil.RunOnFrameworkThread<ushort?>(() =>
        {
            var gameObject = _dalamudUtil.GetPlayerCharacter();
            return gameObject?.ObjectIndex;
        }).ConfigureAwait(false);
        if (!objectIndex.HasValue)
        {
            return;
        }

        var collection = await _ipcManager.Penumbra.GetCollectionForObjectAsync(objectIndex.Value).ConfigureAwait(false);
        if (!collection.Valid || collection.Id == Guid.Empty)
        {
            return;
        }

        var soundMods = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _soundRepairOverrides)
        {
            if (IsEnforceableOverrideValue(item.Value))
            {
                soundMods[item.Key] = item.Value;
            }
        }

        if (soundMods.Count == 0)
        {
            return;
        }

        var soundModsHash = ComputeTempModsHash(soundMods);
        if (collection.Id == _lastStagedSoundRepairCollection && soundModsHash == _lastStagedSoundRepairHash)
        {
            return;
        }

        await _ipcManager.Penumbra.SetTemporaryModsAsync(Logger, Guid.NewGuid(), collection.Id, soundMods, SoundRepairTempModTag).ConfigureAwait(false);
        _soundRepairCollections[collection.Id] = 0;
        _lastStagedSoundRepairCollection = collection.Id;
        _lastStagedSoundRepairHash = soundModsHash;
        Logger.LogDebug("{tag} Proactively staged minion sound redirects for {user}: entries={entries} collection={collection} collectionName={name}",
            SyncProgressTag, Pair.UserData.AliasOrUID, soundMods.Count, collection.Id, collection.Name);
        PublishMinionDebug("Minion sound redirects proactively staged",
            $"entries={soundMods.Count} collection={collection.Id} collectionName={collection.Name}");
    }

    private bool IsMinionRelevantCollectionKey(string gamePath, IReadOnlyDictionary<string, string> tempMods)
    {
        return tempMods.ContainsKey(gamePath) || _lastKnownMinionFileOverrides.ContainsKey(gamePath);
    }

    private void MarkMinionRelevantContentWriteIfNeeded(
        IEnumerable<string> changedKeys,
        IReadOnlyDictionary<string, string> mergedTempMods,
        IReadOnlyDictionary<string, string> tempMods)
    {
        foreach (var changedKey in changedKeys)
        {
            if (!mergedTempMods.ContainsKey(changedKey)) continue;
            if (!IsMinionRelevantCollectionKey(changedKey, tempMods)) continue;
            _lastMinionRelevantContentWriteUtc = DateTime.UtcNow;
            return;
        }
    }

    private static Dictionary<string, string> CreateAuthoritativeMinionCollectionPaths(Dictionary<string, string> tempMods)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in tempMods)
        {
            result[item.Key.Replace('\\', '/').ToLowerInvariant()] = item.Value;
        }

        return result;
    }

    private static string NormalizeCollectionGamePath(string path)
    {
        return path.Replace('\\', '/').ToLowerInvariant();
    }

    private void ComputePlayerCollectionDiff(Dictionary<string, string> collectionPaths,
        out HashSet<string> added, out HashSet<string> contentChanged, out HashSet<string> removed)
    {
        added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        contentChanged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in collectionPaths)
        {
            var normalizedGamePath = NormalizeCollectionGamePath(item.Key);
            if (!_lastLoadedCollectionPaths.TryGetValue(normalizedGamePath, out var existingPath))
            {
                added.Add(normalizedGamePath);
            }
            else if (!string.Equals(existingPath, item.Value, StringComparison.OrdinalIgnoreCase))
            {
                contentChanged.Add(normalizedGamePath);
            }
        }
        foreach (var loadedKey in _lastLoadedCollectionPaths.Keys)
        {
            var stillPresent = false;
            foreach (var item in collectionPaths)
            {
                if (string.Equals(NormalizeCollectionGamePath(item.Key), loadedKey, StringComparison.OrdinalIgnoreCase))
                {
                    stillPresent = true;
                    break;
                }
            }
            if (!stillPresent)
            {
                removed.Add(loadedKey);
            }
        }
    }

    private bool PlayerPartitionChangesLackObjectImpact(
        HashSet<string> added, HashSet<string> contentChanged, HashSet<string> removed, out string diagnostic)
    {
        var playerAddress = _charaHandler?.Address ?? nint.Zero;
        var coverage = _playerObjectResourceTracker.GetTrackedPathCount(playerAddress);
        var trackingHasCoverage = coverage > 0;
        var requiredCount = 0;
        var suppressedCount = 0;
        var requestedCount = 0;
        var requiredExamples = new List<string>();
        var suppressedExamples = new List<string>();

        foreach (var path in added)
        {
            EvaluatePath(RequestAwareRedrawPolicy.PathChangeKind.Added, path);
        }
        foreach (var path in contentChanged)
        {
            EvaluatePath(RequestAwareRedrawPolicy.PathChangeKind.ContentChanged, path);
        }
        foreach (var path in removed)
        {
            EvaluatePath(RequestAwareRedrawPolicy.PathChangeKind.Removed, path);
        }

        diagnostic = string.Format(
            "coverage={0} added={1} changed={2} removed={3} requested={4} required={5} suppressed={6} requiredExamples=[{7}] suppressedExamples=[{8}]",
            coverage, added.Count, contentChanged.Count, removed.Count, requestedCount, requiredCount, suppressedCount,
            string.Join(',', requiredExamples), string.Join(',', suppressedExamples));
        return requiredCount == 0 && trackingHasCoverage;

        void EvaluatePath(RequestAwareRedrawPolicy.PathChangeKind kind, string path)
        {
            var wasRequested = _playerObjectResourceTracker.TryGetRequest(playerAddress, path, out var record);
            if (wasRequested) requestedCount++;
            // runtime-resolved leaf types never justify recreation: vfx/sound/animation leaves
            // re-resolve at their natural trigger and the playback restart path re-arms them
            // after genuinely required recreations. recreating the object for them would only
            // destroy the running animation and sound for no visual gain.
            var requires = RequestAwareRedrawPolicy.PathRequiresRedraw(
                kind, wasRequested, wasRequested && record.LastResolutionPassThrough, trackingHasCoverage,
                IsRuntimeResolvedLeafType(path));
            if (requires)
            {
                requiredCount++;
                if (requiredExamples.Count < 3)
                {
                    requiredExamples.Add(path + (wasRequested ? (record.LastResolutionPassThrough ? "(req:vanilla)" : "(req)") : "(no-coverage)"));
                }
            }
            else
            {
                suppressedCount++;
                if (suppressedExamples.Count < 3)
                {
                    suppressedExamples.Add(path);
                }
            }
        }
    }

    private void InvalidateLoadedCollectionPathStates()
    {
        _lastLoadedCollectionPaths.Clear();
        _lastLoadedCollectionPathsCollection = Guid.Empty;
        _lastLoadedCompanionCollectionPaths.Clear();
        _lastLoadedCompanionCollectionPathsCollection = Guid.Empty;
        _lastLoadedMinionCollectionPaths.Clear();
        _lastLoadedMinionCollectionPathsCollection = Guid.Empty;
    }

    private void StoreLoadedCollectionPaths(Dictionary<string, string> collectionPaths)
    {
        _lastLoadedCollectionPaths.Clear();
        foreach (var item in collectionPaths)
        {
            _lastLoadedCollectionPaths[NormalizeCollectionGamePath(item.Key)] = item.Value;
        }
        _lastLoadedCollectionPathsCollection = _penumbraCollection;
    }

    private void StoreLoadedCompanionCollectionPaths(Dictionary<string, string> collectionPaths)
    {
        _lastLoadedCompanionCollectionPaths.Clear();
        foreach (var item in collectionPaths)
        {
            _lastLoadedCompanionCollectionPaths[NormalizeCollectionGamePath(item.Key)] = item.Value;
        }
        _lastLoadedCompanionCollectionPathsCollection = _penumbraCollection;
    }

    private void StoreLoadedMinionCollectionPaths(Dictionary<string, string> collectionPaths)
    {
        _lastLoadedMinionCollectionPaths.Clear();
        foreach (var item in collectionPaths)
        {
            _lastLoadedMinionCollectionPaths[NormalizeCollectionGamePath(item.Key)] = item.Value;
        }
        _lastLoadedMinionCollectionPathsCollection = _penumbraMinionCollection;
    }

    // file-swap overrides resolve to game paths (chara/...), not physical files - they are
    // enforceable by construction. only local filesystem resolutions can dangle and therefore
    // gate on File.Exists; applying that check to game paths evicts every file swap and makes
    // the convergence rewrite fight the apply path in an endless redraw oscillation.
    private static bool IsEnforceableOverrideValue(string? value)
        => !Data.SenderResourceProvenance.OverrideTargetNeedsFileExistence(value) || File.Exists(value);

    private bool LoadedMinionCollectionMatches(Dictionary<string, string> desiredPaths)
    {
        if (_penumbraMinionCollection == Guid.Empty
            || _lastLoadedMinionCollectionPathsCollection != _penumbraMinionCollection
            || _lastLoadedMinionCollectionPaths.Count != desiredPaths.Count)
        {
            return false;
        }

        foreach (var item in desiredPaths)
        {
            var normalizedPath = NormalizeCollectionGamePath(item.Key);
            if (!_lastLoadedMinionCollectionPaths.TryGetValue(normalizedPath, out var loadedValue)
                || !string.Equals(loadedValue, item.Value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private bool LoadedCollectionMatches(Dictionary<string, string> collectionPaths)
    {
        if (_penumbraCollection == Guid.Empty
            || _lastLoadedCollectionPathsCollection != _penumbraCollection
            || _lastLoadedCollectionPaths.IsEmpty
            || _lastLoadedCollectionPaths.Count != collectionPaths.Count)
        {
            return false;
        }

        foreach (var item in collectionPaths)
        {
            var normalizedGamePath = NormalizeCollectionGamePath(item.Key);
            if (!_lastLoadedCollectionPaths.TryGetValue(normalizedGamePath, out var existingPath)
                || !string.Equals(existingPath, item.Value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private bool LoadedCompanionCollectionMatches(Dictionary<string, string> collectionPaths)
    {
        if (_penumbraCollection == Guid.Empty
            || _lastLoadedCompanionCollectionPathsCollection != _penumbraCollection
            || _lastLoadedCompanionCollectionPaths.IsEmpty
            || _lastLoadedCompanionCollectionPaths.Count != collectionPaths.Count)
        {
            return false;
        }

        foreach (var item in collectionPaths)
        {
            var normalizedGamePath = NormalizeCollectionGamePath(item.Key);
            if (!_lastLoadedCompanionCollectionPaths.TryGetValue(normalizedGamePath, out var existingPath)
                || !string.Equals(existingPath, item.Value, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private HashSet<string> ComputeChangedCompanionCollectionKeys(Dictionary<string, string> collectionPaths)
    {
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in collectionPaths)
        {
            var normalizedGamePath = NormalizeCollectionGamePath(item.Key);
            if (!_lastLoadedCompanionCollectionPaths.TryGetValue(normalizedGamePath, out var existingPath)
                || !string.Equals(existingPath, item.Value, StringComparison.OrdinalIgnoreCase))
            {
                changed.Add(normalizedGamePath);
            }
        }
        foreach (var loadedKey in _lastLoadedCompanionCollectionPaths.Keys)
        {
            if (!collectionPaths.Any(item => string.Equals(NormalizeCollectionGamePath(item.Key), loadedKey, StringComparison.OrdinalIgnoreCase)))
            {
                changed.Add(loadedKey);
            }
        }
        return changed;
    }

    private HashSet<string> ComputeChangedMinionCollectionKeys(Dictionary<string, string> collectionPaths)
    {
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in collectionPaths)
        {
            var normalizedGamePath = NormalizeCollectionGamePath(item.Key);
            if (!_lastLoadedMinionCollectionPaths.TryGetValue(normalizedGamePath, out var existingPath)
                || !string.Equals(existingPath, item.Value, StringComparison.OrdinalIgnoreCase))
            {
                changed.Add(normalizedGamePath);
            }
        }
        foreach (var loadedKey in _lastLoadedMinionCollectionPaths.Keys)
        {
            if (!collectionPaths.Any(item => string.Equals(NormalizeCollectionGamePath(item.Key), loadedKey, StringComparison.OrdinalIgnoreCase)))
            {
                changed.Add(loadedKey);
            }
        }
        return changed;
    }

    private static bool IsLazyLoadLeafType(string gamePath)
        => PlaybackResourcePaths.IsLazyLoadLeafType(gamePath);

    private static bool IsRuntimeResolvedLeafType(string gamePath)
        => PlaybackResourcePaths.IsRuntimeResolvedLeafType(gamePath);

    private static bool IsPlaybackLazyType(string gamePath)
        => PlaybackResourcePaths.IsPlaybackLazyType(gamePath);

    private static bool AllChangedPathsAreCompanionExclusive(HashSet<string> changedGamePaths, CharacterData charaData)
    {
        var minionGamePaths = GetNormalizedGamePathsForObjectKind(charaData, ObjectKind.MinionOrMount);
        var nonMinionGamePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var objectKind in charaData.FileReplacements.Keys)
        {
            if (objectKind == ObjectKind.MinionOrMount) continue;
            foreach (var path in GetNormalizedGamePathsForObjectKind(charaData, objectKind))
            {
                nonMinionGamePaths.Add(path);
            }
        }
        foreach (var changedPath in changedGamePaths)
        {
            var normalized = changedPath.Replace('\\', '/').ToLowerInvariant();
            // lazy leaf types never require a player redraw: redirects are consulted at load time,
            // and already-playing sounds/emotes get reloaded through the native playback restart of
            // the emote reconcile service instead. redrawing the object for them only flickers the
            // pair and their companions without changing the outcome.
            if (normalized.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)
                || normalized.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)
                || normalized.EndsWith(".atex", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var isCompanionPath = minionGamePaths.Contains(normalized) && !nonMinionGamePaths.Contains(normalized);
            if (!isCompanionPath)
            {
                return false;
            }
        }
        return true;
    }

    private async Task<bool> ApplyMinionTempModsToCollectionAsync(Dictionary<string, string> tempMods)
    {
        // empty desired content is only meaningless when nothing is staged: on a mod removal
        // the write must still run so penumbra drops the stale redirects. tag-replacement alone
        // does not clear them because penumbra treats an empty dictionary as a no-op.
        if (tempMods.Count == 0 && _lastLoadedMinionCollectionPaths.IsEmpty)
        {
            return false;
        }

        await EnsureMinionPenumbraCollectionAsync().ConfigureAwait(false);
        if (_penumbraMinionCollection == Guid.Empty)
        {
            _lastMinionWriteBlockReason = "minion collection creation failed";
            _lastMinionWriteBlockUtc = DateTime.UtcNow;
            if (ShouldLogMinionReapplyDebug("minion-tempmods:no-minion-collection"))
            {
                Logger.LogDebug("{tag} Minion temp mods not written for {user}: minion collection is empty after ensure",
                    SyncProgressTag, Pair.UserData.AliasOrUID);
                PublishMinionDebug("Minion temp mods not written (collection creation failed)", string.Empty);
            }
            return false;
        }

        await EnsurePenumbraCollectionAsync().ConfigureAwait(false);
        await EnsureMinionPlaybackRedirectsInPlayerCollectionAsync(tempMods, CancellationToken.None).ConfigureAwait(false);
        await EnsureMinionSoundRedirectsInLocalSoundCollectionAsync(tempMods).ConfigureAwait(false);

        var tempModsHash = ComputeTempModsHash(tempMods);
        if (tempModsHash == _lastMinionTempModsHash
            && DateTime.UtcNow - _lastMinionTempModsApplyAttempt < TimeSpan.FromMilliseconds(MinionTempModsCooldownMs))
        {
            return true;
        }

        // Competing writers must serialize: previously a concurrent application made the
        // caller believe its write succeeded while it was silently dropped, so the reapply
        // chain marked data as current that never reached Penumbra.
        await _minionTempModsApplyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var mergedTempMods = CreateAuthoritativeMinionCollectionPaths(tempMods);
            var writeRequired = !LoadedMinionCollectionMatches(mergedTempMods);
            var changedWriteKeys = writeRequired
                ? ComputeChangedMinionCollectionKeys(mergedTempMods)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (writeRequired)
            {
                if (mergedTempMods.Count == 0)
                {
                    await _ipcManager.Penumbra.RemoveTemporaryModAsync(Logger, _penumbraMinionCollection, "SpheneChara_Files").ConfigureAwait(false);
                    StoreLoadedMinionCollectionPaths(mergedTempMods);
                    Logger.LogDebug("{tag} Minion temp mods removed for {user}: mod state is now unmodded, collection={collection}",
                        SyncProgressTag, Pair.UserData.AliasOrUID, _penumbraMinionCollection);
                    PublishMinionDebug("Minion temp mods removed (companion unmodded)",
                        $"collection={_penumbraMinionCollection}");
                }
                else
                {
                    await _ipcManager.Penumbra.SetTemporaryModsAsync(Logger, Guid.NewGuid(), _penumbraMinionCollection, mergedTempMods).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(_cachedData?.ManipulationData))
                    {
                        await _ipcManager.Penumbra.SetManipulationDataAsync(Logger, Guid.NewGuid(), _penumbraMinionCollection, _cachedData.ManipulationData).ConfigureAwait(false);
                    }
                    StoreLoadedMinionCollectionPaths(mergedTempMods);
                    MarkMinionRelevantContentWriteIfNeeded(changedWriteKeys, mergedTempMods, tempMods);
                    Logger.LogDebug("{tag} Minion temp mods written for {user}: mergedEntries={entries} minionEntries={minionEntries} collection={collection}",
                        SyncProgressTag, Pair.UserData.AliasOrUID, mergedTempMods.Count, tempMods.Count, _penumbraMinionCollection);
                    PublishMinionDebug("Minion temp mods written",
                        $"mergedEntries={mergedTempMods.Count} minionEntries={tempMods.Count} collection={_penumbraMinionCollection}");
                }
            }
            else if (ShouldLogMinionReapplyDebug("minion-tempmods:skip-collection-rewrite"))
            {
                Logger.LogDebug("{tag} Minion temp mods collection already current for {user}; skipping remove/re-add (entries={entries} collection={collection})",
                    SyncProgressTag, Pair.UserData.AliasOrUID, mergedTempMods.Count, _penumbraMinionCollection);
                PublishMinionDebug("Minion temp mods collection already current (skipping rewrite)",
                    $"entries={mergedTempMods.Count} collection={_penumbraMinionCollection}");
            }

            _lastMinionTempModsApplyAttempt = DateTime.UtcNow;
            _lastMinionTempModsAddress = nint.Zero;
            _lastMinionTempModsHash = tempModsHash;
            _lastMinionTempModsCollection = _penumbraMinionCollection;
            _lastTempModWriteEntries = mergedTempMods.Count;
            _lastTempModWriteHadScd = mergedTempMods.Keys.Any(k => k.EndsWith(".scd", StringComparison.OrdinalIgnoreCase));
            _lastTempModWriteUtc = DateTime.UtcNow;
        }
        finally
        {
            _minionTempModsApplyLock.Release();
        }

        return true;
    }

    private async Task<bool> ApplyMinionTempModsAsync(nint minionAddress, Dictionary<string, string> tempMods, CancellationToken token, IReadOnlyCollection<string>? validationPaths = null, string? manipulationData = null, bool forceRewrite = false)
    {
        // same removal contract as the collection write path: empty desired content must still
        // run when redirects are staged, otherwise a mod removal never reaches penumbra.
        if (tempMods.Count == 0 && _lastLoadedMinionCollectionPaths.IsEmpty)
        {
            return false;
        }

        var tempModsHash = ComputeTempModsHash(tempMods);
        var hasCollection = await EnsureMinionCollectionBindingsAsync(minionAddress).ConfigureAwait(false);
        if (!hasCollection || _penumbraMinionCollection == Guid.Empty)
        {
            _lastMinionWriteBlockReason = hasCollection ? "minion collection empty" : "minion collection binding failed";
            _lastMinionWriteBlockUtc = DateTime.UtcNow;
            return false;
        }

        await EnsureMinionPlaybackRedirectsInPlayerCollectionAsync(tempMods, token).ConfigureAwait(false);
        await EnsureMinionSoundRedirectsInLocalSoundCollectionAsync(tempMods).ConfigureAwait(false);

        // Competing writers must serialize: previously a concurrent application made the
        // caller believe its write succeeded while it was silently dropped, so the reapply
        // chain marked data as current that never reached Penumbra. The skip evaluation
        // lives inside the lock because the collection state may change while waiting.
        await _minionTempModsApplyLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // forceRewrite bypasses the hash skip: the convergence monitor only invokes a write
            // when the staged bookkeeping already diverges from the desired state, so the hash
            // equality of a previously latched write must not block the corrective rewrite -
            // that latch is exactly the poisoning case when an earlier write never reached
            // penumbra or the collection lost its content externally.
            var stateUnchanged = !forceRewrite
                && !_pendingPenumbraReapply
                && minionAddress == _lastMinionTempModsAddress
                && tempModsHash == _lastMinionTempModsHash
                && _penumbraMinionCollection == _lastMinionTempModsCollection;
            if (stateUnchanged)
            {
                // budget exhausted before validating: once the written state is accepted as
                // converged, the expensive penumbra resolution query must not run on every
                // reapply cycle either - the answer is already decided.
                if (_minionValidationRedrawCount >= 2)
                {
                    if (ShouldLogMinionReapplyDebug("minion-tempmods:validation-budget-exhausted"))
                    {
                        Logger.LogDebug("{tag} Minion temp mods accepted as converged for {user} without further validation (address={address:X} entries={entries} collection={collection})",
                            SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress, tempMods.Count, _penumbraMinionCollection);
                        PublishMinionDebug("Minion temp mods accepted without further redraws (validation budget exhausted)",
                            $"address={minionAddress:X} collection={_penumbraMinionCollection} entries={tempMods.Count}");
                    }
                    return true;
                }

                if (await AreMinionValidationPathsActiveAsync(validationPaths).ConfigureAwait(false))
                {
                    if (ShouldLogMinionReapplyDebug("minion-tempmods:skip-unchanged"))
                    {
                        Logger.LogDebug("{tag} Minion temp mods unchanged and active for {user}; skipping redraw (address={address:X} entries={entries} collection={collection})",
                            SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress, tempMods.Count, _penumbraMinionCollection);
                        PublishMinionDebug("Minion temp mods unchanged and active (skipping redraw)",
                            $"address={minionAddress:X} collection={_penumbraMinionCollection} entries={tempMods.Count}");
                    }
                    return true;
                }

                // validation failure is diagnostic-only: the measurement queries resources
                // penumbra attributes to the minion object, but companion loads resolve against
                // the owner player collection - most of them never appear in the minion object
                // attribution at all, so "not active" is the normal state of a working redirect
                // (proven in live logs: validation failures while model/vfx/sound all display
                // correctly). a redraw cannot fix a measurement artifact - it only unloads every
                // resource, restarts looping sounds and re-arms the very failure it observes.
                // genuine convergence is covered by the first-application redraw and the
                // resident-path reapply gate, both of which act on real state instead.
                _minionValidationRedrawCount++;
                if (ShouldLogMinionReapplyDebug("minion-tempmods:unchanged-inactive"))
                {
                    Logger.LogDebug("{tag} Minion temp mods unchanged and validation paths not active for {user} - diagnostic only, no redraw (address={address:X} entries={entries} collection={collection})",
                        SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress, tempMods.Count, _penumbraMinionCollection);
                    PublishMinionDebug("Minion validation paths not active (diagnostic only, accepted as converged)",
                        $"address={minionAddress:X} collection={_penumbraMinionCollection} entries={tempMods.Count}");
                }
                return true;
            }
            else
            {
                _minionValidationRedrawCount = 0;
            }

            var mergedTempMods = CreateAuthoritativeMinionCollectionPaths(tempMods);
            var writeRequired = !LoadedMinionCollectionMatches(mergedTempMods);
            var changedWriteKeys = writeRequired
                ? ComputeChangedMinionCollectionKeys(mergedTempMods)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var minionHandler = await _gameObjectHandlerFactory.Create(ObjectKind.MinionOrMount, () => minionAddress, isWatched: false).ConfigureAwait(false);
            if (writeRequired)
            {
                if (mergedTempMods.Count == 0)
                {
                    await _ipcManager.Penumbra.RemoveTemporaryModAsync(Logger, _penumbraMinionCollection, "SpheneChara_Files").ConfigureAwait(false);
                    StoreLoadedMinionCollectionPaths(mergedTempMods);
                    Logger.LogDebug("{tag} Minion temp mods removed for {user}: mod state is now unmodded, collection={collection}",
                        SyncProgressTag, Pair.UserData.AliasOrUID, _penumbraMinionCollection);
                    PublishMinionDebug("Minion temp mods removed (companion unmodded)",
                        $"collection={_penumbraMinionCollection}");
                }
                else
                {
                    await _ipcManager.Penumbra.SetTemporaryModsAsync(Logger, Guid.NewGuid(), _penumbraMinionCollection, mergedTempMods).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(manipulationData))
                    {
                        await _ipcManager.Penumbra.SetManipulationDataAsync(Logger, Guid.NewGuid(), _penumbraMinionCollection, manipulationData).ConfigureAwait(false);
                    }
                    StoreLoadedMinionCollectionPaths(mergedTempMods);
                    MarkMinionRelevantContentWriteIfNeeded(changedWriteKeys, mergedTempMods, tempMods);
                    Logger.LogDebug("{tag} Minion temp mods written before redraw for {user}: mergedEntries={entries} minionEntries={minionEntries} collection={collection}",
                        SyncProgressTag, Pair.UserData.AliasOrUID, mergedTempMods.Count, tempMods.Count, _penumbraMinionCollection);
                    PublishMinionDebug("Minion temp mods written before redraw",
                        $"mergedEntries={mergedTempMods.Count} minionEntries={tempMods.Count} collection={_penumbraMinionCollection}");
                }
            }
            else if (ShouldLogMinionReapplyDebug("minion-tempmods:skip-collection-rewrite"))
            {
                Logger.LogDebug("{tag} Minion temp mods collection already current for {user}; skipping collection rewrite before redraw (entries={entries} collection={collection})",
                    SyncProgressTag, Pair.UserData.AliasOrUID, mergedTempMods.Count, _penumbraMinionCollection);
                PublishMinionDebug("Minion temp mods collection already current (skipping rewrite before redraw)",
                    $"entries={mergedTempMods.Count} collection={_penumbraMinionCollection}");
            }

            // the redraw decision is diff- and lifetime-driven, not write-driven: resident resources
            // never re-request while the object lives, so their changes still redraw. playback leaf
            // types normally re-request through natural triggers, but a spawn or earlier corrective
            // redraw that happened before those leaves were staged has already missed its one trigger.
            // Exactly that object generation needs one corrective redraw. an object whose first frame
            // happened after the content write already resolved through the active redirects and must
            // not be redrawn merely because its address is new to the apply bookkeeping. keys that only
            // enter the merged write through the player collection state remain excluded as write noise.
            var isFirstApplicationForObject = minionAddress != _lastMinionTempModsAddress;
            var objectPresentBeforeContentWrite = minionAddress == _observedMinionObjectAddress
                && _observedMinionObjectSinceUtc != DateTime.MinValue
                && (_lastMinionRelevantContentWriteUtc == DateTime.MinValue
                    || _observedMinionObjectSinceUtc < _lastMinionRelevantContentWriteUtc);
            var diffContainsResidentChange = false;
            var residentDriverKeys = new List<string>();
            foreach (var changedKey in changedWriteKeys)
            {
                if (IsRuntimeResolvedLeafType(changedKey)) continue;
                if (!IsMinionRelevantCollectionKey(changedKey, tempMods)) continue;
                diffContainsResidentChange = true;
                if (residentDriverKeys.Count < 5) residentDriverKeys.Add(changedKey);
            }

            var playbackActivationDrivers = MinionActivationRedrawPolicy.GetPlaybackActivationDrivers(
                changedWriteKeys, tempMods, _lastKnownMinionFileOverrides, mergedTempMods);
            var redrawRequired = MinionActivationRedrawPolicy.ShouldRedraw(
                isFirstApplicationForObject,
                objectPresentBeforeContentWrite,
                diffContainsResidentChange,
                playbackActivationDrivers.Count);
            if (redrawRequired && _deferMinionRedrawForGlamourer)
            {
                _pendingDeferredMinionRedrawAddress = minionAddress;
                Logger.LogDebug("{tag} Minion redraw deferred for {user}: glamourer application follows in the same cycle and decides from draw-object delta (first={first} resident={resident} playbackDrivers={drivers})",
                    SyncProgressTag, Pair.UserData.AliasOrUID, isFirstApplicationForObject, diffContainsResidentChange, playbackActivationDrivers.Count);
                PublishMinionDebug("Minion redraw deferred for glamourer dedupe",
                    $"first={isFirstApplicationForObject} resident={diffContainsResidentChange} playbackDrivers={playbackActivationDrivers.Count}");
            }
            else if (redrawRequired)
            {
                if (diffContainsResidentChange)
                {
                    Logger.LogDebug("{tag} Minion redraw for {user} driven by resident keys: [{keys}] (first={first})",
                        SyncProgressTag, Pair.UserData.AliasOrUID, string.Join(",", residentDriverKeys), isFirstApplicationForObject);
                }
                else if (playbackActivationDrivers.Count > 0)
                {
                    Logger.LogDebug("{tag} Minion redraw for {user} driven by playback activation keys: [{keys}] (first={first})",
                        SyncProgressTag, Pair.UserData.AliasOrUID, string.Join(",", playbackActivationDrivers.Take(5)), isFirstApplicationForObject);
                }
                await _ipcManager.Penumbra.RedrawAsync(Logger, minionHandler, Guid.NewGuid(), token).ConfigureAwait(false);
            }
            else if (ShouldLogMinionReapplyDebug("minion-tempmods:redraw-skipped-lazy-only"))
            {
                Logger.LogDebug("{tag} Minion redraw suppressed for {user}: object already activated after content staging or diff contains no companion-visible resident change (changed={changed} entries={entries} collection={collection} first={first} objectBeforeWrite={objectBeforeWrite})",
                    SyncProgressTag, Pair.UserData.AliasOrUID, changedWriteKeys.Count, mergedTempMods.Count, _penumbraMinionCollection,
                    isFirstApplicationForObject, objectPresentBeforeContentWrite);
                PublishMinionDebug("Minion redraw suppressed (object already activated after content staging)",
                    $"changed={changedWriteKeys.Count} entries={mergedTempMods.Count} collection={_penumbraMinionCollection} first={isFirstApplicationForObject} objectBeforeWrite={objectPresentBeforeContentWrite}");
            }

            _lastMinionTempModsApplyAttempt = DateTime.UtcNow;
            _lastMinionTempModsAddress = minionAddress;
            _lastMinionTempModsHash = tempModsHash;
            _lastMinionTempModsCollection = _penumbraMinionCollection;
            _lastTempModWriteEntries = mergedTempMods.Count;
            _lastTempModWriteHadScd = mergedTempMods.Keys.Any(k => k.EndsWith(".scd", StringComparison.OrdinalIgnoreCase));
            _lastTempModWriteUtc = DateTime.UtcNow;
        }
        finally
        {
            _minionTempModsApplyLock.Release();
        }

        return true;
    }

    private async Task<nint> GetDrawObjectAddressAsync(nint objectAddress)
    {
        if (objectAddress == nint.Zero)
        {
            return nint.Zero;
        }

        return await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            unsafe
            {
                var gameObject = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)objectAddress;
                return (nint)gameObject->DrawObject;
            }
        }).ConfigureAwait(false);
    }

    private async Task ResolveDeferredMinionRedrawAsync(GameObjectHandler handler, Guid applicationId, nint drawObjectBeforeApply, CancellationToken token)
    {
        try
        {
            var pendingAddress = _pendingDeferredMinionRedrawAddress;
            _pendingDeferredMinionRedrawAddress = nint.Zero;
            _deferMinionRedrawForGlamourer = false;
            var deferredRedrawPending = pendingAddress != nint.Zero;
            if (!deferredRedrawPending)
            {
                return;
            }

            // give the glamourer-internal recreation a few frames to materialize, then decide
            // from the draw object identity: a changed draw object proves the object was already
            // recreated with the written redirects in place, so the deferred explicit redraw
            // would recreate the same state a second time.
            var recreated = false;
            nint drawObjectAfter = nint.Zero;
            for (var attempt = 0; attempt < 10; attempt++)
            {
                drawObjectAfter = await GetDrawObjectAddressAsync(handler.Address).ConfigureAwait(false);
                if (drawObjectBeforeApply != nint.Zero && drawObjectAfter != nint.Zero && drawObjectAfter != drawObjectBeforeApply)
                {
                    recreated = true;
                    break;
                }

                await Task.Delay(50, token).ConfigureAwait(false);
            }

            if (recreated)
            {
                Logger.LogDebug("{tag} Minion glamourer application recreated the object for {user}: deferred redraw suppressed as duplicate (drawObject {before:X} -> {after:X})",
                    SyncProgressTag, Pair.UserData.AliasOrUID, drawObjectBeforeApply, drawObjectAfter);
                PublishMinionDebug("Minion glamourer recreated object - deferred redraw suppressed",
                    $"drawObject {drawObjectBeforeApply:X} -> {drawObjectAfter:X}");
                return;
            }

            Logger.LogDebug("{tag} Minion glamourer application did not recreate the object for {user}: executing deferred activation redraw (drawObject stable at {drawObject:X})",
                SyncProgressTag, Pair.UserData.AliasOrUID, drawObjectAfter);
            PublishMinionDebug("Minion glamourer did not recreate object - executing deferred redraw",
                $"drawObject stable at {drawObjectAfter:X}");
            await _ipcManager.Penumbra.RedrawAsync(Logger, handler, applicationId, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Deferred minion redraw resolution failed");
        }
    }

    private async Task<bool> AreMinionValidationPathsActiveAsync(IReadOnlyCollection<string>? validationPaths)
    {
        if (validationPaths == null || validationPaths.Count == 0)
        {
            return false;
        }

        var activePaths = await GetMinionOrMountActivePathsByGamePathAsync().ConfigureAwait(false);
        if (activePaths.Count == 0)
        {
            return false;
        }

        var missingPath = string.Empty;
        var missingCount = 0;
        foreach (var path in validationPaths)
        {
            if (!activePaths.TryGetValue(path, out var activeSource) || string.IsNullOrEmpty(activeSource))
            {
                missingCount++;
                if (missingPath.Length == 0)
                {
                    missingPath = path;
                }
            }
        }

        if (missingCount > 0 && ShouldLogMinionReapplyDebug("minion-tempmods:validation-missing"))
        {
            Logger.LogDebug("{tag} Minion validation paths inactive for {user}: missing={missing} first={first} total={total}",
                SyncProgressTag, Pair.UserData.AliasOrUID, missingCount, missingPath, validationPaths.Count);
            PublishMinionDebug("Minion validation paths inactive",
                $"missing={missingCount} first={missingPath} total={validationPaths.Count}");
        }

        return missingCount == 0;
    }

    private static HashSet<string> GetMinionValidationPaths(CharacterData minionData)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!minionData.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var replacements))
        {
            return result;
        }

        foreach (var replacement in replacements)
        {
            if (!replacement.IsActive || replacement.GamePaths == null)
            {
                continue;
            }

            foreach (var gamePath in replacement.GamePaths)
            {
                if (string.IsNullOrEmpty(gamePath))
                {
                    continue;
                }

                var normalizedPath = gamePath.Replace('\\', '/').ToLowerInvariant();
                if (IsPersistentMinionValidationPath(normalizedPath))
                {
                    result.Add(normalizedPath);
                }
            }
        }

        return result;
    }

    private static bool IsPersistentMinionValidationPath(string gamePath)
    {
        var extension = Path.GetExtension(gamePath);
        return string.Equals(extension, ".mdl", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".mtrl", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".tex", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".sklb", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".phyb", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".pbd", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".skp", StringComparison.OrdinalIgnoreCase);
    }

    private static int ComputeTempModsHash(Dictionary<string, string> tempMods)
    {
        var keys = new string[tempMods.Count];
        var index = 0;
        foreach (var key in tempMods.Keys)
        {
            keys[index] = key;
            index++;
        }

        Array.Sort(keys, StringComparer.Ordinal);

        var hash = new HashCode();
        foreach (var key in keys)
        {
            hash.Add(key, StringComparer.Ordinal);
            hash.Add(tempMods[key], StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    // bone deformer tables are read exactly once per object generation: at creation. the
    // measurement that matters is therefore not whether the file is currently held (it never
    // is - the game releases it right after reading), but which resolution the creation-time
    // read produced. any resolution leaving the game-path namespace proves the redirect was
    // live at creation; a self-resolution proves the object baked vanilla deformers in.
    private void CaptureBoneDeformerLoadEvidence(PenumbraResourceLoadMessage msg)
    {
        var normalizedGamePath = msg.GamePath.Replace('\\', '/').ToLowerInvariant();
        if (!string.Equals(normalizedGamePath, BoneDeformerGamePath, StringComparison.Ordinal))
        {
            return;
        }

        var resolvedFile = (msg.FilePath ?? string.Empty).Replace('\\', '/');
        if (resolvedFile.Length == 0)
        {
            return;
        }

        var attributed = _charaHandler != null && msg.GameObject == _charaHandler.Address;
        if (!attributed)
        {
            return;
        }

        if (string.Equals(resolvedFile, normalizedGamePath, StringComparison.OrdinalIgnoreCase))
        {
            _boneDeformerVanillaLoadUtc = DateTime.UtcNow;
            Logger.LogDebug("{tag} Bone deformer vanilla resolution observed for {user}: {path} object={object:X}",
                SyncProgressTag, Pair.UserData.AliasOrUID, normalizedGamePath, msg.GameObject);
        }
        else
        {
            _boneDeformerPositiveLoadUtc = DateTime.UtcNow;
            Logger.LogDebug("{tag} Bone deformer modded resolution observed for {user}: {path} => {resolved} object={object:X}",
                SyncProgressTag, Pair.UserData.AliasOrUID, normalizedGamePath, resolvedFile, msg.GameObject);
        }
    }

    private void CaptureScdLoadDiagnostic(PenumbraResourceLoadMessage msg)
    {
        var normalizedGamePath = msg.GamePath.Replace('\\', '/').ToLowerInvariant();
        var expected = false;
        if (_cachedData != null)
        {
            foreach (var kind in _cachedData.FileReplacements.Keys)
            {
                foreach (var entry in _cachedData.FileReplacements[kind])
                {
                    if (entry.GamePaths == null) continue;
                    for (var i = 0; i < entry.GamePaths.Length; i++)
                    {
                        if (string.Equals(entry.GamePaths[i].Replace('\\', '/').ToLowerInvariant(), normalizedGamePath, StringComparison.OrdinalIgnoreCase))
                        {
                            expected = true;
                            break;
                        }
                    }
                    if (expected) break;
                }
                if (expected) break;
            }
        }
        if (!expected)
        {
            return;
        }
        var resolvedFile = (msg.FilePath ?? string.Empty).Replace('\\', '/');
        var resolvedToMod = false;
        foreach (var target in _lastKnownMinionFileOverrides.Values)
        {
            if (string.Equals(target.Replace('\\', '/'), resolvedFile, StringComparison.OrdinalIgnoreCase))
            {
                resolvedToMod = true;
                break;
            }
        }
        if (!resolvedToMod && !string.IsNullOrEmpty(resolvedFile))
        {
            // receiver-side redirects resolve into the local sphene file cache - treat any
            // resolution that leaves the game-path namespace as a modded resolution.
            resolvedToMod = !string.Equals(resolvedFile, normalizedGamePath, StringComparison.OrdinalIgnoreCase)
                && resolvedFile.Contains('/');
        }
        _lastScdLoadUtc = DateTime.UtcNow;
        _lastScdLoadGamePath = normalizedGamePath;
        _lastScdLoadResolvedToMod = resolvedToMod;
        _lastScdLoadWasPlayerAttributed = _charaHandler != null && msg.GameObject == _charaHandler.Address;
        lock (_recentScdLoadsLock)
        {
            // distinct by game path and object, most recent first: a repeating sound (looping minion
            // music) refreshes its own entry instead of flooding out parallel sounds like pair emotes.
            // object identity matters because the same shared sound bank loads through many objects
            // (pair player, minion, foreign objects) and only the minion-attributed rows are valid
            // convergence evidence - a player-attributed row must never overwrite them.
            _recentScdLoads.RemoveAll(entry => string.Equals(entry.GamePath, normalizedGamePath, StringComparison.OrdinalIgnoreCase)
                && entry.ObjectAddress == msg.GameObject);
            _recentScdLoads.Insert(0, new global::Sphene.Services.MinionSync.MinionScdLoadObservation(
                normalizedGamePath, DateTime.UtcNow, resolvedToMod, _lastScdLoadWasPlayerAttributed, msg.GameObject));
            while (_recentScdLoads.Count > MaxTrackedScdLoadEntries)
            {
                _recentScdLoads.RemoveAt(_recentScdLoads.Count - 1);
            }
        }
        PublishMinionScdDebug("SCD load observed",
            $"gamePath={normalizedGamePath} resolved={resolvedFile} modded={resolvedToMod} object={msg.GameObject:X}");
    }

    private async Task OnPenumbraResourceLoadAsync(PenumbraResourceLoadMessage msg)
    {
        try
        {
            if (msg == null)
            {
                return;
            }

            _playerObjectResourceTracker.RecordRequest(msg.GameObject, _charaHandler?.Address ?? nint.Zero, msg.GamePath, msg.FilePath, DateTime.UtcNow);

            if (!string.IsNullOrWhiteSpace(msg.GamePath)
                && msg.GamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
            {
                CaptureScdLoadDiagnostic(msg);
            }

            if (!string.IsNullOrWhiteSpace(msg.GamePath))
            {
                CaptureBoneDeformerLoadEvidence(msg);
            }

            if (!_ipcManager.Penumbra.APIAvailable || _lastKnownMinionScdOverrides.Count == 0)
            {
                return;
            }

            if (_dalamudUtil.IsInCutscene || _dalamudUtil.IsInGpose)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(msg.GamePath))
            {
                return;
            }

            var gamePath = msg.GamePath.Replace('\\', '/').ToLowerInvariant();
            if (!gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
            {
                if (_lastKnownMinionFileOverrides.ContainsKey(gamePath))
                {
                    Logger.LogDebug("Detected Minion resource load: {path} for GameObject {ptr:X} resolved={resolved} kind={kind}",
                        gamePath, msg.GameObject, msg.FilePath, IsRuntimeResolvedLeafType(gamePath) ? "playback" : "resident");
                }
                return;
            }

            if (!_lastKnownMinionScdOverrides.ContainsKey(gamePath))
            {
                return;
            }

            Logger.LogDebug("Detected Minion SCD load: {path} for GameObject {ptr:X}", gamePath, msg.GameObject);

            if (DateTime.UtcNow - _lastMinionScdOverrideAttempt < TimeSpan.FromMilliseconds(MinionCollectionBindRetryDelayMs))
            {
                Logger.LogDebug("Skipping SCD override due to cooldown");
                return;
            }

            var resourceAddress = msg.GameObject;
            if (resourceAddress == nint.Zero)
            {
                return;
            }

            // resolution-based gate: only pass-through (unmodded) resolutions need the repair.
            // loads that already resolve into the mod cache are fine regardless of which object
            // they came through - player-attributed emote sounds resolve through the player
            // collection and never reach past this point.
            var resolvedFile = (msg.FilePath ?? string.Empty).Replace('\\', '/');
            var resolvedModded = false;
            foreach (var target in _lastKnownMinionFileOverrides.Values)
            {
                if (string.Equals(target.Replace('\\', '/'), resolvedFile, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedModded = true;
                    break;
                }
            }
            if (!resolvedModded && !string.IsNullOrEmpty(resolvedFile))
            {
                resolvedModded = !string.Equals(resolvedFile, gamePath, StringComparison.OrdinalIgnoreCase)
                    && resolvedFile.Contains('/');
            }
            if (resolvedModded)
            {
                return;
            }

            var playerAddress = _charaHandler?.Address ?? nint.Zero;
            var minionAddress = await _dalamudUtil.RunOnFrameworkThread(() => _dalamudUtil.GetMinionOrMountPtr(PlayerCharacter)).ConfigureAwait(false);

            Logger.LogDebug("SCD Load Addresses - Resource: {res:X}, Player: {plr:X}, Minion: {min:X}", resourceAddress, playerAddress, minionAddress);

            // Sound loads can be misattributed to the local player or another sound-system
            // object. Never assign the pair collection to such an object: that would replace
            // the object's whole resolution state and feed receiver-downloaded cache files back
            // into the sender scan. Repair only the sound redirects inside the collection that
            // already governs the loading object.

            // attribution gate: the shared vfx sound bank loads through every object that plays
            // effects - foreign players, npcs, sound-system objects. their vanilla resolution is
            // correct (the redirect is scoped to this pair's collections) and must not trigger the
            // repair machinery. live logs showed the repair firing endlessly for objects that have
            // nothing to do with this pair - including failing lookups while object references were
            // mid-recreation. only the pair's own player and minion objects are legitimate repair
            // targets; everything else is ignored.
            var isPairPlayerAttributed = playerAddress != nint.Zero && resourceAddress == playerAddress;
            var isPairMinionAttributed = minionAddress != nint.Zero && resourceAddress == minionAddress;
            if (!isPairPlayerAttributed && !isPairMinionAttributed)
            {
                if (ShouldLogMinionThrottled("minion-scd-foreign-skip:" + gamePath, TimeSpan.FromSeconds(30)))
                {
                    Logger.LogDebug("Skipping scoped sound repair for {path}: resource object {res:X} is neither the pair player ({plr:X}) nor the pair minion ({min:X}) - foreign objects resolve vanilla correctly",
                        gamePath, resourceAddress, playerAddress, minionAddress);
                }
                return;
            }

            if (_lastKnownMinionFileOverrides.Count == 0)
            {
                return;
            }

            // failure backoff: when the repair target cannot be resolved (no effective collection,
            // object mid-recreation) every retry fails the same way - the live logs showed identical
            // failures every few seconds for hours. after repeated failures pause the machinery
            // instead of churning; a success or the backoff expiry re-enables it.
            if (_soundRepairConsecutiveFailures >= SoundRepairFailureBackoffCount
                && DateTime.UtcNow - _soundRepairLastFailureUtc < SoundRepairFailureBackoffSpan)
            {
                if (ShouldLogMinionThrottled("minion-scd-backoff:" + gamePath, TimeSpan.FromSeconds(60)))
                {
                    Logger.LogDebug("Scoped sound repair for {path} in failure backoff ({failures} consecutive failures) - skipping",
                        gamePath, _soundRepairConsecutiveFailures);
                }
                return;
            }

            if (DateTime.UtcNow - _lastMinionTempModsApplyAttempt < TimeSpan.FromMilliseconds(MinionTempModsCooldownMs))
            {
                Logger.LogDebug("Skipping TempMods apply due to cooldown");
                return;
            }

            _lastMinionScdOverrideAttempt = DateTime.UtcNow;
            var tempMods = new Dictionary<string, string>(_lastKnownMinionFileOverrides, StringComparer.OrdinalIgnoreCase);
            _ = Task.Run(async () =>
            {
                try
                {
                    Logger.LogDebug("Attempting scoped sound repair for {addr:X} and applying minion temp mods", resourceAddress);
                    var repairApplied = await TryApplySoundRepairToGameObjectCollectionAsync(resourceAddress, gamePath).ConfigureAwait(false);
                    if (repairApplied)
                    {
                        _soundRepairConsecutiveFailures = 0;
                    }
                    else
                    {
                        _soundRepairConsecutiveFailures++;
                        _soundRepairLastFailureUtc = DateTime.UtcNow;
                    }
                    if (ShouldLogMinionThrottled("minion-scd:" + gamePath, TimeSpan.FromSeconds(10)))
                    {
                        PublishMinionScdDebug("SCD override apply",
                            $"gamePath={gamePath} resource={resourceAddress:X} minion={minionAddress:X} entries={tempMods.Count}");
                    }
                    await ApplyMinionTempModsAsync(minionAddress, tempMods, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "Minion SCD override retry failed for {this}", this);
                    PublishMinionScdDebug("SCD override apply failed", ex.ToString());
                }
            });
        }
        catch (Exception ex)
        {
            Logger.LogError(ex,
                "PenumbraResourceLoad failed: path={path} file={file} res={res:X} player={plr:X} cutscene={cutscene} gpose={gpose} zoning={zoning}",
                msg?.GamePath ?? string.Empty,
                msg?.FilePath ?? string.Empty,
                msg?.GameObject ?? nint.Zero,
                _charaHandler?.Address ?? nint.Zero,
                _dalamudUtil.IsInCutscene,
                _dalamudUtil.IsInGpose,
                _dalamudUtil.IsZoning);
        }
    }

    private async Task<bool> TryApplySoundRepairToGameObjectCollectionAsync(nint address, string gamePath)
    {
        if (address == nint.Zero || !_lastKnownMinionScdOverrides.TryGetValue(gamePath, out var cachedSoundPath) || !IsEnforceableOverrideValue(cachedSoundPath))
        {
            return false;
        }

        var objectIndex = await _dalamudUtil.RunOnFrameworkThread<ushort?>(() =>
        {
            var gameObject = _dalamudUtil.CreateGameObject(address);
            if (!_dalamudUtil.IsObjectPresent(gameObject) || gameObject == null || gameObject.Address != address)
            {
                return null;
            }

            return gameObject.ObjectIndex;
        }).ConfigureAwait(false);
        if (!objectIndex.HasValue)
        {
            Logger.LogDebug("Failed to repair sound resolution: Could not find object index for address {addr:X}", address);
            return false;
        }

        var collection = await _ipcManager.Penumbra.GetCollectionForObjectAsync(objectIndex.Value).ConfigureAwait(false);
        if (!collection.Valid || collection.Id == Guid.Empty)
        {
            Logger.LogDebug("Failed to repair sound resolution: no effective collection for object index {idx} (Address: {addr:X})", objectIndex.Value, address);
            return false;
        }

        _soundRepairOverrides[gamePath] = cachedSoundPath;
        var soundMods = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _soundRepairOverrides)
        {
            if (IsEnforceableOverrideValue(item.Value))
            {
                soundMods[item.Key] = item.Value;
            }
        }

        var soundModsHash = ComputeTempModsHash(soundMods);
        if (collection.Id == _lastStagedSoundRepairCollection && soundModsHash == _lastStagedSoundRepairHash)
        {
            return true;
        }

        var applicationId = Guid.NewGuid();
        await _ipcManager.Penumbra.SetTemporaryModsAsync(Logger, applicationId, collection.Id, soundMods, SoundRepairTempModTag).ConfigureAwait(false);
        _soundRepairCollections[collection.Id] = 0;
        _lastStagedSoundRepairCollection = collection.Id;
        _lastStagedSoundRepairHash = soundModsHash;
        Logger.LogDebug("Applied scoped sound repair to collection {coll} for object index {idx} (Address: {addr:X}, entries={entries}, collectionName={name})",
            collection.Id, objectIndex.Value, address, soundMods.Count, collection.Name);
        return true;
    }

    private async Task<bool> EnsureMinionCollectionBindingsAsync(nint minionAddress)
    {
        await EnsurePenumbraCollectionAsync().ConfigureAwait(false);
        if (_penumbraCollection == Guid.Empty)
        {
            if (ShouldLogMinionReapplyDebug("minion-bind:no-collection"))
            {
                Logger.LogDebug("{tag} Minion collection bind failed for {user}: Penumbra collection is empty (minionAddress={address:X})",
                    SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress);
                PublishMinionDebug("Minion collection bind failed (collection empty)", $"minionAddress={minionAddress:X}");
            }
            return false;
        }

        await EnsureMinionPenumbraCollectionAsync().ConfigureAwait(false);
        if (_penumbraMinionCollection == Guid.Empty)
        {
            PublishMinionDebug("Minion collection bind failed (minion collection empty)", $"minionAddress={minionAddress:X}");
            return false;
        }

        int? playerIndex = null;
        if (_charaHandler != null && _charaHandler.Address != nint.Zero)
        {
            playerIndex = await _dalamudUtil.RunOnFrameworkThread(() => _charaHandler.GetGameObject()!.ObjectIndex).ConfigureAwait(false);
            await _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, _penumbraCollection, playerIndex.Value).ConfigureAwait(false);
        }
        else if (ShouldLogMinionReapplyDebug("minion-bind:no-player"))
        {
            Logger.LogDebug("{tag} Minion collection bind warning for {user}: player handler missing while binding minion (minionAddress={address:X} collection={collection})",
                SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress, _penumbraCollection);
            PublishMinionDebug("Minion collection bind warning (no player handler)",
                $"minionAddress={minionAddress:X} collection={_penumbraCollection}");
        }

        int? minionIndex = null;
        using (var minionHandler = await _gameObjectHandlerFactory.Create(ObjectKind.MinionOrMount, () => minionAddress, isWatched: false).ConfigureAwait(false))
        {
            minionIndex = await _dalamudUtil.RunOnFrameworkThread(() => minionHandler.GetGameObject()?.ObjectIndex).ConfigureAwait(false);
        }

        if (!minionIndex.HasValue && playerIndex.HasValue)
        {
            minionIndex = playerIndex.Value + 1;
        }

        if (!minionIndex.HasValue)
        {
            if (ShouldLogMinionReapplyDebug("minion-bind:no-index"))
            {
                Logger.LogDebug("{tag} Minion collection bind failed for {user}: could not resolve object index (minionAddress={address:X} playerIndex={playerIndex} collection={collection})",
                    SyncProgressTag, Pair.UserData.AliasOrUID, minionAddress, playerIndex, _penumbraCollection);
                PublishMinionDebug("Minion collection bind failed (no object index)",
                    $"minionAddress={minionAddress:X} playerIndex={playerIndex} collection={_penumbraCollection}");
            }
            return false;
        }

        if (ShouldLogMinionReapplyDebug("minion-bind:assign"))
        {
            Logger.LogDebug("{tag} Binding collections for {user}: playerIndex={playerIndex} minionIndex={minionIndex} (minionAddress={address:X} playerCollection={playerCollection} minionCollection={minionCollection})",
                SyncProgressTag, Pair.UserData.AliasOrUID, playerIndex, minionIndex.Value, minionAddress, _penumbraCollection, _penumbraMinionCollection);
            PublishMinionDebug("Minion collection bind",
                $"playerIndex={playerIndex} minionIndex={minionIndex.Value} minionAddress={minionAddress:X} playerCollection={_penumbraCollection} minionCollection={_penumbraMinionCollection}");
        }

        await _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, _penumbraMinionCollection, minionIndex.Value).ConfigureAwait(false);
        return true;
    }

    private async Task EnsurePenumbraCollectionAsync()
    {
        if (_penumbraCollection != Guid.Empty)
        {
            return;
        }

        try
        {
            _penumbraCollection = await _ipcManager.Penumbra.CreateTemporaryCollectionAsync(Logger, Pair.UserData.UID).ConfigureAwait(false);
            _lastMinionTempModsCollection = Guid.Empty;
            _lastMinionTempModsAddress = nint.Zero;
            _lastMinionTempModsHash = 0;
            if (_charaHandler != null && _charaHandler.Address != nint.Zero)
            {
                var idx = await _dalamudUtil.RunOnFrameworkThread(() => _charaHandler.GetGameObject()!.ObjectIndex).ConfigureAwait(false);
                await _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, _penumbraCollection, idx).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to create Penumbra collection for {uid}", Pair.UserData.UID);
        }
    }
    private async Task EnsureMinionPenumbraCollectionAsync()
    {
        if (_penumbraMinionCollection != Guid.Empty)
        {
            return;
        }

        try
        {
            _penumbraMinionCollection = await _ipcManager.Penumbra.CreateTemporaryCollectionAsync(Logger, Pair.UserData.UID, "Minion").ConfigureAwait(false);
            Logger.LogDebug("{tag} Created isolated minion collection for {user}: playerCollection={playerCollection} minionCollection={minionCollection}",
                SyncProgressTag, Pair.UserData.AliasOrUID, _penumbraCollection, _penumbraMinionCollection);
            PublishMinionDebug("Created isolated minion collection",
                $"playerCollection={_penumbraCollection} minionCollection={_penumbraMinionCollection}");
            _lastLoadedMinionCollectionPathsCollection = Guid.Empty;
            _lastMinionTempModsCollection = Guid.Empty;
            _lastMinionTempModsAddress = nint.Zero;
            _lastMinionTempModsHash = 0;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to create minion Penumbra collection for {uid}", Pair.UserData.UID);
        }
    }

    private static bool TryGetMinionReapplyChanges(CharacterData data, out HashSet<PlayerChanges> changes, out bool hasCustomize, out bool hasGlamourer, out bool hasFileReplacements)
    {
        changes = [];
        hasCustomize = false;
        hasGlamourer = false;
        hasFileReplacements = false;

        if (data.CustomizePlusData.TryGetValue(ObjectKind.MinionOrMount, out var customizeData) && !string.IsNullOrEmpty(customizeData))
        {
            changes.Add(PlayerChanges.Customize);
            hasCustomize = true;
        }

        if (data.GlamourerData.TryGetValue(ObjectKind.MinionOrMount, out var glamourerData) && !string.IsNullOrEmpty(glamourerData))
        {
            changes.Add(PlayerChanges.Glamourer);
            hasGlamourer = true;
        }

        if (data.FileReplacements.TryGetValue(ObjectKind.MinionOrMount, out var replacements) && replacements.Count > 0)
        {
            changes.Add(PlayerChanges.ForcedRedraw);
            hasFileReplacements = true;
        }

        return changes.Count > 0;
    }

    private sealed record MissingFilesSummary(bool HasPlayerMissing, string Summary, string Details);

    private static MissingFilesSummary BuildMissingFilesSummary(CharacterData charaData, IReadOnlyList<FileReplacementData> missingFiles)
    {
        var missingHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < missingFiles.Count; i++)
        {
            var hash = missingFiles[i].Hash;
            if (!string.IsNullOrWhiteSpace(hash))
            {
                missingHashes.Add(hash);
            }
        }

        var byKind = new Dictionary<ObjectKind, List<(string Hash, string GamePath)>>();
        var mappedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (charaData.FileReplacements != null)
        {
            foreach (var (kind, replacements) in charaData.FileReplacements)
            {
                if (replacements == null || replacements.Count == 0)
                {
                    continue;
                }

                var uniqueHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < replacements.Count; i++)
                {
                    var replacement = replacements[i];
                    if (replacement == null)
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(replacement.FileSwapPath))
                    {
                        continue;
                    }

                    var hash = replacement.Hash;
                    if (string.IsNullOrWhiteSpace(hash) || !missingHashes.Contains(hash) || !uniqueHashes.Add(hash))
                    {
                        continue;
                    }

                    var gamePath = replacement.GamePaths is { Length: > 0 } ? replacement.GamePaths[0] : "-";
                    if (!byKind.TryGetValue(kind, out var list))
                    {
                        list = new List<(string Hash, string GamePath)>();
                        byKind[kind] = list;
                    }

                    list.Add((hash, gamePath));
                    mappedHashes.Add(hash);
                }
            }
        }

        var unmapped = new List<string>();
        foreach (var hash in missingHashes)
        {
            if (!mappedHashes.Contains(hash))
            {
                unmapped.Add(hash);
            }
        }

        var kinds = byKind.Keys.ToList();
        kinds.Sort((a, b) => ((int)a).CompareTo((int)b));

        var summaryParts = new List<string>(kinds.Count + 1);
        for (int i = 0; i < kinds.Count; i++)
        {
            var kind = kinds[i];
            summaryParts.Add($"{kind}({byKind[kind].Count})");
        }
        if (unmapped.Count > 0)
        {
            summaryParts.Add($"Unmapped({unmapped.Count})");
        }

        var summary = summaryParts.Count == 0 ? "missingByKind=Unknown" : $"missingByKind={string.Join(", ", summaryParts)}";

        var detailsBuilder = new StringBuilder(256);
        for (int i = 0; i < kinds.Count; i++)
        {
            var kind = kinds[i];
            var entries = byKind[kind];
            detailsBuilder.Append(kind).Append(": ").Append(entries.Count).Append(" ");

            var maxExamples = Math.Min(3, entries.Count);
            for (int j = 0; j < maxExamples; j++)
            {
                var (hash, gamePath) = entries[j];
                var shortHash = hash.Length > 10 ? hash[..10] : hash;
                detailsBuilder.Append(shortHash).Append(' ').Append(gamePath);
                if (j != maxExamples - 1)
                {
                    detailsBuilder.Append(" | ");
                }
            }

            if (entries.Count > maxExamples)
            {
                detailsBuilder.Append(" (+").Append(entries.Count - maxExamples).Append(" more)");
            }

            detailsBuilder.AppendLine();
        }

        if (unmapped.Count > 0)
        {
            detailsBuilder.Append("Unmapped: ");
            var maxUnmapped = Math.Min(5, unmapped.Count);
            for (int i = 0; i < maxUnmapped; i++)
            {
                var hash = unmapped[i];
                var shortHash = hash.Length > 10 ? hash[..10] : hash;
                detailsBuilder.Append(shortHash);
                if (i != maxUnmapped - 1)
                {
                    detailsBuilder.Append(", ");
                }
            }
            if (unmapped.Count > maxUnmapped)
            {
                detailsBuilder.Append(" (+").Append(unmapped.Count - maxUnmapped).Append(" more)");
            }
            detailsBuilder.AppendLine();
        }

        var hasPlayerMissing = byKind.ContainsKey(ObjectKind.Player);
        return new MissingFilesSummary(hasPlayerMissing, summary, detailsBuilder.ToString().TrimEnd());
    }

    private List<FileReplacementData> TryCalculateModdedDictionary(Guid applicationBase, CharacterData charaData, out Dictionary<(string GamePath, string? Hash), string> moddedDictionary, CancellationToken token)
    {
        Stopwatch st = Stopwatch.StartNew();
        ConcurrentBag<FileReplacementData> missingFiles = [];
        moddedDictionary = [];
        ConcurrentDictionary<(string GamePath, string? Hash), string> outputDict = new();
        bool hasMigrationChanges = false;
        bool cancellationRequested = false;
        var filteredInboundEntries = 0;

        // Check for cancellation at the start
        if (token.IsCancellationRequested)
        {
            Logger.LogDebug("[BASE-{appBase}] Calculation cancelled before starting", applicationBase);
            return [.. missingFiles];
        }

        try
        {
            // Validate input data before processing
            if (charaData?.FileReplacements == null)
            {
                Logger.LogWarning("[BASE-{appBase}] CharacterData or FileReplacements is null", applicationBase);
                return [.. missingFiles];
            }

            var filterCharacterLegacyShpk = _configService.Current.FilterCharacterLegacyShpkInOutgoingCharacterData;
            var replacementList = charaData.FileReplacements
                .SelectMany(k => k.Value.Where(v => string.IsNullOrEmpty(v.FileSwapPath)))
                .Select(item =>
                {
                    if (!filterCharacterLegacyShpk || item?.GamePaths == null)
                        return item;

                    var allowedPaths = item.GamePaths.Where(p => !IsCharacterLegacyShpkPath(p)).ToArray();
                    filteredInboundEntries += item.GamePaths.Length - allowedPaths.Length;
                    if (allowedPaths.Length == 0)
                        return null;

                    return new FileReplacementData
                    {
                        Hash = item.Hash,
                        GamePaths = allowedPaths
                    };
                })
                .Where(item => item != null)
                .ToList();
            
            if (replacementList.Count == 0)
            {
                Logger.LogDebug("[BASE-{appBase}] No file replacements to process", applicationBase);
                return [.. missingFiles];
            }

            try
            {
                Parallel.ForEach(replacementList, new ParallelOptions()
                {
                    CancellationToken = token,
                    MaxDegreeOfParallelism = 4
                },
                (item) =>
                {
                    try
                    {
                        // Check for cancellation without throwing
                        if (token.IsCancellationRequested)
                        {
                            cancellationRequested = true;
                            return;
                        }
                        
                        // Validate item data
                        if (item == null || string.IsNullOrEmpty(item.Hash) || item.GamePaths == null || item.GamePaths.Length == 0)
                        {
                            Logger.LogWarning("[BASE-{appBase}] Invalid FileReplacementData item: Hash={hash}, GamePaths={paths}", 
                                applicationBase, item?.Hash ?? "null", item?.GamePaths?.Length ?? 0);
                            return;
                        }

                        var fileCache = _fileDbManager.GetFileCacheByHash(item.Hash);
                        if (fileCache != null)
                        {
                            // Validate file cache data
                            if (string.IsNullOrEmpty(fileCache.ResolvedFilepath))
                            {
                                Logger.LogWarning("[BASE-{appBase}] FileCache has empty ResolvedFilepath for hash {hash}", applicationBase, item.Hash);
                                return;
                            }

                            // Check if file actually exists before processing
                            if (!File.Exists(fileCache.ResolvedFilepath))
                            {
                                Logger.LogWarning("[BASE-{appBase}] FileCache points to non-existent file: {path} for hash {hash}", 
                                    applicationBase, fileCache.ResolvedFilepath, item.Hash);
                                missingFiles.Add(item);
                                return;
                            }

                            if (string.IsNullOrEmpty(new FileInfo(fileCache.ResolvedFilepath).Extension))
                            {
                                hasMigrationChanges = true;
                                // Validate game path before splitting
                                var firstGamePath = item.GamePaths[0];
                                if (string.IsNullOrEmpty(firstGamePath) || !firstGamePath.Contains('.'))
                                {
                                    Logger.LogWarning("[BASE-{appBase}] Invalid game path for extension extraction: {path}", applicationBase, firstGamePath);
                                    return;
                                }
                                
                                try
                                {
                                    fileCache = _fileDbManager.MigrateFileHashToExtension(fileCache, firstGamePath.Split(".")[^1]);
                                }
                                catch (Exception migrationEx)
                                {
                                    Logger.LogWarning(migrationEx, "[BASE-{appBase}] Failed to migrate file hash to extension for hash {hash}", applicationBase, item.Hash);
                                    return;
                                }
                            }

                            foreach (var gamePath in item.GamePaths)
                            {
                                if (!string.IsNullOrEmpty(gamePath))
                                {
                                    outputDict[(gamePath, item.Hash)] = fileCache.ResolvedFilepath;
                                }
                            }
                        }
                        else
                        {
                            Logger.LogTrace("Missing file: {hash}", item.Hash);
                            missingFiles.Add(item);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        cancellationRequested = true;
                    }
                    catch (Exception itemEx)
                    {
                        Logger.LogWarning(itemEx, "[BASE-{appBase}] Error processing FileReplacementData item with hash {hash}. Exception: {exceptionType} - {message}. GamePaths count: {pathCount}", 
                            applicationBase, item?.Hash ?? "unknown", itemEx.GetType().Name, itemEx.Message, item?.GamePaths?.Length ?? 0);
                        
                        // Log additional details for debugging
                        if (item != null)
                        {
                            Logger.LogDebug("[BASE-{appBase}] Failed item details - Hash: {hash}, GamePaths: [{paths}]", 
                                applicationBase, item.Hash, item.GamePaths != null ? string.Join(", ", item.GamePaths) : "null");
                        }
                    }
                });
            }
            catch (OperationCanceledException)
            {
                cancellationRequested = true;
            }

            if (cancellationRequested || token.IsCancellationRequested)
            {
                Logger.LogDebug("[BASE-{appBase}] Replacement calculation was cancelled. Processed items: {count}", applicationBase, outputDict.Count);
                return [.. missingFiles];
            }

            moddedDictionary = outputDict.ToDictionary(k => k.Key, k => k.Value);

            // Process file swaps with additional validation
            var fileSwapItems = charaData.FileReplacements.SelectMany(k => k.Value.Where(v => !string.IsNullOrEmpty(v.FileSwapPath))).ToList();
            foreach (var item in fileSwapItems)
            {
                if (token.IsCancellationRequested)
                {
                    Logger.LogDebug("[BASE-{appBase}] Cancellation requested during file swap processing", applicationBase);
                    break;
                }

                if (item?.GamePaths != null && !string.IsNullOrEmpty(item.FileSwapPath))
                {
                    foreach (var gamePath in item.GamePaths)
                    {
                        if (filterCharacterLegacyShpk && (IsCharacterLegacyShpkPath(gamePath) || IsCharacterLegacyShpkPath(item.FileSwapPath)))
                        {
                            filteredInboundEntries++;
                            continue;
                        }

                        if (!string.IsNullOrEmpty(gamePath))
                        {
                            Logger.LogTrace("[BASE-{appBase}] Adding file swap for {path}: {fileSwap}", applicationBase, gamePath, item.FileSwapPath);
                            moddedDictionary[(gamePath, null)] = item.FileSwapPath;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("[BASE-{appBase}] Replacement calculation was cancelled. Processed items: {count}", applicationBase, outputDict.Count);
            return [.. missingFiles];
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "[BASE-{appBase}] Something went wrong during calculation replacements. Exception: {exceptionType} - {message}. Processed items: {processedCount}", 
                applicationBase, ex.GetType().Name, ex.Message, outputDict.Count);
            
            // Log stack trace for debugging
            Logger.LogDebug("[BASE-{appBase}] Full exception details: {stackTrace}", applicationBase, ex.ToString());
            
            // Return empty collections to prevent further errors
            moddedDictionary = [];
            return [];
        }
        
        if (hasMigrationChanges) 
        {
            try
            {
                _fileDbManager.WriteOutFullCsv();
            }
            catch (Exception csvEx)
            {
                Logger.LogWarning(csvEx, "[BASE-{appBase}] Failed to write CSV after migration changes", applicationBase);
            }
        }
        
        st.Stop();
        if (filteredInboundEntries > 0)
        {
            Logger.LogDebug("[BASE-{appBase}] Filtered {count} inbound characterlegacy.shpk entries before apply", applicationBase, filteredInboundEntries);
        }
        Logger.LogDebug("[BASE-{appBase}] ModdedPaths calculated in {time}ms, missing files: {count}, total files: {total}", applicationBase, st.ElapsedMilliseconds, missingFiles.Count, moddedDictionary.Keys.Count);
        return [.. missingFiles];
    }

    private static bool IsCharacterLegacyShpkPath(string? value)
    {
        return !string.IsNullOrWhiteSpace(value)
            && value.Contains(CharacterLegacyShpkToken, StringComparison.OrdinalIgnoreCase);
    }

    private void ProcessPendingCoalescedApply()
    {
        CharacterData? pendingData;
        bool forceApply;
        bool forceRedrawIfDisabled;
        bool forceRedrawApp;
        Guid appBase;
        MinionReceiptContext? coalescedReceiptContext;

        lock (_coalesceLock)
        {
            pendingData = _pendingCoalescedData;
            _pendingCoalescedData = null;
            forceApply = _pendingCoalescedForceApply;
            forceRedrawIfDisabled = _pendingCoalescedForceRedrawIfDisabled;
            forceRedrawApp = _pendingCoalescedForceRedrawApplication;
            appBase = _pendingCoalescedApplicationBase;
            coalescedReceiptContext = _pendingCoalescedReceiptContext;
            _pendingCoalescedReceiptContext = null;
            _pendingCoalescedForceApply = false;
            _pendingCoalescedForceRedrawIfDisabled = false;
            _pendingCoalescedForceRedrawApplication = false;
        }

        if (pendingData != null)
        {
            Logger.LogDebug("{tag} Apply coalesced pending: user={user} hash={hash}",
                SyncProgressTag, Pair.UserData.AliasOrUID, pendingData.DataHash?.Value ?? "null");
            ApplyCharacterData(appBase, pendingData, forceApply, forceRedrawIfDisabled, forceRedrawApp, coalescedReceiptContext);
        }
    }
}
