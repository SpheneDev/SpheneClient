using Sphene.API.Dto.User;

namespace Sphene.Services;

/// <summary>
/// Dependency-free state machine behind PublicProfileService - search results, per-uid profile cache, "Following" feed.
/// Responses bind to the issuing state.
/// </summary>
public sealed class PublicProfileStore
{
    /// <summary>
    /// Bounded revalidation for open public views -
    /// older entries refetch once on the next read instead of trusting a push that may never arrive.
    /// </summary>
    public static readonly TimeSpan ProfileTtl = TimeSpan.FromSeconds(45);

    /// <summary>
    /// One in-flight search request bound to (generation, query, skip, stamp) -
    /// a query change kills a still-flying page answer; Stamp records the invalidation clock at issue time.
    /// </summary>
    public readonly record struct SearchRequest(int Generation, string Query,
        int Skip, long Stamp);

    /// <summary>
    /// One in-flight suggestions fetch bound to (generation, stamp) - Stamp records
    /// the invalidation clock at issue time so revoked rows cannot slip in late.
    /// </summary>
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Auto)]
    public readonly record struct SuggestionRequest(int Generation, long Stamp);

    /// <summary>Per-uid cache entry - resolved profiles and explicit "not available" answers share one slot; only one fetch at a time.</summary>
    private sealed class ProfileEntry
    {
        public PublicProfileDto? Dto;
        public bool Resolved;
        public bool Loading;
        public int Generation;
        public DateTime FetchedAtUtc;
    }

    private readonly Lock _lock = new();
    private string _query = string.Empty;
    private IReadOnlyList<PublicProfileSummaryDto> _results = [];
    private bool _searchLoading;
    private bool _searchFailed;
    private bool _searchHasMore;
    private int _generation;
    /// <summary>Server rows consumed by the held pages - the paging position, decoupled from the VISIBLE row count.</summary>
    private int _position;
    /// <summary>The random pick shown while no search is committed - own slot so a query reset never fights it.</summary>
    private IReadOnlyList<PublicProfileSummaryDto> _suggestions = [];
    private bool _suggestionsLoading;
    private bool _suggestionsFailed;
    /// <summary>A suggestions fetch landed at least once (empty pool included) - the tab stops asking until invalidated.</summary>
    private bool _suggestionsResolved;
    private int _suggestionsGeneration;
    /// <summary>
    /// Monotonic clock for every invalidation/override - requests bind its value at issue time;
    /// an answer only filters rows stamped after its issue stamp.
    /// </summary>
    private long _stamp;
    /// <summary>Uids revoked after their stamp - late answers drop them, fresh requests see through to post-revoke truth.</summary>
    private readonly Dictionary<string, long> _invalidatedUidStamps = new(StringComparer.Ordinal);
    /// <summary>FIFO order for _invalidatedUidStamps - evicts the oldest revoke so the bound never drops all protection at once.</summary>
    private readonly Queue<string> _invalidatedOrder = new();
    /// <summary>Last locally-confirmed follow flag per uid, stamped - late answers cannot regress a confirmed toggle.</summary>
    private readonly Dictionary<string, (bool Following, long Stamp)> _followOverrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProfileEntry> _profiles = new(StringComparer.Ordinal);

    /// <summary>The dedicated Following feed - separate items and cursor.</summary>
    public CommunityFeedStore FollowingFeed { get; } = new();

    /// <summary>The query whose results are currently held.</summary>
    public string Query
    {
        get { lock (_lock) { return _query; } }
    }

    /// <summary>Results for Query - an immutable snapshot list that is only replaced, so callers can read between frames safely.</summary>
    public IReadOnlyList<PublicProfileSummaryDto> Results
    {
        get { lock (_lock) { return _results; } }
    }

    public bool SearchLoading
    {
        get { lock (_lock) { return _searchLoading; } }
    }

    /// <summary>The last search request failed - distinct from a legitimately empty result so the UI can offer retry.</summary>
    public bool SearchFailed
    {
        get { lock (_lock) { return _searchFailed; } }
    }

    /// <summary>A follow-up page exists - the server proved it via the +1 row beyond the page size.</summary>
    public bool SearchHasMore
    {
        get { lock (_lock) { return _searchHasMore; } }
    }

    /// <summary>Server rows consumed so far - the position the next page continues from.</summary>
    public int SearchPosition
    {
        get { lock (_lock) { return _position; } }
    }

    /// <summary>The held random pick - immutable snapshot like Results.</summary>
    public IReadOnlyList<PublicProfileSummaryDto> Suggestions
    {
        get { lock (_lock) { return _suggestions; } }
    }

    public bool SuggestionsLoading
    {
        get { lock (_lock) { return _suggestionsLoading; } }
    }

    /// <summary>The last suggestions fetch failed - the surface offers a retry.</summary>
    public bool SuggestionsFailed
    {
        get { lock (_lock) { return _suggestionsFailed; } }
    }

    /// <summary>A suggestions answer landed (empty pool counts) - fetching stays lazy after that.</summary>
    public bool SuggestionsResolved
    {
        get { lock (_lock) { return _suggestionsResolved; } }
    }

    /// <summary>Begins a suggestions fetch - refused while one is in flight.</summary>
    public bool TryBeginSuggestions(out SuggestionRequest request)
    {
        lock (_lock)
        {
            if (_suggestionsLoading)
            {
                request = default;
                return false;
            }
            _suggestionsGeneration++;
            _suggestionsLoading = true;
            _suggestionsFailed = false;
            request = new SuggestionRequest(_suggestionsGeneration, _stamp);
            return true;
        }
    }

    /// <summary>Applies the fetched pick - dropped when a newer fetch or an invalidation superseded it.</summary>
    public void ApplySuggestions(SuggestionRequest request,
        List<PublicProfileSummaryDto> rows)
    {
        lock (_lock)
        {
            if (request.Generation != _suggestionsGeneration) return;
            _suggestions = StampFilter(rows, request.Stamp);
            _suggestionsResolved = true;
        }
    }

    /// <summary>Marks the bound fetch failed - held rows survive, the surface flags retryable state.</summary>
    public void ApplySuggestionsFailure(SuggestionRequest request)
    {
        lock (_lock)
        {
            if (request.Generation != _suggestionsGeneration) return;
            _suggestionsFailed = true;
            _suggestionsResolved = true;
        }
    }

    public void EndSuggestions(SuggestionRequest request)
    {
        lock (_lock)
        {
            if (request.Generation != _suggestionsGeneration) return;
            _suggestionsLoading = false;
        }
    }

    /// <summary>
    /// Starts a fresh search -
    /// a changed query resets paging and bumps the generation so a still-flying answer cannot repopulate the list.
    /// </summary>
    public bool TryBeginSearch(string query, out SearchRequest request)
    {
        lock (_lock)
        {
            var changed = !string.Equals(query, _query, StringComparison.Ordinal);
            if (changed || !_searchLoading)
            {
                if (changed)
                {
                    _query = query;
                    _followOverrides.Clear();
                }
                _generation++;
                _results = [];
                _position = 0;
                _searchHasMore = false;
                _searchFailed = false;
                _searchLoading = true;
                request = new SearchRequest(_generation, query, 0, _stamp);
                return true;
            }
            request = default;
            return false;
        }
    }

    /// <summary>
    /// Begins the next page - refused while in flight, after failure, or at the end.
    /// The continuation is the consumed server-row SearchPosition, not the visible count.
    /// </summary>
    public bool TryBeginSearchPage(out SearchRequest request)
    {
        lock (_lock)
        {
            if (_searchLoading || _searchFailed || !_searchHasMore
                || string.IsNullOrEmpty(_query))
            {
                request = default;
                return false;
            }
            _searchLoading = true;
            request = new SearchRequest(_generation, _query, _position, _stamp);
            return true;
        }
    }

    /// <summary>
    /// Begins a silent revalidation of the visible result set - chunked requests cover every held row;
    /// refused while anything is in flight.
    /// </summary>
    public bool TryBeginSearchRefresh(out SearchRequest request)
    {
        lock (_lock)
        {
            if (_searchLoading || string.IsNullOrEmpty(_query)
                || _position == 0)
            {
                request = default;
                return false;
            }
            _searchLoading = true;
            request = new SearchRequest(_generation, _query, -1, _stamp);
            return true;
        }
    }

    /// <summary>
    /// Replaces the visible set with its revalidated truth - revoked rows vanish, avatars re-mask,
    /// follow flags resync to the newer of server answer and confirmed override.
    /// </summary>
    public void ApplySearchRefresh(SearchRequest request,
        List<PublicProfileSummaryDto> results, bool hasMore)
    {
        lock (_lock)
        {
            if (request.Generation != _generation
                || !string.Equals(request.Query, _query, StringComparison.Ordinal)
                || request.Skip != -1) return;
            _results = StampFilter(results, request.Stamp);
            _position = _results.Count;
            _searchHasMore = hasMore;
        }
    }

    /// <summary>Applies a search page - dropped when the query moved on or the generation went stale; stamped-revoked rows are filtered.</summary>
    public void ApplySearch(SearchRequest request,
        List<PublicProfileSummaryDto> results, bool hasMore)
    {
        lock (_lock)
        {
            if (request.Generation != _generation
                || !string.Equals(request.Query, _query, StringComparison.Ordinal)
                || request.Skip != _position) return;
            if (results.Count > 0)
            {
                var filtered = StampFilter(results, request.Stamp);
                var merged = new List<PublicProfileSummaryDto>(_results.Count + filtered.Count);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in _results) { merged.Add(r); seen.Add(r.User.UID); }
                foreach (var r in filtered)
                {
                    if (seen.Add(r.User.UID)) merged.Add(r);
                }
                _results = merged;
            }
            _position += results.Count;
            _searchHasMore = hasMore;
        }
    }

    /// <summary>
    /// Marks the bound request failed - page failures keep the visible rows and flag retryable state;
    /// first-page failures flag the whole surface.
    /// </summary>
    public void ApplySearchFailure(SearchRequest request)
    {
        lock (_lock)
        {
            if (request.Generation != _generation
                || !string.Equals(request.Query, _query, StringComparison.Ordinal)) return;
            _searchFailed = true;
            _searchHasMore = false;
        }
    }

    public void EndSearch(SearchRequest request)
    {
        lock (_lock)
        {
            if (request.Generation != _generation) return;
            _searchLoading = false;
        }
    }

    /// <summary>The cached profile entry, if any - Resolved=false means the fetch has not landed; Resolved+Dto=null means "not available".</summary>
    public (bool Resolved, PublicProfileDto? Dto) Profile(string uid)
    {
        lock (_lock)
        {
            return _profiles.TryGetValue(uid, out var e)
                ? (e.Resolved, e.Dto) : (false, null);
        }
    }

    /// <summary>Whether a fetch for uid may start - nothing in flight and the entry is unresolved or past the TTL.</summary>
    public bool ShouldFetchProfile(string uid, DateTime utcNow)
    {
        lock (_lock)
        {
            if (!_profiles.TryGetValue(uid, out var e)) return true;
            if (e.Loading) return false;
            return !e.Resolved || utcNow - e.FetchedAtUtc >= ProfileTtl;
        }
    }

    /// <summary>Begins a profile fetch; the returned generation binds the response so a stale answer cannot overwrite an invalidate.</summary>
    public int BeginProfileFetch(string uid)
    {
        lock (_lock)
        {
            var e = Entry(uid);
            e.Loading = true;
            return e.Generation;
        }
    }

    /// <summary>
    /// Applies a profile response; null = "not available". Stale generations are discarded;
    /// a confirmed toggle cannot be regressed by an older wire flag.
    /// </summary>
    public void ApplyProfile(string uid, int generation, PublicProfileDto? dto,
        DateTime utcNow)
    {
        lock (_lock)
        {
            var e = Entry(uid);
            if (generation != e.Generation) return;
            if (dto != null && _followOverrides.TryGetValue(uid, out var o))
            {
                dto = dto with { Following = o.Following };
            }
            e.Dto = dto;
            e.Resolved = true;
            e.FetchedAtUtc = utcNow;
        }
    }

    public void EndProfileFetch(string uid, int generation)
    {
        lock (_lock)
        {
            var e = Entry(uid);
            if (generation != e.Generation) return;
            e.Loading = false;
        }
    }

    /// <summary>
    /// Optimistically flips the follow flag on a cached entry and matching search rows;
    /// rolls back on failure. The stamped override also rewrites the flag inside late search answers.
    /// </summary>
    public void SetFollowFlag(string uid, bool following)
    {
        lock (_lock)
        {
            _followOverrides[uid] = (following, ++_stamp);
            if (_profiles.TryGetValue(uid, out var e) && e.Dto != null)
            {
                // The caller's own edge moves the target's follower count by
                // exactly one - bump it optimistically; a successful call
                // invalidates and the refetch lands the authoritative number.
                e.Dto = e.Dto with
                {
                    Following = following,
                    FollowerCount = e.Dto.FollowerCount is { } fc
                        ? Math.Max(0, fc + (following ? 1 : -1))
                        : null
                };
            }
            _results = MapRow(_results, uid,
                r => r with { Following = following });
            _suggestions = MapRow(_suggestions, uid,
                r => r with { Following = following });
        }
    }

    /// <summary>
    /// Revocation invalidation (push, block, sharing off, disable): drops the profile entry, removes warm rows,
    /// stamps the uid against re-insertion, invalidates the following feed.
    /// </summary>
    public void InvalidateProfile(string uid)
    {
        lock (_lock)
        {
            var e = Entry(uid);
            e.Generation++;
            e.Dto = null;
            e.Resolved = false;
            e.Loading = false;
            _invalidatedUidStamps[uid] = ++_stamp;
            _invalidatedOrder.Enqueue(uid);
            while (_invalidatedOrder.Count > 64)
            {
                _invalidatedUidStamps.Remove(_invalidatedOrder.Dequeue());
            }
            _results = _results.Count == 0
                ? _results
                : _results.Where(r => !string.Equals(r.User.UID, uid,
                    StringComparison.Ordinal)).ToList();
            _suggestions = _suggestions.Count == 0
                ? _suggestions
                : _suggestions.Where(r => !string.Equals(r.User.UID, uid,
                    StringComparison.Ordinal)).ToList();
        }
        FollowingFeed.Invalidate();
    }

    /// <summary>
    /// Follow-state invalidation (local confirm): drops the profile entry and the following feed but keeps the People row -
    /// a follow toggle never revokes search eligibility.
    /// </summary>
    public void InvalidateProfileData(string uid)
    {
        lock (_lock)
        {
            var e = Entry(uid);
            e.Generation++;
            e.Dto = null;
            e.Resolved = false;
            e.Loading = false;
        }
        FollowingFeed.Invalidate();
    }

    /// <summary>
    /// Clears the search surface without a follow-up fetch - unlike TryBeginSearch it leaves no request latched,
    /// so SearchLoading cannot stick on a closed surface.
    /// </summary>
    public void ClearSearch()
    {
        lock (_lock)
        {
            _generation++;
            _query = string.Empty;
            _results = [];
            _position = 0;
            _searchLoading = false;
            _searchFailed = false;
            _searchHasMore = false;
            _followOverrides.Clear();
        }
    }

    /// <summary>Drops everything - search, profiles and the following feed; reconnect, account switch and manual refresh go through here.</summary>
    public void InvalidateAll()
    {
        lock (_lock)
        {
            _generation++;
            _stamp++;
            _results = [];
            _position = 0;
            _searchLoading = false;
            _searchFailed = false;
            _searchHasMore = false;
            _invalidatedUidStamps.Clear();
            _invalidatedOrder.Clear();
            _followOverrides.Clear();
            _suggestionsGeneration++;
            _suggestions = [];
            _suggestionsLoading = false;
            _suggestionsFailed = false;
            _suggestionsResolved = false;
            foreach (var e in _profiles.Values)
            {
                e.Generation++;
                e.Dto = null;
                e.Resolved = false;
                e.Loading = false;
            }
        }
        FollowingFeed.Invalidate();
    }

    /// <summary>
    /// Filters rows stamped-revoked after the request issued and applies stamped follow overrides -
    /// the newer of wire answer and confirmed toggle wins.
    /// </summary>
    private List<PublicProfileSummaryDto> StampFilter(
        List<PublicProfileSummaryDto> rows, long requestStamp)
    {
        var filtered = new List<PublicProfileSummaryDto>(rows.Count);
        foreach (var r in rows)
        {
            if (_invalidatedUidStamps.TryGetValue(r.User.UID, out var s)
                && s > requestStamp) continue;
            filtered.Add(_followOverrides.TryGetValue(r.User.UID, out var o)
                && o.Stamp > requestStamp
                ? r with { Following = o.Following } : r);
        }
        return filtered;
    }

    private static IReadOnlyList<PublicProfileSummaryDto> MapRow(
        IReadOnlyList<PublicProfileSummaryDto> rows, string uid,
        Func<PublicProfileSummaryDto, PublicProfileSummaryDto> map)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (string.Equals(rows[i].User.UID, uid, StringComparison.Ordinal))
            {
                var next = new List<PublicProfileSummaryDto>(rows);
                next[i] = map(next[i]);
                return next;
            }
        }
        return rows;
    }

    private ProfileEntry Entry(string uid)
    {
        if (!_profiles.TryGetValue(uid, out var e))
        {
            e = new ProfileEntry();
            _profiles[uid] = e;
        }
        return e;
    }
}
