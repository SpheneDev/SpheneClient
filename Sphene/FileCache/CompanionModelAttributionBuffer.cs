using Sphene.PlayerData.Data;

namespace Sphene.FileCache;

// Buffers companion resources whose monster model mismatches the currently expected type
// identity. During a minion/mount type switch the stable type identity lags behind the object
// by seconds while the new model's resources stream in immediately; hard-dropping those
// mismatches loses one-shot lazy loads (avfx/scd) for the rest of the type's lifetime. Deferred
// entries are re-evaluated against freshened identity: a match releases them into capture,
// entries that never match expire as genuinely foreign. Entries are never released without a
// matching positive expectation - absence of an expectation is not evidence of belonging.
internal sealed class CompanionModelAttributionBuffer
{
    internal static readonly TimeSpan DeferralTtl = TimeSpan.FromSeconds(10);
    private const int MaxDeferredEntries = 64;

    private readonly List<DeferredEntry> _entries = [];

    internal sealed record DeferredEntry(string GamePath, string ResolvedPath, nint GameObjectAddress, DateTime ObservedUtc);

    public int Count
    {
        get
        {
            lock (_entries) return _entries.Count;
        }
    }

    // Returns true when the entry was newly deferred; duplicates by game path are merged keeping
    // the earliest observation time so the expiry reflects the first miss, not the latest retry.
    public bool Defer(string gamePath, string resolvedPath, nint gameObjectAddress, DateTime observedUtc)
    {
        lock (_entries)
        {
            if (_entries.Any(e => string.Equals(e.GamePath, gamePath, StringComparison.Ordinal)))
                return false;
            if (_entries.Count >= MaxDeferredEntries)
            {
                var oldestIndex = 0;
                for (var i = 1; i < _entries.Count; i++)
                {
                    if (_entries[i].ObservedUtc < _entries[oldestIndex].ObservedUtc) oldestIndex = i;
                }
                _entries.RemoveAt(oldestIndex);
            }
            _entries.Add(new DeferredEntry(gamePath, resolvedPath, gameObjectAddress, observedUtc));
            return true;
        }
    }

    // Partitions the buffer against the current expectation: matching entries come out for
    // capture, entries older than the TTL are dropped as genuinely foreign, the rest stay
    // deferred. expectedModelId of 0 means no positive expectation exists and nothing releases.
    public List<DeferredEntry> Reevaluate(ushort expectedModelId, DateTime nowUtc, out int expiredCount)
    {
        var released = new List<DeferredEntry>();
        var expired = 0;
        lock (_entries)
        {
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                var entry = _entries[i];
                var matches = expectedModelId != 0
                    && SenderResourceProvenance.TryGetMonsterModelId(entry.GamePath, out var pathModelId)
                    && int.TryParse(pathModelId, out var numericModelId)
                    && numericModelId == expectedModelId;
                if (matches)
                {
                    released.Add(entry);
                    _entries.RemoveAt(i);
                }
                else if (nowUtc - entry.ObservedUtc >= DeferralTtl)
                {
                    expired++;
                    _entries.RemoveAt(i);
                }
            }
        }
        expiredCount = expired;
        released.Reverse();
        return released;
    }

    public void Clear()
    {
        lock (_entries) _entries.Clear();
    }
}
