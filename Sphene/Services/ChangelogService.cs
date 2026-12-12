using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Sphene.Services;

/// <summary>
/// Release changelog document cache. The raw JSON persists under
/// ConfigDirectory/changelog-cache.json together with the ETag, so restarts
/// render instantly from the last-known payload while a conditional GET
/// (If-None-Match) revalidates it - a 304 or identical body produces no
/// re-parse and no UI swap; only real content changes land in a new list.
/// Entry images resolve through <see cref="RemoteImageCache"/> (memory +
/// disk) so banners survive restarts as well.
/// </summary>
public sealed class ChangelogService
{
    private readonly ILogger<ChangelogService> _logger;
    private readonly HttpClient _httpClient;
    private readonly string _cacheFilePath;
    private readonly RemoteImageCache _imageCache;
    private const string DefaultUrl = "https://raw.githubusercontent.com/SpheneDev/repo/refs/heads/main/changelogs/sphene.json";
    /// <summary>Minimum gap between HTTP revalidations - opens within the
    /// window serve from memory without a network roundtrip.</summary>
    private const double RevalidateMinIntervalSeconds = 30;

    private readonly Lock _docLock = new();
    private string? _rawJson;
    private string? _etag;
    private List<ReleaseChangelogViewEntry>? _entries;
    private DateTime _fetchedUtc;
    private int _revalidateInFlight;
    private bool _seeded;

    public ChangelogService(ILogger<ChangelogService> logger, HttpClient httpClient,
        string cacheDirectory)
    {
        _logger = logger;
        _httpClient = httpClient;
        _cacheFilePath = Path.Combine(cacheDirectory, "changelog-cache.json");
        _imageCache = new RemoteImageCache(logger, httpClient,
            Path.Combine(cacheDirectory, "changelog-media"));
    }

    private sealed record ChangelogDiskCache(string? ETag, string? Raw, DateTime FetchedUtc);

    /// <summary>Last-known entries without any fetch - the UI renders them
    /// instantly and lets the async path swap in fresher data.</summary>
    public bool TryGetCachedEntries(out List<ReleaseChangelogViewEntry> entries)
    {
        EnsureSeeded();
        lock (_docLock)
        {
            entries = _entries ?? [];
            return _entries != null;
        }
    }

    /// <summary>
    /// Entries for the release list. Returns the cached list immediately
    /// when present (the same instance when the revalidation found no
    /// change - callers can ReferenceEquals-guard their swap); the first
    /// cold call fetches. Every call revalidates once the minimum interval
    /// passed, so changes propagate without a manual refresh.
    /// </summary>
    public async Task<List<ReleaseChangelogViewEntry>> GetChangelogEntriesAsync(CancellationToken ct = default)
    {
        EnsureSeeded();
        List<ReleaseChangelogViewEntry>? cached;
        lock (_docLock)
        {
            cached = _entries;
        }
        if (cached != null)
        {
            await RevalidateAsync(ct).ConfigureAwait(false);
            lock (_docLock)
            {
                return _entries ?? cached;
            }
        }
        return await FetchDocumentAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Changelog text for a single version (startup popup, update check).
    /// Shares the cached document - no extra download.
    /// </summary>
    public async Task<string?> GetChangelogTextForVersionAsync(string version,
        CancellationToken ct = default, bool requireExactVersion = false)
    {
        var entries = await GetChangelogEntriesAsync(ct).ConfigureAwait(false);
        var selected = SelectEntry(entries, version, requireExactVersion);
        if (selected == null)
        {
            if (requireExactVersion)
            {
                _logger.LogDebug("No changelog entry found for version {version}", version);
            }
            else
            {
                _logger.LogWarning("No matching or fallback changelog entry found");
            }
            return null;
        }
        return BuildText(selected);
    }

    /// <summary>Fetches an image referenced by a changelog field (banner,
    /// gallery). Relative paths resolve against the changelog repo; a leading
    /// "repo/" prefix (repo-folder style) is stripped. Cached per URL.</summary>
    public byte[]? GetCachedImage(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        return _imageCache.Get(ResolveImageUrl(url));
    }

    /// <summary>Base URL for repo-relative changelog assets - derived from
    /// the changelog URL's directory (".../changelogs/" → repo root).</summary>
    private static string ResolveImageUrl(string path)
    {
        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }
        var p = path.TrimStart('/');
        if (p.StartsWith("repo/", StringComparison.Ordinal))
        {
            p = p[5..];
        }
        var baseUrl = DefaultUrl.Substring(0,
            DefaultUrl.LastIndexOf("changelogs/", StringComparison.Ordinal));
        return baseUrl + p;
    }

