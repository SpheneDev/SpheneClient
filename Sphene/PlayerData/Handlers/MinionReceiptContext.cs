namespace Sphene.PlayerData.Handlers;

/// <summary>
/// Type correlation captured when character data arrives: which minion/mount type was
/// observed at receipt time and when. The application pipeline can outlast the object
/// type it applies to, so attributing data at completion time misfiles type-specific
/// data whenever the type changes mid-application.
/// </summary>
internal sealed record MinionReceiptContext(string ObservedName, DateTime ReceiptUtc);
