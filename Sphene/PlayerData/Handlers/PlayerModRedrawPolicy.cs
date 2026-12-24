namespace Sphene.PlayerData.Handlers;

internal static class PlayerModRedrawPolicy
{
    public static bool ShouldRedraw(
        bool hasModFileChanges,
        bool hasForcedRedraw,
        bool changesAffectOnlyCompanions,
        bool glamourerApplicationCoversRedraw,
        bool dutyCombatNoRedrawModeActive)
    {
        return hasModFileChanges
            && !hasForcedRedraw
            && !changesAffectOnlyCompanions
            && !glamourerApplicationCoversRedraw
            && !dutyCombatNoRedrawModeActive;
    }

    public static bool ShouldSuppressDuplicateForcedRedraw(bool glamourerApplicationCoversRedraw)
    {
        return glamourerApplicationCoversRedraw;
    }
}
