using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Sphene.API.Dto.Group;
using Sphene.API.Routes;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration;
using Sphene.Utils;
using Sphene.WebAPI;
using Sphene.WebAPI.Files;

namespace Sphene.Services;

/// <summary>
/// Client half of the community media pipeline - hash, upload, local cache for file-server images;
/// the media GET is anonymous by design.
/// </summary>
public sealed class CommunityMediaClientService : DisposableMediatorSubscriberBase
{
    private const long MaxImageBytes = 2 * 1024 * 1024;
    /// <summary>Per-request ceiling - a stalled CDN GET must not park for the HttpClient default (~100s) while the image stays blank.</summary>
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(20);
    /// <summary>Transient failure cooldown before the same hash retries.</summary>
    private static readonly TimeSpan TransientRetryAfter = TimeSpan.FromSeconds(15);
    /// <summary>Missing/unauthorized media cooldown - content-addressed hashes don't reappear server-side, so 404/403 stays negative a while.</summary>
    private static readonly TimeSpan PermanentRetryAfter = TimeSpan.FromMinutes(10);
    /// <summary>404 retry window - shorter than PermanentRetryAfter because media legitimately lands moments after the announcing push.</summary>
    private static readonly TimeSpan MissingRetryAfter = TimeSpan.FromSeconds(90);
    /// <summary>Fallback when a 429 carries no Retry-After header.</summary>
    private static readonly TimeSpan RateLimitRetryAfter = TimeSpan.FromSeconds(60);

    private readonly FileTransferOrchestrator _orchestrator;
    private readonly SpheneConfigService _configService;
    private readonly ConcurrentDictionary<string, Task<string?>> _pendingDownloads
        = new(StringComparer.Ordinal);
    /// <summary>One-shot marker so a missing CDN base only logs once per hash instead of every frame.</summary>
    private readonly ConcurrentDictionary<string, byte> _noCdnLogged
        = new(StringComparer.Ordinal);
    /// <summary>
    /// Negative cache -
    /// hash -> retry-not-before; keeps failed media from restarting a request on every frame while still allowing recovery
    /// once the cooldown elapses.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _negativeCache
        = new(StringComparer.Ordinal);

    public CommunityMediaClientService(ILogger<CommunityMediaClientService> logger,
        SpheneMediator mediator, FileTransferOrchestrator orchestrator,
        SpheneConfigService configService)
        : base(logger, mediator)
    {
        _orchestrator = orchestrator;
        _configService = configService;
        Mediator.Subscribe<SessionContentWipedMessage>(this, (_) =>
        {
            _negativeCache.Clear();
            _noCdnLogged.Clear();
        });
        Mediator.Subscribe<HubReconnectedMessage>(this, (_) => ResetFailures());
        Mediator.Subscribe<ConnectedMessage>(this, (_) => ResetFailures());
    }

