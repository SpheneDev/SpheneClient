namespace Sphene.Services.MinionSync;

/// <summary>
/// Read-only debug facade over the minion/mount correlation state, consumed by the diagnostics UI.
/// Exists as an interface so the workbench can render the debug surface with fixture data.
/// </summary>
public interface IMinionMountSyncDebugData
{
    IReadOnlyList<MinionMountPairDebugInfo> GetPairDebugInfo();
}
