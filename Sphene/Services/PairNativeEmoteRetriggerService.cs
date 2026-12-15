using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.PlayerData.Pairs;
using Sphene.Services.Mediator;
using Sphene.Utils;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using NativeBattleChara = FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using CharacterModes = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes;

namespace Sphene.Services;

/// <summary>
/// Detects natively played emotes of visible pair partners (which BypassEmote can
/// never see, since it only tracks emotes it bypassed itself) and re-triggers them
/// once the partner's modded animation data finished applying. Without this, a
/// modded emote based on a vanilla one-shot ends before the modded loop animation
/// is even applied at the receiver, so the loop (and its sound) never starts.
///
/// The trigger is event-driven, not time-driven: mod data downloads can take far
/// longer than any fixed delay, so the retrigger is armed when the emote starts
/// and fires when a genuine character data change for that pair is applied.
///
/// The replay itself calls the character's own EmoteController.PlayEmote - the exact
/// function the server replication uses - instead of injecting raw timelines through
/// BypassEmote. Only the real emote playback spawns emote props (boombox, portals)
/// and produces the native sound events; raw timeline injection cannot.
/// </summary>
public sealed class PairNativeEmoteRetriggerService : DisposableMediatorSubscriberBase, IHostedService
{
    private static readonly TimeSpan PendingEmoteMaxAge = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan RetriggerSettleDelay = TimeSpan.FromMilliseconds(3000);
    // Continuous data changes (e.g. LivePose spam) must not starve the replay forever:
    // past this age the replay fires even if changes keep arriving.
    private static readonly TimeSpan RetriggerDebounceCap = TimeSpan.FromSeconds(25);
    private const int PlayEmoteOptionSize = 0x20;
    // Any real movement covers multiple yalms per second; this tolerance only
    // absorbs float noise and terrain settling after redraw respawns.
    private const float MovementCancelTolerance = 0.5f;
    // The movement-state bitfield at Character+0x600 also flashes single bits during
    // emote transitions and pose settling (observed live: flags while dist stayed
    // 0.01-0.03). It only counts as movement together with real displacement.
    private const float MovementNoiseTolerance = 0.1f;
    // Emote continuity across redraws/respawns: a redraw destroys the character object and
    // the game does not re-replicate in-progress emotes for a purely client-side respawn.
    // The settle delay lets the new object finish spawning before the playback state is judged.
    private static readonly TimeSpan RestoreSettleDelay = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan RestoreMaxWindow = TimeSpan.FromSeconds(45);
    // The emote must have been observed active within this window before the object vanished,
    // otherwise its end is treated as natural playback completion.
    private static readonly TimeSpan EmoteSeenFreshness = TimeSpan.FromMilliseconds(600);

    private readonly ILogger<PairNativeEmoteRetriggerService> _logger;
    private readonly PairManager _pairManager;
    private readonly IGameInteropProvider _gameInterop;
    private readonly IFramework _framework;
    private readonly IDataManager _gameData;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IObjectTable _objectTable;
    private readonly ConcurrentDictionary<string, PendingEmote> _pendingEmotes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, nint> _livePairCharacterAddresses = new(StringComparer.Ordinal);
    private readonly Lock _hookLock = new();
    private Hook<EmoteController.Delegates.PlayEmote>? _onEmoteHook;
    private DateTime _lastHookFireLog = DateTime.MinValue;
    private bool _disposed;
    // Guard against self-arming: our own replay call passes through the hooked function,
    // so without this the retrigger would re-arm itself and every later data change
    // would restart the correctly playing emote.
    private int _replayInProgress;
    // Native crash-loop circuit breaker: PlayEmote is a native function whose access
    // violations kill the process before any managed catch can run. Before every replay
    // the attempt is persisted to a sentinel file which is deleted only when the call
    // returns - if the process dies inside the native call, the file survives and the
    // next startup permanently disables replaying for this client version.
    private volatile bool _replayDisabled;

    private sealed class PendingEmote
    {
        public required uint EmoteId { get; init; }
        public required DateTime StartedAtUtc { get; init; }
        public required byte[]? OptionsCopy { get; init; }
        public required bool HadOptions { get; init; }
        public required byte OptionsFlags { get; init; }
        public required bool OptionsDisableSitDownAnimation { get; init; }
        public required bool OptionsHadLayout { get; init; }
        public required Vector3 ArmPosition { get; init; }
        // Set by the continuous movement sampler: ANY deviation from the arm position
        // at ANY point while armed means the emote was cancelled - net displacement at
        // fire time cannot detect walk-away-and-return movement.
        public bool MovementCancelled;
        // Debounce: downloads complete in stages, each stage triggers a data change
        // application. The fire time is the LAST data change plus settle delay, so
        // late-arriving files (emote sound especially) are on disk when the replay
        // fires. Null until the first genuine data change.
        public DateTime? LastDataChangeUtc;
    }

    // Post-replay verification: after a pose-settled replay the resulting mode state
    // is checked once, delayed. Divergence means the replay re-ran pose resolution
    // and landed on a different pose variant than the sender's replicated state.
    private sealed class PostReplayCheck
    {
        public required string Uid { get; init; }
        public required DateTime DueUtc { get; init; }
        public required uint ArmedEmoteId { get; init; }
        public required uint ReplayedEmoteId { get; init; }
        public required CharacterModes ExpectedMode { get; init; }
        public required byte ExpectedModeParam { get; init; }
    }

