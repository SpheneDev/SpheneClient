using System.Collections.Concurrent;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.API.Data;
using Sphene.Interop.Ipc;
using Sphene.PlayerData.Pairs;
using Sphene.Services.Mediator;
using FFXIVClientStructs.FFXIV.Client.Game.Control;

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
/// and fires when the character data application for that pair actually happens.
/// </summary>
public sealed class PairNativeEmoteRetriggerService : DisposableMediatorSubscriberBase, IHostedService
{
    // EmoteController.PlayEmote is documented in FFXIVClientStructs as the function that
    // plays emotes for characters that are NOT the local player - exactly the server
    // replication path of nearby real players. Hooking it via the clientstructs-maintained
    // address instead of a raw signature keeps it working across game patches.
    private static readonly TimeSpan PendingEmoteMaxAge = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan RetriggerSettleDelay = TimeSpan.FromMilliseconds(3000);

    private readonly ILogger<PairNativeEmoteRetriggerService> _logger;
    private readonly PairManager _pairManager;
    private readonly IpcManager _ipcManager;
    private readonly IGameInteropProvider _gameInterop;
    private readonly ConcurrentDictionary<string, PendingEmote> _pendingEmotes = new(StringComparer.Ordinal);
    private readonly Lock _hookLock = new();
    private Hook<EmoteController.Delegates.PlayEmote>? _onEmoteHook;
    private DateTime _lastHookFireLog = DateTime.MinValue;
    private bool _disposed;

    private sealed record PendingEmote(uint EmoteId, DateTime StartedAtUtc);

    public PairNativeEmoteRetriggerService(
        ILogger<PairNativeEmoteRetriggerService> logger,
        PairManager pairManager,
        IpcManager ipcManager,
        IGameInteropProvider gameInterop,
        SpheneMediator mediator) : base(logger, mediator)
    {
        _logger = logger;
        _pairManager = pairManager;
        _ipcManager = ipcManager;
        _gameInterop = gameInterop;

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

                // Rate-limited entry diagnostic: proves the hook fires at all, independent
                // of any filtering. Remove once live validation confirms the chain.
                if ((DateTime.UtcNow - _lastHookFireLog).TotalSeconds > 2)
                {
                    _lastHookFireLog = DateTime.UtcNow;
                    _logger.LogInformation("PlayEmote hook fired: emote={emoteId} owner={addr:X}", emoteId, owner);
                }

                var pair = FindVisiblePairByAddress(owner);
                if (pair == null)
                {
                    _logger.LogDebug("PlayEmote owner {addr:X} is not a visible pair partner, skipping", owner);
                }
                else
                {
                    _pendingEmotes[pair.UserData.UID] = new PendingEmote(emoteId, DateTime.UtcNow);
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

        if (!_ipcManager.BypassEmote.APIAvailable)
        {
            _logger.LogDebug("Data applying for {uid} with pending emote but BypassEmote API unavailable, keeping pending", uid);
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

        // Consume exactly once: the first data application after the emote start is
        // the one that activates the modded animation. Later applications must not
        // restart an already correctly playing emote (owner constraint).
        if (!_pendingEmotes.TryRemove(uid, out _)) return;

        _logger.LogInformation("Data application for {uid} detected {age:F1}s after emote start, retriggering emote {emoteId} after settle delay",
            uid, age.TotalSeconds, pending.EmoteId);
        _ = RetriggerAfterSettleAsync(uid, pending.EmoteId);
    }

    private async Task RetriggerAfterSettleAsync(string uid, uint emoteId)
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

            var stateJson = "{\"ExecutedAction\":1,\"CurrentState\":1,\"BaseId\":0,\"Cid\":0,"
                + "\"TargetBaseId\":0,\"TargetObjectIndex\":0,\"TargetCid\":0,\"EmoteId\":" + emoteId + "}";

            _logger.LogInformation("Re-triggering native emote {emoteId} for {user} after mod application (clear+set)",
                emoteId, pair.UserData.AliasOrUID);

            await _ipcManager.BypassEmote.SetStateForCharacterAsync(address, string.Empty).ConfigureAwait(false);
            await Task.Delay(150).ConfigureAwait(false);
            if (_disposed) return;
            if (pair.GetPlayerCharacterAddress() != address) return;
            await _ipcManager.BypassEmote.SetStateForCharacterAsync(address, stateJson).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PairNativeEmoteRetriggerService: retrigger failed");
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
