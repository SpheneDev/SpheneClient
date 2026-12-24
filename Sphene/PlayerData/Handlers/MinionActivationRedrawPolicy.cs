namespace Sphene.PlayerData.Handlers;

internal static class MinionActivationRedrawPolicy
{
    public static List<string> GetPlaybackActivationDrivers(
        IEnumerable<string> changedKeys,
        IReadOnlyDictionary<string, string> desiredMinionMods,
        IReadOnlyDictionary<string, string> registeredMinionOverrides,
        IReadOnlyDictionary<string, string> writtenCollection)
    {
        var drivers = new List<string>();
        foreach (var changedKey in changedKeys)
        {
            if (!PlaybackResourcePaths.IsRuntimeResolvedLeafType(changedKey)) continue;
            if (!writtenCollection.ContainsKey(changedKey)) continue;
            if (!desiredMinionMods.ContainsKey(changedKey) && !registeredMinionOverrides.ContainsKey(changedKey)) continue;
            drivers.Add(changedKey);
        }

        return drivers;
    }

    public static bool ShouldRedraw(
        bool isFirstApplicationForObject,
        bool objectPresentBeforeWrite,
        bool diffContainsResidentChange,
        int playbackActivationDriverCount)
    {
        return diffContainsResidentChange
            || (objectPresentBeforeWrite && (isFirstApplicationForObject || playbackActivationDriverCount > 0));
    }
}
