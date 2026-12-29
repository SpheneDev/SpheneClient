using Microsoft.Extensions.Logging;
using Sphene.API.Dto.Group;
using Sphene.Services;
using Sphene.UI.Design;

namespace Sphene.UI.Syncshell;


/// <summary>
/// Background preparation for the media referenced by one community-page snapshot. The window can open immediately
/// while byte conversion, cache-file reads, media downloads and texture decode work happen off the draw thread.
/// </summary>
internal sealed class CommunityMediaPreloader : IDisposable
{
    private const int MaxParallelAssets = 4;
    private static readonly TimeSpan AssetByteTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan AssetDecodeTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaximumPrepareDuration = TimeSpan.FromSeconds(8);

    private readonly CommunityMediaClientService? _media;
    private readonly ILogger? _logger;
    private readonly CancellationTokenSource _disposeCts = new();
    private int _started;
    private int _disposed;
    private int _totalAssets;
    private int _completedAssets;
    private int _failedAssets;
    private volatile bool _complete;
    private volatile bool _scanComplete;
    private volatile bool _timedOut;

    public CommunityMediaPreloader(CommunityMediaClientService? media, ILogger? logger = null)
    {
        _media = media;
        _logger = logger;
    }

    /// <summary>True once every planned asset reached a terminal state or the bounded prepare window elapsed.</summary>
    public bool IsComplete => _complete;

    public int TotalAssets => Volatile.Read(ref _totalAssets);
    public int CompletedAssets => Volatile.Read(ref _completedAssets);
    public int FailedAssets => Volatile.Read(ref _failedAssets);
    public bool TimedOut => _timedOut;

    /// <summary>Texture key for the shell avatar once its bytes were resolved; null when the shell has no usable logo.</summary>
    public string? AvatarTextureKey { get; private set; }

    /// <summary>Human-readable progress detail shown under the loading status.</summary>
    public string ProgressDetail
    {
        get
        {
            var total = TotalAssets;
            if (total == 0)
            {
                return _scanComplete ? "the aether is already aligned" : "counting memories in the aether";
            }
            var terminal = CompletedAssets;
            var failed = FailedAssets;
            var attuned = Math.Max(0, terminal - failed);
            return failed > 0
                ? $"{attuned}/{total} memories attuned · {failed} will catch up later"
                : $"{terminal}/{total} memories attuned";
        }
    }

    /// <summary>Starts preparation once; the scan itself only copies media references and never decodes bytes.</summary>
    public void Start(SyncshellCommunityDto community, string texturePrefix)
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            IReadOnlyList<CommunityMediaAssetPlan> assets;
            try
            {
                assets = CommunityMediaPreloadPlan.Build(community, texturePrefix);
            }
            catch (Exception ex)
            {
                _scanComplete = true;
                _complete = true;
                _logger?.LogDebug(ex, "Community media preload scan failed");
                return;
            }
            Volatile.Write(ref _totalAssets, assets.Count);
            _scanComplete = true;
            if (assets.Count == 0)
            {
                _complete = true;
                return;
            }
            await RunAsync(assets, _disposeCts.Token).ConfigureAwait(false);
        });
    }

    private async Task RunAsync(IReadOnlyList<CommunityMediaAssetPlan> assets, CancellationToken ct)
    {
        using var throttle = new SemaphoreSlim(MaxParallelAssets);
        var workers = new List<Task>(assets.Count);
        foreach (var asset in assets)
        {
            workers.Add(PrepareAssetAsync(asset, throttle, ct));
        }

        var allWorkers = Task.WhenAll(workers);
        var timeout = Task.Delay(MaximumPrepareDuration);
        var finished = await Task.WhenAny(allWorkers, timeout).ConfigureAwait(false);
        if (finished == timeout)
        {
            _timedOut = true;
            _complete = true;
            try
            {
                await _disposeCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException ex)
            {
                _ = ex;
            }
            try
            {
                await allWorkers.ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                _ = ex;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Community media preload worker failed after timeout");
            }
            return;
        }

        try
        {
            await allWorkers.ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            _ = ex;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Community media preload failed");
        }
        finally
        {
            _complete = true;
        }
    }

    private async Task PrepareAssetAsync(CommunityMediaAssetPlan asset,
        SemaphoreSlim throttle, CancellationToken ct)
    {
        await throttle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var bytes = await ResolveBytesAsync(asset, ct).ConfigureAwait(false);
            if (bytes == null || bytes.Length == 0)
            {
                Interlocked.Increment(ref _failedAssets);
                return;
            }

            var key = asset.KeyFactory();
            if (asset.Kind == CommunityMediaAssetKind.Avatar)
            {
                AvatarTextureKey = key;
            }

            Task<Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap?>? decode = null;
            try
            {
                decode = SpheneUI.Media.PrewarmDecode(key, bytes);
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Community media prewarm could not start");
            }
            if (decode != null)
            {
                try
                {
                    _ = await decode.WaitAsync(AssetDecodeTimeout, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _failedAssets);
                    _logger?.LogDebug(ex, "Community media texture preload failed");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failedAssets);
            _logger?.LogDebug(ex, "Community media asset preparation failed");
        }
        finally
        {
            Interlocked.Increment(ref _completedAssets);
            throttle.Release();
        }
    }

    private async Task<byte[]?> ResolveBytesAsync(
        CommunityMediaAssetPlan asset, CancellationToken ct)
    {
        byte[]? bytes = null;
        if (asset.MediaHash != null && _media != null)
        {
            try
            {
                bytes = await _media.GetBytesAsync(asset.MediaHash, ct)
                    .WaitAsync(AssetByteTimeout, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Community media hash resolution did not finish in time");
            }
        }

        if (bytes is { Length: > 0 })
        {
            return bytes;
        }
        if (!string.IsNullOrEmpty(asset.Base64))
        {
            try
            {
                return Convert.FromBase64String(asset.Base64);
            }
            catch (FormatException ex)
            {
                _logger?.LogDebug(ex, "Community media base64 payload is invalid");
            }
        }
        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }
}
