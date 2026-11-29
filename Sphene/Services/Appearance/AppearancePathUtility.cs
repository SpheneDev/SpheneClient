namespace Sphene.Services.Appearance;

public static class AppearancePathUtility
{
    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        return path.Trim().Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
    }

    public static string NormalizeFileSystemPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            return NormalizePath(Path.GetFullPath(path));
        }
        catch
        {
            return NormalizePath(path);
        }
    }

    public static bool IsPathInsideDirectory(string candidatePath, string directoryPath)
    {
        var candidate = NormalizeFileSystemPath(candidatePath);
        var directory = NormalizeFileSystemPath(directoryPath);
        if (candidate.Length == 0 || directory.Length == 0) return false;
        return candidate.StartsWith(directory + "/", StringComparison.Ordinal);
    }

    public static bool TryGetRelativeModDirectory(string actualPath, string modRootDirectory, out string modDirectory)
    {
        modDirectory = string.Empty;
        if (!IsPathInsideDirectory(actualPath, modRootDirectory)) return false;
        var root = NormalizeFileSystemPath(modRootDirectory);
        var actual = NormalizeFileSystemPath(actualPath);
        var relative = actual[(root.Length + 1)..];
        var slash = relative.IndexOf('/');
        if (slash <= 0) return false;
        modDirectory = relative[..slash];
        return modDirectory.Length != 0 && !string.Equals(modDirectory, ".", StringComparison.Ordinal) && !string.Equals(modDirectory, "..", StringComparison.Ordinal);
    }

    public static AppearanceResourceCategory CategoryFromPath(string path)
    {
        var p = NormalizePath(path);
        if (p.EndsWith(".mdl", StringComparison.Ordinal)) return AppearanceResourceCategory.Model;
        if (p.EndsWith(".tex", StringComparison.Ordinal) || p.EndsWith(".atex", StringComparison.Ordinal)) return AppearanceResourceCategory.Texture;
        if (p.EndsWith(".mtrl", StringComparison.Ordinal)) return AppearanceResourceCategory.Material;
        if (p.EndsWith(".shpk", StringComparison.Ordinal)) return AppearanceResourceCategory.Shader;
        if (p.EndsWith(".sklb", StringComparison.Ordinal)) return AppearanceResourceCategory.Skeleton;
        if (p.EndsWith(".phyb", StringComparison.Ordinal) || p.EndsWith(".pbd", StringComparison.Ordinal)) return AppearanceResourceCategory.Physics;
        if (p.EndsWith(".pap", StringComparison.Ordinal) || p.EndsWith(".tmb", StringComparison.Ordinal)) return AppearanceResourceCategory.Animation;
        if (p.EndsWith(".imc", StringComparison.Ordinal)) return AppearanceResourceCategory.Metadata;
        return AppearanceResourceCategory.Other;
    }
}
