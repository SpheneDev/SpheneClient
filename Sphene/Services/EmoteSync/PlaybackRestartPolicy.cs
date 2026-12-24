namespace Sphene.Services.EmoteSync;

internal static class PlaybackRestartPolicy
{
    private static readonly TimeSpan StandardRestartDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan PostRedrawRestartDelay = TimeSpan.FromMilliseconds(1200);

    public static bool ShouldSchedule(
        bool isModDataChange,
        bool lazyPlaybackContentChanged,
        bool desiredActive,
        bool desiredMatchesActual,
        bool hasPlaybackInstance,
        bool alreadyRestartedForInstance,
        bool playerObjectRedrawn)
    {
        if (!desiredActive || !desiredMatchesActual || !hasPlaybackInstance)
        {
            return false;
        }

        if (!playerObjectRedrawn && (!isModDataChange || !lazyPlaybackContentChanged))
        {
            return false;
        }

        return playerObjectRedrawn || !alreadyRestartedForInstance;
    }

    public static TimeSpan GetRestartDelay(bool playerObjectRedrawn)
    {
        return playerObjectRedrawn ? PostRedrawRestartDelay : StandardRestartDelay;
    }
}
