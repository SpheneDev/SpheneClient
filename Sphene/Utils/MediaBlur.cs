using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Sphene.Utils;

/// <summary>
/// Produces genuinely blurred image payloads - the lightbox preview path decodes the shipped
/// thumbnail once, applies a real Gaussian blur on the pixels and serves the result as its own
/// cached texture instead of stacking offset draws to fake softness.
/// </summary>
public static class MediaBlur
{
    /// <summary>
    /// Decodes a base64 image, blurs it and re-encodes as WebP - null when the payload is not
    /// a readable image (caller keeps its own fallback). Sigma scales with the smaller edge so
    /// thumbs of any size land at the same "vaguely guessable" level.
    /// </summary>
    public static byte[]? BlurBase64Image(string? base64)
    {
        if (string.IsNullOrEmpty(base64))
        {
            return null;
        }
        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return null;
        }
        try
        {
            using var image = Image.Load<Rgba32>(raw);
            var sigma = Math.Clamp(Math.Min(image.Width, image.Height) / 13f, 4f, 32f);
            image.Mutate(x => x.GaussianBlur(sigma));
            using var ms = new MemoryStream();
            image.SaveAsWebp(ms, new WebpEncoder { Quality = 80 });
            return ms.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
