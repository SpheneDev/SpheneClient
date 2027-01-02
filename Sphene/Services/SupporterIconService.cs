using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using Sphene.API.Dto.User;
using Sphene.WebAPI;

namespace Sphene.Services;

public sealed class SupporterIconService : IDisposable
{
    public const string BuiltInHaloId = "builtin:sphene-halo";
    public const string BuiltInHaloName = "Sphene Halo";

    private enum IconLoadState { Loading, Failed, Ready }

    private sealed class SupporterIconEntry
    {
        public IconLoadState State = IconLoadState.Loading;
        public SupporterAnimatedIcon? Icon;
        public byte[]? SourceBytes;
    }

    private const int MaxIconDimension = 512;
    private const int MaxIconFrames = 64;
    private const float DefaultFrameDelaySeconds = 0.1f;
    private static readonly TimeSpan CatalogTtl = TimeSpan.FromSeconds(60);

    private readonly ApiController _apiController;
    private readonly ITextureProvider _textureProvider;
    private readonly ILogger<SupporterIconService> _logger;
    private readonly System.Threading.Lock _iconsLock = new();
    private readonly Dictionary<string, SupporterIconEntry> _icons = new(StringComparer.OrdinalIgnoreCase);
    private List<SupporterIconInfoDto> _catalog = [];
    private DateTime _catalogFetchedAtUtc = DateTime.MinValue;
    private Task? _catalogTask;
    private bool _disposed;
    private int _generation;

    public SupporterIconService(ApiController apiController, ITextureProvider textureProvider,
        ILogger<SupporterIconService> logger, SessionContentGate sessionContentGate)
    {
        _apiController = apiController;
        _textureProvider = textureProvider;
        _logger = logger;
        sessionContentGate.RegisterWipe(nameof(SupporterIconService), ClearSessionState);
    }

    public IReadOnlyList<SupporterIconInfoDto> GetCatalog()
    {
        EnsureCatalog();
        return _catalog;
    }

    public SupporterAnimatedIcon? GetIcon(string? iconId)
    {
        if (string.IsNullOrWhiteSpace(iconId) || _disposed)
            return null;

        lock (_iconsLock)
        {
            if (_icons.TryGetValue(iconId, out var existing))
                return existing.Icon;

            var entry = new SupporterIconEntry();
            _icons[iconId] = entry;
            _ = LoadIconAsync(iconId, entry, Volatile.Read(ref _generation));
            return null;
        }
    }

    /// <summary>The exact source bytes the icon was loaded from (webp/gif/png),
    /// or null while loading or when the fetch failed. Development-bridge only
    /// consumer: transports byte-identical icon content to the workbench.</summary>
    public bool TryGetIconSourceBytes(string? iconId, out byte[]? bytes)
    {
        bytes = null;
        if (string.IsNullOrWhiteSpace(iconId)) return false;
        lock (_iconsLock)
        {
            if (!_icons.TryGetValue(iconId, out var entry) || entry.SourceBytes is not { Length: > 0 })
                return false;
            bytes = entry.SourceBytes;
            return true;
        }
    }

