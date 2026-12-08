using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.PlayerData.Pairs;
using Sphene.Services.Mediator;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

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

    private readonly ILogger<PairNativeEmoteRetriggerService> _logger;
    private readonly PairManager _pairManager;
    private readonly IGameInteropProvider _gameInterop;
    private readonly IFramework _framework;
    private readonly ConcurrentDictionary<string, PendingEmote> _pendingEmotes = new(StringComparer.Ordinal);
    private readonly Lock _hookLock = new();
    private Hook<EmoteController.Delegates.PlayEmote>? _onEmoteHook;
    private DateTime _lastHookFireLog = DateTime.MinValue;
    private bool _disposed;
    // Guard against self-arming: our own replay call passes through the hooked function,
    // so without this the retrigger would re-arm itself and every later data change
    // would restart the correctly playing emote.
    private int _replayInProgress;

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

    public PairNativeEmoteRetriggerService(
        ILogger<PairNativeEmoteRetriggerService> logger,
        PairManager pairManager,
        IGameInteropProvider gameInterop,
        IFramework framework,
        SpheneMediator mediator) : base(logger, mediator)
    {
        _logger = logger;
        _pairManager = pairManager;
        _gameInterop = gameInterop;
        _framework = framework;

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
        if (_pendingEmotes.IsEmpty) return;
        if ((DateTime.UtcNow - _lastMovementSample).TotalMilliseconds < 200) return;
        _lastMovementSample = DateTime.UtcNow;

        var now = DateTime.UtcNow;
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
                var address = pair.GetPlayerCharacterAddress();
                if (address == nint.Zero) continue;

                if (!kvp.Value.MovementCancelled && kvp.Value.LastDataChangeUtc.HasValue)
                {
                    var sinceChange = now - kvp.Value.LastDataChangeUtc.Value;
                    if (sinceChange >= RetriggerSettleDelay || age >= RetriggerDebounceCap)
                    {
                        if (!_pendingEmotes.TryRemove(kvp.Key, out _)) continue;
                        var outcome = ReplayEmoteOnFrameworkThread(address, kvp.Value);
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
                var dx = current.X - kvp.Value.ArmPosition.X;
                var dz = current.Z - kvp.Value.ArmPosition.Z;
                var dist = MathF.Sqrt(dx * dx + dz * dz);

                // The movement-state bitfield at Character+0x600 flashes nonzero whenever
                // the character moves (verified empirically in test time-series). Unlike
                // position deltas it catches movement regardless of how small the test
                // area is or whether the character returns to the original spot.
                var moveBytes = *(ulong*)((byte*)character + 0x600);
                if (moveBytes != 0 || dist > MovementCancelTolerance)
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

    private unsafe ReplayOutcome ReplayEmoteOnFrameworkThread(nint address, PendingEmote pending)
    {
        if (_disposed || address == nint.Zero) return ReplayOutcome.Skipped;

        var character = (NativeCharacter*)address;
        var controller = &character->EmoteController;

        if (pending.MovementCancelled)
        {
            _logger.LogInformation("Emote {emoteId} was cancelled by movement during the armed window, skipping replay", pending.EmoteId);
            return ReplayOutcome.Skipped;
        }

        // Cancellation check: if the character moved since the emote replication, the
        // emote was cancelled and replaying it would resurrect a dead emote. Horizontal
        // distance only - vertical shifts can come from terrain settling after respawns.
        var current = character->Position;
        var dx = current.X - pending.ArmPosition.X;
        var dz = current.Z - pending.ArmPosition.Z;
        var horizontalDistance = MathF.Sqrt(dx * dx + dz * dz);
        _logger.LogInformation(
            "Replay evaluation for emote {emoteId}: armPos=({ax:F2},{ay:F2},{az:F2}) curPos=({cx:F2},{cy:F2},{cz:F2}) dist={dist:F2} emoteId={ctrlEmote} stance={stance} poseType={pose} poseState={poseState} mode={mode} modeParam={modeParam} optionsPresent={optionsPresent} optionFlags={optionFlags:X2} optionDisableSitDown={optionDisableSitDown} optionLayout={optionLayout}",
            pending.EmoteId,
            pending.ArmPosition.X, pending.ArmPosition.Y, pending.ArmPosition.Z,
            current.X, current.Y, current.Z,
            horizontalDistance,
            controller->EmoteId, controller->Stance, controller->CurrentPoseType, controller->CPoseState,
            character->Mode, character->ModeParam,
            pending.HadOptions, pending.OptionsFlags, pending.OptionsDisableSitDownAnimation, pending.OptionsHadLayout);
        if (horizontalDistance > MovementCancelTolerance)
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

        System.Threading.Interlocked.Exchange(ref _replayInProgress, 1);
        try
        {
            // Do not replay the captured option blob verbatim: it carries a raw
            // ILayoutInstance* valid only at the original replication moment, and flags
            // tied to that one execution. Only the target identity stays meaningful.
            if (pending.HadOptions && pending.OptionsCopy != null)
            {
                var option = new EmoteController.PlayEmoteOption();
                fixed (byte* src = pending.OptionsCopy)
                {
                    Buffer.MemoryCopy(src, &option, PlayEmoteOptionSize, PlayEmoteOptionSize);
                }
                option.Layout = null;
                option.Flags = 0;
                option.DisableSitDownAnimation = false;
                return controller->PlayEmote(pending.EmoteId, &option) ? ReplayOutcome.Played : ReplayOutcome.Rejected;
            }

            return controller->PlayEmote(pending.EmoteId, null) ? ReplayOutcome.Played : ReplayOutcome.Rejected;
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _replayInProgress, 0);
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
