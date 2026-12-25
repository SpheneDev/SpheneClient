namespace Sphene.PlayerData.Data;

internal sealed class StableResourceUnionStore
{
    private const int MaxContexts = 64;
    private const int PassThroughDropThreshold = 3;
    private readonly System.Threading.Lock _lock = new();
    private readonly Dictionary<string, StableResourceContext> _contexts = new(StringComparer.Ordinal);

    public int ContextCount
    {
        get
        {
            lock (_lock)
            {
                return _contexts.Count;
            }
        }
    }

    public bool Observe(string contextKey, string gamePath, string resolvedPath, DateTime observedUtc)
    {
        if (string.IsNullOrWhiteSpace(contextKey)) return false;
        var normalizedGamePath = NormalizeGamePath(gamePath);
        var normalizedResolvedPath = NormalizeResolvedPath(resolvedPath);
        if (normalizedGamePath.Length == 0 || normalizedResolvedPath.Length == 0) return false;

        lock (_lock)
        {
            var context = GetOrCreateContext(contextKey, observedUtc);
            return ObserveInternal(context, normalizedGamePath, normalizedResolvedPath, observedUtc) == StableResourceObserveResult.Added;
        }
    }

    public IReadOnlyList<(string GamePath, string ResolvedPath)> GetEntriesSnapshot(string contextKey)
    {
        if (string.IsNullOrWhiteSpace(contextKey)) return [];
        lock (_lock)
        {
            if (!_contexts.TryGetValue(contextKey, out var context)) return [];
            return context.Entries.Values
                .OrderBy(e => e.GamePath, StringComparer.Ordinal)
                .Select(e => (e.GamePath, e.ResolvedPath))
                .ToList();
        }
    }

    // Authoritative reconciliation from live penumbra resolution: unlike observation-time
    // conflict handling (which freezes the first resolution because concurrent observers can
    // race), a direct collection resolution is not racy and must win. Entries resolving
    // pass-through are removed so mod removals propagate instead of replaying stale memory -
    // but only after sustained evidence: a single pass-through sample can be a transient
    // resolution artifact (proven in live logs: one muting mod flipped in and out of the union
    // every few seconds, flapping the sender data hash and churning every receiver). Requiring
    // several consecutive pass-through sightings keeps genuine mod removals fast while
    // transient flips never destroy correct entries. Modded evidence - a resolution update or
    // any fresh observation - resets the streak and is counted as flap evidence for diagnostics.
    public int ReconcileResolutions(string contextKey, IReadOnlyDictionary<string, string> resolutionUpdates, IReadOnlyCollection<string> passThroughGamePaths, DateTime observedUtc)
    {
        if (string.IsNullOrWhiteSpace(contextKey)) return 0;
        var changed = 0;
        lock (_lock)
        {
            if (!_contexts.TryGetValue(contextKey, out var context)) return 0;
            foreach (var gamePath in passThroughGamePaths)
            {
                var normalizedGamePath = NormalizeGamePath(gamePath);
                if (normalizedGamePath.Length == 0) continue;
                if (!context.Entries.ContainsKey(normalizedGamePath)) continue;

                var streak = 0;
                context.PassThroughStreaks.TryGetValue(normalizedGamePath, out streak);
                streak++;
                if (streak >= PassThroughDropThreshold)
                {
                    context.Entries.Remove(normalizedGamePath);
                    context.PassThroughStreaks.Remove(normalizedGamePath);
                    changed++;
                }
                else
                {
                    context.PassThroughStreaks[normalizedGamePath] = streak;
                }
            }

            foreach (var kvp in resolutionUpdates)
            {
                var normalizedGamePath = NormalizeGamePath(kvp.Key);
                var normalizedResolvedPath = NormalizeResolvedPath(kvp.Value);
                if (normalizedGamePath.Length == 0 || normalizedResolvedPath.Length == 0) continue;
                ResetPassThroughStreak(context, normalizedGamePath);
                if (!context.Entries.TryGetValue(normalizedGamePath, out var entry)) continue;
                var resolvedKey = ResolvedPathKey(normalizedResolvedPath);
                if (string.Equals(entry.CanonicalResolvedPath, resolvedKey, StringComparison.Ordinal)) continue;
                context.Entries[normalizedGamePath] = new StableResourceEntry(normalizedGamePath, normalizedResolvedPath, resolvedKey, observedUtc);
                changed++;
            }
        }

        return changed;
    }

    public void ConfirmModdedResolutions(string contextKey, IReadOnlyCollection<string> moddedGamePaths)
    {
        if (string.IsNullOrWhiteSpace(contextKey)) return;
        lock (_lock)
        {
            if (!_contexts.TryGetValue(contextKey, out var context)) return;
            foreach (var gamePath in moddedGamePaths)
            {
                var normalizedGamePath = NormalizeGamePath(gamePath);
                if (normalizedGamePath.Length == 0) continue;
                ResetPassThroughStreak(context, normalizedGamePath);
            }
        }
    }

