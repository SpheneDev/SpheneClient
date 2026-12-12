using Sphene.API.Dto.User;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Sphene.Services;

/// <summary>
/// Persistent warm-start cache for profile payloads under
/// ConfigDirectory/profile-cache. Each user keeps two JSON documents
/// (profile + extras) written through on every successful fetch, so a
/// restart, reconnect or cache eviction can re-render the last-known
/// avatar/blog instantly while the real fetch runs for freshness.
/// Writes are atomic (tmp + move) and content-hashed to skip no-op
/// rewrites; everything is best-effort - corruption just means a cold
/// start like before.
/// </summary>
internal sealed class ProfileDiskCache
{
    /// <summary>Combined file cap (profile + extras) - pruned oldest-first
    /// by last write on store so the directory stays bounded.</summary>
    private const int MaxEntries = 512;

    private readonly ILogger _logger;
    private readonly string _directory;
    private readonly ConcurrentDictionary<string, int> _writtenHashes = new(StringComparer.Ordinal);

    public ProfileDiskCache(ILogger logger, string pluginConfigDirectory)
    {
        _logger = logger;
        _directory = Path.Combine(pluginConfigDirectory, "profile-cache");
    }

    /// <summary>Last persisted profile payload for the uid - null when
    /// nothing is cached or the file cannot be read.</summary>
    public UserProfileDto? TryLoadProfile(string uid)
        => TryLoad<UserProfileDto>(PathFor(uid, ".profile.json"));

    /// <summary>Last persisted gallery/blog extras for the uid.</summary>
    public UserProfileExtrasDto? TryLoadExtras(string uid)
        => TryLoad<UserProfileExtrasDto>(PathFor(uid, ".extras.json"));

    /// <summary>Write-through after a successful fetch - skipped when the
    /// serialized payload matches the last write.</summary>
    public void StoreProfile(UserProfileDto dto)
        => Store(PathFor(dto.User.UID, ".profile.json"), dto);

    public void StoreExtras(string uid, UserProfileExtrasDto dto)
        => Store(PathFor(uid, ".extras.json"), dto);

    private string PathFor(string uid, string suffix)
    {
        var chars = uid.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsLetterOrDigit(chars[i])) chars[i] = '_';
        }
        return Path.Combine(_directory, new string(chars) + suffix);
    }

    private T? TryLoad<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Profile disk cache read failed: {path}", path);
            return null;
        }
    }

    private void Store<T>(string path, T dto) where T : class
    {
        try
        {
            var json = JsonSerializer.Serialize(dto);
            if (_writtenHashes.TryGetValue(path, out var hash)
                && hash == json.GetHashCode(StringComparison.Ordinal))
            {
                return;
            }
            Directory.CreateDirectory(_directory);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
            _writtenHashes[path] = json.GetHashCode(StringComparison.Ordinal);
            Prune();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Profile disk cache write failed: {path}", path);
        }
    }

    private void Prune()
    {
        try
        {
            var files = new DirectoryInfo(_directory).EnumerateFiles("*.json")
                .OrderBy(f => f.LastWriteTimeUtc).ToList();
            for (var i = 0; i + MaxEntries < files.Count; i++)
            {
                files[i].Delete();
                _writtenHashes.TryRemove(files[i].FullName, out _);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Profile disk cache prune failed");
        }
    }
}
