namespace Sphene.PlayerData.Pairs;

/// <summary>
/// Tracks whether the authoritative pair list was pulled since the last clear - early pushes only patch rows;
/// only a completed GroupsGetAll/UserGetPairedClients marks it loaded.
/// </summary>
internal sealed class PairListSyncGate
{
    /// <summary>True once a full pair-list sweep finished.</summary>
    public bool InitialListLoaded { get; private set; }

    /// <summary>True until the first full sweep completed - partial pushes must never count as "list present".</summary>
    public bool RequiresInitialLoad => !InitialListLoaded;

    public void MarkInitialListLoaded() => InitialListLoaded = true;

    public void OnPairsCleared() => InitialListLoaded = false;
}
