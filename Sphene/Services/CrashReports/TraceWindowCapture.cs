namespace Sphene.Services;

public sealed record TraceWindowCapture(
    string Text,
    int CapturedBytes,
    int MatchedRecords,
    bool Truncated,
    bool SawTimestampedEntries);