    public IReadOnlyList<(string GamePath, int Streak, int FlapResets)> GetPassThroughDiagnostics(string contextKey)
    {
        if (string.IsNullOrWhiteSpace(contextKey)) return [];
        lock (_lock)
        {
            if (!_contexts.TryGetValue(contextKey, out var context)) return [];
            return context.PassThroughStreaks
                .Select(kvp => (kvp.Key, kvp.Value, context.PassThroughFlapResets.TryGetValue(kvp.Key, out var resets) ? resets : 0))
                .OrderByDescending(row => row.Value)
                .ToList();
        }
    }

    private static void ResetPassThroughStreak(StableResourceContext context, string normalizedGamePath)
    {
        if (!context.PassThroughStreaks.TryGetValue(normalizedGamePath, out var streak) || streak == 0) return;
        context.PassThroughStreaks.Remove(normalizedGamePath);
        // a broken streak is direct flap evidence: the resolution oscillated between pass-through
        // and modded. counting the breaks surfaces chronic oscillation even when the streak never
        // reaches the drop threshold.
        context.PassThroughFlapResets.TryGetValue(normalizedGamePath, out var resets);
        context.PassThroughFlapResets[normalizedGamePath] = resets + 1;
    }

    public StableResourceObserveResultValue ObserveWithResult(string contextKey, string gamePath, string resolvedPath, DateTime observedUtc)
    {
        if (string.IsNullOrWhiteSpace(contextKey)) return StableResourceObserveResultValue.Rejected;
        var normalizedGamePath = NormalizeGamePath(gamePath);
        var normalizedResolvedPath = NormalizeResolvedPath(resolvedPath);
        if (normalizedGamePath.Length == 0 || normalizedResolvedPath.Length == 0) return StableResourceObserveResultValue.Rejected;

        lock (_lock)
        {
            var context = GetOrCreateContext(contextKey, observedUtc);
            return ObserveInternal(context, normalizedGamePath, normalizedResolvedPath, observedUtc) switch
            {
                StableResourceObserveResult.Added => StableResourceObserveResultValue.Added,
                StableResourceObserveResult.AlreadyKnown => StableResourceObserveResultValue.AlreadyKnown,
                _ => StableResourceObserveResultValue.ConflictingResolution,
            };
        }
    }

    public StableResourceUnionMergeResult MergeObserved(string contextKey, IEnumerable<FileReplacement> activeReplacements, DateTime observedUtc)
    {
        if (string.IsNullOrWhiteSpace(contextKey)) throw new ArgumentException("Context key must not be empty", nameof(contextKey));

        var newlyObserved = 0;
        var resolutionConflicts = 0;
        var activeGamePaths = new HashSet<string>(StringComparer.Ordinal);
        var activeReplacementCount = 0;

        lock (_lock)
        {
            var context = GetOrCreateContext(contextKey, observedUtc);
            foreach (var replacement in activeReplacements)
            {
                if (!replacement.HasFileReplacement) continue;
                var normalizedResolvedPath = NormalizeResolvedPath(replacement.ResolvedPath);
                if (normalizedResolvedPath.Length == 0) continue;

                var countedReplacement = false;
                foreach (var sourceGamePath in replacement.GamePaths)
                {
                    var gamePath = NormalizeGamePath(sourceGamePath);
                    if (gamePath.Length == 0) continue;
                    activeGamePaths.Add(gamePath);
                    if (!countedReplacement)
                    {
                        activeReplacementCount++;
                        countedReplacement = true;
                    }

                    var observeResult = ObserveInternal(context, gamePath, normalizedResolvedPath, observedUtc);
                    if (observeResult == StableResourceObserveResult.Added) newlyObserved++;
                    else if (observeResult == StableResourceObserveResult.ConflictingResolution) resolutionConflicts++;
                }
            }

            var evictedContexts = EvictLeastRecentlyUsedContexts();
            var replacements = CreateSnapshot(context, activeGamePaths);
            return new StableResourceUnionMergeResult(replacements, activeReplacementCount, newlyObserved, CountEntries(context), resolutionConflicts, evictedContexts);
        }
    }

    public int CopyMatchingEntries(string sourceContextKey, string targetContextKey, Func<string, bool> gamePathPredicate, DateTime observedUtc)
    {
        if (string.IsNullOrWhiteSpace(sourceContextKey) || string.IsNullOrWhiteSpace(targetContextKey)) return 0;
        if (string.Equals(sourceContextKey, targetContextKey, StringComparison.Ordinal)) return 0;

        lock (_lock)
        {
            if (!_contexts.TryGetValue(sourceContextKey, out var sourceContext)) return 0;
            var targetContext = GetOrCreateContext(targetContextKey, observedUtc);
            var copied = 0;
            foreach (var entry in sourceContext.Entries.Values)
            {
                if (!gamePathPredicate(entry.GamePath)) continue;
                if (ObserveInternal(targetContext, entry.GamePath, entry.ResolvedPath, observedUtc) == StableResourceObserveResult.Added)
                {
                    copied++;
                }
            }

            EvictLeastRecentlyUsedContexts();
            return copied;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _contexts.Clear();
        }
    }

