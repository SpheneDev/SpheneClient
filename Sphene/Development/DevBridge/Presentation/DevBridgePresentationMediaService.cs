using System.Security.Cryptography;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using System.Text.Json;
using Sphene.DevBridge.Contracts;
using Sphene.Services;

namespace Sphene.Development.DevBridge.Presentation;

/// <summary>
/// Cache-only presentation media boundary. Registers only media referenced by
/// presentation snapshots. Owner/approved media may use the already cached real
/// bytes in memory; unapproved third-party imagery is replaced by deterministic
/// abstract synthetic media. Profile media is never marked as replay-storage safe.
/// </summary>
internal sealed class DevBridgePresentationMediaService
{
    private const long MaxMediaBytes = 2L * 1024L * 1024L;
    private const long MaxFontAtlasBytes = 16L * 1024L * 1024L;
    private const int MaxReferencedMedia = 128;
    private readonly System.Threading.Lock _lock = new();
    private readonly List<RegisteredMedia> _references = [];
    private readonly Dictionary<string, byte[]> _syntheticCache = new(StringComparer.Ordinal);

    public PresentationMediaSet RegisterProfileMedia(string? uid, bool isOwner, SpheneProfileData? profile)
    {
        if (profile == null) return PresentationMediaSet.Empty;
        var allowActual = DevBridgePresentationPolicy.AllowsMedia(uid, isOwner);
        var key = PresentationSanitizer.Pseudonym(uid);
        return new PresentationMediaSet(
            RegisterOne(key, "avatar", profile.Base64ProfilePicture, allowActual),
            RegisterOne(key, "banner", profile.Base64BannerImage, allowActual),
            RegisterOne(key, "row", profile.Base64RowImage, allowActual));
    }

    public DevBridgeMediaEntryDto[] ManifestEntries()
    {
        lock (_lock)
        {
            return _references.Select(x => new DevBridgeMediaEntryDto(
                x.Hash,
                x.FileName,
                x.ContentType,
                x.Bytes.Length,
                x.AllowReplayStorage,
                x.ReferenceMetadataJson)).ToArray();
        }
    }


    public string? RegisterProductionReference(byte[] pngBytes, ProductionReferenceMetadata metadata)
    {
        if (pngBytes.Length == 0 || pngBytes.Length > MaxMediaBytes) return null;
        var validationErrors = ProductionReferenceContract.Validate(metadata);
        if (validationErrors.Length != 0) return null;
        var hash = Convert.ToHexString(SHA256.HashData(pngBytes), 0, 20);
        var metadataJson = JsonSerializer.Serialize(metadata, ProductionReferenceContract.JsonOptions);
        return Register(new RegisteredMedia(
            hash,
            "production-compactui-" + hash[..10] + ".png",
            "image/png",
            pngBytes.ToArray(),
            AllowReplayStorage: false,
            ReferenceMetadataJson: metadataJson)) ? hash : null;
    }

    /// <summary>Registers a live font-atlas texture PNG. Font atlases exceed
    /// the regular profile-media bound and are flagged memory-only (never
    /// persisted into replay storage).</summary>
    public string? RegisterFontAtlasTexture(byte[] pngBytes, int textureIndex)
    {
        if (pngBytes.Length == 0 || pngBytes.Length > MaxFontAtlasBytes) return null;
        var hash = Convert.ToHexString(SHA256.HashData(pngBytes), 0, 20);
        var media = new RegisteredMedia(
            hash,
            "font-atlas-" + textureIndex + "-" + hash[..10] + ".png",
            "image/png",
            pngBytes.ToArray(),
            AllowReplayStorage: false,
            ReferenceMetadataJson: null);
        lock (_lock)
        {
            // The slot key is stable across atlas bakes - replace the slot's
            // previous entry so every re-bake cannot grow the registry into
            // MaxReferencedMedia and trigger first-font-atlas eviction of a
            // still-referenced texture.
            var slotPrefix = "font-atlas-" + textureIndex + "-";
            var slotIndex = _references.FindIndex(x => x.FileName.StartsWith(slotPrefix, StringComparison.Ordinal));
            if (slotIndex >= 0)
            {
                _references[slotIndex] = media;
                return hash;
            }
        }
        return Register(media) ? hash : null;
    }

    /// <summary>Drops registered font-atlas textures whose hash is not in the
    /// keep set. Called after each font bake so stale bake entries cannot grow
    /// the registry into the cap, where the eviction fallback would drop a
    /// still-referenced texture.</summary>
    public void PruneFontAtlasTexturesExcept(IReadOnlySet<string> keepHashes)
    {
        lock (_lock)
        {
            _references.RemoveAll(x =>
                x.FileName.StartsWith("font-atlas-", StringComparison.Ordinal)
                && !keepHashes.Contains(x.Hash));
        }
    }

