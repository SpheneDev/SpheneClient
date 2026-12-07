namespace Sphene.Services;

public static class CrashArtifactSelection
{
    private static readonly TimeSpan RecentArtifactFallbackWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CurrentStartupTraceGrace = TimeSpan.FromMinutes(2);

    public static List<CrashArtifactInfo> NewestUnhandledFirst(IEnumerable<CrashArtifactInfo> artifacts, IReadOnlySet<string> handledKeys)
    {
        return artifacts
            .Where(artifact => !handledKeys.Contains(artifact.Key))
            .OrderByDescending(artifact => artifact.CrashTimeUtc)
            .ThenByDescending(artifact => artifact.FileLastWriteTimeUtc)
            .ToList();
    }

    /// <summary>First-run heuristic: only crashes from the immediately preceding
    /// Sphene session (or a very recent crash) are actionable. Older artifacts
    /// are treated as baseline noise so the feature does not nag about history.</summary>
    public static bool ShouldPromptOnInitialScan(
        DateTimeOffset artifactTimeUtc,
        DateTimeOffset scanTimeUtc,
        IReadOnlyList<CrashTraceFileObservation> traceFiles)
    {
        if (artifactTimeUtc > scanTimeUtc) return false;
        if (scanTimeUtc - artifactTimeUtc <= RecentArtifactFallbackWindow) return true;

        var spheneWasActiveBeforeCrash = false;
        var restartedAfterCrashBeforeThisStartup = false;
        var startupBoundary = scanTimeUtc - CurrentStartupTraceGrace;
        foreach (var trace in traceFiles)
        {
            if (trace.CreatedUtc <= artifactTimeUtc.AddMinutes(1))
            {
                spheneWasActiveBeforeCrash = true;
            }
            if (trace.CreatedUtc > artifactTimeUtc.AddMinutes(1) && trace.CreatedUtc < startupBoundary)
            {
                restartedAfterCrashBeforeThisStartup = true;
            }
        }
        return spheneWasActiveBeforeCrash && !restartedAfterCrashBeforeThisStartup;
    }
}
