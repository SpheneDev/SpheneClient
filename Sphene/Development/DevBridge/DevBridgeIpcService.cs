using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using Sphene.DevBridge.Contracts;
using Sphene.Services;
using Sphene.Services.Appearance;
using Sphene.Services.WorkbenchCapture;
using Sphene.Development.DevBridge.Presentation;
using Sphene.Development.DevBridge.Reference;
using Sphene.SpheneConfiguration;

namespace Sphene.Development.DevBridge;

internal sealed class DevBridgeIpcService : IHostedService, IDisposable
{
    // Font-atlas textures register up to 16 MB per object, so the fetch
    // bound must cover the largest approved media the presentation service
    // accepts - a lower bound here rejects the bytes the manifest already
    // announced and silently breaks the whole media publish.
    private const long MaxApprovedMediaBytes = 16L * 1024L * 1024L;
    private const int MaxApprovedMediaEntries = 128;
    private static readonly HashSet<string> ApprovedMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"
    };

    private readonly ILogger<DevBridgeIpcService> _logger;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly CharacterInspectorService _inspectorService;
    private readonly WorkbenchCaptureService _captureService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly AppearanceEquipmentIconService _iconService;
    private readonly CharaDataConfigService _charaDataConfigService;
    private readonly DevBridgePresentationMediaService _presentationMedia;
    private readonly JsonSerializerOptions _jsonOptions = DevBridgeIpcContract.CreateJsonOptions();

    private readonly DevBridgePresentationRegistry _presentationRegistry;
    private readonly ProductionCompactUiReferenceRenderer _productionReferenceRenderer;
    private readonly ProductionLiveSurfaceCaptureService _liveSurfaceCapture;
    private ICallGateProvider<int>? _getApiVersion;
    private ICallGateProvider<string>? _getCapabilities;
    private ICallGateProvider<Task<string>>? _getSnapshot;
    private ICallGateProvider<string>? _getMediaManifest;
    private ICallGateProvider<string, string>? _getMediaBytes;
    private ICallGateProvider<string, Task<string>>? _getPresentationSnapshot;
    private ICallGateProvider<string, string, Task<string>>? _getPresentationSnapshotV2;
    private ICallGateProvider<string, int, int, Task<string>>? _renderCompactUiProductionReference;
    private ICallGateProvider<Task<string>>? _captureCompactUiLiveSurface;
    private bool _disposed;

    public DevBridgeIpcService(
        ILogger<DevBridgeIpcService> logger,
        IDalamudPluginInterface pluginInterface,
        CharacterInspectorService inspectorService,
        WorkbenchCaptureService captureService,
        DalamudUtilService dalamudUtil,
        AppearanceEquipmentIconService iconService,
        CharaDataConfigService charaDataConfigService,
        DevBridgePresentationRegistry presentationRegistry,
        DevBridgePresentationMediaService presentationMedia,
        ProductionCompactUiReferenceRenderer productionReferenceRenderer,
        ProductionLiveSurfaceCaptureService liveSurfaceCapture)
    {
        _logger = logger;
        _pluginInterface = pluginInterface;
        _inspectorService = inspectorService;
        _captureService = captureService;
        _dalamudUtil = dalamudUtil;
        _iconService = iconService;
        _charaDataConfigService = charaDataConfigService;
        _presentationRegistry = presentationRegistry;
        _presentationMedia = presentationMedia;
        _productionReferenceRenderer = productionReferenceRenderer;
        _liveSurfaceCapture = liveSurfaceCapture;
    }

    private string ApprovedMediaDirectory => Path.Combine(_pluginInterface.ConfigDirectory.FullName, "devbridge-approved-media");

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting development bridge IPC provider");
        _getApiVersion = _pluginInterface.GetIpcProvider<int>(DevBridgeIpcContract.GetApiVersionName);
        _getApiVersion.RegisterFunc(() => DevBridgeIpcContract.ApiVersion);
        _getCapabilities = _pluginInterface.GetIpcProvider<string>(DevBridgeIpcContract.GetCapabilitiesName);
        _getCapabilities.RegisterFunc(GetCapabilities);
        _getSnapshot = _pluginInterface.GetIpcProvider<Task<string>>(DevBridgeIpcContract.GetCharacterInspectorSnapshotName);
        _getSnapshot.RegisterFunc(GetCharacterInspectorSnapshotAsync);
        _getMediaManifest = _pluginInterface.GetIpcProvider<string>(DevBridgeIpcContract.GetApprovedMediaManifestName);
        _getMediaManifest.RegisterFunc(GetApprovedMediaManifest);
        _getMediaBytes = _pluginInterface.GetIpcProvider<string, string>(DevBridgeIpcContract.GetApprovedMediaBytesName);
        _getMediaBytes.RegisterFunc(GetApprovedMediaBytes);
        _getPresentationSnapshot = _pluginInterface.GetIpcProvider<string, Task<string>>(DevBridgeIpcContract.GetPresentationSnapshotName);
        _getPresentationSnapshot.RegisterFunc(GetPresentationSnapshotAsync);
        _getPresentationSnapshotV2 = _pluginInterface.GetIpcProvider<string, string, Task<string>>(DevBridgeIpcContract.GetPresentationSnapshotV2Name);
        _getPresentationSnapshotV2.RegisterFunc(GetPresentationSnapshotV2Async);
        _renderCompactUiProductionReference = _pluginInterface.GetIpcProvider<string, int, int, Task<string>>(DevBridgeIpcContract.RenderCompactUiProductionReferenceName);
        _renderCompactUiProductionReference.RegisterFunc(RenderCompactUiProductionReference);
        _captureCompactUiLiveSurface = _pluginInterface.GetIpcProvider<Task<string>>(DevBridgeIpcContract.CaptureCompactUiLiveSurfaceName);
        _captureCompactUiLiveSurface.RegisterFunc(CaptureCompactUiLiveSurface);
        _logger.LogInformation("Started development bridge IPC provider");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Unregister();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unregister();
    }

    private void Unregister()
    {
        _getApiVersion?.UnregisterFunc();
        _getCapabilities?.UnregisterFunc();
        _getSnapshot?.UnregisterFunc();
        _getMediaManifest?.UnregisterFunc();
        _getMediaBytes?.UnregisterFunc();
        _getPresentationSnapshot?.UnregisterFunc();
        _getPresentationSnapshotV2?.UnregisterFunc();
        _renderCompactUiProductionReference?.UnregisterFunc();
        _captureCompactUiLiveSurface?.UnregisterFunc();
    }

    private string GetCapabilities()
    {
        try
        {
            var snapshot = _inspectorService.Snapshot;
            var providers = new List<DevBridgeProviderCapabilitiesDto>
            {
                new DevBridgeProviderCapabilitiesDto(
                    DevBridgeIpcContract.CharacterInspectorProviderId,
                    snapshot != null,
                    snapshot?.RefreshState ?? "unavailable",
                    snapshot?.IsStale ?? false,
                    snapshot?.IsPartial ?? false,
                    snapshot?.Generation,
                    ["snapshot", "asset-manifest", "layout-metrics", "environment"])
            };
            foreach (var provider in _presentationRegistry.Providers)
            {
                providers.Add(new DevBridgeProviderCapabilitiesDto(
                    provider.ProviderId,
                    provider.CachedStateJson != null,
                    provider.RefreshState,
                    string.Equals(provider.RefreshState, "stale", StringComparison.Ordinal),
                    provider.IsPartial,
                    provider.Generation,
                    ["presentation-state"]));
            }
            var version = typeof(DevBridgeIpcService).Assembly.GetName().Version?.ToString() ?? "unknown";
            var response = new DevBridgeCapabilitiesDto(
                true,
                null,
                DevBridgeIpcContract.ApiVersion,
                version,
                DevBridgeIpcContract.CaptureSchema,
                DevBridgeIpcContract.CaptureSchemaVersion,
                DevBridgeIpcContract.MaxPayloadBytes,
                providers.ToArray(),
                [DevBridgeIpcContract.ScopeCharacterInspectorRead, DevBridgeIpcContract.ScopeApprovedMediaRead, DevBridgeIpcContract.ScopePresentationRead, DevBridgeIpcContract.ScopeProductionReferenceRender],
                PresentationContractCatalog.Serialize(PresentationContractCatalog.Build()));
            return JsonSerializer.Serialize(response, _jsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Development bridge capability query failed");
            return SerializeCapabilitiesError("capability-query-failed");
        }
    }

    private async Task<string> GetCharacterInspectorSnapshotAsync()
    {
        try
        {
            var snapshot = _inspectorService.Snapshot;
            if (snapshot == null)
            {
                return SerializeSnapshotError("snapshot-unavailable", 0);
            }

            var capture = await _dalamudUtil.RunOnFrameworkThread(() => _captureService.BuildCapture(snapshot, CharacterInspectorCaptureViewState.Default, _iconService, _charaDataConfigService.Current, includeWindowMetrics: false)).ConfigureAwait(false);
            var captureJson = JsonSerializer.Serialize(capture, WorkbenchCaptureArchive.JsonOptions);
            var payloadBytes = Encoding.UTF8.GetByteCount(captureJson);
            if (payloadBytes > DevBridgeIpcContract.MaxPayloadBytes)
            {
                return SerializeSnapshotError("payload-too-large", snapshot.Generation);
            }

            var response = new DevBridgeSnapshotResponseDto(
                true,
                null,
                DevBridgeIpcContract.CharacterInspectorProviderId,
                snapshot.Generation,
                capture.Format,
                capture.SchemaVersion,
                captureJson);
            return JsonSerializer.Serialize(response, _jsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Development bridge snapshot query failed");
            return SerializeSnapshotError("snapshot-query-failed", 0);
        }
    }


    private Task<string> RenderCompactUiProductionReference(string fixture, int width, int height)
    {
        try
        {
            return _productionReferenceRenderer.RenderCompactUiAsync(fixture, width, height, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Development bridge production reference request failed before queueing");
            var result = new ProductionReferenceRenderResult(false, "request-rejected:" + ex.GetType().Name, null, null);
            return Task.FromResult(JsonSerializer.Serialize(result, ProductionReferenceContract.JsonOptions));
        }
    }

    private async Task<string> CaptureCompactUiLiveSurface()
    {
        try
        {
            return await _liveSurfaceCapture.CaptureCompactUiAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Development bridge live surface capture request failed before queueing");
            var result = new ProductionReferenceRenderResult(false, "request-rejected:" + ex.GetType().Name, null, null);
            return JsonSerializer.Serialize(result, ProductionReferenceContract.JsonOptions);
        }
    }

    private Task<string> GetPresentationSnapshotV2Async(string providerId, string sessionScope)
    {
        if (PresentationSanitizer.SetSessionScope(sessionScope))
        {
            _presentationMedia.ClearSessionMedia();
            foreach (var provider in _presentationRegistry.Providers) provider.InvalidateForSession();
        }
        return GetPresentationSnapshotAsync(providerId);
    }

    private async Task<string> GetPresentationSnapshotAsync(string providerId)
    {
        try
        {
            if (string.Equals(providerId, DevBridgeIpcContract.CharacterInspectorProviderId, StringComparison.Ordinal))
            {
                return await GetCharacterInspectorSnapshotAsync().ConfigureAwait(false);
            }

            if (!DevBridgePresentationContract.IsPresentationProvider(providerId))
            {
                return SerializePresentationError(providerId, "unknown-provider", 0);
            }

            var provider = _presentationRegistry.GetProvider(providerId);
            if (provider == null)
            {
                return SerializePresentationError(providerId, "provider-unregistered", 0);
            }

            // Rebuild-on-demand: the IPC call itself is a valid reason to
            // refresh stale state once, still on the framework thread.
            await _dalamudUtil.RunOnFrameworkThread(() => provider.RebuildIfNeeded(DateTimeOffset.UtcNow, force: false)).ConfigureAwait(false);

            var stateJson = provider.CachedStateJson;
            if (stateJson == null)
            {
                return SerializePresentationError(providerId, "snapshot-unavailable", provider.Generation);
            }

            var envelope = new PresentationStateEnvelope(
                provider.ProviderId,
                DevBridgePresentationContract.PresentationSchema,
                DevBridgePresentationContract.PresentationSchemaVersion,
                provider.Generation,
                DateTimeOffset.UtcNow,
                provider.RefreshState,
                provider.IsPartial,
                provider.RefreshState is "unavailable" or "error" or "unloaded" ? provider.RefreshState : null,
                stateJson);
            var captureJson = JsonSerializer.Serialize(envelope, _jsonOptions);
            var payloadBytes = Encoding.UTF8.GetByteCount(captureJson);
            if (payloadBytes > DevBridgeIpcContract.MaxPayloadBytes)
            {
                return SerializePresentationError(providerId, "payload-too-large", provider.Generation);
            }

            var response = new DevBridgeSnapshotResponseDto(
                true,
                null,
                provider.ProviderId,
                provider.Generation,
                DevBridgePresentationContract.PresentationSchema,
                DevBridgePresentationContract.PresentationSchemaVersion,
                captureJson);
            return JsonSerializer.Serialize(response, _jsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Development bridge presentation snapshot query failed");
            return SerializePresentationError(providerId ?? "unknown", "snapshot-query-failed", 0);
        }
    }

    private string SerializePresentationError(string providerId, string error, long generation)
        => JsonSerializer.Serialize(new DevBridgeSnapshotResponseDto(
            false, error, providerId, generation,
            DevBridgePresentationContract.PresentationSchema, DevBridgePresentationContract.PresentationSchemaVersion, null), _jsonOptions);

    private string GetApprovedMediaManifest()
    {
        try
        {
            var entries = EnumerateApprovedMedia().Select(entry => entry.Entry)
                .Concat(_presentationMedia.ManifestEntries())
                .Take(MaxApprovedMediaEntries)
                .ToArray();
            return JsonSerializer.Serialize(new DevBridgeMediaManifestResponseDto(true, null, entries), _jsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Development bridge approved-media manifest query failed");
            return JsonSerializer.Serialize(new DevBridgeMediaManifestResponseDto(false, "media-manifest-query-failed", []), _jsonOptions);
        }
    }

    private string GetApprovedMediaBytes(string hash)
    {
        try
        {
            if (!IsValidMediaHash(hash))
            {
                return SerializeMediaBytesError(hash, "invalid-media-hash");
            }

            var match = EnumerateApprovedMedia().FirstOrDefault(entry => string.Equals(entry.Entry.Hash, hash, StringComparison.Ordinal));
            byte[] bytes;
            string contentType;
            if (match != null)
            {
                bytes = File.ReadAllBytes(match.Path!);
                contentType = match.Entry.ContentType;
            }
            else if (_presentationMedia.TryGetMedia(hash, out var mediaBytes, out var mediaContentType))
            {
                bytes = mediaBytes;
                contentType = mediaContentType;
            }
            else
            {
                return SerializeMediaBytesError(hash, "media-not-approved");
            }
            if (bytes.Length == 0 || bytes.Length > MaxApprovedMediaBytes || !string.Equals(ComputeMediaHash(bytes), hash, StringComparison.Ordinal))
            {
                return SerializeMediaBytesError(hash, "media-integrity-check-failed");
            }

            var response = new DevBridgeMediaBytesResponseDto(
                true,
                null,
                hash,
                contentType,
                bytes.Length,
                Convert.ToBase64String(bytes));
            return JsonSerializer.Serialize(response, _jsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Development bridge approved-media byte query failed");
            return SerializeMediaBytesError(hash, "media-byte-query-failed");
        }
    }

    private IEnumerable<ApprovedMediaFile> EnumerateApprovedMedia()
    {
        if (!Directory.Exists(ApprovedMediaDirectory)) yield break;
        foreach (var path in Directory.EnumerateFiles(ApprovedMediaDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            var extension = Path.GetExtension(path);
            if (!ApprovedMediaExtensions.Contains(extension)) continue;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is 0 or > MaxApprovedMediaBytes) continue;
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(path);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Development bridge approved-media file could not be read");
                continue;
            }

            var hash = ComputeMediaHash(bytes);
            yield return new ApprovedMediaFile(path, null, new DevBridgeMediaEntryDto(
                hash,
                Path.GetFileName(path),
                ContentTypeForExtension(extension),
                bytes.Length,
                AllowReplayStorage: true));
        }
    }

    private static string ComputeMediaHash(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes), 0, 20);

    private static bool IsValidMediaHash(string hash)
    {
        if (hash.Length != 40) return false;
        foreach (var c in hash)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }
        return true;
    }

    private static string ContentTypeForExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        _ => "application/octet-stream",
    };

    private string SerializeCapabilitiesError(string error)
        => JsonSerializer.Serialize(new DevBridgeCapabilitiesDto(
            false, error, DevBridgeIpcContract.ApiVersion, "unknown", DevBridgeIpcContract.CaptureSchema,
            DevBridgeIpcContract.CaptureSchemaVersion, DevBridgeIpcContract.MaxPayloadBytes, [], []), _jsonOptions);

    private string SerializeSnapshotError(string error, long generation)
        => JsonSerializer.Serialize(new DevBridgeSnapshotResponseDto(
            false, error, DevBridgeIpcContract.CharacterInspectorProviderId, generation,
            DevBridgeIpcContract.CaptureSchema, DevBridgeIpcContract.CaptureSchemaVersion, null), _jsonOptions);

    private string SerializeMediaBytesError(string hash, string error)
        => JsonSerializer.Serialize(new DevBridgeMediaBytesResponseDto(false, error, hash, "application/octet-stream", 0, null), _jsonOptions);

    private sealed record ApprovedMediaFile(string? Path, byte[]? Bytes, DevBridgeMediaEntryDto Entry);
}