    private static readonly TimeSpan PostReplayVerifyDelay = TimeSpan.FromMilliseconds(1500);
    private readonly List<PostReplayCheck> _postReplayChecks = new();
    private readonly ConcurrentDictionary<uint, bool> _persistentModeEmoteCache = new();

    // Continuously sampled playback state for one pair character. While the same object
    // stays alive this tracks the live emote. Object recreation is detected through the
    // draw object pointer: a redraw only destroys the draw object for a handful of frames,
    // far shorter than the sampling interval, but the recreated model virtually always
    // lives at a new address - and even if the allocation is reused, the emote state of
    // the recreated object no longer matches the tracked one.
    private sealed class EmoteContinuityState
    {
        public nint Address;
        public nint DrawObject;
        public uint EmoteId;
        public Vector3 Position;
        public DateTime LastSeenEmotingUtc = DateTime.MinValue;
        public bool PendingRestore;
        public DateTime LostAtUtc;
        public nint RespawnDrawObject;
        public DateTime RespawnFirstSeenUtc;

        public void Reset()
        {
            EmoteId = 0;
            LastSeenEmotingUtc = DateTime.MinValue;
            PendingRestore = false;
            RespawnDrawObject = nint.Zero;
        }
    }

    private readonly ConcurrentDictionary<string, EmoteContinuityState> _continuityStates = new(StringComparer.Ordinal);

    public PairNativeEmoteRetriggerService(
        ILogger<PairNativeEmoteRetriggerService> logger,
        PairManager pairManager,
        IGameInteropProvider gameInterop,
        IFramework framework,
        IDataManager gameData,
        IDalamudPluginInterface pluginInterface,
        IObjectTable objectTable,
        SpheneMediator mediator) : base(logger, mediator)
    {
        _logger = logger;
        _pairManager = pairManager;
        _gameInterop = gameInterop;
        _framework = framework;
        _gameData = gameData;
        _pluginInterface = pluginInterface;
        _objectTable = objectTable;

        EvaluateReplayCrashBreadcrumb();

        _framework.Update += OnFrameworkUpdate;

        Mediator.Subscribe<PairCharacterDataAppliedMessage>(this, (msg) =>
        {
            try
            {
                OnCharacterDataApplied(msg);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "PairNativeEmoteRetriggerService: data-application evaluation failed");
            }
        });

        TryEnableHook();
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        TryEnableHook();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    private unsafe void TryEnableHook()
    {
        lock (_hookLock)
        {
            if (_onEmoteHook != null) return;
            try
            {
                var addr = EmoteController.Addresses.PlayEmote.Value;
                _onEmoteHook = _gameInterop.HookFromAddress<EmoteController.Delegates.PlayEmote>(addr, OnEmoteDetour);
                _onEmoteHook.Enable();
                _logger.LogInformation("PairNativeEmoteRetriggerService: PlayEmote hook enabled at {addr:X}", addr);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PairNativeEmoteRetriggerService: failed to create PlayEmote hook");
            }
        }
    }

