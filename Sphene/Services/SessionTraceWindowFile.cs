namespace Sphene.Services;

public sealed record SessionTraceWindowFile(
    string Name,
    long Length,
    DateTimeOffset LastWriteTimeUtc,
    DateTimeOffset WindowStartUtc,
    DateTimeOffset WindowEndUtc,
    int MatchedRecords,
    int CapturedBytes,
    bool Truncated,
    string Text);
