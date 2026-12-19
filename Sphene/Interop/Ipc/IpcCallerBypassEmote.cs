using Dalamud.Plugin;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Ipc;
using Microsoft.Extensions.Logging;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration;
using System.Reflection;

namespace Sphene.Interop.Ipc;

public sealed class IpcCallerBypassEmote : IIpcCaller
{
    private const int RequiredApiMajorVersion = 3;
    private const int RequiredApiMinorVersion = 0;
    private const int LocalPlayerEventApiMajorVersion = 4;
    private const int LocalPlayerEventApiMinorVersion = 1;
    private static readonly TimeSpan ImmediateDuplicateSuppressWindow = TimeSpan.FromMilliseconds(800);

    private readonly ILogger<IpcCallerBypassEmote> _logger;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly SpheneMediator _mediator;
    private readonly SpheneConfigService _configService;

    private readonly ICallGateSubscriber<(int, int)> _apiVersion;
    private readonly ICallGateSubscriber<bool> _isReady;
    private readonly ICallGateSubscriber<nint, string> _getStateForCharacter;
    private readonly ICallGateSubscriber<nint, string> _getStateForCharacterV1;
    private readonly ICallGateSubscriber<string, bool, object> _setStateV1;
    private readonly ICallGateSubscriber<nint, string, object> _setStateForCharacter;
    private readonly ICallGateSubscriber<nint, string, object> _setStateForCharacterV1;
    private readonly ICallGateSubscriber<nint, object> _clearStateForCharacter;
    private readonly ICallGateSubscriber<nint, object> _clearStateForCharacterV1;
    private readonly ICallGateSubscriber<string, object> _onStateChangeLegacy;
    private readonly ICallGateSubscriber<string, string?, bool, object> _onStateChange;
    private readonly ICallGateSubscriber<string, string?, bool, object> _onStateChangeV1;
    private readonly ICallGateSubscriber<string, object> _onStateChangeImmediateLegacy;
    private readonly ICallGateSubscriber<string, string?, bool, object> _onStateChangeImmediate;
    private readonly ICallGateSubscriber<string, string?, bool, object> _onStateChangeImmediateV1;
    private readonly ICallGateSubscriber<string, string?, object> _onLocalPlayerStateChangeV1;
    private readonly ICallGateSubscriber<string, string?, object> _onLocalPlayerStateChangeImmediateV1;
    private readonly ICallGateSubscriber<object> _onReady;
    private readonly ICallGateSubscriber<object> _onDispose;
    private readonly BypassEmoteIpcState _state = new();
    private string _lastApiDiagnostics = string.Empty;
    private string _lastImmediateData = string.Empty;
    private DateTime _lastImmediateTime = DateTime.MinValue;
    private bool _preferLocalPlayerStateEvents;
    private bool _bypassEmoteHadSignal;
    private bool _modePromptShown;

    public IpcCallerBypassEmote(
        ILogger<IpcCallerBypassEmote> logger,
        IDalamudPluginInterface pi,
        DalamudUtilService dalamudUtil,
        SpheneMediator mediator,
        SpheneConfigService configService)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _mediator = mediator;
        _configService = configService;

