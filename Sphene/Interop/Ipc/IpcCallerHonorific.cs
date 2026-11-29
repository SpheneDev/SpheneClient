using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Sphene.Services;
using Sphene.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Text;

namespace Sphene.Interop.Ipc;

public sealed class IpcCallerHonorific : IIpcCaller
{
    private readonly ICallGateSubscriber<(uint major, uint minor)> _honorificApiVersion;
    private readonly ICallGateSubscriber<int, object> _honorificClearCharacterTitle;
    private readonly ICallGateSubscriber<object> _honorificDisposing;
    private readonly ICallGateSubscriber<string> _honorificGetLocalCharacterTitle;
    private readonly ICallGateSubscriber<string, object> _honorificLocalCharacterTitleChanged;
    private readonly ICallGateSubscriber<object> _honorificReady;
    private readonly ICallGateSubscriber<int, string, object> _honorificSetCharacterTitle;
    private readonly ILogger<IpcCallerHonorific> _logger;
    private readonly SpheneMediator _spheneMediator;
    private readonly DalamudUtilService _dalamudUtil;

    public IpcCallerHonorific(ILogger<IpcCallerHonorific> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil,
        SpheneMediator spheneMediator)
    {
        _logger = logger;
        _spheneMediator = spheneMediator;
        _dalamudUtil = dalamudUtil;
        _honorificApiVersion = pi.GetIpcSubscriber<(uint, uint)>("Honorific.ApiVersion");
        _honorificGetLocalCharacterTitle = pi.GetIpcSubscriber<string>("Honorific.GetLocalCharacterTitle");
        _honorificClearCharacterTitle = pi.GetIpcSubscriber<int, object>("Honorific.ClearCharacterTitle");
        _honorificSetCharacterTitle = pi.GetIpcSubscriber<int, string, object>("Honorific.SetCharacterTitle");
        _honorificLocalCharacterTitleChanged = pi.GetIpcSubscriber<string, object>("Honorific.LocalCharacterTitleChanged");
        _honorificDisposing = pi.GetIpcSubscriber<object>("Honorific.Disposing");
        _honorificReady = pi.GetIpcSubscriber<object>("Honorific.Ready");

        _honorificLocalCharacterTitleChanged.Subscribe(OnHonorificLocalCharacterTitleChanged);
        _honorificDisposing.Subscribe(OnHonorificDisposing);
        _honorificReady.Subscribe(OnHonorificReady);

        CheckAPI();
    }

    public bool APIAvailable { get; private set; } = false;
    public string? ApiVersionDetail { get; private set; }

    private volatile string _lastLocalTitleJson = string.Empty;

    /// <summary>The most recent TitleData JSON Honorific reported for the local
    /// character, or empty when Honorific has none or never reported one.</summary>
    public string LastLocalTitleJson => _lastLocalTitleJson;

    /// <summary>Fetches the local character's TitleData JSON from Honorific and
    /// caches it in <see cref="LastLocalTitleJson"/>.</summary>
    public async Task<string> GetLocalTitleJsonAsync()
    {
        var result = await TryGetTitleAsync().ConfigureAwait(false);
        if (result.Success)
        {
            _lastLocalTitleJson = result.Title;
            return result.Title;
        }
        return string.Empty;
    }

    public void CheckAPI()
    {
        try
        {
            var version = _honorificApiVersion.InvokeFunc();
            ApiVersionDetail = $"{version.Item1}.{version.Item2}";
            APIAvailable = version is { Item1: 3, Item2: >= 1 };
        }
        catch
        {
            APIAvailable = false;
        }
    }

    public void Dispose()
    {
        _honorificLocalCharacterTitleChanged.Unsubscribe(OnHonorificLocalCharacterTitleChanged);
        _honorificDisposing.Unsubscribe(OnHonorificDisposing);
        _honorificReady.Unsubscribe(OnHonorificReady);
    }

