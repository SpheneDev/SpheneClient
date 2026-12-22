namespace Sphene.PlayerData.Handlers;

/// <summary>
/// Tracks the type-change wait state for minion/mount data on the receiving side.
/// When the observed minion/mount type changes, the character data that is currently
/// cached cannot be proven to belong to the new type. Data whose minion content hash
/// equals the hash captured at the type change may be used as a transient fallback
/// after the wait timeout, but must never be stored or persisted as type-specific
/// data when it was received after the type change - such content is either stale
/// in-flight data from before the change or unproven fallback. Content received
/// before the type change carries its own independent type correlation and is not
/// subject to the exclusion. The exclusion is episode-scoped: it survives the first
/// successful store so oscillating stale data cannot overwrite a proven entry, and it
/// is only replaced when the type changes again. No exclusion is engaged for the very
/// first type observation of a pair, because there is no previous type whose data
/// could be stale.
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

    /// <summary>
    /// Marks the wait as timed out. Returns true exactly once on the transition so
    /// callers can log the timeout a single time per type change.
    /// </summary>
    public bool TryMarkWaitTimedOut(DateTime nowUtc, string? currentContentHash)
    {
        if (!AwaitingTypeData || WaitTimedOut) return false;
        if (!string.Equals(currentContentHash, ContentHashAtTypeChange, StringComparison.Ordinal)) return false;
        if (nowUtc - WaitStartUtc < TypeDataWaitTimeout) return false;
        WaitTimedOut = true;
        return true;
    }

    /// <summary>
    /// Data may only be stored as type-specific data when it does not look like
    /// unproven pre-type-change content. Content matching the at-change hash is
    /// unproven when it was received after the type change: it is either stale
    /// in-flight data from before the change or fallback data reused during the
    /// wait. Content received before the type change carries independent type
    /// correlation from its receipt observation and is exempt. The guard does not
    /// depend on the wait state: the at-change hash predates the current type
    /// episode, so post-change content matching it can never become evidence for
    /// the episode - not even after newer content was stored in between.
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
