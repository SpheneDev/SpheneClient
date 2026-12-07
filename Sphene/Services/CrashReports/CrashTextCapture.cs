namespace Sphene.Services;

public sealed record CrashTextCapture(string Text, long SourceLengthBytes, int CapturedBytes, bool Truncated, string? Error);
