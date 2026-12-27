using Microsoft.Extensions.Logging;
using System.Text;

namespace Sphene.Services;

/// <summary>Time-bounded curated ring of diagnostics events for support reports.
/// Independent of the user-configured log level and of any UI: every debug-level
/// log statement in the plugin flows through here. Noise control happens at ingress -
/// pure echo categories are dropped at debug level, repetitive templates are rate
/// limited per minute with a visible suppression summary, and entries expire by age
/// rather than by count so the covered time window stays meaningful even in busy phases.</summary>
public sealed class SupportDiagnosticsRing
{
    private const int MaxMessageChars = 2048;
    private const int MaxExceptionChars = 512;
    private const int MaxRateLimitSignatures = 4096;
    private const int DefaultMaxTrackedInstances = 8192;

    private static readonly string[] DebugDropCategoryFragments =
    [
        // Pure UI interaction noise with no sync-diagnostics value. Warning and above
        // still pass so genuine failures stay visible.
        "TextureConversionUi",
    ];

    private readonly TimeSpan _retention;
    private readonly long _byteCap;
    private readonly int _rateLimitLowPerMinute;
    private readonly int _rateLimitHighPerMinute;
    private readonly int _firstPassPerMinute;
    private readonly int _maxTrackedInstances;
    private readonly Func<DateTimeOffset> _clock;
    private readonly LinkedList<SupportDiagnosticsEntry> _entries = new();
    private readonly Dictionary<ulong, RateLimitWindow> _rateLimits = new();
    private readonly HashSet<ulong> _seenInstances = new();
    private readonly Queue<ulong> _seenInstanceOrder = new();
    private readonly System.Threading.Lock _gate = new();
    private long _bytes;
    private long _totalReceived;
    private long _totalDroppedNoise;
    private long _totalDroppedRateLimit;
    private long _totalDroppedTrace;
    private long _totalFirstPassAdmitted;

    public long TotalReceived => System.Threading.Interlocked.Read(ref _totalReceived);
    public long TotalDroppedNoise => System.Threading.Interlocked.Read(ref _totalDroppedNoise);
    public long TotalDroppedRateLimit => System.Threading.Interlocked.Read(ref _totalDroppedRateLimit);
    public long TotalDroppedTrace => System.Threading.Interlocked.Read(ref _totalDroppedTrace);
    public long TotalFirstPassAdmitted => System.Threading.Interlocked.Read(ref _totalFirstPassAdmitted);

    public SupportDiagnosticsRing(TimeSpan? retention = null, long byteCap = 1024 * 1024, int rateLimitLowPerMinute = 6, int rateLimitHighPerMinute = 20, int firstPassPerMinute = 512, int maxTrackedInstances = DefaultMaxTrackedInstances, Func<DateTimeOffset>? clock = null)
    {
        _retention = retention ?? TimeSpan.FromMinutes(60);
        _byteCap = byteCap;
        _rateLimitLowPerMinute = rateLimitLowPerMinute;
        _rateLimitHighPerMinute = rateLimitHighPerMinute;
        _firstPassPerMinute = firstPassPerMinute;
        _maxTrackedInstances = maxTrackedInstances;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }






    private sealed class RateLimitWindow
    {
        public DateTimeOffset WindowStartUtc;
        public int Kept;
        public int FirstPassKept;
        public long Suppressed;
    }

    /// <summary>Cheap accounting-only path for trace-level statements, which are never
    /// admitted. Lets the logger skip template extraction on the hottest level.</summary>
    public void RecordTraceDrop()
    {
        System.Threading.Interlocked.Increment(ref _totalReceived);
        System.Threading.Interlocked.Increment(ref _totalDroppedTrace);
    }

    /// <summary>Filter + rate-limit decision without rendering the message. Cheap enough
    /// for the hot logging path; only admitted entries pay for formatting. The instance key
    /// distinguishes occurrences of high-cardinality templates (one template covering hundreds
    /// of semantically distinct lines, e.g. per-file resolution output): the first occurrence of
    /// each instance per session always passes - rare informative lines must not be sacrificed
    /// to arbitrary arrival order - while repeats of the same instance stay minute-capped. A
    /// generous per-minute first-pass backstop bounds pathological templates with rotating
    /// instances; instance key 0 (unstructured messages) falls back to pure template capping.</summary>
    public bool ShouldAdmit(LogLevel level, string category, string template, ulong instanceKey, out string signature, out string shortCategory)
    {
        signature = string.Empty;
        shortCategory = ShortenCategory(category);

        if (level == LogLevel.Trace)
        {
            System.Threading.Interlocked.Increment(ref _totalReceived);
            System.Threading.Interlocked.Increment(ref _totalDroppedTrace);
            return false;
        }

        System.Threading.Interlocked.Increment(ref _totalReceived);
        var hash = ComputeSignatureHash(category, template);
        signature = hash.ToString("x16");

        if (level <= LogLevel.Debug && IsNoiseCategory(category))
        {
            System.Threading.Interlocked.Increment(ref _totalDroppedNoise);
            return false;
        }

        var limit = level >= LogLevel.Warning ? _rateLimitHighPerMinute : _rateLimitLowPerMinute;
        var now = _clock();
        lock (_gate)
        {
            if (_rateLimits.Count > MaxRateLimitSignatures)
            {
                _rateLimits.Clear();
            }
            if (!_rateLimits.TryGetValue(hash, out var window))
            {
                window = new RateLimitWindow { WindowStartUtc = now };
                _rateLimits[hash] = window;
            }
            if ((now - window.WindowStartUtc) >= TimeSpan.FromMinutes(1))
            {
                if (window.Suppressed > 0)
                {
                    AppendSuppressionSummaryLocked(now, shortCategory, template, window.Suppressed);
                }
                window.WindowStartUtc = now;
                window.Kept = 0;
                window.FirstPassKept = 0;
                window.Suppressed = 0;
            }

            if (instanceKey != 0)
            {
                var combined = MixInstanceHash(hash, instanceKey);
                if (!_seenInstances.Contains(combined))
                {
                    if (window.FirstPassKept < _firstPassPerMinute)
                    {
                        window.FirstPassKept++;
                        System.Threading.Interlocked.Increment(ref _totalFirstPassAdmitted);
                        TrackInstanceLocked(combined);
                        return true;
                    }
                    window.Suppressed++;
                    System.Threading.Interlocked.Increment(ref _totalDroppedRateLimit);
                    return false;
                }
            }

            if (window.Kept >= limit)
            {
                window.Suppressed++;
                System.Threading.Interlocked.Increment(ref _totalDroppedRateLimit);
                return false;
            }
            window.Kept++;
        }
        return true;
    }