        _apiVersion = pi.GetIpcSubscriber<(int, int)>("BypassEmote.ApiVersion");
        _isReady = pi.GetIpcSubscriber<bool>("BypassEmote.IsReady");
        _getStateForCharacter = pi.GetIpcSubscriber<nint, string>("BypassEmote.GetStateForCharacter");
        _getStateForCharacterV1 = pi.GetIpcSubscriber<nint, string>("BypassEmote.GetStateForCharacterV1");
        _setStateV1 = pi.GetIpcSubscriber<string, bool, object>("BypassEmote.SetStateV1");
        _setStateForCharacter = pi.GetIpcSubscriber<nint, string, object>("BypassEmote.SetStateForCharacter");
        _setStateForCharacterV1 = pi.GetIpcSubscriber<nint, string, object>("BypassEmote.SetStateForCharacterV1");
        _clearStateForCharacter = pi.GetIpcSubscriber<nint, object>("BypassEmote.ClearStateForCharacter");
        _clearStateForCharacterV1 = pi.GetIpcSubscriber<nint, object>("BypassEmote.ClearStateForCharacterV1");
        _onStateChangeLegacy = pi.GetIpcSubscriber<string, object>("BypassEmote.OnStateChange");
        _onStateChange = pi.GetIpcSubscriber<string, string?, bool, object>("BypassEmote.OnStateChange");
        _onStateChangeV1 = pi.GetIpcSubscriber<string, string?, bool, object>("BypassEmote.OnStateChangeV1");
        _onStateChangeImmediateLegacy = pi.GetIpcSubscriber<string, object>("BypassEmote.OnStateChangeImmediate");
        _onStateChangeImmediate = pi.GetIpcSubscriber<string, string?, bool, object>("BypassEmote.OnStateChangeImmediate");
        _onStateChangeImmediateV1 = pi.GetIpcSubscriber<string, string?, bool, object>("BypassEmote.OnStateChangeImmediateV1");
        _onLocalPlayerStateChangeV1 = pi.GetIpcSubscriber<string, string?, object>("BypassEmote.OnLocalPlayerStateChangeV1");
        _onLocalPlayerStateChangeImmediateV1 = pi.GetIpcSubscriber<string, string?, object>("BypassEmote.OnLocalPlayerStateChangeImmediateV1");
        _onReady = pi.GetIpcSubscriber<object>("BypassEmote.OnReady");
        _onDispose = pi.GetIpcSubscriber<object>("BypassEmote.OnDispose");

        TrySubscribe(() => _onStateChangeLegacy.Subscribe(OnStateChangeLegacy), "BypassEmote.OnStateChange (legacy)");
        TrySubscribe(() => _onStateChange.Subscribe(OnStateChange), "BypassEmote.OnStateChange");
        TrySubscribe(() => _onStateChangeV1.Subscribe(OnStateChangeV1), "BypassEmote.OnStateChangeV1");
        TrySubscribe(() => _onStateChangeImmediateLegacy.Subscribe(OnStateChangeImmediateLegacy), "BypassEmote.OnStateChangeImmediate (legacy)");
        TrySubscribe(() => _onStateChangeImmediate.Subscribe(OnStateChangeImmediate), "BypassEmote.OnStateChangeImmediate");
        TrySubscribe(() => _onStateChangeImmediateV1.Subscribe(OnStateChangeImmediateV1), "BypassEmote.OnStateChangeImmediateV1");
        TrySubscribe(() => _onLocalPlayerStateChangeV1.Subscribe(OnLocalPlayerStateChangeV1), "BypassEmote.OnLocalPlayerStateChangeV1");
        TrySubscribe(() => _onLocalPlayerStateChangeImmediateV1.Subscribe(OnLocalPlayerStateChangeImmediateV1), "BypassEmote.OnLocalPlayerStateChangeImmediateV1");
        TrySubscribe(() => _onReady.Subscribe(OnReady), "BypassEmote.OnReady");
        TrySubscribe(() => _onDispose.Subscribe(OnDispose), "BypassEmote.OnDispose");