    /// <summary>SHA-256 -> first-20-bytes hex - byte-identical to the server CommunityMediaService.ComputeMediaHash and the FileCache.Hash scheme.</summary>
    public static string ComputeMediaHash(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes), 0, 20);

    /// <summary>Local cache dir for downloaded community media (content-addressed, immutable).</summary>
    private string CacheDir => Path.Combine(_configService.Current.CacheFolder ?? Path.GetTempPath(),
        "community-media");

    /// <summary>
    /// Uploads raw image bytes to community/media/{hash} (raw + SHA-256, not the mod pipeline's LZ4/SHA-1). Returns the hash;
    /// null on failure or channel down.
    /// </summary>
    public async Task<string?> UploadImageAsync(byte[] bytes, string? contentType,
        CancellationToken ct = default)
    {
        if (!_orchestrator.IsInitialized || _orchestrator.FilesCdnUri == null) return null;
        if (bytes.Length == 0 || bytes.Length > MaxImageBytes) return null;

        var hash = ComputeMediaHash(bytes);
        try
        {
            var target = new UriBuilder(
                new Uri(_orchestrator.FilesCdnUri, $"community/media/{hash}"));
            if (!string.IsNullOrWhiteSpace(contentType))
            {
                target.Query = $"contentType={Uri.EscapeDataString(contentType)}";
            }
            using var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var response = await _orchestrator.SendRequestAsync(HttpMethod.Post,
                target.Uri, content, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    Directory.CreateDirectory(CacheDir);
                    await File.WriteAllBytesAsync(Path.Combine(CacheDir, hash), bytes, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "Community media cache seed failed · {hash}", hash);
                }
                return hash;
            }
            Logger.LogWarning("Community media upload failed · {hash} · {status}", hash, response.StatusCode);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Community media upload error · {hash}", hash);
            return null;
        }
    }

    /// <summary>Decode + upload a base64 image - shared by every profile-avatar write path.</summary>
    public Task<string?> UploadBase64ImageAsync(string base64, string? contentType,
        CancellationToken ct = default)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return Task.FromResult<string?>(null);
        }
        return UploadImageAsync(bytes, contentType, ct);
    }

    /// <summary>Locally cached file for a hash - kicks the background download on first miss; null while absent, callers fall back to base64.</summary>
    public string? TryGetLocalFile(string? hash)
    {
        if (string.IsNullOrEmpty(hash) || hash.Length != 40) return null;
        var path = Path.Combine(CacheDir, hash);
        if (File.Exists(path)) return path;
        if (_negativeCache.TryGetValue(hash, out var retryNotBefore)
            && retryNotBefore > DateTimeOffset.UtcNow)
        {
            return null;
        }
        if (_orchestrator.FilesCdnUri != null)
        {
            _ = _pendingDownloads.GetOrAdd(hash, h => DownloadAsync(h));
        }
        else if (_noCdnLogged.TryAdd(hash, 0))
        {
            Logger.LogDebug("Community media fetch skipped · {hash} · FilesCdnUri unavailable", hash);
        }
        return null;
    }

    /// <summary>Drops negative-cache entries - called on reconnect so media that failed while offline can retry immediately.</summary>
    internal IReadOnlyList<(string Hash, string Path, long SizeBytes, DateTimeOffset LastWriteUtc)> GetCachedFilesSnapshot()
    {
        try
        {
            if (!Directory.Exists(CacheDir)) return [];
            return Directory.EnumerateFiles(CacheDir)
                .Select(f => new FileInfo(f))
                .Where(f => f.Name.Length == 40)
                .Select(f => (f.Name, f.FullName, f.Length, (DateTimeOffset)f.LastWriteTimeUtc))
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    public void ResetFailures()
    {
        _negativeCache.Clear();
    }

    /// <summary>Bytes for <c>SpheneUI.Media.Texture</c> - sync, tiny file, null while downloading.</summary>
    public byte[]? TryGetBytes(string? hash)
    {
        var path = TryGetLocalFile(hash);
        if (path == null) return null;
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Community media read failed · {hash}", hash);
            return null;
        }
    }

    /// <summary>
    /// Async byte resolution for background preloaders - starts or joins the hash download when needed and
    /// performs cache-file reads without occupying the UI thread.
    /// </summary>
    public async Task<byte[]?> GetBytesAsync(string? hash, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(hash) || hash.Length != 40) return null;
        var path = TryGetLocalFile(hash);
        if (path == null)
        {
            if (!_pendingDownloads.TryGetValue(hash, out var download))
            {
                return null;
            }
            try
            {
                _ = await download.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Community media download wait failed · {hash}", hash);
                return null;
            }
            path = TryGetLocalFile(hash);
            if (path == null) return null;
        }
        try
        {
            return await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Community media async read failed · {hash}", hash);
            return null;
        }
    }

    private async Task<string?> DownloadAsync(string hash)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Logger.LogDebug("Community media fetch start · {hash}", hash);
        try
        {
            var uri = new Uri(_orchestrator.FilesCdnUri!, $"community/media/{hash}");
            using var cts = new CancellationTokenSource(DownloadTimeout);
            var response = await _orchestrator.SendRequestAsync(HttpMethod.Get, uri,
                cts.Token, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var cooldown = response.StatusCode switch
                {
                    HttpStatusCode.NotFound => MissingRetryAfter,
                    HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => PermanentRetryAfter,
                    HttpStatusCode.TooManyRequests => response.Headers.RetryAfter?.Delta
                        ?? RateLimitRetryAfter,
                    _ => TransientRetryAfter,
                };
                _negativeCache[hash] = DateTimeOffset.UtcNow + cooldown;
                Logger.LogDebug("Community media GET {hash} · {status} · {ms}ms · retry in {cooldown}s",
                    hash, (int)response.StatusCode, sw.ElapsedMilliseconds, cooldown.TotalSeconds);
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            if (bytes.Length == 0 || !string.Equals(ComputeMediaHash(bytes), hash, StringComparison.Ordinal))
            {
                _negativeCache[hash] = DateTimeOffset.UtcNow + PermanentRetryAfter;
                Logger.LogDebug("Community media {hash} rejected · {bytes}b · content hash mismatch",
                    hash, bytes.Length);
                return null;
            }

            Directory.CreateDirectory(CacheDir);
            var path = Path.Combine(CacheDir, hash);
            await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
            _negativeCache.TryRemove(hash, out _);
            Logger.LogDebug("Community media {hash} downloaded · {bytes}b · {ms}ms",
                hash, bytes.Length, sw.ElapsedMilliseconds);
            return path;
        }
        catch (Exception ex)
        {
            _negativeCache[hash] = DateTimeOffset.UtcNow + TransientRetryAfter;
            Logger.LogDebug(ex, "Community media download failed · {hash} · {ms}ms · retry in {cooldown}s",
                hash, sw.ElapsedMilliseconds, TransientRetryAfter.TotalSeconds);
            return null;
        }
        finally
        {
            _pendingDownloads.TryRemove(hash, out _);
        }
    }
}
