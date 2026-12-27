using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace Sphene.UI.Design;

public static partial class SpheneUI
{
    /// <summary>Application-wide layout density profile - Sphene runs a single profile (Compact) in every window.</summary>
    public enum DensityProfile
    {
        /// <summary>The one active profile: tight rows and padding everywhere.</summary>
        Compact,

        /// <summary>Retired - kept so legacy switch arms stay valid; never resolved.</summary>
        Balanced,

        /// <summary>Retired - kept so legacy switch arms stay valid; never resolved.</summary>
        Comfortable,
    }

    /// <summary>
    /// Density scope stack - pushed per window by the base class after Theme.WindowScope().
    /// Semantic Spacing aliases and Metrics remap per profile; raw grid steps never move.
    /// </summary>
    public static class Density
    {
        /// <summary>Style-var multiplier applied in <see cref="DensityProfile.Compact"/>.</summary>
        public const float CompactFactor = 0.75f;

        /// <summary>Style-var multiplier applied in <see cref="DensityProfile.Comfortable"/>.</summary>
        public const float ComfortableFactor = 1.15f;

        private static readonly List<DensityProfile> Scopes = new();

        /// <summary>The active profile - DensityProfile.Compact.</summary>
        public static DensityProfile Current => Scopes.Count > 0 ? Scopes[^1] : DensityProfile.Compact;

        /// <summary>The active profile's style-var multiplier.</summary>
        public static float Factor => Current switch
        {
            DensityProfile.Compact => CompactFactor,
            DensityProfile.Comfortable => ComfortableFactor,
            _ => 1f,
        };

        /// <summary>True in <see cref="DensityProfile.Compact"/> - always.</summary>
        public static bool IsCompact => Current == DensityProfile.Compact;

        /// <summary>True in <see cref="DensityProfile.Comfortable"/> - never.</summary>
        public static bool IsComfortable => Current == DensityProfile.Comfortable;

        /// <summary>Resolves the profile for a window - Sphene only uses DensityProfile.Compact, regardless of window size.</summary>
        public static DensityProfile Resolve(Vector2 windowSizeUnscaled)
            => DensityProfile.Compact;

        /// <summary>
        /// Resolves the current window's profile and pushes it with its style-var pass (called inside Draw);
        /// hands the profile back through resolved for the next frame's PushFrame.
        /// </summary>
        public static IDisposable AutoWindowScope(out DensityProfile resolved)
        {
            resolved = Resolve(ImGui.GetWindowSize() / SpheneUI.Scale);
            return Scope(resolved);
        }

        /// <summary>Pushes an explicit profile (and its style vars) for nested surfaces.</summary>
        public static IDisposable Scope(DensityProfile profile) => new DensityScope(profile, applyVars: true);

        /// <summary>
        /// Pushes a stored profile for the PreDraw -> Draw -> PostDraw span without style vars - the Draw-time AutoWindowScope
        /// owns those; paired with PopFrame.
        /// </summary>
        public static void PushFrame(DensityProfile profile) => Scopes.Add(profile);

        /// <summary>Pops the innermost frame marker pushed by <see cref="PushFrame"/>.</summary>
        public static void PopFrame()
        {
            if (Scopes.Count > 0)
            {
                Scopes.RemoveAt(Scopes.Count - 1);
            }
        }

        private sealed class DensityScope : ThemeStyleScope
        {
            private bool _popped;

            public DensityScope(DensityProfile profile, bool applyVars)
            {
                Scopes.Add(profile);
                var factor = profile switch
                {
                    DensityProfile.Compact => CompactFactor,
                    DensityProfile.Comfortable => ComfortableFactor,
                    _ => 1f,
                };
                if (applyVars && MathF.Abs(factor - 1f) > 0.001f)
                {
                    ApplyVars(factor);
                }
            }

            private void ApplyVars(float factor)
            {
                var style = ImGui.GetStyle();
                static Vector2 Shrink(Vector2 v, float f)
                    => new(MathF.Max(1f, v.X * f), MathF.Max(1f, v.Y * f));
                PushStyleVar(ImGuiStyleVar.ItemSpacing, Shrink(style.ItemSpacing, factor));
                PushStyleVar(ImGuiStyleVar.ItemInnerSpacing, Shrink(style.ItemInnerSpacing, factor));
                PushStyleVar(ImGuiStyleVar.FramePadding, Shrink(style.FramePadding, factor));
                PushStyleVar(ImGuiStyleVar.CellPadding, Shrink(style.CellPadding, factor));
                PushStyleVar(ImGuiStyleVar.IndentSpacing, MathF.Max(1f, style.IndentSpacing * factor));
            }

            protected override void Dispose(bool disposing)
            {
                if (_popped)
                {
                    return;
                }
                _popped = true;
                if (Scopes.Count > 0)
                {
                    Scopes.RemoveAt(Scopes.Count - 1);
                }
                base.Dispose(disposing);
            }
        }
    }
}
