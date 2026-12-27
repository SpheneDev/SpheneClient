namespace Sphene.PlayerData.Handlers;

internal static class PlaybackResourcePaths
{
    public static bool IsLazyLoadLeafType(string gamePath)
    {
        return gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)
            || gamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)
            || gamePath.EndsWith(".atex", StringComparison.OrdinalIgnoreCase);
    }

    // Playback/timeline resources resolve when the runtime system uses them, never at object construction -
    // sounds and vfx at trigger time, animations at playback start -
    // so a content diff limited to them must never reset the live object. The object-creation set (mdl/mtrl/tex/sklb,
    // physics) is deliberately excluded: the object itself holds those resolved and they stay redraw-relevant.
    public static bool IsRuntimeResolvedLeafType(string gamePath)
    {
        return IsLazyLoadLeafType(gamePath)
            || gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)
            || gamePath.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase);
    }

    // Playback lazy types are what an active emote playback actually requests (animation, sound, vfx leaf files) -
    // redirects apply at load time, so a playback restart is the only re-trigger they need. Resident types are irrelevant to
    // playback.
    public static bool IsPlaybackLazyType(string gamePath)
    {
        return IsRuntimeResolvedLeafType(gamePath);
    }
}
