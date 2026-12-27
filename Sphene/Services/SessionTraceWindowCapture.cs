namespace Sphene.Services;

/// <summary>
/// Captures the manual support-report trace window - current session's trace log only, fixed lookback ending at capture;
/// the session is identified by the newest sphene-trace-*.log.
/// </summary>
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

