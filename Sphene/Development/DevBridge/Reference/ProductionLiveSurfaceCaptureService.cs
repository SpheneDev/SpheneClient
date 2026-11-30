using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sphene.DevBridge.Contracts;
using Sphene.Development.DevBridge.Presentation;
using Sphene.Services;
using Sphene.SpheneConfiguration;

namespace Sphene.Development.DevBridge.Reference;

/// <summary>
/// Development-only live-surface reference capture. On explicit request the
/// service arms <see cref="DevBridgeLiveSurfaceCapture"/>; the next normal
/// production CompactUI draw appends an ImDrawCallback whose recorded
/// backbuffer copy contains the exact composited pixels of the real window
/// (scene-composited translucency included). The region is encoded to PNG and
/// registered through the existing memory-only approved-media transport.
/// Nothing is captured unless the owner explicitly requests it, the window
/// itself is never forced open, and no pixels outside the window rect are read.
/// </summary>
internal sealed class ProductionLiveSurfaceCaptureService
{
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(12);

    private readonly ILogger<ProductionLiveSurfaceCaptureService> _logger;
    private readonly ScreenCaptureService _screenCapture;
    private readonly DevBridgePresentationMediaService _mediaService;
    private readonly DevBridgePresentationRegistry _presentationRegistry;
    private readonly SpheneConfigService _configService;

    public ProductionLiveSurfaceCaptureService(
        ILogger<ProductionLiveSurfaceCaptureService> logger,
        ScreenCaptureService screenCapture,
        DevBridgePresentationMediaService mediaService,
        DevBridgePresentationRegistry presentationRegistry,
        SpheneConfigService configService)
    {
        _logger = logger;
        _screenCapture = screenCapture;
        _mediaService = mediaService;
        _presentationRegistry = presentationRegistry;
        _configService = configService;
    }

    public async Task<string> CaptureCompactUiAsync(CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var completion = new TaskCompletionSource<DevBridgeLiveSurfaceCapture.LiveSurfaceCaptureResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new DevBridgeLiveSurfaceCapture.PendingRequest(
            CaptureRegion,
            CollectProviderGenerations,
            () => _configService.Current.SelectedTheme,
            completion);
        if (!DevBridgeLiveSurfaceCapture.BeginPending(request))
            return ErrorJson("capture-already-pending", null);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CaptureTimeout);
            var result = await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (!result.Ok || result.Pixels == null)
                return ErrorJson(result.Error ?? "capture-failed", null);

            var pixels = result.Pixels;
            byte[] pngBytes;
            using (var image = Image.LoadPixelData<Rgba32>(MemoryMarshal.Cast<byte, Rgba32>(pixels.Rgba), pixels.Width, pixels.Height))
            {
                using var stream = new MemoryStream();
                await image.SaveAsPngAsync(stream).ConfigureAwait(false);
                pngBytes = stream.ToArray();
            }
            if (pngBytes.Length == 0 || pngBytes.Length > 2L * 1024L * 1024L)
                return ErrorJson("png-bounds", "Encoded live surface PNG exceeded the approved-media bound.");

            stopwatch.Stop();
            var now = DateTimeOffset.UtcNow;
            var clientVersion = typeof(ProductionLiveSurfaceCaptureService).Assembly.GetName().Version?.ToString() ?? "unknown";
            // Measured comparison backdrop: the capture rect is the window
            // rect, so the four extreme corner patches are the real scene
            // behind the rounded window corners. Sampling the raw capture
            // pixels (not the re-encoded PNG) keeps the tone exact.
            var backdropSample = ProductionBackdropSampler.SampleCorners(pixels.Rgba, pixels.Width, pixels.Height);
            var metadata = new ProductionReferenceMetadata(
                ProductionReferenceContract.Schema,
                ProductionReferenceContract.SchemaVersion,
                ProductionReferenceContract.CompactUiWindowId,
                clientVersion,
                result.LogicalSize.X,
                result.LogicalSize.Y,
                pixels.Width,
                pixels.Height,
                result.UiScale,
                result.FramebufferScale.X,
                result.FramebufferScale.Y,
                "dalamud-font-atlas:live-active-fonts",
                "live:" + string.Join(";", result.Generations
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => kv.Key + "=" + kv.Value)),
                "game-backbuffer:composited-scene+window",
                now,
                now,
                "production-live-surface",
                stopwatch.Elapsed.TotalMilliseconds,
                null,
                "Normal production CompactUI window captured from the game backbuffer inside the real render path (explicit request, memory-only, scene-composited translucency included).",
                ProductionReferenceContract.KindLiveSurface,
                true,
                new Dictionary<string, long>(result.Generations, StringComparer.Ordinal),
                result.ThemeName,
                result.ImGuiTimeSeconds,
                PresentationWindowIds.MainInstance,
                backdropSample);

            var hash = _mediaService.RegisterProductionReference(pngBytes, metadata)
                ?? throw new InvalidOperationException("Live surface reference failed metadata validation or media bounds.");
            var payload = new ProductionReferenceRenderResult(true, null, hash, metadata);
            return JsonSerializer.Serialize(payload, ProductionReferenceContract.JsonOptions);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            DevBridgeLiveSurfaceCapture.CancelPending(request);
            _logger.LogDebug("Live surface capture timed out because the CompactUI did not draw");
            return ErrorJson("compact-ui-window-not-drawn",
                "The live CompactUI did not draw within the capture window. Open the Sphene CompactUI in game, keep it visible and retry the explicit capture.");
        }
        catch (Exception ex)
        {
            DevBridgeLiveSurfaceCapture.CancelPending(request);
            _logger.LogDebug(ex, "Live surface capture failed");
            return ErrorJson("capture-failed", ex.Message);
        }
    }

    private DevBridgeLiveSurfaceCapture.LiveSurfacePixels? CaptureRegion(Vector2 min, Vector2 max)
        => _screenCapture.TryCapture(min, max, out var rgba, out var width, out var height)
            ? new DevBridgeLiveSurfaceCapture.LiveSurfacePixels(rgba, width, height)
            : null;

    private Dictionary<string, long> CollectProviderGenerations()
    {
        var generations = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var provider in _presentationRegistry.Providers)
            generations[provider.ProviderId] = provider.Generation;
        return generations;
    }

    private static string ErrorJson(string error, string? detail)
        => JsonSerializer.Serialize(
            new ProductionReferenceRenderResult(false,
                string.IsNullOrWhiteSpace(detail) ? error : error + ":" + detail, null, null),
            ProductionReferenceContract.JsonOptions);
}