    /// <summary>Compatibility overload for callers without structured argument access.</summary>
    public bool ShouldAdmit(LogLevel level, string category, string template, out string signature, out string shortCategory)
        => ShouldAdmit(level, category, template, 0, out signature, out shortCategory);

    private void TrackInstanceLocked(ulong combined)
    {
        if (_seenInstances.Count >= _maxTrackedInstances)
        {
            var evicted = _seenInstanceOrder.Dequeue();
            _seenInstances.Remove(evicted);
        }
        _seenInstances.Add(combined);
        _seenInstanceOrder.Enqueue(combined);
    }

    private static ulong MixInstanceHash(ulong signatureHash, ulong instanceKey)
    {
        unchecked
        {
            return (signatureHash * 1099511628211UL) ^ instanceKey;
        }
    }

    public void Admit(DateTimeOffset timestampUtc, LogLevel level, string shortCategory, string signature, string message, Exception? exception)
    {
        if (message.Length > MaxMessageChars)
        {
            message = message[..MaxMessageChars] + "...[truncated]";
        }
        string? exceptionText = null;
        if (exception != null)
        {
            var firstLine = exception.ToString().Split('\n')[0];
            exceptionText = exception.GetType().Name + ": " + firstLine.Trim();
            if (exceptionText.Length > MaxExceptionChars)
            {
                exceptionText = exceptionText[..MaxExceptionChars];
            }
        }

        var entry = new SupportDiagnosticsEntry(
            timestampUtc,
            LevelName(level),
            shortCategory,
            signature,
            message,
            exceptionText);
        lock (_gate)
        {
            AppendLocked(entry);
        }
    }

    /// <summary>Convenience combined admission for callers that already have the rendered message.</summary>
    public bool TryAppend(LogLevel level, string category, string template, string message, Exception? exception, DateTimeOffset? timestampUtc = null)
    {
        if (!ShouldAdmit(level, category, template, out var signature, out var shortCategory))
        {
            return false;
        }
        Admit(timestampUtc ?? DateTimeOffset.UtcNow, level, shortCategory, signature, message, exception);
        return true;
    }

    public IReadOnlyList<SupportDiagnosticsEntry> Snapshot()
    {
        lock (_gate)
        {
            return _entries.ToList();
        }
    }

    public (int Count, long Bytes, DateTimeOffset? OldestUtc, DateTimeOffset? NewestUtc) Stats()
    {
        lock (_gate)
        {
            return (_entries.Count, _bytes, _entries.First?.Value.TimestampUtc, _entries.Last?.Value.TimestampUtc);
        }
    }

    private void AppendLocked(SupportDiagnosticsEntry entry)
    {
        _entries.AddLast(entry);
        _bytes += entry.Message.Length + 64;
        EvictLocked(entry.TimestampUtc);
    }

    private void AppendSuppressionSummaryLocked(DateTimeOffset now, string shortCategory, string template, long suppressed)
    {
        var templatePreview = template.Length > 80 ? template[..80] : template;
        var entry = new SupportDiagnosticsEntry(
            now,
            "INF",
            shortCategory,
            ComputeSignature(shortCategory, "suppression-summary"),
            $"[rate-limit] suppressed {suppressed}x further occurrences of: {templatePreview}",
            null);
        _entries.AddLast(entry);
        _bytes += entry.Message.Length + 64;
    }

    private void EvictLocked(DateTimeOffset newestTimestampUtc)
    {
        var threshold = newestTimestampUtc - _retention;
        while (_entries.First != null && (_entries.First.Value.TimestampUtc < threshold || _bytes > _byteCap))
        {
            _bytes -= _entries.First.Value.Message.Length + 64;
            _entries.RemoveFirst();
        }
    }

    private static bool IsNoiseCategory(string category)
    {
        foreach (var fragment in DebugDropCategoryFragments)
        {
            if (category.Contains(fragment, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    internal static string ShortenCategory(string category)
    {
        var lastDot = category.LastIndexOf('.');
        return lastDot >= 0 && lastDot < category.Length - 1 ? category[(lastDot + 1)..] : category;
    }

    internal static string ComputeSignature(string category, string template)
    {
        return ComputeSignatureHash(category, template).ToString("x16");
    }

    /// <summary>FNV-1a 64-bit over category + template. Deliberately not string.GetHashCode -
    /// signatures must stay stable across processes so they can later be matched against
    /// known-issue catalogs.</summary>
    private static ulong ComputeSignatureHash(string category, string template)
    {
        const ulong offsetBasis = 14695981039346656037;
        const ulong prime = 1099511628211;
        var hash = offsetBasis;
        foreach (var c in category)
        {
            hash = (hash ^ c) * prime;
        }
        hash = (hash ^ '|') * prime;
        foreach (var c in template)
        {
            hash = (hash ^ c) * prime;
        }
        return hash;
    }

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "TRC",
    };
}
