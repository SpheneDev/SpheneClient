using Sphene.API.Dto.Group;

namespace Sphene.Services;

/// <summary>Dependency-free request state for the Discover surface - directory fetch + preview lookups, generation-bound under one lock.</summary>
public sealed class DiscoverRequestTracker
{
    private readonly Lock _lock = new();
    private int _generation;
    private List<SyncshellDirectoryEntryDto>? _entries;
    private bool _directoryLoading;
    private bool _directoryError;
    private DateTime _directoryFetchedUtc;
    private string? _previewLoadingGid;
    private string? _previewError;

    /// <summary>Loaded directory snapshot; null until the first result lands.</summary>
    public List<SyncshellDirectoryEntryDto>? Entries
    {
        get { lock (_lock) { return _entries; } }
    }

    /// <summary>True while a directory fetch is in flight.</summary>
    public bool DirectoryLoading
    {
        get { lock (_lock) { return _directoryLoading; } }
    }

    /// <summary>When the held snapshot landed - <see cref="DateTime.MinValue"/> until the first result.</summary>
    public DateTime DirectoryFetchedUtc
    {
        get { lock (_lock) { return _directoryFetchedUtc; } }
    }

    /// <summary>The last directory fetch failed - the section shows a retry.</summary>
    public bool DirectoryError
    {
        get { lock (_lock) { return _directoryError; } }
    }

    /// <summary>GID of the preview request in flight; null when idle.</summary>
    public string? PreviewLoadingGid
    {
        get { lock (_lock) { return _previewLoadingGid; } }
    }

    /// <summary>Inline retry hint after a failed preview open; null when clear.</summary>
    public string? PreviewError
    {
        get { lock (_lock) { return _previewError; } }
    }

    /// <summary>Whether a request issued under generation is still the current one - re-checked wherever queued work lands.</summary>
    public bool IsCurrent(int generation)
    {
        lock (_lock) { return generation == _generation; }
    }

    /// <summary>Bumps the generation and clears request state (profile switch, followed-set change) - in-flight completions become stale.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _generation++;
            _entries = null;
            _directoryLoading = false;
            _directoryError = false;
            _directoryFetchedUtc = DateTime.MinValue;
            _previewLoadingGid = null;
            _previewError = null;
        }
    }

    /// <summary>Atomic gate + claim for the directory fetch - refuses while entries exist, a fetch is in flight or an error is latched.</summary>
    public bool TryBeginDirectory(bool hasEntries, bool connected, out int generation)
    {
        lock (_lock)
        {
            generation = _generation;
            if (hasEntries || _directoryLoading || _directoryError || !connected)
            {
                return false;
            }
            _directoryLoading = true;
            return true;
        }
    }

    /// <summary>Publishes a successful directory result - no-op for a stale generation.</summary>
    public bool ApplyDirectoryResult(int generation, List<SyncshellDirectoryEntryDto> entries)
    {
        lock (_lock)
        {
            if (generation != _generation) return false;
            _entries = entries;
            _directoryFetchedUtc = DateTime.UtcNow;
            return true;
        }
    }

    /// <summary>Latches the directory error state - no-op for a stale generation.</summary>
    public bool ApplyDirectoryFailure(int generation)
    {
        lock (_lock)
        {
            if (generation != _generation) return false;
            _directoryError = true;
            return true;
        }
    }

    /// <summary>The user asked to retry after a latched error.</summary>
    public void ClearDirectoryError()
    {
        lock (_lock) { _directoryError = false; }
    }

    /// <summary>
    /// Releases the directory slot - only while the finishing request still owns the generation,
    /// so a stale finally cannot evict the request that claimed it after Reset.
    /// </summary>
    public void EndDirectory(int generation)
    {
        lock (_lock)
        {
            if (generation != _generation) return;
            _directoryLoading = false;
        }
    }

    /// <summary>Atomic gate + claim for a public-preview fetch - one preview request at a time; a fresh claim clears the previous hint.</summary>
    public bool TryBeginPreview(string gid, out int generation)
    {
        lock (_lock)
        {
            generation = _generation;
            if (_previewLoadingGid != null) return false;
            _previewLoadingGid = gid;
            _previewError = null;
            return true;
        }
    }

    /// <summary>Latches the inline preview retry hint - no-op for a stale generation.</summary>
    public bool ApplyPreviewError(int generation, string error)
    {
        lock (_lock)
        {
            if (generation != _generation) return false;
            _previewError = error;
            return true;
        }
    }

    /// <summary>Releases the preview slot - generation-bound like EndDirectory.</summary>
    public void EndPreview(int generation)
    {
        lock (_lock)
        {
            if (generation != _generation) return;
            _previewLoadingGid = null;
        }
    }
}