    public async Task ClearTitleAsync(nint character)
    {
        if (!APIAvailable) return;
        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            var gameObj = _dalamudUtil.CreateGameObject(character);
            if (gameObj is IPlayerCharacter c)
            {
                _logger.LogTrace("Honorific removing for {addr}", c.Address.ToString("X"));
                _honorificClearCharacterTitle!.InvokeAction(c.ObjectIndex);
            }
        }).ConfigureAwait(false);
    }

    public async Task<string> GetTitle()
    {
        var result = await TryGetTitleAsync().ConfigureAwait(false);
        if (!result.Success) return string.Empty;
        return string.IsNullOrEmpty(result.Title) ? string.Empty : Convert.ToBase64String(Encoding.UTF8.GetBytes(result.Title));
    }

    public async Task SetTitleAsync(IntPtr character, string honorificDataB64)
    {
        if (!APIAvailable) return;
        _logger.LogTrace("Applying Honorific data to {chara}", character.ToString("X"));
        try
        {
            await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                var gameObj = _dalamudUtil.CreateGameObject(character);
                if (gameObj is IPlayerCharacter pc)
                {
                    string honorificData = string.IsNullOrEmpty(honorificDataB64) ? string.Empty : Encoding.UTF8.GetString(Convert.FromBase64String(honorificDataB64));
                    if (string.IsNullOrEmpty(honorificData))
                    {
                        _honorificClearCharacterTitle!.InvokeAction(pc.ObjectIndex);
                    }
                    else
                    {
                        _honorificSetCharacterTitle!.InvokeAction(pc.ObjectIndex, honorificData);
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            _logger.LogWarning(e, "Invalid operation applying Honorific data");
            _spheneMediator.Publish(new DebugLogEventMessage(LogLevel.Warning, "IPC", "Honorific apply failed", Details: e.ToString()));
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not apply Honorific data");
            _spheneMediator.Publish(new DebugLogEventMessage(LogLevel.Warning, "IPC", "Honorific apply failed", Details: e.ToString()));
        }
    }

    private void OnHonorificDisposing()
    {
        _lastLocalTitleJson = string.Empty;
        _spheneMediator.Publish(new HonorificMessage(string.Empty));
    }

    private void OnHonorificLocalCharacterTitleChanged(string titleJson)
    {
        _lastLocalTitleJson = titleJson ?? string.Empty;
        string titleData = string.IsNullOrEmpty(titleJson) ? string.Empty : Convert.ToBase64String(Encoding.UTF8.GetBytes(titleJson));
        _spheneMediator.Publish(new HonorificMessage(titleData));
    }

    private void OnHonorificReady()
    {
        CheckAPI();
        _spheneMediator.Publish(new HonorificReadyMessage());
        _ = PublishCurrentTitleAsync();
    }

    private async Task PublishCurrentTitleAsync()
    {
        var result = await TryGetTitleAsync().ConfigureAwait(false);
        if (!result.Success) return;
        _lastLocalTitleJson = result.Title;
        string titleData = string.IsNullOrEmpty(result.Title) ? string.Empty : Convert.ToBase64String(Encoding.UTF8.GetBytes(result.Title));
        _spheneMediator.Publish(new HonorificMessage(titleData));
    }

    private async Task<(bool Success, string Title)> TryGetTitleAsync()
    {
        if (!APIAvailable)
        {
            CheckAPI();
            if (!APIAvailable) return (false, string.Empty);
        }

        try
        {
            string title = await _dalamudUtil.RunOnFrameworkThread(() => _honorificGetLocalCharacterTitle.InvokeFunc()).ConfigureAwait(false);
            return (true, title ?? string.Empty);
        }
        catch (InvalidOperationException e)
        {
            _logger.LogWarning(e, "Invalid operation fetching Honorific title");
            _spheneMediator.Publish(new DebugLogEventMessage(LogLevel.Warning, "IPC", "Honorific get title failed", Details: e.ToString()));
            return (false, string.Empty);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to fetch Honorific title");
            _spheneMediator.Publish(new DebugLogEventMessage(LogLevel.Warning, "IPC", "Honorific get title failed", Details: e.ToString()));
            return (false, string.Empty);
        }
    }
}
