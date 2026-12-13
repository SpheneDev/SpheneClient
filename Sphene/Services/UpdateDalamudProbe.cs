namespace Sphene.Services;

/// <summary>Dependency-free decision core for the Dalamud-first update
/// detection. Rules: only a readable, post-refresh update list is
/// authoritative - dev installs and mid-refresh or moved members degrade to
/// the manifest fallback.</summary>
internal static class UpdateDalamudProbe
{
    /// <summary>Verdict of the Dalamud-first update probe.</summary>
    internal enum Verdict
    {
        Available,   // Dalamud lists a pending update for this plugin
        NotListed,   // Dalamud's update list is readable and has nothing pending - authoritative
        Unknown      // internals moved or dev install - caller falls back to the manifest check
    }

    /// <summary>Plain-input snapshot of everything <see cref="UpdateCheckService"/>
    /// gathered via reflection - keeps the verdict testable without Dalamud types.</summary>
    internal readonly struct Snapshot
    {
        public bool SelfIsDev { get; init; }
        public bool? ReposReady { get; init; }
        public bool UpdatablesReadable { get; init; }
        public bool MatchFound { get; init; }
        public string? MatchedVersionText { get; init; }
    }

    public static Verdict Decide(in Snapshot snapshot, Version currentVersion)
    {
        if (snapshot.SelfIsDev || snapshot.ReposReady is not true || !snapshot.UpdatablesReadable)
        {
            return Verdict.Unknown;
        }

        if (!snapshot.MatchFound)
        {
            return Verdict.NotListed;
        }

        return Version.TryParse(snapshot.MatchedVersionText, out var latest)
            && latest > currentVersion
            ? Verdict.Available
            : Verdict.NotListed;
    }
}
