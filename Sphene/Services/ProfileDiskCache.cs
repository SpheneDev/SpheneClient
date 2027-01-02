using Sphene.API.Dto.User;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Sphene.Services;

/// <summary>
/// Persistent warm-start cache for profile payloads - two JSON docs per user, write-through on fetch;
/// atomic tmp+move writes. The active directory resolves per call: while a session is bound the
/// provider hands out the per-account dir under {config}/usercontent/...; unbound calls fall back to
/// the legacy shared {config}/profile-cache. Missing entries are copied forward from the legacy dir
/// once per (dir, uid) so existing installs warm-start the per-account stores.
/// </summary>
internal sealed class ProfileDiskCache
{
    /// <summary>Combined file cap (profile + extras) - pruned oldest-first by last write on store so the directory stays bounded.</summary>
    private const int MaxEntries = 512;

    private readonly ILogger _logger;
    private readonly string _legacyDirectory;
    private readonly Func<string?> _accountDirectoryProvider;
    private readonly ConcurrentDictionary<string, int> _writtenHashes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _seedAttempts = new(StringComparer.Ordinal);

    public ProfileDiskCache(ILogger logger, string pluginConfigDirectory,
        Func<string?> accountDirectoryProvider)
    {
        _logger = logger;
        _legacyDirectory = Path.Combine(pluginConfigDirectory, "profile-cache");
        _accountDirectoryProvider = accountDirectoryProvider;
    }

    /// <summary>Last persisted profile payload for the uid - null when nothing is cached or the file cannot be read.</summary>
    public UserProfileDto? TryLoadProfile(string uid)
        => TryLoad<UserProfileDto>(ResolvePath(uid, ".profile.json"));

    /// <summary>Last persisted gallery/blog extras for the uid.</summary>
    public UserProfileExtrasDto? TryLoadExtras(string uid)
        => TryLoad<UserProfileExtrasDto>(ResolvePath(uid, ".extras.json"));

    /// <summary>Write-through after a successful fetch - skipped when the serialized payload matches the last write.</summary>
    public void StoreProfile(UserProfileDto dto)
    {
        var dir = CurrentDirectory();
        Store(PathFor(dir, dto.User.UID, ".profile.json"), dir, dto);
    }

    public void StoreExtras(string uid, UserProfileExtrasDto dto)
    {
        var dir = CurrentDirectory();
        Store(PathFor(dir, uid, ".extras.json"), dir, dto);
    }

    private string CurrentDirectory() => _accountDirectoryProvider() ?? _legacyDirectory;

    private string ResolvePath(string uid, string suffix)
    {
        var dir = CurrentDirectory();
        var path = PathFor(dir, uid, suffix);
        if (!string.Equals(dir, _legacyDirectory, StringComparison.Ordinal) && !File.Exists(path))
            SeedFromLegacy(dir, uid, suffix, path);
        return path;
    }

    /// <summary>One lazy copy-forward per (dir, uid, suffix) - pruned files are not re-seeded.</summary>
    private void SeedFromLegacy(string dir, string uid, string suffix, string target)
    {
        if (!_seedAttempts.TryAdd(dir + "|" + uid + suffix, 0)) return;
        try
        {
            var legacy = PathFor(_legacyDirectory, uid, suffix);
            if (!File.Exists(legacy)) return;
            Directory.CreateDirectory(dir);
            File.Copy(legacy, target, overwrite: false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Profile disk cache legacy seed failed: {uid}", uid);
        }
    }

    private static string PathFor(string directory, string uid, string suffix)
    {
        var chars = uid.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsLetterOrDigit(chars[i])) chars[i] = '_';
        }
        return Path.Combine(directory, new string(chars) + suffix);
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

    private void Store<T>(string path, string directory, T dto) where T : class
    {
        try
        {
            var json = JsonSerializer.Serialize(dto);
            if (_writtenHashes.TryGetValue(path, out var hash)
                && hash == json.GetHashCode(StringComparison.Ordinal))
            {
                return;
            }
            Directory.CreateDirectory(directory);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
            _writtenHashes[path] = json.GetHashCode(StringComparison.Ordinal);
            Prune(directory);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Profile disk cache write failed: {path}", path);
        }
    }

    private void Prune(string directory)
    {
        try
        {
            var files = new DirectoryInfo(directory).EnumerateFiles("*.json")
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
