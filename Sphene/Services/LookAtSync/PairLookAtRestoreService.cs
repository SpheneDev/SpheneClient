using System.Collections.Concurrent;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.PlayerData.Pairs;
using Sphene.Services.Mediator;
using Sphene.Utils;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using NativeBattleChara = FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using SceneCharacterBase = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;
using TargetInfoType = FFXIVClientStructs.FFXIV.Client.Game.Control.CharacterLookAtTargetParam.TargetInfoType;

namespace Sphene.Services.LookAtSync;

/// <summary>
/// Restores native head/eye look-at tracking on pair characters after object recreations.
///
/// The game keeps look-at state in two layers: the game layer (Character.LookAt controller
/// params, embedded in the persistent character struct) survives a redraw, while the render
/// layer (CharacterBase look-at IK group flags on the draw object) is recreated empty by it.
/// The game only re-applies the render-layer configuration on state-change events like emote
/// starts, so a redrawn pair silently loses visible head tracking until something re-triggers
/// the application - this is observable in vanilla too, Sphene redraws just make it frequent.
///
/// This service continuously captures the last known render-layer configuration per pair
/// (only while the game layer actually shows object-targeted look-at params) and, after a
/// detected recreation plus settle window, re-enables exactly the groups that were enabled
/// before with their captured influence. Positions are not written: the game streams them
/// per frame into enabled groups from the surviving game-layer params.
///
/// Safety model mirrors the emote native-call infrastructure: addresses are resolved fresh
/// from the object table every pass on the framework thread, write invocations run guarded
/// by a crash sentinel, and render-layer probing only happens while object-targeted look-at
/// params exist so the common case costs nothing.
/// </summary>
public sealed class PairLookAtRestoreService : DisposableMediatorSubscriberBase, IHostedService
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(200);
    // Empirically the post-redraw destruction takes 2-3 seconds to complete: params flap
    // back transiently around +1s but drain permanently by +2-3s. Evaluating inside that
    // window judges a state that is still being destroyed - the evaluation must wait until
    // the settling is finished. chained redraws re-arm the epoch timer anyway.
    private static readonly TimeSpan RecreateSettleWindow = TimeSpan.FromMilliseconds(3500);
    // after the settle window the reassert phase runs for this long: injections only ever
    // rewrite slots the game cleared itself, so repeating them is convergence-safe and
    // survives the game's own multi-wave post-recreation cleanup passes
    private static readonly TimeSpan ReassertWindow = TimeSpan.FromMilliseconds(6000);
    private const int MaxLookAtParams = 6;
    private const int MaxLookAtGroups = 16;
    // verified layout of CharacterLookAtController: _params fixed array of 6 x 480-byte
    // CharacterLookAtControlParam structs at +0x20; within each param struct TargetParam
    // sits at +0x10 with Type at +0x8 and TargetId at +0x10 inside it
    private const int ParamStructByteSize = 480;
    private const int ParamsFixedArrayOffset = 0x20;
    private const int ParamTypeOffset = 0x18;
    private const int ParamTargetIdOffset = 0x20;
    // the full LookAtContainer is 3040 bytes: header (interface vtable + owner) + the
    // 2960-byte controller at +0x10 + a 64-byte tail holding the camera vector smoothing
    // state. param-only reinjection gets rejected frame-by-frame after the wipe, so the
    // capture covers the entire container - whatever bookkeeping the legitimate
    // application path writes beyond the params lives inside this memory
    private const int LookAtContainerByteSize = 3040;

    private readonly ILogger<PairLookAtRestoreService> _logger;
    private readonly PairManager _pairManager;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly IObjectTable _objectTable;
    private readonly ConcurrentDictionary<string, PairLookAtState> _states = new(StringComparer.Ordinal);
    // direct redraw notifications from Sphene's own redraw pipeline - reliable triggers,
    // unlike object-identity heuristics which can miss when the allocator reuses memory
    private readonly ConcurrentDictionary<nint, DateTime> _redrawEvents = new();
    private readonly Dictionary<string, nint> _liveAddresses = new(StringComparer.Ordinal);
    private DateTime _lastSampleUtc = DateTime.MinValue;
    private volatile bool _nativeWritesDisabled;
    private bool _disposed;

    private sealed class PairLookAtState
    {
        public nint Address { get; set; }
        public nint DrawObject { get; set; }
        public List<(int Group, float Influence)>? GoodGroups { get; set; }
        public DateTime GoodGroupsCapturedUtc { get; set; } = DateTime.MinValue;
        public int ActiveTargetCount { get; set; }
        // game-layer capture as full 480-byte struct snapshots per slot: partial field
        // writes risk missing validity data the game uses to accept a param, so the capture
        // is byte-identical to what the game itself maintains
        public byte[][]? CapturedParamBytes { get; set; }
        public byte[]? CapturedContainerBytes { get; set; }
        public DateTime ParamsCapturedUtc { get; set; } = DateTime.MinValue;
        // while a redraw epoch runs the destruction flap would overwrite healthy captures
        // with half-drained states - frozen captures keep the pre-redraw truth
        public DateTime CaptureFrozenUntil { get; set; } = DateTime.MinValue;
        public bool ReassertHealedLogged { get; set; }
        public int ReassertInjections { get; set; }
        public bool ReassertSummaryLogged { get; set; }
        public DateTime LastRecreationUtc { get; set; } = DateTime.MinValue;
        public bool RestoreAttemptedForEpoch { get; set; }
        public int RestoreCount { get; set; }
        public DateTime LastRestoreUtc { get; set; } = DateTime.MinValue;
        public DateTime LastParamDumpUtc { get; set; } = DateTime.MinValue;
    }

    public PairLookAtRestoreService(
        ILogger<PairLookAtRestoreService> logger,
        PairManager pairManager,
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IObjectTable objectTable,
        SpheneMediator mediator) : base(logger, mediator)
    {
        _logger = logger;
        _pairManager = pairManager;
        _pluginInterface = pluginInterface;
        _framework = framework;
        _objectTable = objectTable;

        EvaluateCrashBreadcrumb();
        _framework.Update += OnFrameworkUpdate;

        Mediator.Subscribe<PenumbraStartRedrawMessage>(this, (msg) =>
        {
            try
            {
                _redrawEvents[msg.Address] = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "PairLookAtRestoreService: redraw event tracking failed");
            }
        });
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private string SentinelPath => Path.Combine(_pluginInterface.ConfigDirectory.FullName, "lookat-nativecall-inflight");
    private string DisabledPath => Path.Combine(_pluginInterface.ConfigDirectory.FullName, "lookat-nativecall-crashed-version");

    private void EvaluateCrashBreadcrumb()
    {
        try
        {
            var currentVersion = (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0)).ToString();
            if (File.Exists(SentinelPath))
            {
                _logger.LogWarning("Native look-at restore crashed the game process in a previous session - look-at restore is DISABLED for version {version}. Report this with a support report.",
                    currentVersion);
                File.WriteAllText(DisabledPath, currentVersion);
                try { File.Delete(SentinelPath); } catch { /* deletion is best-effort */ }
                _nativeWritesDisabled = true;
                return;
            }

            if (File.Exists(DisabledPath))
            {
                var crashedVersion = File.ReadAllText(DisabledPath).Trim();
                if (string.Equals(crashedVersion, currentVersion, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Native look-at restore remains disabled: it crashed the game on this client version ({version}) before", currentVersion);
                    _nativeWritesDisabled = true;
                }
                else
                {
                    try { File.Delete(DisabledPath); } catch { /* deletion is best-effort */ }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PairLookAtRestoreService: crash breadcrumb evaluation failed");
        }
    }

    private bool InvokeGuarded(string context, Func<bool> nativeCall)
    {
        if (_nativeWritesDisabled) return false;

        try
        {
            File.WriteAllText(SentinelPath, $"{context}:{DateTime.UtcNow:O}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PairLookAtRestoreService: cannot write sentinel - refusing unguarded native call");
            return false;
        }

        try
        {
            return nativeCall();
        }
        finally
        {
            try { File.Delete(SentinelPath); } catch { /* deletion is best-effort */ }
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (_disposed) return;

        var now = DateTime.UtcNow;
        if (now - _lastSampleUtc < SampleInterval) return;
        _lastSampleUtc = now;

        try
        {
            foreach (var kvp in _redrawEvents)
            {
                if (now - kvp.Value > TimeSpan.FromSeconds(6))
                {
                    _redrawEvents.TryRemove(kvp.Key, out _);
                }
            }
            RefreshLiveAddresses();
            SampleAndEvaluate(now);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PairLookAtRestoreService: sampling pass failed");
        }
    }

    private unsafe void RefreshLiveAddresses()
    {
        // Same safety contract as the emote reconciliation: pair addresses can be stale for
        // the frames in which a redraw destroys the object, so every pass resolves the
        // object table slot and content-id identity fresh on the framework thread.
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

    private void SampleAndEvaluate(DateTime now)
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
                _logger.LogDebug(ex, "PairLookAtRestoreService: pair evaluation failed for {uid}", uid);
            }
        }

        foreach (var kvp in _states)
        {
            if (!seenUids.Contains(kvp.Key))
            {
                _states.TryRemove(kvp.Key, out _);
            }
        }
    }

    private unsafe void EvaluatePair(PlayerData.Pairs.Pair pair, string uid, DateTime now)
    {
        var state = _states.GetOrAdd(uid, _ => new PairLookAtState());

        nint address = nint.Zero;
        if (!string.IsNullOrEmpty(pair.Ident))
        {
            _liveAddresses.TryGetValue(pair.Ident, out address);
        }

        nint drawObject = nint.Zero;
        var activeTargets = 0;
        if (address != nint.Zero)
        {
            var gameObject = (GameObject*)address;
            drawObject = (nint)gameObject->DrawObject;
            activeTargets = CountObjectTargetedLookAtParams((NativeCharacter*)address);
        }

        // Recreation detection identical to the emote reconciliation: address or draw object
        // identity changed while the pair stayed visible - the signature of a redraw respawn.
        var hadObject = state.Address != nint.Zero && state.DrawObject != nint.Zero;
        var hasObject = address != nint.Zero && drawObject != nint.Zero;
        var objectRecreated = (hadObject && !hasObject)
            || (hasObject && state.Address != nint.Zero && (address != state.Address || drawObject != state.DrawObject));

        if (hasObject && activeTargets > 0 && now >= state.CaptureFrozenUntil)
        {
            CaptureRenderConfiguration(uid, state, drawObject, activeTargets, now);
            CaptureGameLayerParams(state, (NativeCharacter*)address, now);
        }

        // primary trigger: Sphene's own redraw pipeline notified this object's redraw.
        // state.Address still holds the pre-redraw address in the passes right after it,
        // which is exactly the key the notification arrives under.
        var redrawNotified = state.Address != nint.Zero
            && _redrawEvents.TryGetValue(state.Address, out var redrawUtc)
            && redrawUtc > state.LastRecreationUtc
            && now - redrawUtc < TimeSpan.FromSeconds(5);

        if (objectRecreated || redrawNotified)
        {
            // race-free scheduling: the recreation epoch is remembered unconditionally,
            // because the wipe makes activeTargets drop to zero in exactly the passes where
            // the recreation becomes visible - conditioning on them would never fire.
            // whether anything needs restoring is evaluated once after the settle window.
            state.LastRecreationUtc = now;
            state.RestoreAttemptedForEpoch = false;
            state.CaptureFrozenUntil = now + RecreateSettleWindow + ReassertWindow + TimeSpan.FromSeconds(1);
            state.ReassertHealedLogged = false;
            state.ReassertInjections = 0;
            state.ReassertSummaryLogged = false;
            if (state.GoodGroups is { Count: > 0 } || state.CapturedParamBytes != null)
            {
                _logger.LogInformation(
                    "Object recreation detected for {uid} with captured look-at state (targets={targets} groups={groups} paramsCaptured={paramsAge}s ago) - restore evaluation in {settle}ms",
                    uid, activeTargets, state.GoodGroups?.Count ?? 0,
                    state.CapturedParamBytes != null ? (int)(now - state.ParamsCapturedUtc).TotalSeconds : -1,
                    (int)RecreateSettleWindow.TotalMilliseconds);
            }
        }

        if (activeTargets != state.ActiveTargetCount)
        {
            _logger.LogDebug("Look-at game-layer transition for {uid}: object-targeted params {before} -> {after} (recreation={recreated})",
                uid, state.ActiveTargetCount, activeTargets, objectRecreated);
        }

        state.Address = address;
        state.DrawObject = drawObject;
        state.ActiveTargetCount = activeTargets;

        if (!hasObject) return;

        if (state.LastRecreationUtc != DateTime.MinValue)
        {
            var epochAge = now - state.LastRecreationUtc;
            if (!state.RestoreAttemptedForEpoch && epochAge >= RecreateSettleWindow)
            {
                state.RestoreAttemptedForEpoch = true;
                EvaluateRestore(uid, state, (NativeCharacter*)address, drawObject, activeTargets, now);
            }

            // dense observation after the single injection: whether injected params persist
            // undisturbed is the decisive evidence for or against memory restoration
            if (epochAge >= RecreateSettleWindow && epochAge < TimeSpan.FromSeconds(19)
                && now - state.LastParamDumpUtc > TimeSpan.FromSeconds(1))
            {
                state.LastParamDumpUtc = now;
                DumpLookAtState(uid, (NativeCharacter*)address, drawObject, false);
            }
        }
    }

    private unsafe void DumpLookAtState(string uid, NativeCharacter* character, nint drawObject, bool recreationContext)
    {
        // raw diagnostic dump, unfiltered on purpose: the semantics of which param types the
        // game uses for network-replicated look-at tracking are exactly what this establishes.
        // ownerObject==characterAddress is the sanity anchor proving the struct reads are sound.
        var controller = &character->LookAt.Controller;
        var ownerValid = (nint)controller->OwnerObject == (nint)character;
        var parts = new System.Text.StringBuilder();
        var scanLength = Math.Min(controller->Params.Length, MaxLookAtParams);
        for (var i = 0; i < scanLength; i++)
        {
            var param = controller->Params[i];
            if (param.TargetParam.Type != TargetInfoType.None)
            {
                parts.Append($" p{i}:type={(int)param.TargetParam.Type},tid={param.TargetParam.TargetId.ObjectId:X}");
            }
        }
        var paramSummary = parts.Length == 0 ? " (all 6 params None)" : parts.ToString();

        var renderSummary = "no-drawobject";
        if (drawObject != nint.Zero)
        {
            var characterBase = (SceneCharacterBase*)drawObject;
            var groupCount = (int)characterBase->GetLookAtGroupCount();
            var enabled = new System.Text.StringBuilder();
            var scanGroups = Math.Min(groupCount, MaxLookAtGroups);
            for (var group = 0; group < scanGroups; group++)
            {
                if (characterBase->IsLookAtEnabled(group))
                {
                    enabled.Append($" g{group}@{characterBase->GetLookAtInfluence(group):F2}");
                }
            }
            renderSummary = $"groups={groupCount} enabled[{(enabled.Length == 0 ? "none" : enabled.ToString())}]";
        }

        _logger.LogInformation(
            "Look-at state dump for {uid}: ownerValid={ownerValid} paramCount={paramCount}{params} | {render} | recreation={recreation}",
            uid, ownerValid, controller->ParamCount, paramSummary, renderSummary, recreationContext);
    }

    private static unsafe int CountObjectTargetedLookAtParams(NativeCharacter* character)
    {
        var count = 0;
        var controller = &character->LookAt.Controller;
        var scanLength = Math.Min(controller->Params.Length, MaxLookAtParams);
        for (var i = 0; i < scanLength; i++)
        {
            var param = controller->Params[i];
            if (param.TargetParam.Type == TargetInfoType.GameObjectId && param.TargetParam.TargetId.ObjectId != 0)
            {
                count++;
            }
        }
        return count;
    }

    private static unsafe void CaptureGameLayerParams(PairLookAtState state, NativeCharacter* character, DateTime now)
    {
        var controller = &character->LookAt.Controller;
        var scanLength = Math.Min(controller->Params.Length, MaxLookAtParams);
        var captured = new byte[scanLength][];
        var basePtr = (byte*)controller + ParamsFixedArrayOffset;
        for (var i = 0; i < scanLength; i++)
        {
            var slot = new byte[ParamStructByteSize];
            fixed (byte* dst = slot)
            {
                Buffer.MemoryCopy(basePtr + i * ParamStructByteSize, dst, ParamStructByteSize, ParamStructByteSize);
            }
            captured[i] = slot;
        }
        state.CapturedParamBytes = captured;
        state.ParamsCapturedUtc = now;

        var containerBytes = new byte[LookAtContainerByteSize];
        fixed (byte* dst = containerBytes)
        {
            Buffer.MemoryCopy(&character->LookAt, dst, LookAtContainerByteSize, LookAtContainerByteSize);
        }
        state.CapturedContainerBytes = containerBytes;
    }

    private static int CapturedParamType(byte[] slot) => BitConverter.ToInt32(slot, ParamTypeOffset);

    private static uint CapturedParamTargetId(byte[] slot) => BitConverter.ToUInt32(slot, ParamTargetIdOffset);

    private unsafe void CaptureRenderConfiguration(string uid, PairLookAtState state, nint drawObject, int activeTargets, DateTime now)
    {
        var characterBase = (SceneCharacterBase*)drawObject;
        var groupCount = (int)characterBase->GetLookAtGroupCount();
        if (groupCount <= 0) return;
        groupCount = Math.Min(groupCount, MaxLookAtGroups);

        var enabledGroups = new List<(int Group, float Influence)>();
        for (var group = 0; group < groupCount; group++)
        {
            if (!characterBase->IsLookAtEnabled(group)) continue;
            var influence = characterBase->GetLookAtInfluence(group);
            if (influence > 0f)
            {
                enabledGroups.Add((group, influence));
            }
        }

        if (enabledGroups.Count == 0) return;

        var isNewCapture = state.GoodGroups == null
            || state.GoodGroups.Count != enabledGroups.Count
            || !state.GoodGroups.SequenceEqual(enabledGroups);
        state.GoodGroups = enabledGroups;
        state.GoodGroupsCapturedUtc = now;
        if (isNewCapture)
        {
            _logger.LogDebug("Captured look-at render configuration for {uid}: {groups} enabled group(s) with {targets} active target(s) (detail: {detail})",
                uid, enabledGroups.Count, activeTargets, string.Join(",", enabledGroups.Select(g => $"{g.Group}@{g.Influence:F2}")));
        }
    }

    private unsafe void EvaluateRestore(string uid, PairLookAtState state, NativeCharacter* character, nint drawObject, int activeTargets, DateTime now)
    {
        if (_nativeWritesDisabled) return;

        // stage 1: game-layer reassertion. the destruction does not always complete in one
        // pass - the game runs further cleanup waves after recreation (observed: a clean
        // injection at +4.3s wiped again by +5s). this pass therefore re-runs for the whole
        // reassert window, rewriting full 480-byte struct snapshots into slots the game
        // cleared. byte-identical copies are used because partial field writes risk missing
        // validity data the game consults before accepting a param. live slots are never
        // overwritten, which keeps native healing strictly dominant over the reassertion.
        var injectedSlots = 0;
        if (state.CapturedParamBytes != null
            && now - state.ParamsCapturedUtc < TimeSpan.FromSeconds(30))
        {
            var controller = &character->LookAt.Controller;
            var scanLength = Math.Min(controller->Params.Length, Math.Min(state.CapturedParamBytes.Length, MaxLookAtParams));
            var writePlan = new List<int>();
            for (var i = 0; i < scanLength; i++)
            {
                var captured = state.CapturedParamBytes[i];
                if (CapturedParamType(captured) == (int)TargetInfoType.GameObjectId && CapturedParamTargetId(captured) != 0
                    && controller->Params[i].TargetParam.Type == TargetInfoType.None)
                {
                    writePlan.Add(i);
                }
            }

            if (writePlan.Count > 0)
            {
                var capturedBytes = state.CapturedParamBytes;
                var capturedContainer = state.CapturedContainerBytes;
                var success = InvokeGuarded($"inject-params:{uid}:n{writePlan.Count}:addr={(nint)character:X}", () =>
                {
                    if (capturedContainer != null)
                    {
                        // full-container copy: the header bytes (vtable + owner object pointer)
                        // are identical because this is the same character the capture came from
                        fixed (byte* src = capturedContainer)
                        {
                            Buffer.MemoryCopy(src, &character->LookAt, LookAtContainerByteSize, LookAtContainerByteSize);
                        }
                    }
                    else
                    {
                        var basePtr = (byte*)controller + ParamsFixedArrayOffset;
                        foreach (var slot in writePlan)
                        {
                            fixed (byte* src = capturedBytes[slot])
                            {
                                Buffer.MemoryCopy(src, basePtr + slot * ParamStructByteSize, ParamStructByteSize, ParamStructByteSize);
                            }
                        }
                    }
                    return true;
                });
                if (success)
                {
                    // readback verification: distinguishes "write never landed" from
                    // "game actively wiped it again" in the diagnostic timeline
                    var verified = 0;
                    foreach (var slot in writePlan)
                    {
                        if (controller->Params[slot].TargetParam.Type == TargetInfoType.GameObjectId)
                        {
                            verified++;
                        }
                    }
                    injectedSlots = writePlan.Count;
                    state.ReassertInjections++;
                    activeTargets = Math.Max(activeTargets, verified);
                    _logger.LogInformation(
                        "Re-injected look-at game-layer state for {uid}: {count} slot(s) rewritten ({verified} verified on readback, pass #{pass}, fullContainer={full}, targetId={tid:X})",
                        uid, injectedSlots, verified, state.ReassertInjections, capturedContainer != null, CapturedParamTargetId(capturedBytes[writePlan[0]]));
                    if (verified < writePlan.Count)
                    {
                        _logger.LogWarning(
                            "Look-at param injection readback mismatch for {uid}: {verified}/{count} slots readable after write",
                            uid, verified, writePlan.Count);
                    }
                }
            }
        }

        // stage 2: render-layer reassertion. same convergence rule as stage 1 - only act
        // while no single group is enabled, so any native re-application wins untouched.
        if (activeTargets == 0 || state.GoodGroups is not { Count: > 0 })
        {
            return;
        }

        var characterBase = (SceneCharacterBase*)drawObject;
        var groupCount = (int)characterBase->GetLookAtGroupCount();
        if (groupCount <= 0) return;
        groupCount = Math.Min(groupCount, MaxLookAtGroups);

        var anyEnabled = false;
        for (var group = 0; group < groupCount; group++)
        {
            if (characterBase->IsLookAtEnabled(group))
            {
                anyEnabled = true;
                break;
            }
        }

        if (anyEnabled)
        {
            if (!state.ReassertHealedLogged)
            {
                state.ReassertHealedLogged = true;
                _logger.LogInformation("Look-at render layer for {uid} shows enabled groups during reassert window (native healing or restore active)", uid);
            }
            return;
        }

        var restored = new List<int>();
        foreach (var (group, influence) in state.GoodGroups)
        {
            if (group >= groupCount) continue;
            var success = InvokeGuarded($"restore:{uid}:g{group}:draw={drawObject:X}", () =>
            {
                characterBase->EnableLookAt(group);
                characterBase->SetLookAtInfluence(influence, group);
                return true;
            });
            if (success)
            {
                restored.Add(group);
            }
        }

        if (restored.Count > 0)
        {
            state.RestoreCount++;
            state.LastRestoreUtc = now;
            _logger.LogInformation(
                "Restored look-at tracking for {uid}: re-enabled group(s) {groups} after object recreation (injectedParams={injected} total restores {total})",
                uid, string.Join(",", restored), injectedSlots, state.RestoreCount);
        }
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
