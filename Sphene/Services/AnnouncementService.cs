using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.API.Dto.Announcement;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration.Models;
using Sphene.WebAPI;
using System.Net.Http;

namespace Sphene.Services;

/// <summary>
/// Session cache for server announcements - fetched once on demand/reconnect,
/// live-invalidated by pushes (last-known stays visible until swap).
/// Images resolve via GetCachedImage (http(s) + media:{hash}).
/// </summary>
public class AnnouncementService : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly ApiController _apiController;
    private readonly RemoteImageCache _imageCache;
    private readonly CommunityMediaClientService? _communityMedia;
    private readonly SessionContentGate _sessionContentGate;
    private readonly Lock _lock = new();
    private List<AnnouncementDto> _items = [];
    private List<AnnouncementDto> _staffItems = [];
    private bool _loading;
    private bool _requested;
    private bool _staffRequested;

    public AnnouncementService(ILogger<AnnouncementService> logger,
        SpheneMediator mediator, ApiController apiController, HttpClient httpClient,
        string cacheDirectory, SessionContentGate sessionContentGate,
        CommunityMediaClientService? communityMedia = null)
        : base(logger, mediator)
    {
        _apiController = apiController;
        _communityMedia = communityMedia;
        _sessionContentGate = sessionContentGate;
        _imageCache = new RemoteImageCache(logger, httpClient,
            Path.Combine(cacheDirectory, "announcement-media"));
        Mediator.Subscribe<SessionContentWipedMessage>(this, (_) => ClearSessionState());
        Mediator.Subscribe<HubReconnectedMessage>(this, (_) => Invalidate());
        Mediator.Subscribe<HubClosedMessage>(this, (_) => Invalidate());
        Mediator.Subscribe<AnnouncementPublishedMessage>(this, OnPublished);
        Mediator.Subscribe<AnnouncementsChangedMessage>(this, (_) => Invalidate());
    }

    /// <summary>Pinned-first, newest-next snapshot - empty until the first refresh lands.</summary>
    public IReadOnlyList<AnnouncementDto> Items
    {
        get
        {
            lock (_lock)
            {
                return _items;
            }
        }
    }

    /// <summary>
    /// Staff list - every live announcement incl. drafts, for the admin surfaces;
    /// empty for non-staff callers (the server returns [] anyway).
    /// </summary>
    public IReadOnlyList<AnnouncementDto> StaffItems
    {
        get
        {
            lock (_lock)
            {
                return _staffItems;
            }
        }
    }

    /// <summary>True while a fetch is in flight.</summary>
    public bool IsLoading
    {
        get { lock (_lock) { return _loading; } }
    }

    /// <summary>Kicks a fetch the first time a news surface renders (idempotent) - safe to call every frame, deduped against in-flight requests.</summary>
    public void EnsureRequested()
    {
        if (!_apiController.IsConnected)
        {
            return;
        }
        lock (_lock)
        {
            if (_requested || _loading)
            {
                return;
            }
            _requested = true;
        }
        _ = Refresh();
    }

    /// <summary>
    /// Kicks the staff fetch for admin surfaces (idempotent, safe every frame) -
    /// only call it when the connection actually reports staff; the server returns [] for anyone else.
    /// </summary>
    public void EnsureStaffRequested()
    {
        if (!_apiController.IsConnected)
        {
            return;
        }
        lock (_lock)
        {
            if (_staffRequested || _loading)
            {
                return;
            }
            _staffRequested = true;
        }
        _ = RefreshStaff();
    }

    /// <summary>Marks both lists stale and refetches - the last-known items stay visible until the swap; a hard clear only happens on shutdown.</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _requested = false;
            _staffRequested = false;
        }
        // Kick the refetch only when a hub exists -
        // on close/disconnect the items stay stale-visible until the reconnect invalidation refires.
        if (_apiController.IsConnected)
        {
            _ = Refresh();
        }
    }

    /// <summary>Development-only workbench seed for already-authorized live presentation state - the production client never calls this path.</summary>
    internal void DevSeed(IReadOnlyList<AnnouncementDto> items,
        IReadOnlyList<AnnouncementDto> staffItems)
    {
        lock (_lock)
        {
            _items = items.ToList();
            _staffItems = staffItems.ToList();
            _requested = true;
            _staffRequested = true;
            _loading = false;
        }
    }

    /// <summary>Fetches the feed; dedupes concurrent calls.</summary>
    public async Task Refresh()
    {
        // Last-line guard: hub invocation throws before the connection exists -
        // callers stay pending and retry through ensure-paths.
        if (!_apiController.IsConnected)
        {
            return;
        }
        lock (_lock)
        {
            if (_loading)
            {
                return;
            }
            _loading = true;
        }
        var generation = _sessionContentGate.Generation;
        try
        {
            var items = await _apiController.GetAnnouncements().ConfigureAwait(false);
            lock (_lock)
            {
                if (generation != _sessionContentGate.Generation) return;
                _items = items;
                // A completed fetch satisfies the lazy ensure-path too - without this a change push would refetch twice.
                _requested = true;
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Announcement fetch failed");
        }
        finally
        {
            lock (_lock)
            {
                _loading = false;
            }
        }
    }

    /// <summary>Fetches the staff list; dedupes concurrent calls.</summary>
    public async Task RefreshStaff()
    {
        if (!_apiController.IsConnected)
        {
            return;
        }
        lock (_lock)
        {
            if (_loading)
            {
                return;
            }
            _loading = true;
        }
        var generation = _sessionContentGate.Generation;
        try
        {
            var items = await _apiController.AdminGetAnnouncements().ConfigureAwait(false);
            lock (_lock)
            {
                if (generation != _sessionContentGate.Generation) return;
                _staffItems = items;
                _staffRequested = true;
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Announcement staff fetch failed");
        }
        finally
        {
            lock (_lock)
            {
                _loading = false;
            }
        }
    }

    /// <summary>
    /// Cached bytes for a remote image URL or media:{hash} - first call starts the fetch and returns null; persisted on disk.
    /// Unknown schemes never fetch.
    /// </summary>
    public byte[]? GetCachedImage(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }
        if (url.StartsWith("media:", StringComparison.Ordinal))
        {
            return _communityMedia?.TryGetBytes(url[6..]);
        }
        if (!(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
              || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        return _imageCache.Get(url);
    }

    /// <summary>Session-content wipe - drops both lists so no previous-account announcement stays visible.</summary>
    private void ClearSessionState()
    {
        lock (_lock)
        {
            _requested = false;
            _staffRequested = false;
            _loading = false;
            _items = [];
            _staffItems = [];
        }
    }

    /// <summary>A publish landed - toast into the real inbox and refresh the cache.</summary>
    private void OnPublished(AnnouncementPublishedMessage msg)
    {
        Invalidate();
        Mediator.Publish(new NotificationMessage(
            $"Announcement: {msg.Announcement.Title}",
            string.IsNullOrWhiteSpace(msg.Announcement.Summary)
                ? "New announcement published."
                : msg.Announcement.Summary,
            NotificationType.Info));
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _requested = false;
            _staffRequested = false;
            _items = [];
            _staffItems = [];
        }
        _imageCache.Clear();
        return Task.CompletedTask;
    }
}
