using System.Collections.Concurrent;

namespace Sphene.Services;

/// <summary>
/// Per-key bookkeeping for lazy server fetches -
/// in-flight slot plus failure timestamps so a transient error never pins placeholders; retries after cooldown.
/// </summary>
internal sealed class ProfileFetchTracker<TKey> where TKey : notnull
{
    private readonly TimeSpan _retryDelay;
    private readonly ConcurrentDictionary<TKey, byte> _inFlight;
    private readonly ConcurrentDictionary<TKey, DateTimeOffset> _failures;

    public ProfileFetchTracker(IEqualityComparer<TKey> keyComparer, TimeSpan retryDelay)
    {
        _retryDelay = retryDelay;
        _inFlight = new(keyComparer);
        _failures = new(keyComparer);
    }

    /// <summary>True while a fetch for the key is claimed but not finished.</summary>
    public bool IsInFlight(TKey key) => _inFlight.ContainsKey(key);

    /// <summary>
    /// Claims the fetch slot for a key - false while a fetch is in flight or inside the retry cooldown;
    /// atomic so per-frame callers cannot stampede.
    /// </summary>
    public bool TryBeginFetch(TKey key, DateTimeOffset utcNow)
    {
        if (_failures.TryGetValue(key, out var failedAt)
            && utcNow - failedAt < _retryDelay)
        {
            return false;
        }

        return _inFlight.TryAdd(key, 0);
    }

    /// <summary>Clears the claim and any recorded failure.</summary>
    public void ReportSucceeded(TKey key) => Drop(key);

    /// <summary>Frees the slot but arms the retry cooldown.</summary>
    public void ReportFailed(TKey key, DateTimeOffset utcNow)
    {
        _inFlight.TryRemove(key, out _);
        _failures[key] = utcNow;
    }

    /// <summary>Drops every failure record - a fresh connect lets failed reads retry on their next call instead of waiting out the cooldown.</summary>
    public void ResetFailures() => _failures.Clear();

    /// <summary>Drops all bookkeeping for a single key - targeted cache clear.</summary>
    public void Drop(TKey key)
    {
        _inFlight.TryRemove(key, out _);
        _failures.TryRemove(key, out _);
    }

    /// <summary>Full reset - disconnect or whole-cache clear.</summary>
    public void Reset()
    {
        _inFlight.Clear();
        _failures.Clear();
    }
}
