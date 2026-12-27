namespace Sphene.PlayerData.Handlers;

internal static class PlayerModRedrawPolicy
{
    // A glamourer application in the same cycle never substitutes the redraw:
    // it writes object state but does not force re-resolution of modded file content for unchanged slots.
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
