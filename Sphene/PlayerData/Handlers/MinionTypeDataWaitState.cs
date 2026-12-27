namespace Sphene.PlayerData.Handlers;

/// <summary>
/// Type-change wait state for minion/mount data - after a type change,
/// cached data cannot be proven to belong to the new type; episode-scoped until the next change.
/// </summary>
internal sealed class MinionTypeDataWaitState
{
    public static readonly TimeSpan TypeDataWaitTimeout = TimeSpan.FromSeconds(6);

    public bool AwaitingTypeData { get; private set; }
    public string? ContentHashAtTypeChange { get; private set; }
    public DateTime TypeChangeUtc { get; private set; } = DateTime.MinValue;
    public DateTime WaitStartUtc { get; private set; } = DateTime.MinValue;
    public bool WaitTimedOut { get; private set; }

    public void BeginTypeChange(string? contentHash, DateTime nowUtc, bool hasPreviousType)
    {
        AwaitingTypeData = true;
        ContentHashAtTypeChange = hasPreviousType ? contentHash : null;
        TypeChangeUtc = nowUtc;
        WaitStartUtc = nowUtc;
        WaitTimedOut = false;
    }

    public void Reset()
    {
        AwaitingTypeData = false;
        ContentHashAtTypeChange = null;
        TypeChangeUtc = DateTime.MinValue;
        WaitStartUtc = DateTime.MinValue;
        WaitTimedOut = false;
    }

    public bool ShouldWaitForTypeData(DateTime nowUtc, string? currentContentHash)
    {
        if (!AwaitingTypeData || WaitTimedOut) return false;
        if (!string.Equals(currentContentHash, ContentHashAtTypeChange, StringComparison.Ordinal)) return false;
        return nowUtc - WaitStartUtc < TypeDataWaitTimeout;
    }

    /// <summary>Marks the wait as timed out - returns true exactly once on the transition so callers can log it a single time per type change.</summary>
    public bool TryMarkWaitTimedOut(DateTime nowUtc, string? currentContentHash)
    {
        if (!AwaitingTypeData || WaitTimedOut) return false;
        if (!string.Equals(currentContentHash, ContentHashAtTypeChange, StringComparison.Ordinal)) return false;
        if (nowUtc - WaitStartUtc < TypeDataWaitTimeout) return false;
        WaitTimedOut = true;
        return true;
    }

    /// <summary>
    /// Data may persist as type-specific only when it does not match the unproven at-change hash (post-change receipt) -
    /// pre-change content carries independent correlation. Guard is wait-state-independent.
    /// </summary>
    public bool ShouldStoreObservedData(string? contentHash, DateTime receiptUtc)
    {
        if (ContentHashAtTypeChange == null) return true;
        if (!string.Equals(contentHash, ContentHashAtTypeChange, StringComparison.Ordinal)) return true;
        return receiptUtc < TypeChangeUtc;
    }

    public void OnDataStored()
    {
        AwaitingTypeData = false;
        WaitStartUtc = DateTime.MinValue;
        WaitTimedOut = false;
    }
}
