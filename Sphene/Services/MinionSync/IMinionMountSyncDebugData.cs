namespace Sphene.Services.MinionSync;

/// <summary>
/// Read-only debug facade over minion/mount correlation state for the diagnostics UI -
/// an interface so the workbench renders fixtures.
/// </summary>
public interface IMinionMountSyncDebugData
{
    IReadOnlyList<MinionMountPairDebugInfo> GetPairDebugInfo();
}
