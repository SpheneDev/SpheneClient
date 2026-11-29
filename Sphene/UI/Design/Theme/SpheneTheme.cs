using System;

namespace Sphene.UI.Design;

/// <summary>
/// Holds the currently active <see cref="ThemeConfiguration"/> for the Sphene
/// design system. Every token, scope and helper resolves against
/// <see cref="Current"/> · this is the single source of truth for theme state.
/// Replaces the former <c>SpheneTheme.Current</c> static.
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
            // Development builds render window surfaces opaque: translucent
            // surfaces composite over the game scene in production, which makes
            // any pixel comparison against the workbench state non-deterministic
            // (the scene behind the window is unknowable downstream). The stored
            // theme configuration instance is not mutated - comparisons and the
            // synced ThemeJson see the same opaque copy the dev client draws.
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
