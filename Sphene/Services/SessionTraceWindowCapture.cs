namespace Sphene.Services;

/// <summary>Captures the manual support-report trace window: entries from the
/// current session's trace log only, bounded to a fixed lookback ending at
/// capture time. The current session is identified by the newest trace file
/// creation time because every plugin start writes a new sphene-trace-*.log
/// file; older files belong to previous sessions and are never read here.
/// Crash reports intentionally use their own crash-relative window instead.</summary>
public static class SessionTraceWindowCapture
{
    public static SessionTraceWindowFile? CaptureCurrentSession(
        string traceDirectory,
        DateTimeOffset windowEndUtc,
        TimeSpan lookback,
        int maxBytes,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(traceDirectory)) return null;
        var sessionFile = new DirectoryInfo(traceDirectory)
            .EnumerateFiles("sphene-trace-*.log")
            .OrderByDescending(file => file.CreationTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        if (sessionFile == null) return null;

        var windowStartUtc = windowEndUtc.Subtract(lookback);
        var capture = TraceLogWindowExtractor.Extract(
            ReadLines(sessionFile.FullName, cancellationToken), windowStartUtc, windowEndUtc, maxBytes);
        return new SessionTraceWindowFile(
            sessionFile.Name,
            sessionFile.Length,
            new DateTimeOffset(sessionFile.LastWriteTimeUtc, TimeSpan.Zero),
            windowStartUtc,
            windowEndUtc,
            capture.MatchedRecords,
            capture.CapturedBytes,
            capture.Truncated,
            capture.Text);
    }

    private static IEnumerable<string> ReadLines(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return line;
        }
    }
}

