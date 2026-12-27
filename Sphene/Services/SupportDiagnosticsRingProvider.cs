using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Sphene.Services;

/// <summary>
/// Logging provider mirroring every statement into the diagnostics ring - registered beside the trace sink;
/// the Trace floor means the ring sees debug content regardless of the dalamud.log level.
/// </summary>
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
