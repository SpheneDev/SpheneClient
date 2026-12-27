using System.Numerics;
using System.Runtime.InteropServices;

namespace Sphene.Services;

/// <summary>
/// Per-plate tuning values resolved from nameplate settings and distance presets. Offsets apply per line;
/// scales are multipliers, GfdMaskOffset is px.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PlateTune(Vector2 TitleOffset, Vector2 NameOffset, float PitchMul, float AdvanceMul, Vector2 Edge,
    float IconMaskScale, float IconSize, float GfdMaskScale, Vector2 GfdMaskOffset);