        CheckAPI();
    }

    public bool APIAvailable => _state.ApiAvailable;
    public string? ApiVersionDetail { get; private set; }
    public bool PluginDetected => _state.PluginDetected;

    public void CheckAPI()
    {
        var versionSignal = false;
        var versionCompatible = false;
        var versionText = "n/a";
        var readySignal = false;
        var isReady = false;
        var isReadyText = "n/a";
        _preferLocalPlayerStateEvents = false;

        if (_apiVersion.HasFunction)
        {
            try
            {
                var version = _apiVersion.InvokeFunc();
                versionSignal = true;
                versionText = $"{version.Item1}.{version.Item2}";
                ApiVersionDetail = versionText;
                versionCompatible = version.Item1 > RequiredApiMajorVersion
                                    || (version.Item1 == RequiredApiMajorVersion && version.Item2 >= RequiredApiMinorVersion);
                _preferLocalPlayerStateEvents = version.Item1 > LocalPlayerEventApiMajorVersion
                                                || (version.Item1 == LocalPlayerEventApiMajorVersion && version.Item2 >= LocalPlayerEventApiMinorVersion);
            }
            catch (Exception ex) when (IsExpectedUnavailableIpcError(ex))
            {
                versionCompatible = false;
            }
            catch (Exception ex)
            {
                versionSignal = true;
                _logger.LogDebug(ex, "BypassEmote.ApiVersion IPC gate is not available");
            }
        }

        if (_isReady.HasFunction)
        {
            try
            {
                isReady = _isReady.InvokeFunc();
                readySignal = true;
                isReadyText = isReady.ToString();
            }
            catch (Exception ex) when (IsExpectedUnavailableIpcError(ex))
            {
                isReady = false;
            }
            catch (Exception ex)
            {
                readySignal = true;
                _logger.LogDebug(ex, "BypassEmote.IsReady IPC gate is not available");
            }
        }

        if (!versionSignal)
        {
            ApiVersionDetail = null;
        }

        var becameAvailable = _state.UpdateApiState(versionSignal, versionCompatible, readySignal, isReady);
        var shouldLogState = PluginDetected || _bypassEmoteHadSignal;
        if (PluginDetected)
        {
            _bypassEmoteHadSignal = true;
        }

        var diagnostics = $"apiAvailable={APIAvailable};hasSignal={PluginDetected};version={versionText};ready={isReadyText}";
        if (!string.Equals(_lastApiDiagnostics, diagnostics, StringComparison.Ordinal))
        {
            _lastApiDiagnostics = diagnostics;
            if (shouldLogState)
            {
                _logger.LogDebug("BypassEmote API state changed: {state}", diagnostics);
            }
        }

        if (becameAvailable)
        {
            EvaluateBypassMode();
        }
    }

    /// <summary>Last bypass mode observed through reflection on BypassEmote's
    /// generated configuration - <c>null</c> until the plugin's mode could be
    /// read, also cleared when it unloads. 0 = DirectPlay, 1 = EmoteSwap.</summary>
    public int? ObservedBypassMode { get; private set; }

    /// <summary>Stores the preferred bypass mode (0 = DirectPlay, 1 = EmoteSwap)
    /// and applies it to the live plugin when reachable - the path the Sphene
    /// settings surface and the mode prompt share so a choice made inside
    /// Sphene never counts as an external change.</summary>
    public void SetPreferredMode(int mode)
    {
        _configService.Current.BypassEmoteModePreference = mode;
        _configService.Save();
        ApplyBypassMode(mode);
    }

    /// <summary>Invokes BypassEmote's own <c>ModeSwitcher.Apply</c> for the given
    /// mode - the same code path its settings UI uses, including the clean
    /// teardown (swap-mod deselect, loop stop, redraw) and config persistence.
    /// Reflection because the IPC surface (v4.x) exposes state gates only, no
    /// configuration gate; every step is presence-checked so a renamed or
    /// removed upstream API just logs and skips.</summary>
    public void ApplyBypassMode(int mode)
    {
        try
        {
            var modeSwitcher = FindBypassType("BypassEmote.EmoteSwap.ModeSwitcher");
            var apply = modeSwitcher?.GetMethod("Apply", BindingFlags.Public | BindingFlags.Static);
            var modeType = apply?.GetParameters() is { Length: 1 } parameters
                ? parameters[0].ParameterType
                : null;
            if (apply == null || modeType == null || !modeType.IsEnum)
            {
                _logger.LogDebug("BypassEmote mode switcher not found - leaving the configured mode untouched");
                return;
            }
            apply.Invoke(null, new object?[] { Enum.ToObject(modeType, mode) });
            ObservedBypassMode = mode;
            _logger.LogInformation("BypassEmote bypass mode requested: {mode}", mode == 0 ? "DirectPlay" : "EmoteSwap");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not apply the preferred BypassEmote mode");
        }
    }

    /// <summary>Reads the live bypass mode back from BypassEmote's generated
    /// static <c>Configuration</c> class (<c>SelfBypassMode</c> is a
    /// NoireSetting whose <c>Value</c> property holds the enum). Returns null
    /// when any link of the chain is missing.</summary>
    private int? ReadBypassMode()
    {
        try
        {
            var configuration = FindBypassType("BypassEmote.Configuration");
            var member = (MemberInfo?)configuration?.GetProperty("SelfBypassMode",
                             BindingFlags.Public | BindingFlags.Static)
                         ?? configuration?.GetField("SelfBypassMode",
                             BindingFlags.Public | BindingFlags.Static);
            var setting = member switch
            {
                PropertyInfo property => property.GetValue(null),
                FieldInfo field => field.GetValue(null),
                _ => null
            };
            var value = setting?.GetType().GetProperty("Value")?.GetValue(setting);
            return value == null ? null : Convert.ToInt32(value);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the live BypassEmote mode");
            return null;
        }
    }

    /// <summary>Compares the live bypass mode against the configured Sphene
    /// preference once the API comes up. A divergence means the user changed
    /// the mode outside Sphene - surfaces the explanatory prompt once per
    /// session instead of silently fighting the user's other choice.</summary>
    private void EvaluateBypassMode()
    {
        var actual = ReadBypassMode();
        ObservedBypassMode = actual;
        if (actual is not { } actualMode
            || actualMode == _configService.Current.BypassEmoteModePreference
            || _modePromptShown)
        {
            return;
        }
        _modePromptShown = true;
        _mediator.Publish(new BypassEmoteModePromptMessage(actualMode));
    }

    private static Type? FindBypassType(string fullName)
        => AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => string.Equals(a.GetName().Name, "BypassEmote", StringComparison.Ordinal))
            ?.GetType(fullName);

    public async Task<string> GetStateForCharacterAsync(nint characterAddress)
    {
        if (characterAddress == nint.Zero) return string.Empty;

        var cachedPayload = _state.GetCachedPayload();
        if (!string.IsNullOrEmpty(cachedPayload))
        {
            return cachedPayload;
        }

        if (!APIAvailable) return string.Empty;

        try
        {
            return await _dalamudUtil.RunOnFrameworkThread(() => TryGetState(characterAddress)).ConfigureAwait(false);
        }
        catch (IpcNotReadyError ex)
        {
            _logger.LogDebug(ex, "BypassEmote.GetState IPC gate is not available");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Invalid operation obtaining BypassEmote data");
            _mediator.Publish(new DebugLogEventMessage(LogLevel.Warning, "IPC", "BypassEmote GetState failed", Details: ex.ToString()));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not obtain BypassEmote data");
            _mediator.Publish(new DebugLogEventMessage(LogLevel.Warning, "IPC", "BypassEmote GetState failed", Details: ex.ToString()));
        }

        return string.Empty;
    }

    public async Task SetStateForCharacterAsync(nint characterAddress, string data)
    {
        if (characterAddress == nint.Zero || !APIAvailable) return;

        try
        {
            _logger.LogDebug("Applying BypassEmote state: addr={address}, len={length}, apiAvailable={apiAvailable}",
                characterAddress, data.Length, APIAvailable);
            await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                if (string.IsNullOrEmpty(data))
                {
                    TryInvokeClear(characterAddress);
                }
                else
                {
                    TryInvokeSet(characterAddress, data);
                }
            }).ConfigureAwait(false);
        }
        catch (IpcNotReadyError ex)
        {
            _logger.LogDebug(ex, "BypassEmote.SetState IPC gate is not available");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Invalid operation applying BypassEmote data");
            _mediator.Publish(new DebugLogEventMessage(LogLevel.Warning, "IPC", "BypassEmote SetState failed", Details: ex.ToString()));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not apply BypassEmote data");
            _mediator.Publish(new DebugLogEventMessage(LogLevel.Warning, "IPC", "BypassEmote SetState failed", Details: ex.ToString()));
        }
    }

    private string TryGetState(nint characterAddress)
    {
        var useV1 = _getStateForCharacterV1.HasFunction;
        var gate = useV1 ? _getStateForCharacterV1 : _getStateForCharacter;
        return TryInvokeStateGate(gate, characterAddress, useV1 ? "GetStateForCharacterV1" : "GetStateForCharacter");
    }

    private string TryInvokeStateGate(ICallGateSubscriber<nint, string> gate, nint characterAddress, string gateName)
    {
        if (!gate.HasFunction) return string.Empty;

        try
        {
            return gate.InvokeFunc(characterAddress);
        }
        catch (Exception ex)
        {
            if (!IsExpectedUnavailableIpcError(ex))
            {
                _logger.LogDebug(ex, "BypassEmote.{gate} failed", gateName);
            }

            return string.Empty;
        }
    }

    private void TryInvokeSet(nint characterAddress, string data)
    {
        if (BypassEmoteIpcState.IsIpcDataPayload(data))
        {
            TryInvokeSetPayload(data);
            return;
        }

        var useV1 = _setStateForCharacterV1.HasAction;
        var gate = useV1 ? _setStateForCharacterV1 : _setStateForCharacter;
        TryInvokeCharacterStateGate(gate, characterAddress, data, useV1 ? "SetStateForCharacterV1" : "SetStateForCharacter");
    }

    private void TryInvokeSetPayload(string data)
    {
        if (!_setStateV1.HasAction) return;

        try
        {
            _setStateV1.InvokeAction(data, true);
        }
        catch (Exception ex)
        {
            if (!IsExpectedUnavailableIpcError(ex))
            {
                _logger.LogDebug(ex, "BypassEmote.SetStateV1 failed while applying IpcData payload");
            }
        }
    }

    private void TryInvokeCharacterStateGate(ICallGateSubscriber<nint, string, object> gate, nint characterAddress, string data, string gateName)
    {
        if (!gate.HasAction) return;

        try
        {
            gate.InvokeAction(characterAddress, data);
        }
        catch (Exception ex)
        {
            if (!IsExpectedUnavailableIpcError(ex))
            {
                _logger.LogDebug(ex, "BypassEmote.{gate} failed", gateName);
            }
        }
    }

    private void TryInvokeClear(nint characterAddress)
    {
        var useV1 = _clearStateForCharacterV1.HasAction;
        var gate = useV1 ? _clearStateForCharacterV1 : _clearStateForCharacter;
        TryInvokeClearGate(gate, characterAddress, useV1 ? "ClearStateForCharacterV1" : "ClearStateForCharacter");
    }

    private void TryInvokeClearGate(ICallGateSubscriber<nint, object> gate, nint characterAddress, string gateName)
    {
        if (!gate.HasAction) return;

        try
        {
            gate.InvokeAction(characterAddress);
        }
        catch (Exception ex)
        {
            if (!IsExpectedUnavailableIpcError(ex))
            {
                _logger.LogDebug(ex, "BypassEmote.{gate} failed", gateName);
            }
        }
    }

    private static bool IsExpectedUnavailableIpcError(Exception ex)
        => ex is IpcNotReadyError or ObjectDisposedException
           || ex.InnerException is ObjectDisposedException;

    private void OnStateChangeLegacy(string data)
    {
        HandleStateChange(data, null, false, false);
    }

    private void OnStateChange(string liveData, string? cacheData, bool isLocalPlayer)
    {
        HandleStateChange(liveData, cacheData, isLocalPlayer, false);
    }

    private void OnStateChangeV1(string liveData, string? cacheData, bool isLocalPlayer)
    {
        HandleStateChange(liveData, cacheData, isLocalPlayer, false);
    }

    private void OnStateChangeImmediateLegacy(string data)
    {
        HandleImmediateStateChange(data, null, false, false);
    }

    private void OnStateChangeImmediate(string liveData, string? cacheData, bool isLocalPlayer)
    {
        HandleImmediateStateChange(liveData, cacheData, isLocalPlayer, false);
    }

    private void OnStateChangeImmediateV1(string liveData, string? cacheData, bool isLocalPlayer)
    {
        HandleImmediateStateChange(liveData, cacheData, isLocalPlayer, false);
    }

    private void OnLocalPlayerStateChangeV1(string liveData, string? cacheData)
    {
        HandleStateChange(liveData, cacheData, true, true);
    }

    private void OnLocalPlayerStateChangeImmediateV1(string liveData, string? cacheData)
    {
        HandleImmediateStateChange(liveData, cacheData, true, true);
    }

    private void HandleStateChange(string liveData, string? cacheData, bool isLocalPlayer, bool isLocalPlayerOnlyEvent)
    {
        if (_preferLocalPlayerStateEvents && isLocalPlayer && !isLocalPlayerOnlyEvent)
        {
            return;
        }

        CacheIpcPayload(liveData, cacheData);

        if (string.Equals(liveData, _lastImmediateData, StringComparison.Ordinal)
            && DateTime.UtcNow - _lastImmediateTime <= ImmediateDuplicateSuppressWindow)
        {
            return;
        }

        PublishState(liveData);
    }

    private void HandleImmediateStateChange(string liveData, string? cacheData, bool isLocalPlayer, bool isLocalPlayerOnlyEvent)
    {
        if (_preferLocalPlayerStateEvents && isLocalPlayer && !isLocalPlayerOnlyEvent)
        {
            return;
        }

        CacheIpcPayload(liveData, cacheData);
        _lastImmediateData = liveData;
        _lastImmediateTime = DateTime.UtcNow;
        PublishState(liveData);
    }

    private void PublishState(string data)
    {
        _mediator.Publish(new BypassEmoteMessage($"{data}|{DateTime.UtcNow.Ticks}"));
    }

    private void OnReady()
    {
        CheckAPI();
        _mediator.Publish(new BypassEmoteReadyMessage());
        _ = PublishCurrentStateAsync();
    }

    private void OnDispose()
    {
        ObservedBypassMode = null;
        _state.MarkDisposed();
        _preferLocalPlayerStateEvents = false;
        _lastImmediateData = string.Empty;
        _lastImmediateTime = DateTime.MinValue;
        _mediator.Publish(new BypassEmoteMessage(string.Empty));
    }

    private async Task PublishCurrentStateAsync()
    {
        var playerAddress = await _dalamudUtil.GetPlayerPointerAsync().ConfigureAwait(false);
        var state = await GetStateForCharacterAsync(playerAddress).ConfigureAwait(false);
        if (BypassEmoteIpcState.IsIpcDataPayload(state))
        {
            PublishState(state);
        }
    }

    private void CacheIpcPayload(string liveData, string? cacheData)
    {
        _state.CachePayload(liveData, cacheData);
    }

    private void TrySubscribe(Action subscribeAction, string gateName)
    {
        try
        {
            subscribeAction.Invoke();
        }
        catch (Exception ex)
        {
            if (!IsExpectedUnavailableIpcError(ex))
            {
                if (ex is InvalidOperationException)
                {
                    _logger.LogDebug(ex, "BypassEmote IPC gate invalid operation during subscribe: {gate}", gateName);
                }
                else
                {
                    _logger.LogDebug(ex, "BypassEmote IPC gate unavailable during subscribe: {gate}", gateName);
                }
            }
        }
    }

    private void TryUnsubscribe(Action unsubscribeAction, string gateName)
    {
        try
        {
            unsubscribeAction.Invoke();
        }
        catch (Exception ex)
        {
            if (!IsExpectedUnavailableIpcError(ex))
            {
                if (ex is InvalidOperationException)
                {
                    _logger.LogDebug(ex, "BypassEmote IPC gate invalid operation during unsubscribe: {gate}", gateName);
                }
                else
                {
                    _logger.LogDebug(ex, "BypassEmote IPC gate unavailable during unsubscribe: {gate}", gateName);
                }
            }
        }
    }

    public void Dispose()
    {
        TryUnsubscribe(() => _onStateChangeLegacy.Unsubscribe(OnStateChangeLegacy), "BypassEmote.OnStateChange (legacy)");
        TryUnsubscribe(() => _onStateChange.Unsubscribe(OnStateChange), "BypassEmote.OnStateChange");
        TryUnsubscribe(() => _onStateChangeV1.Unsubscribe(OnStateChangeV1), "BypassEmote.OnStateChangeV1");
        TryUnsubscribe(() => _onStateChangeImmediateLegacy.Unsubscribe(OnStateChangeImmediateLegacy), "BypassEmote.OnStateChangeImmediate (legacy)");
        TryUnsubscribe(() => _onStateChangeImmediate.Unsubscribe(OnStateChangeImmediate), "BypassEmote.OnStateChangeImmediate");
        TryUnsubscribe(() => _onStateChangeImmediateV1.Unsubscribe(OnStateChangeImmediateV1), "BypassEmote.OnStateChangeImmediateV1");
        TryUnsubscribe(() => _onLocalPlayerStateChangeV1.Unsubscribe(OnLocalPlayerStateChangeV1), "BypassEmote.OnLocalPlayerStateChangeV1");
        TryUnsubscribe(() => _onLocalPlayerStateChangeImmediateV1.Unsubscribe(OnLocalPlayerStateChangeImmediateV1), "BypassEmote.OnLocalPlayerStateChangeImmediateV1");
        TryUnsubscribe(() => _onReady.Unsubscribe(OnReady), "BypassEmote.OnReady");
        TryUnsubscribe(() => _onDispose.Unsubscribe(OnDispose), "BypassEmote.OnDispose");
    }
}
