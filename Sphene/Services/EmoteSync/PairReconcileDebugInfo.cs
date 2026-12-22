namespace Sphene.Services.EmoteSync;

/// <summary>Debug view of one pair's reconcile state, safe for UI consumption.</summary>
public record PairReconcileDebugInfo(
    string Uid,
    EmoteStateSnapshot? Desired,
    DateTime DesiredReceivedAtUtc,
    EmoteStateSnapshot Actual,
    bool ActualLive,
    bool Mismatch,
    string Status,
    int CorrectionCount,
    DateTime LastCorrectionUtc,
    string? LastCorrectionDescription);