    public bool IsIconKnown(string? iconId)
    {
        if (string.IsNullOrWhiteSpace(iconId) || IsBuiltInHalo(iconId))
            return true;
        var catalog = GetCatalog();
        for (var i = 0; i < catalog.Count; i++)
        {
            if (string.Equals(catalog[i].Id, iconId, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Recognizes the client-bundled supporter icon identifier.</summary>
    public static bool IsBuiltInHalo(string? iconId)
        => string.Equals(iconId, BuiltInHaloId, StringComparison.OrdinalIgnoreCase);

    private void EnsureCatalog()
    {
        var now = DateTime.UtcNow;
        if (_disposed || _catalogTask != null || now - _catalogFetchedAtUtc < CatalogTtl)
            return;

        var generation = Volatile.Read(ref _generation);
        _catalogTask = Task.Run(async () =>
        {
            try
            {
                var catalog = await _apiController.SupporterGetIcons().ConfigureAwait(false);
                if (generation == Volatile.Read(ref _generation))
                    _catalog = catalog;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[SupporterIcons] Catalog fetch failed");
            }
            finally
            {
                _catalogFetchedAtUtc = DateTime.UtcNow;
                _catalogTask = null;
            }
        });
    }

    private async Task LoadIconAsync(string iconId, SupporterIconEntry entry, int generation)
    {
        try
        {
            var bytes = IsBuiltInHalo(iconId)
                ? await Task.Run(ReadBuiltInHalo).ConfigureAwait(false)
                : await _apiController.SupporterGetIconFile(iconId).ConfigureAwait(false);
            var icon = bytes == null || bytes.Length == 0 ? null : await DecodeIconAsync(bytes).ConfigureAwait(false);
            lock (_iconsLock)
            {
                if (_disposed || generation != _generation)
                {
                    icon?.Dispose();
                    return;
                }
                entry.Icon = icon;
                entry.SourceBytes = bytes;
                entry.State = icon == null ? IconLoadState.Failed : IconLoadState.Ready;
            }
            _logger.LogDebug("[SupporterIcons] Loaded {iconId}: {state} ({frames} frames)", iconId, entry.State, icon?.FrameCount ?? 0);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[SupporterIcons] Failed to load icon {iconId}", iconId);
            lock (_iconsLock)
            {
                entry.State = IconLoadState.Failed;
            }
        }
    }

    private static byte[]? ReadBuiltInHalo()
    {
        var assembly = typeof(SupporterIconService).Assembly;
        var name = Array.Find(assembly.GetManifestResourceNames(),
            n => n.EndsWith("images.supporter_halo.webp", StringComparison.OrdinalIgnoreCase));
        if (name == null)
            return null;
        using var stream = assembly.GetManifestResourceStream(name);
        if (stream == null)
            return null;
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    private async Task<SupporterAnimatedIcon?> DecodeIconAsync(byte[] bytes)
    {
        using var image = Image.Load<Rgba32>(bytes);
        var frameWidth = image.Width;
        var frameHeight = image.Height;
        if (frameWidth <= 0 || frameHeight <= 0 || frameWidth > MaxIconDimension || frameHeight > MaxIconDimension)
            return null;

        var frameCount = Math.Clamp(image.Frames.Count, 1, MaxIconFrames);
        var durations = new float[frameCount];
        using var atlas = new Image<Rgba32>(frameWidth * frameCount, frameHeight);
        var framePixels = new Rgba32[frameWidth * frameHeight];
        for (var i = 0; i < frameCount; i++)
        {
            var frame = image.Frames[i];
            durations[i] = GetFrameDelaySeconds(frame);
            frame.CopyPixelDataTo(framePixels);
            var xOffset = i * frameWidth;
            atlas.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < frameHeight; y++)
                {
                    framePixels.AsSpan(y * frameWidth, frameWidth)
                        .CopyTo(accessor.GetRowSpan(y).Slice(xOffset, frameWidth));
                }
            });
        }

        using var stream = new MemoryStream();
        await atlas.SaveAsPngAsync(stream).ConfigureAwait(false);
        var wrap = await _textureProvider.CreateFromImageAsync(stream.ToArray()).ConfigureAwait(false);
        return new SupporterAnimatedIcon(wrap, frameWidth, frameHeight, durations);
    }

    private static float GetFrameDelaySeconds(ImageFrame<Rgba32> frame)
    {
        var gif = frame.Metadata.GetGifMetadata();
        if (gif != null && gif.FrameDelay > 0)
            return gif.FrameDelay / 100f;
        var webp = frame.Metadata.GetWebpMetadata();
        if (webp != null && webp.FrameDelay > 0)
            return webp.FrameDelay / 1000f;
        return DefaultFrameDelaySeconds;
    }

    /// <summary>Session-content wipe - drops catalog + loaded icons; in-flight loads discard their results.</summary>
    private void ClearSessionState()
    {
        if (_disposed)
            return;
        Interlocked.Increment(ref _generation);
        lock (_iconsLock)
        {
            foreach (var entry in _icons.Values)
            {
                entry.Icon?.Dispose();
                entry.Icon = null;
            }
            _icons.Clear();
        }
        _catalog = [];
        _catalogFetchedAtUtc = DateTime.MinValue;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (_iconsLock)
        {
            foreach (var entry in _icons.Values)
            {
                entry.Icon?.Dispose();
                entry.Icon = null;
            }
            _icons.Clear();
        }
    }
}
