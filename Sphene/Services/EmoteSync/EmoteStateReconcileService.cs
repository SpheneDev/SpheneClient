using System.Collections.Concurrent;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.API.Data;
using Sphene.API.Dto.User;
using Sphene.PlayerData.Pairs;
using Sphene.Services.Mediator;
using Sphene.Utils;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using CharacterModes = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes;
using NativeBattleChara = FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara;
using EmoteController = FFXIVClientStructs.FFXIV.Client.Game.Control.EmoteController;

namespace Sphene.Services.EmoteSync;

/// <summary>Receiver side of emote sync - tracks each visible pair's desired state and repairs divergence event-driven.</summary>
public sealed class EmoteStateReconcileService : DisposableMediatorSubscriberBase, IHostedService
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(200);
    // Native replication lands within a few hundred ms -
    // the grace window lets it win before the correction evaluates divergence.
    private static readonly TimeSpan ApplyGraceWindow = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan RecreateSettleWindow = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan RetryBackoff = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CancelConfirmWindow = TimeSpan.FromMilliseconds(2500);
    private const int MaxCorrectionRetries = 2;

    private readonly ILogger<EmoteStateReconcileService> _logger;
    private readonly PairManager _pairManager;
    private readonly NativeEmoteCallGuard _nativeGuard;
    private readonly IFramework _framework;
    private readonly IObjectTable _objectTable;
    private readonly ConcurrentDictionary<string, PairReconcileState> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, nint> _liveAddresses = new(StringComparer.Ordinal);
    private DateTime _lastSampleUtc = DateTime.MinValue;
    private bool _disposed;

    public sealed class PairReconcileState
    {
        public EmoteStateSnapshot? Desired { get; set; }
        public DateTime DesiredReceivedAtUtc { get; set; } = DateTime.MinValue;
        public EmoteStateSnapshot Actual { get; set; }
        public DateTime ActualSampledAtUtc { get; set; } = DateTime.MinValue;
        public nint Address { get; set; }
        public nint DrawObject { get; set; }
        public DateTime ActualEmoteFirstSeenUtc { get; set; } = DateTime.MinValue;
        public DateTime RestartedForFirstSeenUtc { get; set; } = DateTime.MinValue;
        public DateTime? PendingApplyCheckUtc { get; set; }
        public DateTime? PendingRestoreCheckUtc { get; set; }
        public DateTime? PendingRestartUtc { get; set; }
        public int RetryCount { get; set; }
        public DateTime? NextRetryUtc { get; set; }
        public DateTime? PendingCancelConfirmUtc { get; set; }
        public ushort? ReconcilerStartedEmoteId { get; set; }
        public DateTime LastCorrectionUtc { get; set; } = DateTime.MinValue;
        public string? LastCorrectionDescription { get; set; }
        public int CorrectionCount { get; set; }

        public bool HasMismatch(EmoteStateSnapshot desired) => !desired.Equals(Actual);
    }

    public EmoteStateReconcileService(
        ILogger<EmoteStateReconcileService> logger,
        PairManager pairManager,
        NativeEmoteCallGuard nativeGuard,
        IFramework framework,
        IObjectTable objectTable,
        SpheneMediator mediator) : base(logger, mediator)
    {
        _logger = logger;
        _pairManager = pairManager;
        _nativeGuard = nativeGuard;
        _framework = framework;
        _objectTable = objectTable;

        _framework.Update += OnFrameworkUpdate;

        Mediator.Subscribe<PairEmoteStateReceivedMessage>(this, (msg) =>
        {
            try
            {
                ReceiveEmoteState(msg.Sender, msg.State);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "EmoteStateReconcileService: state receive failed");
            }
        });

        Mediator.Subscribe<PairCharacterDataAppliedMessage>(this, (msg) =>
        {
            try
            {
                OnCharacterDataApplied(msg);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "EmoteStateReconcileService: data-application evaluation failed");
            }
        });

        Mediator.Subscribe<PenumbraEndRedrawMessage>(this, (msg) =>
        {
            try
            {
                OnPairObjectRedrawn(msg.Address);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "EmoteStateReconcileService: redraw evaluation failed");
            }
        });

        Mediator.Subscribe<PenumbraRedrawMessage>(this, (msg) =>
        {
            try
            {
                OnPairObjectRedrawn(msg.Address);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "EmoteStateReconcileService: redraw event evaluation failed");
            }
        });
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Entry point for received emote state updates, routed from PairManager.</summary>
    public void ReceiveEmoteState(UserData sender, EmoteStateUpdateDto dto)
    {
        var state = _states.GetOrAdd(sender.UID, _ => new PairReconcileState());
        var snapshot = new EmoteStateSnapshot(dto.EmoteId, dto.PoseType, dto.CPoseState, dto.Mode, dto.ModeParam);

        var changed = state.Desired == null || !state.Desired.Value.Equals(snapshot);
        state.Desired = snapshot;
        state.DesiredReceivedAtUtc = DateTime.UtcNow;

        if (!changed)
        {
            // Heartbeat of the same truth: re-arm one verification check when a live divergence is visible -
            // bounds silent replication loss to the heartbeat cadence without turning correction continuous.
            if (state.ActualSampledAtUtc != DateTime.MinValue
                && !state.PendingApplyCheckUtc.HasValue
                && !state.PendingRestoreCheckUtc.HasValue
                && !state.PendingCancelConfirmUtc.HasValue
                && state.HasMismatch(snapshot))
            {
                state.PendingApplyCheckUtc = DateTime.UtcNow + ApplyGraceWindow;
                _logger.LogInformation(
                    "Heartbeat from {user} shows live mismatch (desired emote={demote} mode={dmode}, actual emote={aemote} mode={amode}) - verification re-armed",
                    sender.AliasOrUID, snapshot.EmoteId, snapshot.Mode, state.Actual.EmoteId, state.Actual.Mode);
            }
            return;
        }

        var latency = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - dto.SenderTicksUtc).TotalMilliseconds;
        _logger.LogInformation(
            "Emote state received from {user}: emote={emote} poseType={pose} cpose={cpose} mode={mode}/{modeParam} idle={idle} latency={latency:F0}ms",
            sender.AliasOrUID, snapshot.EmoteId, snapshot.PoseType, snapshot.CPoseState, snapshot.Mode, snapshot.ModeParam, snapshot.IsIdle, latency);

        // Event-driven correction: one grace-window check per state change -
        // vanilla states replicate natively within the window, bypassed states get applied when it expires.
        state.PendingApplyCheckUtc = DateTime.UtcNow + ApplyGraceWindow;
        state.RetryCount = 0;
    }

    /// <summary>Debug snapshot for UI: all tracked pairs with desired/actual and status.</summary>
    public IReadOnlyList<PairReconcileDebugInfo> GetDebugInfo()
    {
        var result = new List<PairReconcileDebugInfo>();
        foreach (var kvp in _states)
        {
            var s = kvp.Value;
            string status;
            if (s.Desired == null) status = "no data";
            else if (s.PendingApplyCheckUtc.HasValue) status = "apply-check pending";
            else if (s.PendingRestoreCheckUtc.HasValue) status = "restore pending";
            else if (s.Desired.Value.IsIdle && s.Actual.IsIdle) status = "idle";
            else if (s.HasMismatch(s.Desired.Value)) status = "MISMATCH";
            else status = "in sync";

            result.Add(new PairReconcileDebugInfo(
                kvp.Key,
                s.Desired,
                s.DesiredReceivedAtUtc,
                s.Actual,
                s.Address != nint.Zero,
                s.Desired.HasValue && s.HasMismatch(s.Desired.Value),
                status,
                s.CorrectionCount,
                s.LastCorrectionUtc,
                s.LastCorrectionDescription));
        }
        return result;
    }

    private unsafe void OnFrameworkUpdate(IFramework framework)
    {
        if (_disposed) return;

        var now = DateTime.UtcNow;
        if (now - _lastSampleUtc < SampleInterval) return;
        _lastSampleUtc = now;

        try
        {
            RefreshLiveAddresses();
            SampleAndEvaluate(now);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "EmoteStateReconcileService: sampling pass failed");
        }
    }

    private unsafe void RefreshLiveAddresses()
    {
        // PairHandler addresses can be stale for the frames a redraw destroys the object - unsafe reads kill the process,
        // so every pass resolves the object-table slot and identity fresh.
        _liveAddresses.Clear();
        for (var index = 0; index < 200; index += 2)
        {
            var address = _objectTable.GetObjectAddress(index);
            if (address == nint.Zero) continue;
            var gameObject = (GameObject*)address;
            if (gameObject->ObjectKind != ObjectKind.Pc) continue;
            var contentId = ((NativeBattleChara*)address)->Character.ContentId;
            if (contentId == 0) continue;
            _liveAddresses[contentId.ToString().GetHash256()] = address;
        }
    }

    private unsafe void SampleAndEvaluate(DateTime now)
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
                EvaluatePair(pair, uid, now);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "EmoteStateReconcileService: pair evaluation failed for {uid}", uid);
            }
        }

        // Drop tracking for pairs no longer visible - their next appearance starts clean.
        foreach (var kvp in _states)
        {
            if (!seenUids.Contains(kvp.Key) && kvp.Value.PendingRestoreCheckUtc == null)
            {
                _states.TryRemove(kvp.Key, out _);
            }
        }
    }

    private unsafe void EvaluatePair(PlayerData.Pairs.Pair pair, string uid, DateTime now)
    {
        var state = _states.GetOrAdd(uid, _ => new PairReconcileState());

        nint address = nint.Zero;
        if (!string.IsNullOrEmpty(pair.Ident))
        {
            _liveAddresses.TryGetValue(pair.Ident, out address);
        }

        nint drawObject = nint.Zero;
        if (address != nint.Zero)
        {
            var gameObject = (GameObject*)address;
            drawObject = (nint)gameObject->DrawObject;

            var actual = EmoteStateSnapshotNative.ReadFrom(address);
            if (actual.EmoteId != state.Actual.EmoteId && actual.EmoteId != 0)
            {
                state.ActualEmoteFirstSeenUtc = now;
            }
            state.Actual = actual;
            state.ActualSampledAtUtc = now;
        }

        // Recreation detection: address or draw-object identity changed since the last sample while the pair stayed visible -
        // the signature of a redraw respawn.
        var hadObject = state.Address != nint.Zero && state.DrawObject != nint.Zero;
        var hasObject = address != nint.Zero && drawObject != nint.Zero;
        var objectRecreated = (hadObject && !hasObject)
            || (hasObject && state.Address != nint.Zero && (address != state.Address || drawObject != state.DrawObject));

        if (objectRecreated && state.Desired.HasValue && !state.Desired.Value.IsIdle)
        {
            state.PendingRestoreCheckUtc = now + RecreateSettleWindow;
            _logger.LogInformation(
                "Object recreation detected for {uid} while desired state is active (emote={emote} mode={mode}/{modeParam}) - restore check scheduled",
                uid, state.Desired.Value.EmoteId, state.Desired.Value.Mode, state.Desired.Value.ModeParam);
        }

        state.Address = address;
        state.DrawObject = drawObject;

        if (!hasObject || state.Desired == null) return;

        var desired = state.Desired.Value;

        // Event: grace-window apply check after a newly received desired state.
        if (state.PendingApplyCheckUtc.HasValue && now >= state.PendingApplyCheckUtc.Value)
        {
            state.PendingApplyCheckUtc = null;
            EvaluateCorrection(pair, uid, state, desired, address, now, "apply-check");
        }

        // Event: settle-window restore check after object recreation.
        if (state.PendingRestoreCheckUtc.HasValue && now >= state.PendingRestoreCheckUtc.Value)
        {
            state.PendingRestoreCheckUtc = null;
            EvaluateCorrection(pair, uid, state, desired, address, now, "redraw-restore");
        }

        // Event: forced playback restart after mod data completion - fires even when desired and actual match,
        // because the running instance plays with incomplete data.
        if (state.PendingRestartUtc.HasValue && now >= state.PendingRestartUtc.Value)
        {
            state.PendingRestartUtc = null;
            ForcePlaybackRestart(uid, state, desired, address, now);
        }

        // Bounded retry after a failed/rejected correction.
        if (state.NextRetryUtc.HasValue && now >= state.NextRetryUtc.Value)
        {
            state.NextRetryUtc = null;
            EvaluateCorrection(pair, uid, state, desired, address, now, "retry");
        }

        // Confirmation round for a stuck persistent state whose native end was lost.
        if (state.PendingCancelConfirmUtc.HasValue && now >= state.PendingCancelConfirmUtc.Value)
        {
            state.PendingCancelConfirmUtc = null;
            EvaluateCorrection(pair, uid, state, desired, address, now, "cancel-confirm");
        }
    }

    private unsafe void EvaluateCorrection(PlayerData.Pairs.Pair pair, string uid, PairReconcileState state, EmoteStateSnapshot desired, nint address, DateTime now, string context)
    {
        var actual = EmoteStateSnapshotNative.ReadFrom(address);
        state.Actual = actual;

        if (desired.IsIdle)
        {
            EvaluateCancelPath(uid, state, actual, address, now, context);
            return;
        }

        state.PendingCancelConfirmUtc = null;

        if (desired.Equals(actual))
        {
            // Native replication (or an earlier correction) already converged - the common case.
            if (state.RetryCount > 0 || !string.Equals(context, "retry", StringComparison.Ordinal))
            {
                _logger.LogDebug("Emote state for {uid} already in sync at {context} (emote={emote}) - no correction", uid, context, desired.EmoteId);
            }
            state.RetryCount = 0;
            return;
        }

        // Divergence: desired is active and actual differs - correct exactly once per event, bounded retries only on rejection.
        if (state.RetryCount >= MaxCorrectionRetries)
        {
            _logger.LogInformation("Emote state correction for {uid} gave up after {retries} retries (emote={emote}, context={context})",
                uid, state.RetryCount, desired.EmoteId, context);
            return;
        }

        var character = (NativeCharacter*)address;
        var controller = &character->EmoteController;
        if ((nint)controller->OwnerObject != address)
        {
            _logger.LogDebug("Emote correction for {uid} skipped: object memory not coherent", uid);
            return;
        }

        var poseAlreadySettled = IsPoseSettledState(actual);
        var emoteId = desired.EmoteId;
        bool outcome;
        if (emoteId == 0)
        {
            outcome = _nativeGuard.InvokeGuarded($"apply-mode:{desired.Mode}:{desired.ModeParam}:addr={address:X}", () =>
            {
                character->SetMode((CharacterModes)desired.Mode, desired.ModeParam);
                return true;
            });
        }
        else
        {
            outcome = _nativeGuard.InvokeGuarded($"apply:{emoteId}:addr={address:X}", () =>
            {
                var option = new EmoteController.PlayEmoteOption
                {
                    DisableLogMessage = true,
                    DisableSitDownAnimation = poseAlreadySettled,
                };
                return controller->PlayEmote(emoteId, &option);
            });
        }

        if (outcome)
        {
            state.ReconcilerStartedEmoteId = emoteId;
            state.RetryCount = 0;
            state.PendingRestartUtc = null;
            state.CorrectionCount++;
            state.LastCorrectionUtc = now;
            state.LastCorrectionDescription = $"play {emoteId} ({context})";
            _logger.LogInformation(
                "Corrected emote state for {user}: playing {emote} (desired mode={mode}/{modeParam} pose={pose}/{cpose}, context={context})",
                pair.UserData.AliasOrUID, emoteId, desired.Mode, desired.ModeParam, desired.PoseType, desired.CPoseState, context);

            // Persistent mode states carry their variant in Mode/ModeParam - re-pin them so pose resolution cannot drift.
            var desiredMode = (CharacterModes)desired.Mode;
            var modeMismatch = character->Mode != desiredMode || character->ModeParam != desired.ModeParam;
            if (emoteId != 0
                && (desired.Mode == (byte)CharacterModes.EmoteLoop || desired.Mode == (byte)CharacterModes.InPositionLoop)
                && modeMismatch)
            {
                _nativeGuard.InvokeGuarded($"setmode:{desired.Mode}:{desired.ModeParam}:addr={address:X}", () =>
                {
                    character->SetMode((CharacterModes)desired.Mode, desired.ModeParam);
                    return true;
                });
            }

            // Pose variants:
            // the sender transmits the resolved timeline id. Residual cpose drift cannot be pinned client-side and is surfaced as a
            // visible mismatch instead.
        }
        else
        {
            state.RetryCount++;
            state.NextRetryUtc = now + RetryBackoff;
            _logger.LogInformation("Emote correction for {uid} was rejected/disabled (emote={emote}, context={context}, retry {retry}/{max})",
                uid, emoteId, context, state.RetryCount, MaxCorrectionRetries);
        }
    }

    private unsafe void ForcePlaybackRestart(string uid, PairReconcileState state, EmoteStateSnapshot desired, nint address, DateTime now)
    {
        if (desired.IsIdle) return;
        var actual = EmoteStateSnapshotNative.ReadFrom(address);
        if (!desired.Equals(actual)) return;

        var character = (NativeCharacter*)address;
        var controller = &character->EmoteController;
        if ((nint)controller->OwnerObject != address) return;

        var poseSettled = IsPoseSettledState(actual);
        var emoteId = desired.EmoteId;
        var outcome = _nativeGuard.InvokeGuarded($"restart:{emoteId}:addr={address:X}", () =>
        {
            var option = new EmoteController.PlayEmoteOption
            {
                DisableLogMessage = true,
                DisableSitDownAnimation = poseSettled,
            };
            return controller->PlayEmote(emoteId, &option);
        });

        if (outcome)
        {
            state.CorrectionCount++;
            state.LastCorrectionUtc = now;
            state.LastCorrectionDescription = $"restart {emoteId} (mod-data)";
            state.RestartedForFirstSeenUtc = state.ActualEmoteFirstSeenUtc;
            _logger.LogInformation("Restarted emote {emote} playback for {uid} after mod data completion", emoteId, uid);
        }
    }

    private unsafe void EvaluateCancelPath(string uid, PairReconcileState state, EmoteStateSnapshot actual, nint address, DateTime now, string context)
    {
        if (actual.EmoteId == 0 && actual.IsIdle)
        {
            state.ReconcilerStartedEmoteId = null;
            state.PendingCancelConfirmUtc = null;
            return;
        }

        // One-shot playback terminates on its own. Only persistent states can actually get stuck.
        if (!actual.IsPersistentState)
        {
            state.PendingCancelConfirmUtc = null;
            return;
        }

        // A persistent state while the sender is idle means the stand-up/end replication is in flight or lost -
        // reconciler-started playback is cancelled immediately. Native playback gets exactly one confirmation round before the
        // end is declared lost.
        var confirmed = string.Equals(context, "cancel-confirm", StringComparison.Ordinal);
        if (state.ReconcilerStartedEmoteId == null && !confirmed)
        {
            if (state.PendingCancelConfirmUtc == null)
            {
                state.PendingCancelConfirmUtc = now + CancelConfirmWindow;
                _logger.LogInformation(
                    "Persistent state on {uid} while sender is idle (emote={emote} mode={mode}/{modeParam}) - lost-end confirmation scheduled",
                    uid, actual.EmoteId, actual.Mode, actual.ModeParam);
            }
            return;
        }

        var character = (NativeCharacter*)address;
        if ((nint)character->EmoteController.OwnerObject != address) return;

        var outcome = _nativeGuard.InvokeGuarded($"cancel:addr={address:X}", () =>
        {
            character->SetMode(CharacterModes.Normal, 0);
            return true;
        });

        if (outcome)
        {
            state.ReconcilerStartedEmoteId = null;
            state.PendingCancelConfirmUtc = null;
            state.CorrectionCount++;
            state.LastCorrectionUtc = now;
            state.LastCorrectionDescription = $"cancel ({context})";
            _logger.LogInformation("Cancelled stuck persistent state for {uid} - sender is idle (emote={emote} mode={mode}/{modeParam}, context={context})",
                uid, actual.EmoteId, actual.Mode, actual.ModeParam, context);
        }
    }

    private static bool IsPoseSettledState(EmoteStateSnapshot state)
    {
        if (state.Mode == (byte)CharacterModes.InPositionLoop) return true;
        return state.PoseType >= 2;
    }

    private void OnPairObjectRedrawn(nint address)
    {
        if (address == nint.Zero) return;
        var now = DateTime.UtcNow;
        foreach (var pair in _pairManager.PairsWithGroups.Keys)
        {
            if (!pair.IsVisible) continue;
            var uid = pair.UserData.UID;
            if (string.IsNullOrEmpty(uid)) continue;
            if (!_states.TryGetValue(uid, out var state)) continue;

            var liveAddressMatches = !string.IsNullOrEmpty(pair.Ident)
                && _liveAddresses.TryGetValue(pair.Ident, out var liveAddress)
                && liveAddress == address;
            if (state.Address != address && !liveAddressMatches) continue;
            if (state.Desired == null || state.Desired.Value.IsIdle) continue;

            var desired = state.Desired.Value;
            state.PendingRestoreCheckUtc = now + RecreateSettleWindow;
            if (!desired.Equals(state.Actual) || state.ActualEmoteFirstSeenUtc == DateTime.MinValue) continue;

            state.PendingRestartUtc = now + PlaybackRestartPolicy.GetRestartDelay(true);
            _logger.LogDebug(
                "Object redraw detected for {uid} while emote {emote} is active - playback restart scheduled",
                uid, desired.EmoteId);
        }
    }

    /// <summary>
    /// Mod data finished applying: when playback started before the data completed, the instance runs with incomplete data -
    /// restart it once against current truth.
    /// </summary>
    private void OnCharacterDataApplied(PairCharacterDataAppliedMessage msg)
    {
        // The restart exists for playback-time resources (sound/animation/vfx) whose one natural trigger already passed -
        // lazy mod content during active playback, and every redraw destroying the running emitter.
        if (!msg.PlayerObjectRedrawn && (!msg.IsModDataChange || !msg.LazyPlaybackContentChanged)) return;
        if (string.IsNullOrEmpty(msg.Uid)) return;
        if (!_states.TryGetValue(msg.Uid, out var state)) return;
        if (state.Desired == null || state.Desired.Value.IsIdle) return;

        var desired = state.Desired.Value;
        var alreadyRestartedForInstance = state.RestartedForFirstSeenUtc == state.ActualEmoteFirstSeenUtc;
        if (!PlaybackRestartPolicy.ShouldSchedule(
                msg.IsModDataChange,
                msg.LazyPlaybackContentChanged,
                true,
                desired.Equals(state.Actual),
                state.ActualEmoteFirstSeenUtc != DateTime.MinValue,
                alreadyRestartedForInstance,
                msg.PlayerObjectRedrawn))
        {
            if (alreadyRestartedForInstance && !msg.PlayerObjectRedrawn)
            {
                _logger.LogDebug(
                    "Playback restart for {uid} skipped: this playback instance was already restarted once (emote={emote} firstSeen={firstSeen:HH:mm:ss})",
                    msg.Uid, desired.EmoteId, state.ActualEmoteFirstSeenUtc);
            }
            return;
        }

        // At most one restart per playback instance - a redraw invalidates running playback even when the emote id survives,
        // so the cap must not carry across that boundary. Without it, load-state churn re-arms the restart every application.
        state.PendingRestartUtc = DateTime.UtcNow + PlaybackRestartPolicy.GetRestartDelay(msg.PlayerObjectRedrawn);
        _logger.LogInformation(
            "Mod data application for {uid} completed while emote {emote} is active - playback restart scheduled (firstSeen={firstSeen:HH:mm:ss} redraw={redraw})",
            msg.Uid, desired.EmoteId, state.ActualEmoteFirstSeenUtc, msg.PlayerObjectRedrawn);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            _framework.Update -= OnFrameworkUpdate;
        }
        base.Dispose(disposing);
    }
}