    private unsafe bool OnEmoteDetour(EmoteController* controller, uint emoteId, EmoteController.PlayEmoteOption* options)
    {
        try
        {
            if (emoteId != 0 && controller != null && controller->OwnerObject != null)
            {
                var owner = (nint)controller->OwnerObject;

                if ((DateTime.UtcNow - _lastHookFireLog).TotalSeconds > 2)
                {
                    _lastHookFireLog = DateTime.UtcNow;
                    _logger.LogDebug("PlayEmote hook fired: emote={emoteId} owner={addr:X}", emoteId, owner);
                }

                var selfReplay = System.Threading.Interlocked.CompareExchange(ref _replayInProgress, 0, 0) != 0;
                var pair = selfReplay ? null : FindVisiblePairByAddress(owner);
                if (pair == null)
                {
                    _logger.LogDebug("PlayEmote owner {addr:X} is not a visible pair partner, skipping", owner);
                }
                else
                {
                    byte[]? optionsCopy = null;
                    if (options != null)
                    {
                        optionsCopy = new byte[PlayEmoteOptionSize];
                        Marshal.Copy((nint)options, optionsCopy, 0, PlayEmoteOptionSize);
                    }

                    // Movement cancels emote playback. The position at arm time is the
                    // baseline for the cancellation check at fire time: a character that
                    // moved since the replication no longer has a live emote to restart.
                    var nativeCharacter = (NativeCharacter*)owner;
                    var armPosition = nativeCharacter->Position;
                    var optionsFlags = options != null ? options->Flags : (byte)0;
                    var optionsDisableSitDownAnimation = options != null && options->DisableSitDownAnimation;
                    var optionsHadLayout = options != null && options->Layout != null;
                    _pendingEmotes[pair.UserData.UID] = new PendingEmote
                    {
                        EmoteId = emoteId,
                        StartedAtUtc = DateTime.UtcNow,
                        OptionsCopy = optionsCopy,
                        HadOptions = options != null,
                        OptionsFlags = optionsFlags,
                        OptionsDisableSitDownAnimation = optionsDisableSitDownAnimation,
                        OptionsHadLayout = optionsHadLayout,
                        ArmPosition = armPosition,
                    };
                    _logger.LogInformation(
                        "Native emote {emoteId} armed for pair partner {user}, waiting for mod data application (controllerEmote={controllerEmote} pose={pose} mode={mode} optionsPresent={optionsPresent} optionFlags={optionFlags:X2} optionDisableSitDown={optionDisableSitDown} optionLayout={optionLayout})",
                        emoteId, pair.UserData.AliasOrUID, controller->EmoteId, controller->CurrentPoseType, nativeCharacter->Mode,
                        options != null, optionsFlags, optionsDisableSitDownAnimation, optionsHadLayout);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PairNativeEmoteRetriggerService: detour evaluation failed");
        }

        return _onEmoteHook!.Original(controller, emoteId, options);
    }

    private DateTime _lastMovementSample = DateTime.MinValue;

    private unsafe void OnFrameworkUpdate(IFramework framework)
    {
        if ((DateTime.UtcNow - _lastMovementSample).TotalMilliseconds < 200) return;
        _lastMovementSample = DateTime.UtcNow;

        var now = DateTime.UtcNow;
        RefreshLivePairCharacterAddresses();
        SampleEmoteContinuity(now);
        EvaluatePostReplayChecks(now);

        if (_pendingEmotes.IsEmpty) return;

        foreach (var kvp in _pendingEmotes)
        {
            try
            {
                var age = now - kvp.Value.StartedAtUtc;
                if (age > PendingEmoteMaxAge)
                {
                    if (_pendingEmotes.TryRemove(kvp.Key, out _))
                        _logger.LogDebug("Pending emote {emoteId} for {uid} expired without firing", kvp.Value.EmoteId, kvp.Key);
                    continue;
                }

                var pair = _pairManager.GetPairByUID(kvp.Key);
                if (pair == null || !pair.IsVisible) continue;
                var address = ResolveLivePairCharacterAddress(pair);
                if (address == nint.Zero) continue;

                if (!kvp.Value.MovementCancelled && kvp.Value.LastDataChangeUtc.HasValue)
                {
                    var sinceChange = now - kvp.Value.LastDataChangeUtc.Value;
                    if (sinceChange >= RetriggerSettleDelay || age >= RetriggerDebounceCap)
                    {
                        if (!_pendingEmotes.TryRemove(kvp.Key, out _)) continue;
                        var outcome = ReplayEmoteOnFrameworkThread(address, kvp.Key, kvp.Value);
                        if (outcome == ReplayOutcome.Played)
                        {
                            _logger.LogInformation("Re-triggered native emote {emoteId} for {user} via EmoteController.PlayEmote ({since:F1}s after last data change)",
                                kvp.Value.EmoteId, pair.UserData.AliasOrUID, sinceChange.TotalSeconds);
                        }
                        else if (outcome == ReplayOutcome.Rejected)
                        {
                            _logger.LogInformation("Native emote replay for {user} was rejected by the game (emote {emoteId})",
                                pair.UserData.AliasOrUID, kvp.Value.EmoteId);
                        }
                        continue;
                    }
                }

                if (kvp.Value.MovementCancelled) continue;

                var character = (NativeCharacter*)address;
                var current = character->Position;
                // "Moved" is judged against the last position where the emote was still
                // alive, not the arm position: a pose relocation (bed snap, heels emote
                // position) or a redraw respawn changes the object position without
                // cancelling the emote, and both move it away from the arm baseline.
                var baseline = kvp.Value.ArmPosition;
                if (_continuityStates.TryGetValue(kvp.Key, out var continuity)
                    && continuity.LastSeenEmotingUtc != DateTime.MinValue)
                {
                    baseline = continuity.Position;
                }
                var dx = current.X - baseline.X;
                var dz = current.Z - baseline.Z;
                var dist = MathF.Sqrt(dx * dx + dz * dz);

                // A character that is still emoting or already settled into a persistent
                // pose did not move in the cancellation sense: furniture snapping and
                // heels emote positions relocate the object while the emote stays alive.
                // Real movement ends the emote first and is caught on the next sample.
                var stillEmotingOrPosed = character->EmoteController.EmoteId != 0
                    || IsPoseSettled(&character->EmoteController, character)
                    || character->Mode == CharacterModes.EmoteLoop;
                if (stillEmotingOrPosed) continue;

                // The movement-state bitfield at Character+0x600 flashes nonzero whenever
                // the character moves, but also during emote transitions and settling.
                // A bare nonzero value is noise; only paired with real displacement it
                // catches movement below the cancel tolerance or walk-away-and-return.
                // Mode-family emotes (sit, groundsit, doze) additionally relocate the
                // object while their transition animation runs - sitting down scoots,
                // lying down snaps - so for them only real displacement can cancel.
                var moveBytes = *(ulong*)((byte*)character + 0x600);
                if (dist > MovementCancelTolerance
                    || (!IsPersistentModeEmote(kvp.Value.EmoteId) && moveBytes != 0 && dist > MovementNoiseTolerance))
                {
                    kvp.Value.MovementCancelled = true;
                    _logger.LogInformation(
                        "Movement detected while emote {emoteId} was armed for {uid} (moveState={ms:X16} dist={dist:F2}) - any later retrigger will be skipped",
                        kvp.Value.EmoteId, kvp.Key, moveBytes, dist);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "PairNativeEmoteRetriggerService: movement sampling failed");
            }
        }
    }

    private unsafe void RefreshLivePairCharacterAddresses()
    {
        // PairHandler addresses are cached and can be stale for the frames in which a
        // redraw destroys the object. Unsafe reads from such an address terminate the
        // process before the surrounding catch can run, so every unsafe sampling pass
        // resolves the object table slot and content-id identity immediately beforehand.
        _livePairCharacterAddresses.Clear();
        for (var index = 0; index < 200; index += 2)
        {
            var address = _objectTable.GetObjectAddress(index);
            if (address == nint.Zero) continue;
            var gameObject = (GameObject*)address;
            if (gameObject->ObjectKind != ObjectKind.Pc) continue;
            var contentId = ((NativeBattleChara*)address)->Character.ContentId;
            if (contentId == 0) continue;
            _livePairCharacterAddresses[contentId.ToString().GetHash256()] = address;
        }
    }

    private nint ResolveLivePairCharacterAddress(Pair pair)
    {
        var ident = pair.Ident;
        if (string.IsNullOrEmpty(ident)) return nint.Zero;
        return _livePairCharacterAddresses.TryGetValue(ident, out var address) ? address : nint.Zero;
    }

    private unsafe void SampleEmoteContinuity(DateTime now)
    {
        var seenUids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in _pairManager.PairsWithGroups.Keys)
        {
            if (!pair.IsVisible) continue;
            var uid = pair.UserData.UID;
            if (string.IsNullOrEmpty(uid)) continue;
            seenUids.Add(uid);

            try
            {
                var address = ResolveLivePairCharacterAddress(pair);
                nint drawObject = nint.Zero;
                uint liveEmote = 0;
                Vector3 position = default;
                if (address != nint.Zero)
                {
                    var gameObject = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)address;
                    drawObject = (nint)gameObject->DrawObject;
                    var character = (NativeCharacter*)address;
                    liveEmote = character->EmoteController.EmoteId;
                    position = character->Position;
                }

                var state = _continuityStates.GetOrAdd(uid, _ => new EmoteContinuityState());

                if (state.PendingRestore)
                {
                    EvaluatePendingRestore(uid, state, address, drawObject, position, now);
                    continue;
                }

                if (state.EmoteId == 0)
                {
                    // Nothing tracked yet: adopt whatever the object is currently doing.
                    state.Address = address;
                    state.DrawObject = drawObject;
                    state.Position = position;
                    if (liveEmote != 0)
                    {
                        state.EmoteId = liveEmote;
                        state.LastSeenEmotingUtc = now;
                    }
                    continue;
                }

                if (liveEmote != 0)
                {
                    // Playback continues. If the object was recreated in the meantime the
                    // game has restored the emote by itself - adopt the new object identity
                    // and keep tracking instead of treating it as an interruption.
                    // A zero draw object is never adopted: during the first destruction
                    // frames the game object (and its emote controller) briefly outlives the
                    // model, and keeping the last live draw object identity is what lets the
                    // recreation check below recognize the respawned replacement.
                    state.Address = address;
                    if (drawObject != nint.Zero)
                    {
                        state.DrawObject = drawObject;
                    }
                    state.EmoteId = liveEmote;
                    state.LastSeenEmotingUtc = now;
                    state.Position = position;
                    continue;
                }

                // No live emote on the current object. Whether the playback was interrupted
                // or ended naturally is decided by object continuity: same object AND same
                // draw object means the character simply finished or cancelled the emote.
                var objectRecreated = address == nint.Zero
                    || drawObject == nint.Zero
                    || address != state.Address
                    || (state.DrawObject != nint.Zero && drawObject != state.DrawObject);

                if (!objectRecreated)
                {
                    state.EmoteId = 0;
                    state.LastSeenEmotingUtc = DateTime.MinValue;
                    continue;
                }

                if (now - state.LastSeenEmotingUtc <= EmoteSeenFreshness)
                {
                    state.PendingRestore = true;
                    state.LostAtUtc = now;
                    state.RespawnDrawObject = nint.Zero;
                    _logger.LogInformation(
                        "Native emote {emoteId} for {uid} was interrupted by object recreation (redraw/respawn) - will restore on respawn",
                        state.EmoteId, uid);
                }
                else
                {
                    state.EmoteId = 0;
                    state.LastSeenEmotingUtc = DateTime.MinValue;
                    state.Address = address;
                    state.DrawObject = drawObject;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "PairNativeEmoteRetriggerService: continuity sampling failed");
            }
        }

        // Drop stale tracking for pairs that are no longer visible and carry no pending restore.
        foreach (var kvp in _continuityStates)
        {
            if (!seenUids.Contains(kvp.Key) && !kvp.Value.PendingRestore)
            {
                _continuityStates.TryRemove(kvp.Key, out _);
            }
        }
    }

