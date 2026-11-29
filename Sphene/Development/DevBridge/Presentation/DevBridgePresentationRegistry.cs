using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;

namespace Sphene.Development.DevBridge.Presentation;

/// <summary>
/// Central development-only presentation-state registry. Owns the providers,
/// rebuilds dirty snapshots debounced on the framework thread (state reads
/// are only safe there) and exposes cached generations/serializations to the
/// DevBridge IPC service. Event-driven through the mediator; a slow backstop
/// rebuild covers transitions without dedicated events. No production server
/// traffic is ever generated here.
/// </summary>
internal sealed class DevBridgePresentationRegistry : IDisposable
{
    private static readonly TimeSpan RebuildDebounce = TimeSpan.FromMilliseconds(400);

    private readonly ILogger<DevBridgePresentationRegistry> _logger;
    private readonly IFramework _framework;
    private readonly IReadOnlyList<IPresentationProvider> _providers;
    private readonly Dictionary<string, IPresentationProvider> _byId;
    private DateTimeOffset _lastRebuildUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public DevBridgePresentationRegistry(
        ILogger<DevBridgePresentationRegistry> logger,
        IFramework framework,
        IEnumerable<IPresentationProvider> providers)
    {
        _logger = logger;
        _framework = framework;
        _providers = providers.ToArray();
        _byId = _providers.ToDictionary(p => p.ProviderId, StringComparer.Ordinal);
        _framework.Update += OnFrameworkUpdate;
    }

    public IReadOnlyList<IPresentationProvider> Providers => _providers;

    public IPresentationProvider? GetProvider(string providerId)
        => _byId.TryGetValue(providerId, out var provider) ? provider : null;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _framework.Update -= OnFrameworkUpdate;
        foreach (var provider in _providers.OfType<IDisposable>())
        {
            try { provider.Dispose(); } catch (Exception ex) { _logger.LogDebug(ex, "Development presentation provider disposal failed"); }
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (_disposed) return;
        var now = DateTimeOffset.UtcNow;
        if (now - _lastRebuildUtc < RebuildDebounce) return;
        _lastRebuildUtc = now;
        foreach (var provider in _providers)
        {
            try
            {
                provider.RebuildIfNeeded(now, force: false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Development presentation provider {provider} rebuild error", provider.ProviderId);
            }
        }
    }
}
