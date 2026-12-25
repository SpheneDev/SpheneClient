namespace Sphene.PlayerData.Handlers;

// Pure decision logic for player object redraw relevance of player-partition collection changes.
// A redraw re-resolves every path the object uses, so it is only worth its flicker when a changed
// redirect can actually alter what the live object displays. Paths the object never requested since
// it exists at its current address are invisible to it and additions for them apply silently at
// natural load time or never. An addition for a path the object already requested in pass-through
// vanilla form leaves the object holding the vanilla resolution, which requires recreation. A
// content change or removal for a requested path leaves the object holding a stale modded
// resolution, which likewise requires recreation. Without any tracked requests for the current
// address the coverage is unknown and the policy fails open so behavior never regresses below the
// pre-tracking baseline.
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
        // playback leaf types (vfx/sound/animation triggers) never justify recreation: they
        // re-resolve at their natural trigger and the playback restart path re-arms them
        // after genuinely required recreations.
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
