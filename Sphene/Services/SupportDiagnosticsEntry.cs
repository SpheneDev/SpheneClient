namespace Sphene.Services;

/// <summary>A single curated diagnostics entry. The signature is a stable hash of the
/// originating message template plus category - it drives rate limiting now and is the
/// correlation handle for future known-issue matching ("error numbers").</summary>
public sealed record SupportDiagnosticsEntry(
    DateTimeOffset TimestampUtc,
    string Level,
    string Category,
    string Signature,
    string Message,
    string? Exception);