    public bool TryGetMedia(string hash, out byte[] bytes, out string contentType)
    {
        lock (_lock)
        {
            var match = _references.FirstOrDefault(x => string.Equals(x.Hash, hash, StringComparison.Ordinal));
            if (match != null)
            {
                bytes = match.Bytes.ToArray();
                contentType = match.ContentType;
                return true;
            }
        }
        bytes = [];
        contentType = "application/octet-stream";
        return false;
    }

    public void ClearSessionMedia()
    {
        lock (_lock)
        {
            _references.Clear();
            _syntheticCache.Clear();
        }
    }

    private string? RegisterOne(string key, string kind, string? base64, bool allowActual)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;
        byte[] bytes;
        var synthetic = false;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return null;
        }
        if (!allowActual)
        {
            bytes = SyntheticImage(key + ":" + kind, kind);
            synthetic = true;
        }
        if (bytes.Length == 0 || bytes.Length > MaxMediaBytes) return null;
        var hash = Convert.ToHexString(SHA256.HashData(bytes), 0, 20);
        return Register(new RegisteredMedia(
            hash,
            (synthetic ? "synthetic-" : "profile-") + hash[..10] + "-" + kind + ".png",
            synthetic ? "image/png" : ContentTypeForBytes(bytes),
            bytes,
            AllowReplayStorage: synthetic)) ? hash : null;
    }

    private bool Register(RegisteredMedia media)
    {
        lock (_lock)
        {
            var index = _references.FindIndex(x => string.Equals(x.Hash, media.Hash, StringComparison.Ordinal));
            if (index >= 0)
            {
                _references[index] = media;
                return true;
            }
            // Production references mint a fresh hash per capture. Keeping only
            // the newest one prevents the churned entries from filling the
            // registry and starving essential media like font atlases.
            if (!string.IsNullOrWhiteSpace(media.ReferenceMetadataJson))
            {
                var referenceIndex = _references.FindIndex(x => !string.IsNullOrWhiteSpace(x.ReferenceMetadataJson));
                if (referenceIndex >= 0)
                {
                    _references[referenceIndex] = media;
                    return true;
                }
            }
            if (_references.Count < MaxReferencedMedia)
            {
                _references.Add(media);
                return true;
            }
            if (media.FileName.StartsWith("font-atlas-", StringComparison.Ordinal))
            {
                var atlasIndex = _references.FindIndex(x => x.FileName.StartsWith("font-atlas-", StringComparison.Ordinal));
                if (atlasIndex >= 0)
                {
                    _references[atlasIndex] = media;
                    return true;
                }
            }
            return false;
        }
    }

    private byte[] SyntheticImage(string key, string kind)
    {
        lock (_lock)
        {
            if (_syntheticCache.TryGetValue(key, out var cached)) return cached;
        }
        var seed = DevBridgePresentationPolicy.Hash(key);
        var (width, height) = kind switch
        {
            "banner" => (512, 160),
            "row" => (512, 64),
            _ => (128, 128),
        };
        using var image = new Image<Rgba32>(width, height);
        var c1 = seed[0] / 255f;
        var c2 = seed[1] / 255f;
        var c3 = seed[2] / 255f;
        var cx = 0.25f + (seed[3] % 50) / 100f;
        var cy = 0.25f + (seed[4] % 50) / 100f;
        var radius = 0.20f + (seed[5] % 24) / 100f;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var nx = width <= 1 ? 0f : (float)x / (width - 1);
                var ny = height <= 1 ? 0f : (float)y / (height - 1);
                var wave = 0.5f + 0.5f * MathF.Sin((nx * (seed[6] % 5 + 2) + ny * (seed[7] % 4 + 1)) * MathF.PI);
                var dx = nx - cx;
                var dy = ny - cy;
                var dist = MathF.Sqrt(dx * dx + dy * dy);
                var glow = MathF.Max(0f, 1f - dist / radius);
                var r = (byte)Math.Clamp((int)(35 + 150 * c1 * wave + 55 * glow), 0, 255);
                var g = (byte)Math.Clamp((int)(45 + 150 * c2 * (1f - ny) + 50 * glow), 0, 255);
                var b = (byte)Math.Clamp((int)(65 + 165 * c3 * nx + 35 * glow), 0, 255);
                image[x, y] = new Rgba32(r, g, b, 255);
            }
        }
        using var stream = new MemoryStream();
        image.SaveAsPng(stream);
        var bytes = stream.ToArray();
        lock (_lock)
        {
            if (_syntheticCache.Count < 96) _syntheticCache[key] = bytes;
        }
        return bytes;
    }

    private static string ContentTypeForBytes(byte[] bytes)
        => bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 ? "image/png"
            : bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 ? "image/jpeg"
            : bytes.Length >= 6 && bytes[0] == 0x47 && bytes[1] == 0x49 ? "image/gif"
            : bytes.Length >= 12 && bytes[8] == 0x57 && bytes[9] == 0x45 ? "image/webp"
            : "image/png";

    private sealed record RegisteredMedia(string Hash, string FileName, string ContentType, byte[] Bytes, bool AllowReplayStorage, string? ReferenceMetadataJson = null);
}

