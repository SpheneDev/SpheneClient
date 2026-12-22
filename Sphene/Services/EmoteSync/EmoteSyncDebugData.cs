namespace Sphene.Services.EmoteSync;

/// <summary>Production implementation of the emote sync debug facade.</summary>
public sealed class EmoteSyncDebugData : IEmoteSyncDebugData
{
    private readonly EmoteStateSyncService _syncService;
    private readonly EmoteStateReconcileService _reconcileService;

    public EmoteSyncDebugData(
        EmoteStateSyncService syncService,
        EmoteStateReconcileService reconcileService)
    {
        _syncService = syncService;
        _reconcileService = reconcileService;
    }

    public EmoteStateSnapshot? LastSentState => _syncService.LastSentState;

    public DateTime LastSendUtc => _syncService.LastSendUtc;

    public IReadOnlyList<PairReconcileDebugInfo> GetPairDebugInfo()
        => _reconcileService.GetDebugInfo();
}
