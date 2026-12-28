namespace Sphene.UI.Components;

/// <summary>Pure timing rules for the Sphene aethergate reveal sequence.</summary>
public static class SpheneAethergateTiming
{
    /// <summary>Minimum duration of the IntroUI reveal.</summary>
    public static readonly TimeSpan IntroMinimumDuration = TimeSpan.FromSeconds(4);

    /// <summary>Returns true while the IntroUI reveal must remain visible.</summary>
    public static bool IsIntroActive(TimeSpan elapsed)
        => elapsed < IntroMinimumDuration;

    /// <summary>Returns normalized IntroUI reveal progress in the range 0..1.</summary>
    public static float IntroProgress(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero) return 0f;
        if (elapsed >= IntroMinimumDuration) return 1f;
        return (float)(elapsed.TotalSeconds / IntroMinimumDuration.TotalSeconds);
    }

    /// <summary>Duration of the CompactUI connection-animation fade-out.</summary>
    public static readonly TimeSpan ConnectionFadeOutDuration = TimeSpan.FromSeconds(1.2);

    /// <summary>Returns the smoothstepped remaining opacity of the CompactUI connection fade-out.</summary>
    public static float ConnectionFadeOpacity(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero) return 1f;
        if (elapsed >= ConnectionFadeOutDuration) return 0f;
        var t = (float)(elapsed.TotalSeconds / ConnectionFadeOutDuration.TotalSeconds);
        var smooth = t * t * (3f - 2f * t);
        return 1f - smooth;
    }

    /// <summary>Returns the user-facing phase label for the IntroUI reveal.</summary>
    public static string IntroPhase(TimeSpan elapsed)
    {
        var progress = IntroProgress(elapsed);
        if (progress < 0.34f) return "Awakening crystalline memory";
        if (progress < 0.72f) return "Binding the Living Memory lattice";
        return "Opening the Sphene aethergate";
    }
}
