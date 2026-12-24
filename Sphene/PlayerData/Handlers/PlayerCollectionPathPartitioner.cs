using Sphene.API.Data;
using Sphene.API.Data.Enum;

namespace Sphene.PlayerData.Handlers;

internal static class PlayerCollectionPathPartitioner
{
    public static void Partition(
        CharacterData charaData,
        Dictionary<(string GamePath, string? Hash), string> moddedPaths,
        out Dictionary<string, string> playerPaths,
        out Dictionary<string, string> companionPaths)
    {
        playerPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        companionPaths = new Dictionary<string, string>(StringComparer.Ordinal);

        var minionGamePaths = GetNormalizedGamePaths(charaData, ObjectKind.MinionOrMount);
        var playerGamePaths = GetNormalizedGamePaths(charaData, ObjectKind.Player);

        foreach (var entry in moddedPaths)
        {
            var normalizedGamePath = Normalize(entry.Key.GamePath);
            var isCompanionOwned = minionGamePaths.Contains(normalizedGamePath)
                || (normalizedGamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)
                    && playerGamePaths.Contains(normalizedGamePath));

            var target = isCompanionOwned ? companionPaths : playerPaths;
            target[entry.Key.GamePath] = entry.Value;
        }
    }

    private static HashSet<string> GetNormalizedGamePaths(CharacterData charaData, ObjectKind objectKind)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!charaData.FileReplacements.TryGetValue(objectKind, out var replacements))
        {
            return result;
        }

        foreach (var replacement in replacements)
        {
            foreach (var gamePath in replacement.GamePaths)
            {
                if (!string.IsNullOrEmpty(gamePath))
                {
                    result.Add(Normalize(gamePath));
                }
            }
        }

        return result;
    }

    private static string Normalize(string gamePath)
        => gamePath.Replace('\\', '/').ToLowerInvariant();
}
