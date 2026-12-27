using System;
using System.Numerics;

namespace Sphene.Helpers.Emoji;

/// <summary>
/// Display size for a chat GIF:
/// aspect-fit inside a maximum box of MaxWidth x MaxHeight logical pixels at the current UI scale - never upscales,
/// shrinks further when the available column is narrower.
/// </summary>
public static class GifFit
{
    /// <summary>Maximum rendered width at scale 1.0 (owner requirement).</summary>
    public const float MaxWidth = 320f;

    /// <summary>Maximum rendered height at scale 1.0 (owner requirement).</summary>
    public const float MaxHeight = 220f;

    /// <summary>
    /// Drawn size for a srcW x srcH source inside an availWidth column at the UI scale -
    /// portrait sources get the transposed box; invalid sources yield a placeholder.
    /// </summary>
    public static Vector2 Fit(int srcW, int srcH, float availWidth, float scale = 1f)
    {
        // Orientation-aware box: landscape fits 320x220,
        // portrait gets the transposed 220x320 so a tall GIF keeps readable width - max dimension and area stay identical,
        // so size is bounded either way.
        var portrait = srcH > srcW;
        var boxW = MathF.Min((portrait ? MaxHeight : MaxWidth) * scale,
            MathF.Max(1f, availWidth));
        var boxH = (portrait ? MaxWidth : MaxHeight) * scale;
        if (srcW <= 0 || srcH <= 0)
        {
            var s = MathF.Min(boxW, MathF.Min(boxH, 96f * scale));
            return new Vector2(s, s);
        }
        var factor = MathF.Min(boxW / srcW, boxH / srcH);
        // Never enlarge: sources smaller than the box keep their size.
        factor = MathF.Min(factor, 1f);
        return new Vector2(MathF.Max(1f, srcW * factor), MathF.Max(1f, srcH * factor));
    }
}
