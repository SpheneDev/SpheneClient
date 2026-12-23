using Sphene.PlayerData.Pairs;

namespace Sphene.Services.MinionSync;

/// <summary>
/// Production implementation of the minion/mount debug facade. Enumerates the live pairs
/// and snapshots each handler's correlation state - the handlers own the authoritative state.
/// </summary>
public sealed class MinionMountSyncDebugData : IMinionMountSyncDebugData
{
    private readonly PairManager _pairManager;

    public MinionMountSyncDebugData(PairManager pairManager)
    {
        _pairManager = pairManager;
    }

    public IReadOnlyList<MinionMountPairDebugInfo> GetPairDebugInfo()
    {
        var result = new List<MinionMountPairDebugInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        CollectPairs(_pairManager.DirectPairs, result, seen);
        foreach (var groupPairs in _pairManager.GroupPairs.Values)
        {
            CollectPairs(groupPairs, result, seen);
        }

        return result;
    }

    private static void CollectPairs(IEnumerable<Pair> pairs, List<MinionMountPairDebugInfo> result, HashSet<string> seen)
    {
        foreach (var pair in pairs)
        {
            if (!seen.Add(pair.UserData.UID))
            {
                continue;
            }

            var snapshot = pair.GetMinionMountDebugSnapshot();
            if (snapshot != null)
            {
                result.Add(snapshot);
            }
        }
    }
}
