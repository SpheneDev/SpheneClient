using System.Text.Json;
using Microsoft.Extensions.Logging;
using Sphene.DevBridge.Contracts;
using Sphene.Services.Mediator;

namespace Sphene.Development.DevBridge.Presentation;

/// <summary>
/// Base implementation for presentation providers: mediator-driven dirty
/// tracking, debounced framework-thread rebuilds, content-deduplicated
/// generations. A slow backstop rebuild covers state transitions that have
/// no dedicated mediator event; generations only advance when the serialized
/// snapshot actually changes, so idle rebuilds produce no network traffic.
/// </summary>
internal abstract class PresentationProviderBase : DisposableMediatorSubscriberBase, IPresentationProvider
{
    protected static readonly TimeSpan BackstopInterval = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions JsonOptions = DevBridgeIpcContract.CreateJsonOptions();

    private int _dirty = 1;
    private long _generation;
    private string? _cachedStateJson;

    protected PresentationProviderBase(ILogger logger, SpheneMediator mediator) : base(logger, mediator)
    {
    }

    public abstract string ProviderId { get; }
    public long Generation => Interlocked.CompareExchange(ref _generation, 0, 0);
    public string RefreshState { get; protected set; } = "unloaded";
    public bool IsPartial { get; protected set; }
    public string? CachedStateJson => Volatile.Read(ref _cachedStateJson);
    public DateTimeOffset? LastBuiltUtc { get; private set; }

    public void MarkDirty() => Interlocked.Exchange(ref _dirty, 1);

    /// <summary>Session-scope reset: the presentation media registry was
    /// cleared, so cached serializations must not be reused - the next rebuild
    /// has to re-run the full state path so side effects like media
    /// registration execute again.</summary>
    public void InvalidateForSession()
    {
        InvalidateCachedContent();
        Interlocked.Exchange(ref _dirty, 1);
    }

    protected virtual void InvalidateCachedContent()
    {
        Volatile.Write(ref _cachedStateJson, null);
    }

    public bool RebuildIfNeeded(DateTimeOffset nowUtc, bool force)
    {
        var dirty = Interlocked.CompareExchange(ref _dirty, 0, 0) == 1;
        var backstopDue = LastBuiltUtc == null || nowUtc - LastBuiltUtc.Value >= BackstopInterval;
        if (!force && !dirty && !backstopDue) return false;

        string? json;
        try
        {
            json = BuildStateJson();
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Development presentation provider {provider} rebuild failed", ProviderId);
            RefreshState = "error";
            LastBuiltUtc = nowUtc;
            return false;
        }

        LastBuiltUtc = nowUtc;
        if (json == null)
        {
            if (_cachedStateJson != null)
            {
                Volatile.Write(ref _cachedStateJson, null);
                Interlocked.Increment(ref _generation);
                return true;
            }
            return false;
        }

        if (!string.Equals(json, Volatile.Read(ref _cachedStateJson), StringComparison.Ordinal))
        {
            Volatile.Write(ref _cachedStateJson, json);
            Interlocked.Increment(ref _generation);
            return true;
        }
        return false;
    }

    /// <summary>Builds the sanitized provider state serialization on the
    /// framework thread. Return null when the domain is genuinely unavailable
    /// (the provider then reports no snapshot at all).</summary>
    protected abstract string? BuildStateJson();

    protected static string Serialize<T>(T state) => JsonSerializer.Serialize(state, JsonOptions);

    protected void SubscribeDirty<T>() where T : MessageBase
        => Mediator.Subscribe<T>(this, _ => MarkDirty());
}
