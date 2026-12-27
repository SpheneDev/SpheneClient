using Microsoft.Extensions.Logging;

namespace Sphene.Services;

/// <summary>
/// Per-category logger created by SupportDiagnosticsRingProvider - mirrors admitted statements into the ring;
/// never throws, never influences sibling providers.
/// </summary>
internal sealed class SupportDiagnosticsRingLogger : ILogger
{
    private const string OriginalFormatKey = "{OriginalFormat}";

    private readonly string _category;
    private readonly SupportDiagnosticsRing _ring;

    public SupportDiagnosticsRingLogger(string category, SupportDiagnosticsRing ring)
    {
        _category = category;
        _ring = ring;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    /// <summary>Always enabled: the ring does its own ingress filtering and must never influence the composite enabled-check of sibling providers.</summary>
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        try
        {
            // Trace is the hottest level and is never admitted - reject it before paying for template extraction.
            if (logLevel == LogLevel.Trace)
            {
                _ring.RecordTraceDrop();
                return;
            }
            var template = ExtractTemplate(state);
            var instanceKey = ComputeInstanceKey(state);
            if (!_ring.ShouldAdmit(logLevel, _category, template, instanceKey, out var signature, out var shortCategory))
            {
                return;
            }
            var message = formatter(state, exception);
            _ring.Admit(DateTimeOffset.UtcNow, logLevel, shortCategory, signature, message, exception);
        }
        catch
        {
            // Diagnostics capture must never break the logging pipeline.
        }
    }

    /// <summary>
    /// FNV-1a over structured argument values to distinguish template occurrences without formatting -
    /// 0 when no args (pure template capping).
    /// </summary>
    private static ulong ComputeInstanceKey<TState>(TState state)
    {
        if (state is not IReadOnlyList<KeyValuePair<string, object?>> pairs || pairs.Count == 0)
        {
            return 0;
        }
        const ulong offsetBasis = 14695981039346656037;
        const ulong prime = 1099511628211;
        var hash = offsetBasis;
        var any = false;
        for (var i = 0; i < pairs.Count; i++)
        {
            var pair = pairs[i];
            if (string.Equals(pair.Key, OriginalFormatKey, StringComparison.Ordinal))
            {
                continue;
            }
            var value = pair.Value?.ToString();
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }
            any = true;
            foreach (var c in value)
            {
                hash = (hash ^ c) * prime;
            }
            hash = (hash ^ '|') * prime;
        }
        return any ? hash : 0;
    }

    /// <summary>
    /// Extracts the original message template ("Hello {Name}") from the log state so the signature is stable across parameter
    /// values - falls back to a prefix of the rendered state for non-templated calls.
    /// </summary>
    private static string ExtractTemplate<TState>(TState state)
    {
        if (state is IReadOnlyList<KeyValuePair<string, object?>> pairs && pairs.Count > 0)
        {
            for (var i = pairs.Count - 1; i >= 0; i--)
            {
                if (string.Equals(pairs[i].Key, OriginalFormatKey, StringComparison.Ordinal))
                {
                    return pairs[i].Value?.ToString() ?? string.Empty;
                }
            }
        }
        if (state is IEnumerable<KeyValuePair<string, object?>> enumerable)
        {
            foreach (var pair in enumerable)
            {
                if (string.Equals(pair.Key, OriginalFormatKey, StringComparison.Ordinal))
                {
                    return pair.Value?.ToString() ?? string.Empty;
                }
            }
        }
        var fallback = state?.ToString() ?? string.Empty;
        return fallback.Length > 60 ? fallback[..60] : fallback;
    }
}