    private StableResourceContext GetOrCreateContext(string contextKey, DateTime observedUtc)
    {
        if (_contexts.TryGetValue(contextKey, out var context))
        {
            context.LastUseUtc = observedUtc;
            return context;
        }

        context = new StableResourceContext(observedUtc);
        _contexts[contextKey] = context;
        EvictLeastRecentlyUsedContexts();
        return context;
    }

    private static StableResourceObserveResult ObserveInternal(StableResourceContext context, string gamePath, string resolvedPath, DateTime observedUtc)
    {
        var resolvedKey = ResolvedPathKey(resolvedPath);
        ResetPassThroughStreak(context, gamePath);
        if (!context.Entries.TryGetValue(gamePath, out var entry))
        {
            context.Entries[gamePath] = new StableResourceEntry(gamePath, resolvedPath, resolvedKey, observedUtc);
            return StableResourceObserveResult.Added;
        }

        entry.LastObservedUtc = observedUtc;
        return string.Equals(entry.CanonicalResolvedPath, resolvedKey, StringComparison.Ordinal)
            ? StableResourceObserveResult.AlreadyKnown
            : StableResourceObserveResult.ConflictingResolution;
    }

    private static List<FileReplacement> CreateSnapshot(StableResourceContext context, HashSet<string> activeGamePaths)
    {
        var groups = new Dictionary<string, ReplacementGroup>(StringComparer.Ordinal);
        foreach (var entry in context.Entries.Values.OrderBy(e => e.GamePath, StringComparer.Ordinal))
        {
            if (!groups.TryGetValue(entry.CanonicalResolvedPath, out var group))
            {
                group = new ReplacementGroup(entry.ResolvedPath);
                groups[entry.CanonicalResolvedPath] = group;
            }

            group.GamePaths.Add(entry.GamePath);
            group.IsActive |= activeGamePaths.Contains(entry.GamePath);
        }

        var result = new List<FileReplacement>(groups.Count);
        foreach (var group in groups.OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Value))
        {
            result.Add(new FileReplacement(group.GamePaths.OrderBy(p => p, StringComparer.Ordinal).ToArray(), group.ResolvedPath, group.IsActive));
        }

        return result;
    }

    private int EvictLeastRecentlyUsedContexts()
    {
        var evicted = 0;
        while (_contexts.Count > MaxContexts)
        {
            var oldestKey = _contexts.OrderBy(kvp => kvp.Value.LastUseUtc).First().Key;
            _contexts.Remove(oldestKey);
            evicted++;
        }

        return evicted;
    }

    private static int CountEntries(StableResourceContext context) => context.Entries.Count;

    private static string NormalizeGamePath(string? path)
    {
        return string.IsNullOrWhiteSpace(path) ? string.Empty : path.Replace('\\', '/').ToLowerInvariant();
    }

    private static string NormalizeResolvedPath(string? path)
    {
        return string.IsNullOrWhiteSpace(path) ? string.Empty : path.Replace('\\', '/');
    }

    private static string ResolvedPathKey(string path) => path.ToLowerInvariant();

    public enum StableResourceObserveResultValue
    {
        Rejected,
        Added,
        AlreadyKnown,
        ConflictingResolution
    }

    private enum StableResourceObserveResult
    {
        Added,
        AlreadyKnown,
        ConflictingResolution
    }

    private sealed class StableResourceContext(DateTime lastUseUtc)
    {
        public Dictionary<string, StableResourceEntry> Entries { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> PassThroughStreaks { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> PassThroughFlapResets { get; } = new(StringComparer.Ordinal);
        public DateTime LastUseUtc { get; set; } = lastUseUtc;
    }

    private sealed class StableResourceEntry(string gamePath, string resolvedPath, string resolvedPathKey, DateTime lastObservedUtc)
    {
        public string GamePath { get; } = gamePath;
        public string ResolvedPath { get; } = resolvedPath;
        public string CanonicalResolvedPath { get; } = resolvedPathKey;
        public DateTime LastObservedUtc { get; set; } = lastObservedUtc;
    }

    private sealed class ReplacementGroup(string resolvedPath)
    {
        public string ResolvedPath { get; } = resolvedPath;
        public HashSet<string> GamePaths { get; } = new(StringComparer.Ordinal);
        public bool IsActive { get; set; }
    }
}
