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
        public required Vector3 ArmPosition { get; init; }
        // Set by the continuous movement sampler: ANY deviation from the arm position
        // at ANY point while armed means the emote was cancelled - net displacement at
        // fire time cannot detect walk-away-and-return movement.
        public bool MovementCancelled;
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

        Mediator.Subscribe<PairCharacterDataApplyingMessage>(this, (msg) =>
        {
            try
            {
                OnCharacterDataApplying(msg);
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
                    var armPosition = ((NativeCharacter*)owner)->Position;
                    _pendingEmotes[pair.UserData.UID] = new PendingEmote
                    {
                        EmoteId = emoteId,
                        StartedAtUtc = DateTime.UtcNow,
                        OptionsCopy = optionsCopy,
                        HadOptions = options != null,
                        ArmPosition = armPosition,
                    };
                    _logger.LogInformation("Native emote {emoteId} armed for pair partner {user}, waiting for data application",
                        emoteId, pair.UserData.AliasOrUID);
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

        foreach (var kvp in _pendingEmotes)
        {
            if (kvp.Value.MovementCancelled) continue;
            try
            {
                var pair = _pairManager.GetPairByUID(kvp.Key);
                if (pair == null || !pair.IsVisible) continue;
                var address = pair.GetPlayerCharacterAddress();
                if (address == nint.Zero) continue;

                var character = (NativeCharacter*)address;
                var current = character->Position;
                var dx = current.X - kvp.Value.ArmPosition.X;
                var dz = current.Z - kvp.Value.ArmPosition.Z;
                var dist = MathF.Sqrt(dx * dx + dz * dz);

                var moveBytes = *(ulong*)((byte*)character + 0x600);
                _logger.LogInformation(
                    "MoveSample emote={emote} dx={dx:F2} dz={dz:F2} dist={dist:F2} pos=({px:F2},{pz:F2}) moveState={ms:X16} mode={mode} modeParam={mp} emoteId={eid}",
                    kvp.Value.EmoteId, dx, dz, dist, current.X, current.Z, moveBytes, character->Mode, character->ModeParam, character->EmoteController.EmoteId);

                if (dist > MovementCancelTolerance)
                {
                    kvp.Value.MovementCancelled = true;
                    _logger.LogDebug("Movement detected while emote {emoteId} was armed for {uid} - any later retrigger will be skipped",
                        kvp.Value.EmoteId, kvp.Key);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "PairNativeEmoteRetriggerService: movement sampling failed");
            }
        }
    }

    private void OnCharacterDataApplying(PairCharacterDataApplyingMessage msg)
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

        // Owner constraint: only a genuine data change can transition the emote from
        // unmodded to modded playback. Forced reapplications of unchanged data (redraws,
        // mismatch-tracker refreshes) mean the modded emote was already playing correctly
        // and must never be restarted.
        if (!msg.IsDataChange)
        {
            _logger.LogDebug("Data application for {uid} has unchanged hash, not a mod state change - no retrigger", uid);
            return;
        }

        // Consume exactly once: the first data change after the emote start is the one
        // that activates the modded animation. Later applications must not restart an
        // already correctly playing emote (owner constraint).
        if (!_pendingEmotes.TryRemove(uid, out _)) return;

        _logger.LogInformation("Data application for {uid} detected {age:F1}s after emote start, retriggering emote {emoteId} after settle delay",
            uid, age.TotalSeconds, pending.EmoteId);
        _ = RetriggerAfterSettleAsync(uid, pending);
    }

    private async Task RetriggerAfterSettleAsync(string uid, PendingEmote pending)
    {
        try
        {
            await Task.Delay(RetriggerSettleDelay).ConfigureAwait(false);
            if (_disposed) return;

            var pair = _pairManager.GetPairByUID(uid);
            if (pair == null || !pair.IsVisible) return;

            // Resolve the address fresh at fire time: the application may have redrawn
            // the character, which respawns it under a new object address.
            var address = pair.GetPlayerCharacterAddress();
            if (address == nint.Zero) return;

            var outcome = await _framework.RunOnFrameworkThread(() => ReplayEmoteOnFrameworkThread(address, pending)).ConfigureAwait(false);
            if (outcome == ReplayOutcome.Played)
            {
                _logger.LogInformation("Re-triggered native emote {emoteId} for {user} via EmoteController.PlayEmote",
                    pending.EmoteId, pair.UserData.AliasOrUID);
            }
            else if (outcome == ReplayOutcome.Rejected)
            {
                _logger.LogInformation("Native emote replay for {user} was rejected by the game (emote {emoteId})",
                    pair.UserData.AliasOrUID, pending.EmoteId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PairNativeEmoteRetriggerService: retrigger failed");
        }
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
            "Replay evaluation for emote {emoteId}: armPos=({ax:F2},{ay:F2},{az:F2}) curPos=({cx:F2},{cy:F2},{cz:F2}) dist={dist:F2} emoteId={ctrlEmote} stance={stance} poseType={pose} poseState={poseState} mode={mode} modeParam={modeParam}",
            pending.EmoteId,
            pending.ArmPosition.X, pending.ArmPosition.Y, pending.ArmPosition.Z,
            current.X, current.Y, current.Z,
            horizontalDistance,
            controller->EmoteId, controller->Stance, controller->CurrentPoseType, controller->CPoseState,
            character->Mode, character->ModeParam);
        if (horizontalDistance > MovementCancelTolerance)
        {
            _logger.LogInformation("Emote {emoteId} was cancelled by movement ({dist:F2} yalms since start), skipping replay",
                pending.EmoteId, horizontalDistance);
            return ReplayOutcome.Skipped;
        }

        if (controller->EmoteId == pending.EmoteId)
        {
            _logger.LogInformation("Emote {emoteId} already playing on the character, skipping redundant replay", pending.EmoteId);
            return ReplayOutcome.Skipped;
        }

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
