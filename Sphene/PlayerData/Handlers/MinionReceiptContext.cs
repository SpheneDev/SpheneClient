namespace Sphene.PlayerData.Handlers;

/// <summary>
/// Type correlation captured when character data arrives (minion/mount type + time) -
/// the pipeline can outlive the type it applies to,
/// so attributing at completion misfiles data on mid-application type changes.
/// </summary>
internal sealed record MinionReceiptContext(string ObservedName, DateTime ReceiptUtc);
