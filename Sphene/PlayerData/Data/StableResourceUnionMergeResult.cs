namespace Sphene.PlayerData.Data;

internal sealed class StableResourceUnionMergeResult(
    IReadOnlyList<FileReplacement> replacements,
    int activeReplacementCount,
    int newlyObservedCount,
    int unionEntryCount,
    int resolutionConflictCount,
    int evictedContextCount)
{
    public IReadOnlyList<FileReplacement> Replacements { get; } = replacements;
    public int ActiveReplacementCount { get; } = activeReplacementCount;
    public int NewlyObservedCount { get; } = newlyObservedCount;
    public int UnionEntryCount { get; } = unionEntryCount;
    public int ResolutionConflictCount { get; } = resolutionConflictCount;
    public int EvictedContextCount { get; } = evictedContextCount;
}
