namespace Sphene.Development.DevBridge.Presentation;

/// <summary>
/// One development presentation-state provider. Providers project existing,
/// already-acquired production state into the sanitized development contract.
/// They must never trigger additional production server requests solely to
/// populate the Workbench; lazily-acquired domains report their state as
/// unloaded/stale instead.
/// </summary>
internal interface IPresentationProvider
{
    /// <summary>Stable provider identifier (see DevBridgePresentationContract).</summary>
    string ProviderId { get; }

    /// <summary>Monotonically increasing generation of the cached snapshot.</summary>
    long Generation { get; }

    /// <summary>Refresh state: ready, unavailable, stale, partial or unloaded.</summary>
    string RefreshState { get; }

    bool IsPartial { get; }

    /// <summary>Serialized provider state JSON, or null when never built.</summary>
    string? CachedStateJson { get; }

    DateTimeOffset? LastBuiltUtc { get; }

    /// <summary>Marks the provider dirty; rebuild happens debounced on the framework thread.</summary>
    void MarkDirty();

    /// <summary>Session-scope reset: drops cached serializations so the next
    /// rebuild re-runs the full state path (including media registration).</summary>
    void InvalidateForSession();

    /// <summary>Rebuilds the cached snapshot if dirty or older than the backstop.
    /// Must be called on the framework thread. Returns true when the snapshot changed.</summary>
    bool RebuildIfNeeded(DateTimeOffset nowUtc, bool force);
}
