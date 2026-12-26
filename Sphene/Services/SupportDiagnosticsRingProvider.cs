using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Sphene.Services;

/// <summary>Logging provider that mirrors every plugin log statement into the curated
/// support diagnostics ring. Registered alongside the trace file sink in the host logging
/// pipeline - the factory floor is already Trace, so the ring sees debug-level content
/// regardless of the user-configured dalamud.log level and without any call-site changes.</summary>
public sealed class SupportDiagnosticsRingProvider : ILoggerProvider
{
    private readonly SupportDiagnosticsRing _ring;
    private readonly ConcurrentDictionary<string, SupportDiagnosticsRingLogger> _loggers = new(StringComparer.Ordinal);

    public SupportDiagnosticsRingProvider(SupportDiagnosticsRing ring)
    {
        _ring = ring;
    }

    public ILogger CreateLogger(string categoryName)
        => _loggers.GetOrAdd(categoryName, name => new SupportDiagnosticsRingLogger(name, _ring));

    public void Dispose()
    {
        _loggers.Clear();
    }
}
