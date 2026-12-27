namespace Sphene.Services;

/// <summary>
/// Decides whether a Dalamud crash log implicates an owner plugin - only the crashing thread is authoritative;
/// noise filter, not proof.
/// </summary>
public static class CrashRelevanceAnalyzer
{
    private static readonly string[] ManagedFramePrefixes = ["at Sphene.", "at ShrinkU."];
    private static readonly string[] ModuleFrameMarkers = ["Sphene.dll+", "ShrinkU.dll+"];
    private static readonly string[] ResolvedFramePrefixes = ["Sphene.", "ShrinkU."];

    public static bool HasEvidenceInCrashingThread(string? crashLogText)
    {
        if (string.IsNullOrEmpty(crashLogText)) return false;
        using var reader = new StringReader(crashLogText);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var trimmed = line.TrimStart();
            if (IsScanRegionBoundary(trimmed)) return false;
            if (IsOwnedPluginFrame(trimmed)) return true;
        }
        return false;
    }

    private static bool IsScanRegionBoundary(string trimmedLine)
    {
        if (trimmedLine.Equals("Modules", StringComparison.Ordinal)) return true;
        // Background thread sections are headed "Thread 0x.... Call Stack" -
        // the crashing thread inside "Exception Info" uses "Thread: 0x....", which must NOT terminate the scan.
        return trimmedLine.StartsWith("Thread 0x", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOwnedPluginFrame(string trimmedLine)
    {
        foreach (var prefix in ManagedFramePrefixes)
        {
            if (trimmedLine.StartsWith(prefix, StringComparison.Ordinal)) return true;
        }
        foreach (var marker in ModuleFrameMarkers)
        {
            if (trimmedLine.Contains(marker, StringComparison.Ordinal)) return true;
        }
        return IsClrResolvedNativeFrame(trimmedLine);
    }

    /// <summary>Native call-stack rows look like "[5]\tSphene.Namespace.Method(...)" when the crash handler resolves them to managed methods.</summary>
    private static bool IsClrResolvedNativeFrame(string trimmedLine)
    {
        if (trimmedLine.Length == 0 || trimmedLine[0] != '[') return false;
        var close = trimmedLine.IndexOf(']');
        if (close <= 1) return false;
        for (var i = 1; i < close; i++)
        {
            if (!char.IsDigit(trimmedLine[i])) return false;
        }
        var rest = trimmedLine[(close + 1)..].TrimStart();
        foreach (var prefix in ResolvedFramePrefixes)
        {
            if (rest.StartsWith(prefix, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
