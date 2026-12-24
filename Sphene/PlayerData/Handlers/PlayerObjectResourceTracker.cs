namespace Sphene.PlayerData.Handlers;

// Tracks which game paths the pair player object actually requests at runtime, keyed by the
// object address. Penumbra resource load events carry the requesting object, so construction-time
// and streaming requests of the live object are observable as they happen. The redraw relevance
// of a collection write depends on this: a redirect for a path the object never requests cannot
// change what the object displays, while a redirect for a path the object already resolved in
// pass-through (vanilla) form absolutely requires recreation.
internal sealed class PlayerObjectResourceTracker
{
    public const int MaxTrackedPaths = 2048;

    private readonly System.Threading.Lock _lock = new();
    private nint _trackedAddress;
    private readonly Dictionary<string, RequestRecord> _records = new(StringComparer.OrdinalIgnoreCase);

    public sealed class RequestRecord
    {
        public int RequestCount;
        public bool EverPassThrough;
        public bool LastResolutionPassThrough;
        public DateTime LastRequestUtc;
    }

    public void RecordRequest(nint objectAddress, nint currentPlayerAddress, string gamePath, string? resolvedFile, DateTime utcNow)
    {
        if (currentPlayerAddress == nint.Zero || objectAddress != currentPlayerAddress)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(gamePath))
        {
            return;
        }

        var normalizedGamePath = NormalizePath(gamePath);
        var passThrough = IsPassThroughResolution(normalizedGamePath, resolvedFile);
        lock (_lock)
        {
            if (_trackedAddress != currentPlayerAddress)
            {
                _trackedAddress = currentPlayerAddress;
                _records.Clear();
            }

            if (!_records.TryGetValue(normalizedGamePath, out var record))
            {
                if (_records.Count >= MaxTrackedPaths)
                {
                    return;
                }

                record = new RequestRecord();
                _records[normalizedGamePath] = record;
            }

            record.RequestCount++;
            record.LastRequestUtc = utcNow;
            record.EverPassThrough |= passThrough;
            record.LastResolutionPassThrough = passThrough;
        }
    }

    public bool TryGetRequest(nint currentPlayerAddress, string gamePath, out RequestRecord record)
    {
        record = null!;
        if (currentPlayerAddress == nint.Zero || string.IsNullOrWhiteSpace(gamePath))
        {
            return false;
        }

        var normalizedGamePath = NormalizePath(gamePath);
        lock (_lock)
        {
            if (_trackedAddress != currentPlayerAddress)
            {
                return false;
            }

            return _records.TryGetValue(normalizedGamePath, out record!);
        }
    }

    public int GetTrackedPathCount(nint currentPlayerAddress)
    {
        lock (_lock)
        {
            return _trackedAddress == currentPlayerAddress ? _records.Count : 0;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _trackedAddress = nint.Zero;
            _records.Clear();
        }
    }

    internal static string NormalizePath(string gamePath)
        => gamePath.Replace('\\', '/').ToLowerInvariant();

    internal static bool IsPassThroughResolution(string normalizedGamePath, string? resolvedFile)
    {
        if (string.IsNullOrWhiteSpace(resolvedFile))
        {
            return true;
        }

        var normalizedResolved = resolvedFile.Replace('\\', '/').ToLowerInvariant();
        if (normalizedResolved.StartsWith("|", StringComparison.Ordinal))
        {
            var parts = normalizedResolved.Split('|');
            if (parts.Length > 2)
            {
                normalizedResolved = parts[2];
            }
        }

        return string.Equals(normalizedResolved, normalizedGamePath, StringComparison.OrdinalIgnoreCase);
    }
}