    private unsafe void EvaluatePendingRestore(string uid, EmoteContinuityState state, nint address, nint drawObject, Vector3 position, DateTime now)
    {
        if (now - state.LostAtUtc > RestoreMaxWindow)
        {
            _logger.LogDebug("Emote restore for {uid} expired: no respawn within {window}s (emote {emoteId})",
                uid, RestoreMaxWindow.TotalSeconds, state.EmoteId);
            state.Reset();
            return;
        }

        // The respawn only counts once the replacement model exists - replaying into a
        // draw-less object would be swallowed before becoming visible.
        if (address == nint.Zero || drawObject == nint.Zero) return;

        if (state.RespawnDrawObject != drawObject)
        {
            state.RespawnDrawObject = drawObject;
            state.RespawnFirstSeenUtc = now;
            return;
        }

        if (now - state.RespawnFirstSeenUtc < RestoreSettleDelay) return;

        var character = (NativeCharacter*)address;
        var liveEmote = (uint)character->EmoteController.EmoteId;

        if (liveEmote != 0)
        {
            // Either the game re-replicated the emote itself (e.g. genuine server-side
            // respawn after zoning) or the remote player started a different emote in the
            // meantime. Both cases make the restore unnecessary or unwanted.
            _logger.LogDebug("Emote restore for {uid} not needed: object is already emoting ({liveEmote}, wanted {emoteId})",
                uid, liveEmote, state.EmoteId);
            state.Reset();
            state.Address = address;
            state.DrawObject = drawObject;
            state.Position = position;
            state.EmoteId = liveEmote;
            state.LastSeenEmotingUtc = now;
            return;
        }

        var dx = position.X - state.Position.X;
        var dz = position.Z - state.Position.Z;
        var dist = MathF.Sqrt(dx * dx + dz * dz);
        if (dist > MovementCancelTolerance)
        {
            _logger.LogInformation("Emote restore for {uid} skipped: character moved {dist:F2} yalms since the emote was interrupted", uid, dist);
            state.Reset();
            state.Address = address;
            state.DrawObject = drawObject;
            return;
        }

        var emoteId = state.EmoteId;
        var lostAt = state.LostAtUtc;
        state.Reset();
        state.Address = address;
        state.DrawObject = drawObject;

        var outcome = ReplayEmoteDirect(address, emoteId);
        if (outcome == ReplayOutcome.Played)
        {
            _logger.LogInformation("Restored native emote {emoteId} for {uid} after object respawn ({since:F1}s after interruption)",
                emoteId, uid, (now - lostAt).TotalSeconds);
            state.EmoteId = emoteId;
            state.LastSeenEmotingUtc = now;
            state.Position = position;
        }
        else
        {
            _logger.LogInformation("Emote restore replay for {uid} was rejected by the game (emote {emoteId})", uid, emoteId);
        }
    }

