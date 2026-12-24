namespace Sphene.PlayerData.Handlers;

internal static class PlaybackResourcePaths
{
    public static bool IsLazyLoadLeafType(string gamePath)
    {
        return gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)
            || gamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)
            || gamePath.EndsWith(".atex", StringComparison.OrdinalIgnoreCase);
    }

    // playback/timeline resources resolve when the runtime system uses them, never at
    // object construction: sounds and vfx at trigger time, animations and their timeline
    // control at playback start. their redirects apply to the next natural request, so a
    // content diff limited to them must never reset the live object. the object-creation
    // set (mdl/mtrl/tex/sklb and physics) is deliberately NOT here: those resources are
    // held resolved by the object itself and remain redraw-relevant.
    public static bool IsRuntimeResolvedLeafType(string gamePath)
    {
        return IsLazyLoadLeafType(gamePath)
            || gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)
            || gamePath.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase);
    }

    // playback lazy types are the resources an active emote playback actually requests: animation,
    // sound and vfx leaf files. redirects for them apply at load time, so a playback restart is the
    // only re-trigger they ever need - resident types (models/textures) are irrelevant to playback.
    public static bool IsPlaybackLazyType(string gamePath)
    {
        return IsRuntimeResolvedLeafType(gamePath);
    }
}
