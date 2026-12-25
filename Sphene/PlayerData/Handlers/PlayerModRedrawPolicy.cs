namespace Sphene.PlayerData.Handlers;

internal static class PlayerModRedrawPolicy
{
    // A glamourer application in the same cycle never substitutes the redraw:
    // it writes object state but does not force re-resolution of modded file
    // content for unchanged equipment slots, so first encounters, outfit
    // changes and explicit refreshes would keep vanilla-cached resources.
    public static bool ShouldRedraw(
        bool hasModFileChanges,
        bool hasForcedRedraw,
        bool changesAffectOnlyCompanions,
        bool dutyCombatNoRedrawModeActive)
    {
        return hasModFileChanges
            && !hasForcedRedraw
            && !changesAffectOnlyCompanions
            && !dutyCombatNoRedrawModeActive;
    }
}
