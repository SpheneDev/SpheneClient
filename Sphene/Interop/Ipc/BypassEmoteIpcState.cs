namespace Sphene.Interop.Ipc;

internal sealed class BypassEmoteIpcState
{
    private string _lastLiveIpcData = string.Empty;
    private string _lastCacheIpcData = string.Empty;

    public bool ApiAvailable { get; private set; }
    public bool PluginDetected { get; private set; }

    public bool UpdateApiState(bool versionSignal, bool versionCompatible, bool readySignal, bool isReady)
    {
        var wasAvailable = ApiAvailable;
        PluginDetected = versionSignal || readySignal;
        ApiAvailable = versionSignal && versionCompatible && readySignal && isReady;
        if (!ApiAvailable)
        {
            ClearIpcPayloads();
        }

        return ApiAvailable && !wasAvailable;
    }

    public void MarkDisposed()
    {
        ApiAvailable = false;
        PluginDetected = false;
        ClearIpcPayloads();
    }

    public string GetCachedPayload()
    {
        if (IsIpcDataPayload(_lastCacheIpcData))
        {
            return _lastCacheIpcData;
        }

        return IsIpcDataPayload(_lastLiveIpcData) ? _lastLiveIpcData : string.Empty;
    }

    public void CachePayload(string liveData, string? cacheData)
    {
        if (IsIpcDataPayload(liveData))
        {
            _lastLiveIpcData = liveData;
        }

        if (IsIpcDataPayload(cacheData))
        {
            _lastCacheIpcData = cacheData!;
        }
        else if (cacheData == null)
        {
            _lastCacheIpcData = string.Empty;
        }
    }

    public void ClearIpcPayloads()
    {
        _lastLiveIpcData = string.Empty;
        _lastCacheIpcData = string.Empty;
    }

    public static bool IsIpcDataPayload(string? data)
    {
        if (string.IsNullOrWhiteSpace(data))
        {
            return false;
        }

        return data.Contains("\"PlayerData\"", StringComparison.Ordinal)
               && data.Contains("\"Configuration\"", StringComparison.Ordinal);
    }
}
