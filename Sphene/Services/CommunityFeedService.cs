using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;
using Sphene.Services.Mediator;
using Sphene.WebAPI;

namespace Sphene.Services;

/// <summary>Session cache for the aggregated community feed - fetched on demand/reconnect, never polled; requests bind to the generation.</summary>
public class CommunityFeedService : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly ApiController _apiController;
    private readonly CommunityFeedStore _store = new();
    private readonly CommunityFeedStore _forYouStore = new();

    public CommunityFeedService(ILogger<CommunityFeedService> logger,
        SpheneMediator mediator, ApiController apiController)
        : base(logger, mediator)
    {
        _apiController = apiController;
        Mediator.Subscribe<SessionContentWipedMessage>(this, (_) =>
        {
            _store.Invalidate();
            _forYouStore.Invalidate();
        });
        Mediator.Subscribe<HubReconnectedMessage>(this, (_) => Invalidate());
        Mediator.Subscribe<HubClosedMessage>(this, (_) => Invalidate());
        Mediator.Subscribe<CommunityChangedMessage>(this, (msg) =>
        {
            var change = msg.Community;
            if (change.ReactionsOnly) ActivityChanged();
            else Invalidate();
        });
        Mediator.Subscribe<UserReactionChangedMessage>(this, _ => ActivityChanged());
        Mediator.Subscribe<CommunityReactionWrittenMessage>(this, _ => ActivityChanged());
        Mediator.Subscribe<ClearProfileDataMessage>(this, (_) => Invalidate());
        // Follow/unfollow changes the eligible set (followed shells feed public events) - a cached result,
        // including an empty one, must re-resolve against the new set.
        Mediator.Subscribe<SyncshellFavoritesChangedMessage>(this, (_) => Invalidate());
        // A follow edge changes For You's candidate set AND its author boost - mark stale,
        // keep visible rows, let the next ensure refetch silently.
        Mediator.Subscribe<PublicFollowChangedMessage>(this, (_) => _forYouStore.Refresh());
    }

    /// <summary>Newest-first snapshot of the feed. Empty until the first refresh lands.</summary>
    public IReadOnlyList<SyncshellCommunityFeedItemDto> Items => _store.Items;

    /// <summary>True while a fetch is in flight.</summary>
    public bool IsLoading => _store.IsLoading;

    /// <summary>Another page is available via <see cref="LoadMoreAsync"/>.</summary>
    public bool HasMore => _store.HasMore;

    /// <summary>The last first-page fetch failed - visible items stay up and the feed surfaces a retry instead of the plain empty state.</summary>
    public bool RefreshFailed => _store.RefreshFailed;

    /// <summary>The last LoadMoreAsync failed - items and cursor are untouched, so the same page can be retried.</summary>
    public bool PageFailed => _store.PageFailed;

    /// <summary>When the last first-page payload landed - MinValue while the feed has never loaded.</summary>
    public DateTime LastRefreshedUtc => _store.LastAppliedUtc;

    /// <summary>Earliest eligible upcoming event for the highlight tile, resolved server-side independent of feed paging.</summary>
    public SyncshellCommunityFeedItemDto? NextEvent => _store.NextEvent;

    /// <summary>Kicks the next-event lookup on first highlight render - generation-bound, so a profile switch discards stale responses.</summary>
    public void EnsureNextEventRequested()
    {
        if (!_store.ShouldRequestNextEvent(DateTime.UtcNow))
        {
            return;
        }
        _store.MarkNextEventRequested();
        _ = LoadNextEvent();
    }

    /// <summary>Missed-push revalidation window - pushes keep the feed fresh; a warm page re-pulls silently after this.</summary>
    private static readonly TimeSpan FeedRevalidation = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Kicks a fetch on first feed render (idempotent, deduped against in-flight) and quietly
    /// revalidates a warm feed past the revalidation window - pushes from non-member followed
    /// shells never reach this client, so the window bounds that staleness. After failure the
    /// flag releases under RetryBackoff.
    /// </summary>
    public void EnsureRequested()
    {
        if (!_apiController.IsConnected) return;
        var now = DateTime.UtcNow;
        if (_store.IsStale(now, FeedRevalidation))
        {
            _store.Refresh(); // marks stale, keeps visible items; ReadVisiblePages preserves held depth
        }
        if (!_store.ShouldRequest(now))
        {
            return;
        }
        _store.MarkRequested();
        _ = Refresh();
    }

    /// <summary>
    /// Marks the cache stale;
    /// the next EnsureRequested refetches in the background while the last page stays visible. In-flight responses bound to
    /// the old generation are discarded.
    /// </summary>
    public void Invalidate()
    {
        _store.Refresh();
        _forYouStore.Refresh();
    }

    private void ActivityChanged()
    {
        _store.ActivityChanged(DateTime.UtcNow);
        _forYouStore.ActivityChanged(DateTime.UtcNow);
    }


    /// <summary>Ranked For You rows; empty until the first fetch lands.</summary>
    public IReadOnlyList<SyncshellCommunityFeedItemDto> ForYouItems => _forYouStore.Items;

    /// <summary>True while the ranked fetch is in flight.</summary>
    public bool ForYouLoading => _forYouStore.IsLoading;

    /// <summary>The last For You fetch failed - the tab surfaces retry.</summary>
    public bool ForYouRefreshFailed => _forYouStore.RefreshFailed;

    /// <summary>Same first-touch + revalidation trigger as EnsureRequested, bound to the For You store's own generation.</summary>
    public void EnsureForYouRequested()
    {
        if (!_apiController.IsConnected) return;
        var now = DateTime.UtcNow;
        if (_forYouStore.IsStale(now, FeedRevalidation))
        {
            _forYouStore.Refresh();
        }
        if (!_forYouStore.ShouldRequest(now)) return;
        _forYouStore.MarkRequested();
        _ = RefreshForYou();
    }

    /// <summary>Development-only workbench seed for already-authorized live presentation state - the production client never calls this path.</summary>
    internal void DevSeed(IReadOnlyList<SyncshellCommunityFeedItemDto> items,
        bool hasMore, bool refreshFailed, bool pageFailed,
        SyncshellCommunityFeedItemDto? nextEvent,
        IReadOnlyList<SyncshellCommunityFeedItemDto> forYouItems,
        bool forYouRefreshFailed,
        DateTime? lastAppliedUtc = null)
    {
        _store.DevSeed(items, hasMore, refreshFailed, pageFailed, nextEvent, lastAppliedUtc);
        _forYouStore.DevSeed(forYouItems, false, forYouRefreshFailed, false, null, lastAppliedUtc);
    }

    /// <summary>Fetches the ranked slice; dedupes concurrent calls.</summary>
    public async Task RefreshForYou()
    {
        if (!_apiController.IsConnected
            || !_forYouStore.TryBeginRefresh(out var request)) return;
        try
        {
            var page = await _apiController.UserGetForYouFeed(
                new FeedPageRequestDto(Take: 20)).ConfigureAwait(false);
            _forYouStore.ApplyPage(request, page.Items, page.NextCursor);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "For You feed fetch failed");
            _forYouStore.ApplyFailure(request, DateTime.UtcNow);
        }
        finally { _forYouStore.EndRequest(request); }
    }

    /// <summary>Fetches the first page; dedupes concurrent calls.</summary>
    public async Task Refresh()
    {
        if (!_apiController.IsConnected
            || !_store.TryBeginRefresh(out var request)) return;
        try
        {
            await _store.ReadVisiblePages(request, _apiController.GroupGetCommunityFeedPage).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Community feed fetch failed");
            _store.ApplyFailure(request, DateTime.UtcNow);
        }
        finally { _store.EndRequest(request); }
    }

    /// <summary>Appends the next cursor page; no-op at end or in-flight. Dedupes by identity; failed appends keep visible items.</summary>
    public async Task LoadMoreAsync()
    {
        if (!_store.TryBeginPage(out var request)) return;
        try
        {
            var page = await _apiController.GroupGetCommunityFeedPage(
                new FeedPageRequestDto(request.Cursor)).ConfigureAwait(false);
            _store.ApplyPage(request, page.Items, page.NextCursor);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Community feed page fetch failed");
            _store.ApplyFailure(request, DateTime.UtcNow);
        }
        finally { _store.EndRequest(request); }
    }

    /// <summary>
    /// Fetches the true next community event - a single narrow call, not a feed page,
    /// so the result is correct no matter how far the feed has paged.
    /// </summary>
    private async Task LoadNextEvent()
    {
        if (!_store.TryBeginNextEvent(out var generation)) return;
        try
        {
            var ev = await _apiController.GroupGetNextCommunityEvent().ConfigureAwait(false);
            _store.ApplyNextEvent(generation, ev);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Community next-event fetch failed");
            _store.ApplyNextEventFailure(generation, DateTime.UtcNow);
        }
        finally { _store.EndNextEventRequest(generation); }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Invalidate();
        return Task.CompletedTask;
    }
}
