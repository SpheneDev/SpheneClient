using System;

namespace Sphene.UI.Design;

/// <summary>
/// Holds the active ThemeConfiguration for the Sphene design system - every token,
/// scope and helper resolves against Current; the single source of truth for theme state.
/// </summary>
public static class SpheneTheme
{
#if SPHENE_DEV_BRIDGE || SPHENE_UI_WORKBENCH
    private static ThemeConfiguration _current = new ThemeConfiguration();

    /// <summary>The active theme. Assigned on startup load and by the theme editor.</summary>
    public static ThemeConfiguration Current
    {
        get => _current;
        set
        {
            // Development builds render window surfaces opaque: translucent surfaces composite over the game scene in production,
            // which would make pixel comparison against workbench state non-deterministic. The stored theme instance is not mutated.
            var clone = value.Clone();
            clone.WindowBg = Opaque(clone.WindowBg);
            clone.CompactWindowBg = Opaque(clone.CompactWindowBg);
            clone.PopupBg = Opaque(clone.PopupBg);
            _current = clone;
        }
    }
#else
    /// <summary>The active theme. Assigned on startup load and by the theme editor.</summary>
    public static ThemeConfiguration Current { get; set; } = new ThemeConfiguration();
#endif

#if SPHENE_DEV_BRIDGE || SPHENE_UI_WORKBENCH
    private static System.Numerics.Vector4 Opaque(System.Numerics.Vector4 color)
        => new(color.X, color.Y, color.Z, 1f);
#endif
}
