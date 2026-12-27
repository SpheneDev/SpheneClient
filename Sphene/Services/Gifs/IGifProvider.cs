using System.Threading;
using System.Threading.Tasks;

namespace Sphene.Services.Gifs;

/// <summary>
/// Pluggable GIF backend - implementations own endpoint shape, key delivery, filtering, allowlist, attribution.
/// Providers never combine (terms).
/// </summary>
public interface IGifProvider
{
    /// <summary>Short stable id persisted inside the sealed payload ("klipy").</summary>
    string ProviderId { get; }

    /// <summary>Attribution display name ("KLIPY").</summary>
    string DisplayName { get; }

    /// <summary>Search-box placeholder required by the provider's attribution rules.</summary>
    string SearchPlaceholder { get; }

    /// <summary>Footer attribution text required by the provider's guidelines.</summary>
    string AttributionText { get; }

    /// <summary>Server-granted GIF capability AND a provider key - when false the UI must not expose GIF search.</summary>
    bool IsConfigured { get; }

    /// <summary>Whether the user consented to contacting the external provider.</summary>
    bool ConsentGiven { get; }

    /// <summary>Whether search/fetch can run right now.</summary>
    bool Available { get; }

    /// <summary>Provider is actively rate-limiting (test keys cap at 100 req/h).</summary>
    bool RateLimited { get; }

    /// <summary>Rolling 60-minute usage counters for the diagnostics view - local-only, never authoritative global key usage.</summary>
    GifApiMetrics.Snapshot Usage { get; }

    /// <summary>Keyword search; <paramref name="page"/> is a zero-based page index.</summary>
    Task<GifPage> SearchAsync(string query, int page, CancellationToken ct);

    /// <summary>Trending page used as the picker's empty-query state.</summary>
    Task<GifPage> TrendingAsync(int page, CancellationToken ct);

    /// <summary>Keyword search in the provider's sticker catalog - same paging contract as SearchAsync; items carry GifItem.IsSticker.</summary>
    Task<GifPage> SearchStickersAsync(string query, int page, CancellationToken ct);

    /// <summary>Trending sticker page for the sticker picker's empty state.</summary>
    Task<GifPage> TrendingStickersAsync(int page, CancellationToken ct);

    /// <summary>Resolves one item's metadata by id (received messages).</summary>
    Task<GifItem?> GetByIdAsync(string id, CancellationToken ct);

    /// <summary>Preview rendition bytes (picker cells) - memory only.</summary>
    Task<byte[]?> FetchPreviewBytesAsync(GifItem item, CancellationToken ct);

    /// <summary>Full media bytes for rendering - memory only, never persisted.</summary>
    Task<byte[]?> FetchGifBytesAsync(GifItem item, CancellationToken ct);

    /// <summary>Reports a share/send event to the provider (fire-and-forget).</summary>
    void RegisterShare(GifItem item);
}
