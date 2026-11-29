using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration;
using Microsoft.Extensions.Logging;

namespace Sphene.Services.Appearance;

internal sealed class CharacterInspectorService : DisposableMediatorSubscriberBase
{
    private readonly CharacterAppearanceAcquisitionService _acquisition;
    private readonly CharaDataConfigService _configService;
    private readonly System.Threading.Lock _gate = new();
    private CharacterAppearanceSnapshot? _snapshot;
    private CancellationTokenSource? _refreshCts;
    private int _activeSurfaces;
    private long _generation;
    private bool _refreshQueued;
    private DateTime _lastAutomaticRequestUtc = DateTime.MinValue;
    private string? _lastFailure;

    public CharacterInspectorService(ILogger<CharacterInspectorService> logger, SpheneMediator mediator,
        CharacterAppearanceAcquisitionService acquisition, CharaDataConfigService configService) : base(logger, mediator)
    {
        _acquisition = acquisition;
        _configService = configService;
        Mediator.Subscribe<PenumbraModSettingChangedMessage>(this, _ => Invalidate("Penumbra settings changed"));
        Mediator.Subscribe<GlamourerChangedMessage>(this, _ => Invalidate("Glamourer state changed"));
        Mediator.Subscribe<PenumbraRedrawMessage>(this, _ => Invalidate("Character redrawn"));
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => MarkStale("Zoning"));
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => Clear());
        Mediator.Subscribe<DalamudLoginMessage>(this, _ => Clear());
    }

    public CharacterAppearanceSnapshot? Snapshot => _snapshot;
    public bool IsActive => _activeSurfaces > 0;
    public bool IsRefreshing { get; private set; }
    public string? LastFailure => _lastFailure;

    public bool AutoRefresh
    {
        get => _configService.Current.AppearanceInspectorAutomaticRefresh;
        set
        {
            if (_configService.Current.AppearanceInspectorAutomaticRefresh == value) return;
            _configService.Current.AppearanceInspectorAutomaticRefresh = value;
            _configService.Save();
            if (value && IsActive) QueueRefresh(CharacterInspectorRefreshOrigin.Automatic, "Automatic refresh enabled");
        }
    }

    public void Activate()
    {
        var shouldRefresh = false;
        lock (_gate)
        {
            _activeSurfaces++;
            shouldRefresh = _activeSurfaces == 1;
        }
        if (shouldRefresh) QueueRefresh(CharacterInspectorRefreshOrigin.Initial, "Inspector opened");
    }

    public void Deactivate()
    {
        CancellationTokenSource? cancel = null;
        lock (_gate)
        {
            if (_activeSurfaces <= 0) return;
            _activeSurfaces--;
            if (_activeSurfaces == 0)
            {
                cancel = _refreshCts;
                _refreshCts = null;
                IsRefreshing = false;
                _refreshQueued = false;
                _generation++;
            }
        }
        cancel?.Cancel();
    }

    public void Refresh()
    {
        if (!IsActive) Activate();
        QueueRefresh(CharacterInspectorRefreshOrigin.Manual, "Manual refresh");
    }

    public void RefreshOnce() => QueueRefresh(CharacterInspectorRefreshOrigin.Manual, "Explicit one-shot diagnostics refresh", requiresActiveSurface: false);

    private void Invalidate(string reason)
    {
        if (!IsActive) return;
        if (!AutoRefresh)
        {
            MarkStale(reason);
            return;
        }
        var now = DateTime.UtcNow;
        if ((now - _lastAutomaticRequestUtc).TotalMilliseconds < 350)
        {
            lock (_gate) _refreshQueued = IsRefreshing || IsActive;
            return;
        }
        _lastAutomaticRequestUtc = now;
        QueueRefresh(CharacterInspectorRefreshOrigin.Automatic, reason);
    }

    private void MarkStale(string reason)
    {
        var old = _snapshot;
        if (old != null)
            _snapshot = old with { IsStale = true, RefreshState = "Stale - " + reason };
    }

    private void Clear()
    {
        CancellationTokenSource? cancel;
        lock (_gate)
        {
            _snapshot = null;
            _lastFailure = null;
            cancel = _refreshCts;
            _refreshCts = null;
            IsRefreshing = false;
            _refreshQueued = false;
            _generation++;
        }
        cancel?.Cancel();
    }

    private void QueueRefresh(CharacterInspectorRefreshOrigin origin, string reason, bool requiresActiveSurface = true)
    {
        CancellationTokenSource? old;
        CancellationTokenSource cts;
        long generation;
        lock (_gate)
        {
            if (requiresActiveSurface && !IsActive) return;
            if (IsRefreshing)
            {
                _refreshQueued = true;
                return;
            }
            IsRefreshing = true;
            _refreshQueued = false;
            generation = ++_generation;
            old = _refreshCts;
            _refreshCts = new CancellationTokenSource();
            cts = _refreshCts;
        }
        old?.Cancel();
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(350, token).ConfigureAwait(false);
                var snapshot = await _acquisition.CaptureAsync(generation, token, origin).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (generation == _generation && (!requiresActiveSurface || IsActive))
                    {
                        if (snapshot != null)
                        {
                            _snapshot = snapshot;
                            _lastFailure = snapshot.IsPartial ? "Partial acquisition: " + snapshot.RefreshState : null;
                            if (_configService.Current.AppearanceInspectorExtendedDiagnostics)
                                Logger.LogDebug("Character Inspector extended diagnostics | Generation={Generation} | Resources={Resources} | Mods={Mods} | Shared={Shared} | State={State}",
                                    snapshot.Generation, snapshot.ObservedResourceCount, snapshot.ModContributions.Count, snapshot.SharedResources.Count, snapshot.RefreshState);
                        }
                        else
                        {
                            _lastFailure = "Actor unavailable: the local player could not be captured.";
                            if (_snapshot != null)
                                _snapshot = _snapshot with { IsStale = true, RefreshState = "Stale - actor unavailable" };
                        }
                    }
                }
            }
            catch (OperationCanceledException ex) when (CharacterInspectorRefreshPolicy.IsExpectedCancellation(ex, token))
            {
                Logger.LogTrace("Character Inspector refresh cancelled. Generation={Generation}", generation);
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (generation == _generation)
                        _lastFailure = ex.GetType().Name + ": " + AppearanceDiagnosticText.Sanitize(ex.Message);
                }
                Logger.LogWarning(ex,
                    "Character Inspector refresh failed | Stage={Stage} | Origin={Origin} | Reason={Reason} | Generation={Generation} | Exception={ExceptionType} | Message={SanitizedMessage} | HasPreviousSnapshot={HasPreviousSnapshot} | PenumbraIpc={PenumbraIpc} | GlamourerIpc={GlamourerIpc}",
                    "RefreshOrchestration", origin, reason, generation, ex.GetType().Name, AppearanceDiagnosticText.Sanitize(ex.Message), _snapshot != null, _acquisition.PenumbraAvailable, _acquisition.GlamourerAvailable);
            }
            finally
            {
                var again = false;
                lock (_gate)
                {
                    if (generation == _generation)
                    {
                        IsRefreshing = false;
                        again = _refreshQueued && (!requiresActiveSurface || IsActive);
                        _refreshQueued = false;
                    }
                }
                if (again) QueueRefresh(CharacterInspectorRefreshOrigin.Coalesced, "Coalesced changes", requiresActiveSurface);
                lock (_gate)
                {
                    if (ReferenceEquals(_refreshCts, cts) && !IsRefreshing)
                    {
                        _refreshCts = null;
                        cts.Dispose();
                    }
                }
            }
        }, CancellationToken.None);
    }

    protected override void Dispose(bool disposing)
    {
        CancellationTokenSource? cancel;
        lock (_gate)
        {
            _activeSurfaces = 0;
            cancel = _refreshCts;
            _refreshCts = null;
            IsRefreshing = false;
            _generation++;
        }
        cancel?.Cancel();
        base.Dispose(disposing);
        cancel?.Dispose();
    }
}
