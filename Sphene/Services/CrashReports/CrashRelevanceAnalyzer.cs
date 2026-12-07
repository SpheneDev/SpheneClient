namespace Sphene.Services;

/// <summary>Heuristic that decides whether a Dalamud crash log implicates one of
/// the owner's plugins (Sphene or ShrinkU). Only the crashing thread is
/// authoritative: the managed exception stack in "Additional Information" plus
/// the native "Call Stack" of the "Exception Info" sections. The scan region
/// deliberately ends at the "Modules" section (every loaded plugin is always
/// listed there) and at the first background "Thread 0x..." section (always-running
/// background threads would otherwise match every crash, even ones caused
/// entirely elsewhere).
/// This is a noise filter, not proof of causation: crashes caused indirectly
/// (corrupted state surfacing later in game code) leave no plugin frames and are
/// intentionally not reported, while frames can theoretically appear in crashes
/// the plugins did not cause.</summary>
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
        // Background thread sections are headed "Thread 0x.... Call Stack" - the
        // crashing thread inside "Exception Info" uses "Thread: 0x...." instead,
        // which must NOT terminate the scan.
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

    /// <summary>Native call-stack rows look like "[5]\tSphene.Namespace.Method(...)"
    /// when the crash handler resolves them to managed methods.</summary>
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