    /// <summary>Seeds the document cache from disk once per session -
    /// synchronous file IO, cheap and only on the first call.</summary>
    private void EnsureSeeded()
    {
        if (_seeded)
        {
            return;
        }
        _seeded = true;
        try
        {
            if (!File.Exists(_cacheFilePath))
            {
                return;
            }
            var doc = JsonSerializer.Deserialize<ChangelogDiskCache>(File.ReadAllText(_cacheFilePath));
            if (doc?.Raw == null)
            {
                return;
            }
            var entries = ParseEntries(doc.Raw);
            if (entries.Count == 0)
            {
                return;
            }
            lock (_docLock)
            {
                _rawJson = doc.Raw;
                _etag = doc.ETag;
                _entries = entries;
                _fetchedUtc = doc.FetchedUtc;
            }
            _logger.LogDebug("Changelog disk seed: {count} entries", entries.Count);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Changelog disk seed failed");
        }
    }

    /// <summary>Conditional revalidation - skips the request inside the
    /// throttle window, dedupes concurrent calls. A 304 or identical body
    /// only refreshes the timestamp; changed bytes re-parse and persist.</summary>
    private async Task RevalidateAsync(CancellationToken ct)
    {
        string? etag;
        lock (_docLock)
        {
            if (DateTime.UtcNow - _fetchedUtc < TimeSpan.FromSeconds(RevalidateMinIntervalSeconds))
            {
                return;
            }
            etag = _etag;
        }
        if (Interlocked.Exchange(ref _revalidateInFlight, 1) != 0)
        {
            return;
        }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, DefaultUrl);
            if (etag != null)
            {
                req.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }
            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotModified)
            {
                lock (_docLock)
                {
                    _fetchedUtc = DateTime.UtcNow;
                }
                return;
            }
            resp.EnsureSuccessStatusCode();
            var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            ApplyDocument(raw, resp.Headers.ETag?.ToString());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Changelog revalidation failed - keeping cached entries");
            lock (_docLock)
            {
                // push the next attempt out so a flaky link does not
                // retry on every single open
                _fetchedUtc = DateTime.UtcNow;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _revalidateInFlight, 0);
        }
    }

    /// <summary>Cold fetch for the very first load - returns the last-known
    /// list when the request fails so callers never see an empty feed.</summary>
    private async Task<List<ReleaseChangelogViewEntry>> FetchDocumentAsync(CancellationToken ct)
    {
        try
        {
            _logger.LogDebug("Fetching release changelog entries from {url}", DefaultUrl);
            using var resp = await _httpClient.GetAsync(DefaultUrl, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            ApplyDocument(raw, resp.Headers.ETag?.ToString());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to fetch or parse release changelog entries");
        }
        lock (_docLock)
        {
            return _entries ?? [];
        }
    }

    /// <summary>Swaps the document when the body actually changed - equal
    /// bytes keep the parsed list (and its image keys) untouched.</summary>
    private void ApplyDocument(string raw, string? etag)
    {
        var changed = false;
        lock (_docLock)
        {
            _fetchedUtc = DateTime.UtcNow;
            if (string.Equals(raw, _rawJson, StringComparison.Ordinal))
            {
                _etag = etag ?? _etag;
            }
            else
            {
                _rawJson = raw;
                _etag = etag;
                _entries = ParseEntries(raw);
                changed = true;
            }
        }
        if (changed)
        {
            _ = Task.Run(() => PersistDocument(raw, etag));
        }
    }

    private void PersistDocument(string raw, string? etag)
    {
        try
        {
            var json = JsonSerializer.Serialize(new ChangelogDiskCache(etag, raw, DateTime.UtcNow));
            var tmp = _cacheFilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _cacheFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Changelog disk persist failed");
        }
    }

    /// <summary>Version matching shared by the text path - exact first,
    /// then normalized equality, then same core version.</summary>
    private static ReleaseChangelogViewEntry? SelectEntry(List<ReleaseChangelogViewEntry> entries,
        string version, bool requireExactVersion)
    {
        var requested = ParseVersionSafe(version);
        ReleaseChangelogViewEntry? normalizedMatch = null;
        ReleaseChangelogViewEntry? coreMatch = null;
        ReleaseChangelogViewEntry? bestBelow = null;
        var bestVersion = new Version(0, 0, 0, 0);
        foreach (var item in entries)
        {
            if (!string.IsNullOrEmpty(item.Version)
                && string.Equals(item.Version, version, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
            var parsed = ParseVersionSafe(item.Version);
            if (requireExactVersion)
            {
                normalizedMatch ??= parsed.Equals(requested) ? item : null;
                coreMatch ??= SameCoreVersion(parsed, requested) ? item : null;
            }
            else if (parsed <= requested && parsed > bestVersion)
            {
                bestVersion = parsed;
                bestBelow = item;
            }
        }
        return requireExactVersion ? normalizedMatch ?? coreMatch : bestBelow;
    }

    private static string BuildText(ReleaseChangelogViewEntry selected)
    {
        var builder = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(selected.Title))
        {
            builder.AppendLine(selected.Title);
        }
        if (!string.IsNullOrWhiteSpace(selected.Description))
        {
            builder.AppendLine(selected.Description);
        }
        if (selected.Changes.Count > 0)
        {
            builder.AppendLine();
            foreach (var change in selected.Changes)
            {
                builder.AppendLine($"• {change.Text}");
                foreach (var subLine in change.Sub)
                {
                    builder.AppendLine($"  • {subLine}");
                }
            }
        }
        return builder.ToString().Trim();
    }

    private static List<ReleaseChangelogViewEntry> ParseEntries(string raw)
    {
        var result = new List<ReleaseChangelogViewEntry>();
        using var jsonDoc = JsonDocument.Parse(raw);
        var root = jsonDoc.RootElement;
        if (!root.TryGetProperty("changelogs", out var changelogs) || changelogs.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in changelogs.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            var entry = new ReleaseChangelogViewEntry();
            entry.Version = item.TryGetProperty("version", out var vProp) && vProp.ValueKind == JsonValueKind.String
                ? vProp.GetString() ?? string.Empty
                : string.Empty;
            entry.Title = item.TryGetProperty("title", out var tProp) && tProp.ValueKind == JsonValueKind.String
                ? (tProp.GetString() ?? string.Empty).Trim()
                : string.Empty;
            entry.Date = item.TryGetProperty("date", out var dateProp) && dateProp.ValueKind == JsonValueKind.String
                ? (dateProp.GetString() ?? string.Empty).Trim()
                : string.Empty;
            entry.Description = item.TryGetProperty("description", out var dProp) && dProp.ValueKind == JsonValueKind.String
                ? (dProp.GetString() ?? string.Empty).Trim()
                : string.Empty;
            entry.IsPrerelease = item.TryGetProperty("isPrerelease", out var prProp) && prProp.ValueKind == JsonValueKind.True;
            // structure v3 · optional presentation fields, all absent-tolerant
            if (item.TryGetProperty("banner", out var bProp) && bProp.ValueKind == JsonValueKind.String)
                entry.Banner = bProp.GetString() ?? string.Empty;
            if (item.TryGetProperty("author", out var aProp) && aProp.ValueKind == JsonValueKind.String)
                entry.Author = aProp.GetString() ?? string.Empty;
            if (item.TryGetProperty("pinned", out var pProp) && pProp.ValueKind == JsonValueKind.True)
                entry.Pinned = true;
            if (item.TryGetProperty("highlights", out var hProp) && hProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in hProp.EnumerateArray())
                {
                    var hv = new ReleaseHighlightView();
                    if (h.TryGetProperty("icon", out var hi) && hi.ValueKind == JsonValueKind.String)
                        hv.Icon = hi.GetString() ?? string.Empty;
                    if (h.TryGetProperty("title", out var ht) && ht.ValueKind == JsonValueKind.String)
                        hv.Title = ht.GetString() ?? string.Empty;
                    if (h.TryGetProperty("text", out var hx) && hx.ValueKind == JsonValueKind.String)
                        hv.Text = hx.GetString() ?? string.Empty;
                    if (hv.Title.Length > 0) entry.Highlights.Add(hv);
                }
            }
            if (item.TryGetProperty("gallery", out var gProp) && gProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in gProp.EnumerateArray())
                {
                    if (g.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(g.GetString()))
                        entry.Gallery.Add(g.GetString()!);
                }
            }
            if (item.TryGetProperty("links", out var lProp) && lProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var l in lProp.EnumerateArray())
                {
                    var lv = new ReleaseLinkView();
                    if (l.TryGetProperty("label", out var ll) && ll.ValueKind == JsonValueKind.String)
                        lv.Label = ll.GetString() ?? string.Empty;
                    if (l.TryGetProperty("url", out var lu) && lu.ValueKind == JsonValueKind.String)
                        lv.Url = lu.GetString() ?? string.Empty;
                    if (lv.Label.Length > 0 && lv.Url.Length > 0) entry.Links.Add(lv);
                }
            }
            ExtractLegacyTitleDate(entry);

            if (item.TryGetProperty("changes", out var changesProp) && changesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var change in changesProp.EnumerateArray())
                {
                    var view = new ReleaseChangeView();
                    if (change.ValueKind == JsonValueKind.String)
                    {
                        var line = change.GetString();
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            view.Text = line!.Trim();
                            entry.Changes.Add(view);
                        }
                    }
                    else if (change.ValueKind == JsonValueKind.Object)
                    {
                        string text = string.Empty;
                        if (change.TryGetProperty("description", out var cdProp) && cdProp.ValueKind == JsonValueKind.String)
                            text = cdProp.GetString() ?? string.Empty;

                        var subLines = new List<string>();
                        var hasSubArray = change.TryGetProperty("sub", out var subProp) && subProp.ValueKind == JsonValueKind.Array;
                        if (hasSubArray)
                            subLines = ParseSubLines(subProp);

                        if (hasSubArray && subLines.Count == 0)
                            continue;

                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            view.Text = text.Trim();
                            foreach (var subLine in subLines)
                            {
                                view.Sub.Add(subLine);
                            }

                            entry.Changes.Add(view);
                        }
                    }
                }
            }

            result.Add(entry);
        }

        // Sort descending by version
        result.Sort((a, b) => ParseVersionSafe(b.Version).CompareTo(ParseVersionSafe(a.Version)));
        return result;
    }

    private static List<string> ParseSubLines(JsonElement subProp)
    {
        var lines = new List<string>();
        foreach (var sub in subProp.EnumerateArray())
        {
            if (sub.ValueKind == JsonValueKind.String)
            {
                var line = sub.GetString();
                if (!string.IsNullOrWhiteSpace(line))
                    lines.Add(line.Trim());
                continue;
            }

            if (sub.ValueKind != JsonValueKind.Object)
                continue;

            if (sub.TryGetProperty("subcategory", out var subcategoryProp) && subcategoryProp.ValueKind == JsonValueKind.String &&
                sub.TryGetProperty("items", out var itemsProp) && itemsProp.ValueKind == JsonValueKind.Array)
            {
                var subcategory = (subcategoryProp.GetString() ?? string.Empty).Trim();
                var addedSubcategoryHeading = false;
                foreach (var item in itemsProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        continue;
                    var itemText = (item.GetString() ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(itemText))
                        continue;

                    if (!string.IsNullOrWhiteSpace(subcategory) && !addedSubcategoryHeading)
                    {
                        lines.Add($"{subcategory}:");
                        addedSubcategoryHeading = true;
                    }

                    lines.Add(itemText);
                }

                continue;
            }

            if (sub.TryGetProperty("description", out var descriptionProp) && descriptionProp.ValueKind == JsonValueKind.String)
            {
                var line = descriptionProp.GetString();
                if (!string.IsNullOrWhiteSpace(line))
                    lines.Add(line.Trim());
            }
        }

        return lines;
    }

    // Legacy v1-era entries carry the date inside the title as "[YY-MM-DD]"
    // or "[YYYY-MM-DD]" - move it into Date and keep only the trailing title.
    private static void ExtractLegacyTitleDate(ReleaseChangelogViewEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Date) || string.IsNullOrWhiteSpace(entry.Title))
            return;
        var t = entry.Title.Trim();
        if (!t.StartsWith('['))
            return;
        var end = t.IndexOf(']');
        if (end <= 1)
            return;
        var parts = t.Substring(1, end - 1).Trim().Split('-');
        if (parts.Length != 3)
            return;
        foreach (var p in parts)
        {
            if (p.Length == 0 || p.Length > 4 || !p.All(char.IsDigit))
            {
                return;
            }
        }
        if (parts[0].Length != 2 && parts[0].Length != 4)
            return;
        var year = parts[0].Length == 2 ? $"20{parts[0]}" : parts[0];
        entry.Date = $"{year}-{parts[1].PadLeft(2, '0')}-{parts[2].PadLeft(2, '0')}";
        entry.Title = t[(end + 1)..].Trim();
    }

    private static bool SameCoreVersion(Version a, Version b)
        => a.Major == b.Major && a.Minor == b.Minor && a.Build == b.Build;

    private static Version ParseVersionSafe(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return new Version(0,0,0,0);
        try
        {
            var clean = v.Trim().TrimStart('v', 'V');
            return new Version(clean);
        }
        catch
        {
            return new Version(0,0,0,0);
        }
    }
}
