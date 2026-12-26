namespace Sphene.PlayerData.Data;

internal static class SenderResourceProvenance
{
    public static bool IsCacheResolvedPath(string? resolvedPath, string? cacheFolder)
    {
        if (!IsLocalPath(resolvedPath) || string.IsNullOrWhiteSpace(cacheFolder)) return false;
        var candidate = NormalizePath(resolvedPath);
        var directory = NormalizePath(cacheFolder).TrimEnd('/');
        if (candidate.Length == 0 || directory.Length == 0) return false;
        return string.Equals(candidate, directory, StringComparison.Ordinal)
            || candidate.StartsWith(directory + "/", StringComparison.Ordinal);
    }

    public static bool IsMonsterModelGamePath(string? gamePath)
    {
        return TryGetMonsterModelId(gamePath, out _);
    }

    // override targets come in exactly two shapes: local filesystem resolutions (cache files),
    // which dangle when the file vanishes and therefore need an existence check, and file-swap
    // game-path redirects (chara/...), which never exist on disk by construction. filtering the
    // second shape through File.Exists always evicts them - the minion convergence oscillation
    // of Session-008 was exactly that eviction fighting the apply path every four seconds.
    public static bool OverrideTargetNeedsFileExistence(string? resolvedTarget)
    {
        return IsLocalPath(resolvedTarget);
    }

    public static bool IsForeignMonsterModelGamePath(string? gamePath, ushort expectedModelId)
    {
        if (expectedModelId == 0 || !TryGetMonsterModelId(gamePath, out var pathModelId)) return false;
        return int.TryParse(pathModelId, out var numericModelId) && numericModelId != expectedModelId;
    }

    public static bool TryGetMonsterModelId(string? gamePath, out string modelId)
    {
        modelId = string.Empty;
        if (string.IsNullOrWhiteSpace(gamePath)) return false;
        var normalized = gamePath.Replace('\\', '/');
        const string marker = "chara/monster/m";
        var markerIndex = normalized.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0) return false;
        var start = markerIndex + marker.Length;
        if (start + 4 > normalized.Length) return false;
        for (var i = 0; i < 4; i++)
        {
            if (!char.IsDigit(normalized[start + i])) return false;
        }
        if (start + 4 < normalized.Length && normalized[start + 4] != '/') return false;
        modelId = normalized.Substring(start, 4);
        return true;
    }

    private static string NormalizePath(string? path)
    {
        return string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim().Replace('\\', '/').ToLowerInvariant();
    }

    private static bool IsLocalPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 3) return false;
        return char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '/' || path[2] == '\\');
    }
}