    private string ReplaySentinelPath => Path.Combine(_pluginInterface.ConfigDirectory.FullName, "emote-replay-inflight");
    private string ReplayDisabledPath => Path.Combine(_pluginInterface.ConfigDirectory.FullName, "emote-replay-crashed-version");

    private void EvaluateReplayCrashBreadcrumb()
    {
        try
        {
            var currentVersion = (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0)).ToString();
            if (File.Exists(ReplaySentinelPath))
            {
                var attempt = File.ReadAllText(ReplaySentinelPath);
                _logger.LogWarning("Native emote replay crashed the game process in a previous session (attempt: {attempt}) - native emote replay is DISABLED for version {version}. Report this with a support report.",
                    attempt.Trim(), currentVersion);
                File.WriteAllText(ReplayDisabledPath, currentVersion);
                try { File.Delete(ReplaySentinelPath); } catch { /* deletion is best-effort */ }
                _replayDisabled = true;
                return;
            }

            if (File.Exists(ReplayDisabledPath))
            {
                var crashedVersion = File.ReadAllText(ReplayDisabledPath).Trim();
                if (string.Equals(crashedVersion, currentVersion, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Native emote replay remains disabled: it crashed the game on this client version ({version}) before", currentVersion);
                    _replayDisabled = true;
                }
                else
                {
                    try { File.Delete(ReplayDisabledPath); } catch { /* deletion is best-effort */ }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PairNativeEmoteRetriggerService: replay crash breadcrumb evaluation failed");
        }
    }

    private unsafe bool ValidateReplayTarget(nint address, uint emoteId, out string reason)
    {
        reason = string.Empty;
        if (_replayDisabled)
        {
            reason = "replay disabled by crash circuit breaker";
            return false;
        }

        if (emoteId == 0)
        {
            reason = "emote id is zero";
            return false;
        }

        // An invalid emote row makes the native function dereference a null row wrapper -
        // validate through the managed excel sheet where a miss is safe.
        try
        {
            if (_gameData.GetExcelSheet<Lumina.Excel.Sheets.Emote>()?.GetRowOrDefault(emoteId) == null)
            {
                reason = $"emote {emoteId} has no excel row";
                return false;
            }
        }
        catch (Exception ex)
        {
            reason = $"emote row validation failed: {ex.Message}";
            return false;
        }

        var gameObject = (GameObject*)address;
        if (gameObject->ObjectKind != ObjectKind.Pc)
        {
            reason = $"object kind {gameObject->ObjectKind} is not a player character";
            return false;
        }

        // Memory coherence proof: a live character's emote controller back-references its
        // owner object. A freed or repurposed object virtually never satisfies this.
        var character = (NativeCharacter*)address;
        if ((nint)character->EmoteController.OwnerObject != address)
        {
            reason = "emote controller owner mismatch - object memory is not coherent";
            return false;
        }

        return true;
    }

    // Pose types that keep the character in a persistent position pose once the
    // transitional emote has run its course (sit, ground sit, doze/lying, ...).
    private static unsafe bool IsPoseSettled(EmoteController* controller, NativeCharacter* character)
    {
        if (character->Mode == CharacterModes.InPositionLoop) return true;
        return controller->CurrentPoseType is EmoteController.PoseType.Sit
            or EmoteController.PoseType.GroundSit
            or EmoteController.PoseType.Doze
            or EmoteController.PoseType.Umbrella
            or EmoteController.PoseType.Accessory
            or EmoteController.PoseType.AvalancheGatlingGun;
    }

    // Emotes belonging to an EmoteMode family (sit, groundsit, doze, pose stances)
    // run a transition animation into a persistent position mode. Row 0 of the
    // EmoteMode sheet is "no mode" - regular one-shot/looping emotes.
    private bool IsPersistentModeEmote(uint emoteId)
    {
        if (_persistentModeEmoteCache.TryGetValue(emoteId, out var cached)) return cached;
        var result = false;
        try
        {
            var row = _gameData.GetExcelSheet<Lumina.Excel.Sheets.Emote>()?.GetRowOrDefault(emoteId);
            result = row.HasValue && row.Value.EmoteMode.RowId != 0;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PairNativeEmoteRetriggerService: emote mode lookup failed for {emoteId}", emoteId);
        }
        _persistentModeEmoteCache[emoteId] = result;
        return result;
    }

    private unsafe void EvaluatePostReplayChecks(DateTime now)
    {
        if (_postReplayChecks.Count == 0) return;
        for (var i = _postReplayChecks.Count - 1; i >= 0; i--)
        {
            var check = _postReplayChecks[i];
            if (now < check.DueUtc) continue;
            _postReplayChecks.RemoveAt(i);
            try
            {
                var pair = _pairManager.GetPairByUID(check.Uid);
                if (pair == null || !pair.IsVisible) continue;
                var address = ResolveLivePairCharacterAddress(pair);
                if (address == nint.Zero) continue;
                var character = (NativeCharacter*)address;
                var liveEmote = (uint)character->EmoteController.EmoteId;
                var modeDiverged = character->Mode != check.ExpectedMode || character->ModeParam != check.ExpectedModeParam;
                var emoteDiverged = liveEmote != 0 && liveEmote != check.ReplayedEmoteId;
                if (modeDiverged || emoteDiverged)
                {
                    _logger.LogInformation(
                        "Post-replay pose check for {uid}: pose diverged after re-trigger (armed={armed} replayed={replayed} liveEmote={live} mode={mode}/{modeParam} expected={expectedMode}/{expectedModeParam})",
                        check.Uid, check.ArmedEmoteId, check.ReplayedEmoteId, liveEmote,
                        character->Mode, character->ModeParam, check.ExpectedMode, check.ExpectedModeParam);
                }
                else
                {
                    _logger.LogDebug("Post-replay pose check for {uid}: pose held (emote={emote} mode={mode}/{modeParam})",
                        check.Uid, liveEmote, character->Mode, character->ModeParam);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "PairNativeEmoteRetriggerService: post-replay verification failed");
            }
        }
    }

    private unsafe ReplayOutcome InvokePlayEmoteGuarded(EmoteController* controller, uint emoteId, string path, string context)
    {
        // Never pass a null options pointer: the native function is only ever exercised
        // by the game with a real options struct, and a null deref inside it crashes the
        // process uncatchably. A zeroed struct is the valid-memory equivalent of no options.
        // Restore replays target a respawned standing object - disabling the sit-down
        // animation drops pose emotes straight into their looped pose.
        var fallbackOption = new EmoteController.PlayEmoteOption
        {
            DisableLogMessage = true,
            DisableSitDownAnimation = true,
        };

        var sentinelContent = $"{path}:{emoteId}:{context}";
        try
        {
            File.WriteAllText(ReplaySentinelPath, sentinelContent);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PairNativeEmoteRetriggerService: cannot write replay sentinel - refusing unguarded native call");
            return ReplayOutcome.Skipped;
        }

        System.Threading.Interlocked.Exchange(ref _replayInProgress, 1);
        try
        {
            return controller->PlayEmote(emoteId, &fallbackOption) ? ReplayOutcome.Played : ReplayOutcome.Rejected;
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _replayInProgress, 0);
            try { File.Delete(ReplaySentinelPath); } catch { /* deletion is best-effort */ }
        }
    }

    private unsafe ReplayOutcome ReplayEmoteDirect(nint address, uint emoteId)
    {
        if (_disposed || address == nint.Zero) return ReplayOutcome.Skipped;
        if (!ValidateReplayTarget(address, emoteId, out var reason))
        {
            _logger.LogInformation("Emote restore replay skipped: {reason} (emote {emoteId}, address {addr:X})", reason, emoteId, address);
            return ReplayOutcome.Skipped;
        }

        var character = (NativeCharacter*)address;
        var controller = &character->EmoteController;
        return InvokePlayEmoteGuarded(controller, emoteId, "restore", $"addr={address:X}");
    }

    private void OnCharacterDataApplied(PairCharacterDataAppliedMessage msg)
    {
        var uid = msg.Uid;
        if (string.IsNullOrEmpty(uid)) return;
        if (!_pendingEmotes.TryGetValue(uid, out var pending)) return;

        var age = DateTime.UtcNow - pending.StartedAtUtc;
        if (age > PendingEmoteMaxAge)
        {
            _pendingEmotes.TryRemove(uid, out _);
            _logger.LogDebug("Pending emote for {uid} expired ({age:F0}s old), no retrigger", uid, age.TotalSeconds);
            return;
        }

        // Owner constraint: only a genuine mod data change can transition the emote from
        // unmodded to modded playback. Forced reapplications and non-Penumbra component
        // updates (Heels, Honorific, Moodles, ...) must never restart an already correct emote.
        if (!msg.IsDataChange)
        {
            _logger.LogDebug("Data application for {uid} has unchanged hash, not a mod state change - no retrigger", uid);
            return;
        }

        if (!msg.IsModDataChange)
        {
            _logger.LogDebug("Data application for {uid} completed without Penumbra/mod data changes (changes={changes}) - no retrigger",
                uid, msg.ChangeSummary ?? "unknown");
            return;
        }

        // Debounce instead of consume-once: every genuine mod data application pushes the fire
        // time out, so the replay happens after the LAST application once downloads
        // quiesce - late-arriving emote sound files must exist at replay time or the
        // timeline sound events fire into nothing.
        pending.LastDataChangeUtc = DateTime.UtcNow;
        _logger.LogInformation("Mod data application for {uid} completed {age:F1}s after emote start, (re)scheduling emote {emoteId} replay (changes={changes})",
            uid, age.TotalSeconds, pending.EmoteId, msg.ChangeSummary ?? "unknown");
    }


    private enum ReplayOutcome { Played, Rejected, Skipped }

    private unsafe ReplayOutcome ReplayEmoteOnFrameworkThread(nint address, string uid, PendingEmote pending)
    {
        if (_disposed || address == nint.Zero) return ReplayOutcome.Skipped;

        var character = (NativeCharacter*)address;
        var controller = &character->EmoteController;
        var poseSettled = IsPoseSettled(controller, character);

        // Mode-family emotes (sit, groundsit, doze) resolve the requested base id to a
        // concrete pose variant stored in EmoteId (doze 88 -> l_pose01 100, groundsit
        // 52 -> pose02 92). Replaying the base id re-runs that resolution and can land
        // on a different pose variant than the sender's replicated state - replay the
        // resolved row instead so the already-correct pose only restarts its loop.
        // A differing live emote on an unsettled character means the armed emote was
        // superseded by another one - replaying it would resurrect a dead emote.
        var liveEmoteId = (uint)controller->EmoteId;
        var replayEmoteId = pending.EmoteId;
        if (liveEmoteId != 0 && liveEmoteId != pending.EmoteId)
        {
            if (!poseSettled)
            {
                _logger.LogInformation(
                    "Emote {emoteId} for {uid} was superseded by live emote {liveEmote} before the replay fired - skipping replay",
                    pending.EmoteId, uid, liveEmoteId);
                return ReplayOutcome.Skipped;
            }
            replayEmoteId = liveEmoteId;
        }

        if (!ValidateReplayTarget(address, replayEmoteId, out var validationReason))
        {
            _logger.LogInformation("Emote retrigger skipped: {reason} (emote {emoteId}, address {addr:X})", validationReason, replayEmoteId, address);
            return ReplayOutcome.Skipped;
        }

        if (pending.MovementCancelled)
        {
            _logger.LogInformation("Emote {emoteId} was cancelled by movement during the armed window, skipping replay", pending.EmoteId);
            return ReplayOutcome.Skipped;
        }

        // Cancellation check: if the character moved since the emote replication, the
        // emote was cancelled and replaying it would resurrect a dead emote. Horizontal
        // distance only - vertical shifts can come from terrain settling after respawns.
        var current = character->Position;
        // Compare against the last position where the emote was alive (see the armed
        // window sampler) - not the arm position, which predates pose relocations and
        // redraw respawns.
        var baseline = pending.ArmPosition;
        if (_continuityStates.TryGetValue(uid, out var continuity)
            && continuity.LastSeenEmotingUtc != DateTime.MinValue)
        {
            baseline = continuity.Position;
        }
        var dx = current.X - baseline.X;
        var dz = current.Z - baseline.Z;
        var horizontalDistance = MathF.Sqrt(dx * dx + dz * dz);
        _logger.LogInformation(
            "Replay evaluation for emote {emoteId}: replayId={replayId} armPos=({ax:F2},{ay:F2},{az:F2}) curPos=({cx:F2},{cy:F2},{cz:F2}) dist={dist:F2} emoteId={ctrlEmote} stance={stance} poseType={pose} poseState={poseState} mode={mode} modeParam={modeParam} poseSettled={poseSettled} optionsPresent={optionsPresent} optionFlags={optionFlags:X2} optionDisableSitDown={optionDisableSitDown} optionLayout={optionLayout}",
            pending.EmoteId, replayEmoteId,
            baseline.X, baseline.Y, baseline.Z,
            current.X, current.Y, current.Z,
            horizontalDistance,
            controller->EmoteId, controller->Stance, controller->CurrentPoseType, controller->CPoseState,
            character->Mode, character->ModeParam, poseSettled,
            pending.HadOptions, pending.OptionsFlags, pending.OptionsDisableSitDownAnimation, pending.OptionsHadLayout);
        // A settled pose legitimately relocates the object (bed snap, heels emote
        // position) - the distance delta is the pose destination, not a walk-away.
        if (!poseSettled && horizontalDistance > MovementCancelTolerance)
        {
            _logger.LogInformation("Emote {emoteId} was cancelled by movement ({dist:F2} yalms since start), skipping replay",
                pending.EmoteId, horizontalDistance);
            return ReplayOutcome.Skipped;
        }

        // No already-playing skip: reaching the fire point at all means a genuine data
        // change arrived AFTER the emote started, so the initial playback ran with
        // incomplete mod data - its timeline sound events fired before the sound files
        // existed. Restarting the still-playing emote is exactly what refires them.
        // (No data change after the emote start = no fire = no redundant restart.)

        // Replicated pose state the replay must not disturb: replaying a mode-family
        // emote should only restart its timeline loop. Any mode/modeParam change our
        // call produces is a side effect of re-resolution, not replicated state.
        var preMode = character->Mode;
        var preModeParam = character->ModeParam;

        try
        {
            File.WriteAllText(ReplaySentinelPath, $"retrigger:{replayEmoteId}:addr={address:X}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PairNativeEmoteRetriggerService: cannot write replay sentinel - refusing unguarded native call");
            return ReplayOutcome.Skipped;
        }

        System.Threading.Interlocked.Exchange(ref _replayInProgress, 1);
        try
        {
            // Do not replay the captured option blob verbatim: it carries a raw
            // ILayoutInstance* valid only at the original replication moment, and flags
            // tied to that one execution. Only the target identity stays meaningful.
            // Pose-persistent emotes (sit, ground sit, doze, ...) enter the pose through a
            // transitional animation. Replaying that transition on a character already
            // settled in the pose produces a visible stand-up/re-pose glitch - the
            // sit-down/init animation is disabled so the pose loop restarts in place.
            ReplayOutcome outcome;
            if (pending.HadOptions && pending.OptionsCopy != null)
            {
                var option = new EmoteController.PlayEmoteOption();
                fixed (byte* src = pending.OptionsCopy)
                {
                    Buffer.MemoryCopy(src, &option, PlayEmoteOptionSize, PlayEmoteOptionSize);
                }
                option.Layout = null;
                option.Flags = 0;
                option.DisableSitDownAnimation = poseSettled;
                option.DisableLogMessage = true;
                outcome = controller->PlayEmote(replayEmoteId, &option) ? ReplayOutcome.Played : ReplayOutcome.Rejected;
            }
            else
            {
                // Never pass a null options pointer - see InvokePlayEmoteGuarded.
                var fallbackOption = new EmoteController.PlayEmoteOption
                {
                    DisableLogMessage = true,
                    DisableSitDownAnimation = poseSettled,
                };
                outcome = controller->PlayEmote(replayEmoteId, &fallbackOption) ? ReplayOutcome.Played : ReplayOutcome.Rejected;
            }

            if (outcome == ReplayOutcome.Played && poseSettled)
            {
                // A same-tick mode/modeParam change can only come from our replay call -
                // re-pin the replicated pose state. Late shifts are caught by the
                // delayed post-replay verification.
                if (character->Mode != preMode || character->ModeParam != preModeParam)
                {
                    _logger.LogInformation(
                        "Emote replay perturbed pose state for {uid} (mode {mode}/{modeParam} -> back to {preMode}/{preModeParam}) - re-pinning replicated pose",
                        uid, character->Mode, character->ModeParam, preMode, preModeParam);
                    character->SetMode(preMode, preModeParam);
                }
                _postReplayChecks.Add(new PostReplayCheck
                {
                    Uid = uid,
                    DueUtc = DateTime.UtcNow + PostReplayVerifyDelay,
                    ArmedEmoteId = pending.EmoteId,
                    ReplayedEmoteId = replayEmoteId,
                    ExpectedMode = preMode,
                    ExpectedModeParam = preModeParam,
                });
            }
            return outcome;
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _replayInProgress, 0);
            try { File.Delete(ReplaySentinelPath); } catch { /* deletion is best-effort */ }
        }
    }

    private Pair? FindVisiblePairByAddress(nint address)
    {
        foreach (var pair in _pairManager.PairsWithGroups.Keys)
        {
            if (!pair.IsVisible) continue;
            if (pair.GetPlayerCharacterAddress() == address) return pair;
        }
        return null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            _framework.Update -= OnFrameworkUpdate;
            lock (_hookLock)
            {
                try
                {
                    _onEmoteHook?.Disable();
                    _onEmoteHook?.Dispose();
                }
                catch { /* hook teardown must never throw during unload */ }
                _onEmoteHook = null;
            }
        }
        base.Dispose(disposing);
    }
}
