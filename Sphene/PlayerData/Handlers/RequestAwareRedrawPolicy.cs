namespace Sphene.PlayerData.Handlers;

// Pure decision logic for redraw relevance of player-partition collection changes:
// a redraw re-resolves every path the object uses, so it is only worth its flicker when a changed redirect can alter what the live object displays -
// additions for never-requested paths apply silently. An addition over a pass-through request leaves vanilla, a change/removal leaves stale modded, both needing recreation.
// With no tracked requests coverage is unknown and the policy fails open.
internal static class RequestAwareRedrawPolicy
{
    public enum PathChangeKind
    {
        Added,
        ContentChanged,
        Removed,
    }

    public static bool PathRequiresRedraw(
        PathChangeKind kind,
        bool objectRequestedPath,
        bool lastResolutionPassThrough,
        bool trackingHasCoverage,
        bool isRuntimeResolvedLeafType = false)
    {
        // Playback leaf types (vfx/sound/animation triggers) never justify recreation -
        // they re-resolve at their natural trigger and the playback restart path re-arms them.
        if (isRuntimeResolvedLeafType)
        {
            return false;
        }

        if (!trackingHasCoverage)
        {
            return true;
        }

        if (!objectRequestedPath)
        {
            return false;
        }

        if (kind == PathChangeKind.Added)
        {
            return lastResolutionPassThrough;
        }

        return true;
    }
}
