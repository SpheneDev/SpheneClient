using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Microsoft.Extensions.Logging;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration;
using Sphene.UI.Design;
using System.Numerics;

namespace Sphene.UI.Syncshell;

public class AreaBoundSyncshellConsentUI : WindowMediatorSubscriberBase
{
    private readonly AreaBoundSyncshellService _areaBoundService;
    private readonly SpheneConfigService _configService;
    private AreaBoundSyncshellConsentRequestMessage? _currentRequest;
    private AreaBoundSyncshellConsentContentState? _contentState;
    private DateTime _openedAt;

    public AreaBoundSyncshellConsentUI(ILogger<AreaBoundSyncshellConsentUI> logger,
        SpheneMediator mediator,
        PerformanceCollectorService performanceCollectorService,
        AreaBoundSyncshellService areaBoundService,
        SpheneConfigService configService)
        : base(logger, mediator, "Area-Bound Syncshell Consent###AreaBoundSyncshellConsent", performanceCollectorService)
    {
        _areaBoundService = areaBoundService;
        _configService = configService;

        Size = new Vector2(AreaBoundSyncshellConsentContent.WindowWidth,
            AreaBoundSyncshellConsentContent.WindowHeight);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = Size.Value,
            MaximumSize = Size.Value,
        };
        Flags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize;

        Mediator.Subscribe<AreaBoundSyncshellConsentRequestMessage>(this, OnConsentRequest);
        Mediator.Subscribe<AreaBoundLocationChangedMessage>(this, OnLocationChanged);
        Mediator.Subscribe<SessionContentWipedMessage>(this, _ =>
        {
            _currentRequest = null;
            _contentState = null;
            IsOpen = false;
        });
    }

    private void OnConsentRequest(AreaBoundSyncshellConsentRequestMessage message)
    {
        _currentRequest = message;
        var isPublicCity = IsPublicCitySyncshell(message.Syncshell.Group.GID);
        _contentState = new AreaBoundSyncshellConsentContentState
        {
            Syncshell = message.Syncshell,
            RequiresRulesAcceptance = message.RequiresRulesAcceptance,
            IsPublicCitySyncshell = isPublicCity,
            IsFirstCityRun = isPublicCity && !_configService.Current.HasSeenCitySyncshellExplanation,
            RulesAccepted = false,
            AutoShowConsent = _configService.Current.AutoShowAreaBoundSyncshellConsent,
            EnableCityJoinRequests = _configService.Current.EnableCitySyncshellJoinRequests,
        };
        _openedAt = DateTime.UtcNow;
        IsOpen = true;
        _logger.LogDebug("Received consent request for syncshell: {syncshellId}", message.Syncshell.Group.GID);
    }

    protected override void DrawInternal()
    {
        if (_currentRequest == null || _contentState == null) return;

        AreaBoundSyncshellConsentContent.Draw(_contentState);
        if (_contentState.SettingsChanged)
        {
            _configService.Current.AutoShowAreaBoundSyncshellConsent = _contentState.AutoShowConsent;
            _configService.Current.EnableCitySyncshellJoinRequests = _contentState.EnableCityJoinRequests;
            _configService.Save();
        }

        if (_contentState.AcceptClicked)
        {
            _ = Task.Run(async () =>
            {
                try { await HandleAccept().ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogError(ex, "Background error during area-bound consent accept"); }
            });
        }
        else if (_contentState.DeclineClicked)
        {
            MarkCityExplanationSeen();
            _logger.LogDebug("User declined consent for syncshell: {syncshellId}", _currentRequest.Syncshell.Group.GID);
            Close();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Mediator.UnsubscribeAll(this);
        }
        base.Dispose(disposing);
    }

    private async Task HandleAccept()
    {
        if (_currentRequest?.Syncshell?.Group == null || _contentState == null)
        {
            if (_contentState != null) _contentState.ErrorMessage = "No pending request";
            return;
        }

        _logger.LogDebug("User accepted consent for syncshell: {syncshellId}", _currentRequest.Syncshell.Group.GID);
        try
        {
            var rulesVersion = _currentRequest.Syncshell.Settings?.RulesVersion ?? 0;
            await _areaBoundService.JoinAreaBoundSyncshell(_currentRequest.Syncshell.Group.GID, _contentState.RulesAccepted, rulesVersion).ConfigureAwait(false);
            MarkCityExplanationSeen();
            Close();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error joining area-bound syncshell");
            _contentState.ErrorMessage = "Failed to join syncshell. Please try again.";
        }
    }

    private void MarkCityExplanationSeen()
    {
        if (_contentState is not { IsFirstCityRun: true }) return;
        _configService.Current.HasSeenCitySyncshellExplanation = true;
        _configService.Save();
    }

    private void Close()
    {
        _currentRequest = null;
        _contentState = null;
        IsOpen = false;
    }

    private static bool IsPublicCitySyncshell(string gid)
        => gid.StartsWith("PUB", StringComparison.Ordinal);

    private void OnLocationChanged(AreaBoundLocationChangedMessage message)
    {
        if (!IsOpen) return;

        var timeSinceOpened = DateTime.UtcNow - _openedAt;
        if (timeSinceOpened.TotalSeconds >= 1)
        {
            _logger.LogDebug("Location changed while consent UI was open, closing popup (open for {seconds}s)", timeSinceOpened.TotalSeconds);
            Close();
        }
    }
}
