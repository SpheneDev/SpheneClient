namespace Sphene.Services.EmoteSync;

/// <summary>
/// Read-only debug facade over the emote sync services, consumed by the diagnostics UI.
/// Exists as an interface so the workbench can render the debug surface with fixture data.
/// </summary>
public interface IEmoteSyncDebugData
{
    EmoteStateSnapshot? LastSentState { get; }
    DateTime LastSendUtc { get; }
    IReadOnlyList<PairReconcileDebugInfo> GetPairDebugInfo();
}
