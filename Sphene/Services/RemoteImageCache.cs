using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace Sphene.Services;

/// <summary>
/// Memory + disk cache for remote image payloads (changelog banners,
/// announcement media). The first call for a URL starts the resolution
/// and returns null; later calls serve the bytes once they landed.
/// Disk writes are atomic (tmp + move) and the directory is pruned by
/// last-write time - a corrupt or stale file just means one extra fetch.
/// </summary>
internal sealed class RemoteImageCache
{
    private const int MaxDiskEntries = 256;

    private readonly ILogger _logger;
    private readonly HttpClient _httpClient;
    private readonly string? _directory;
    private readonly ConcurrentDictionary<string, byte[]?> _cache = new(StringComparer.Ordinal);

    public RemoteImageCache(ILogger logger, HttpClient httpClient, string? directory)
    {
        _logger = logger;
        _httpClient = httpClient;
        _directory = directory;
    }

    /// <summary>Cached bytes for <paramref name="url"/> - null while the
    /// resolution (disk seed or fetch) is still running. Safe to call every
    /// frame; misses dedupe into a single background task.</summary>
    public byte[]? Get(string url)
    {
        if (_cache.TryGetValue(url, out var cached))
        {
            return cached;
        }
        if (!_cache.TryAdd(url, null))
        {
            return _cache.TryGetValue(url, out cached) ? cached : null;
        }
        _ = Task.Run(() => ResolveAsync(url));
        return null;
    }

    /// <summary>Drops every memory entry; disk seeds refill on next read.</summary>
    public void Clear()
        => _cache.Clear();

    private async Task ResolveAsync(string url)
    {
        try
        {
            var path = _directory == null ? null : PathFor(url);
            if (path != null && File.Exists(path))
            {
                var disk = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
                if (disk.Length > 0)
                {
                    _cache[url] = disk;
                    return;
                }
            }
            var bytes = await _httpClient.GetByteArrayAsync(url).ConfigureAwait(false);
            _cache[url] = bytes;
            if (path != null)
            {
                await StoreAsync(path, bytes).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Remote image fetch failed: {url}", url);
            // keep the null marker - a dead URL must not refetch every frame
        }
    }

    private async Task StoreAsync(string path, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(_directory!);
            var tmp = path + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
            Prune();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Remote image store failed: {path}", path);
        }
    }

    private string PathFor(string url)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        return Path.Combine(_directory!, hash + ".img");
    }

    private void Prune()
    {
        try
        {
            var files = new DirectoryInfo(_directory!).EnumerateFiles("*.img")
                .OrderBy(f => f.LastWriteTimeUtc).ToList();
            for (var i = 0; i + MaxDiskEntries < files.Count; i++)
            {
                files[i].Delete();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Remote image cache prune failed");
        }
    }
}
