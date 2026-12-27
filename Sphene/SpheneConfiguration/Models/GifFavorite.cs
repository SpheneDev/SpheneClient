namespace Sphene.SpheneConfiguration.Models;

/// <summary>
/// One pinned GIF reference - rendition URLs + dimensions so it previews/sends without a provider lookup;
/// media bytes never persisted (provider terms).
/// </summary>
public sealed class GifFavorite
{
    public string Provider { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string PreviewUrl { get; set; } = string.Empty;
    public string MediaUrl { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>Sticker catalog entry vs GIF - keeps favorites in the matching picker tab; older entries default to GIF.</summary>
    public bool IsSticker { get; set; }
}
