#pragma warning disable MA0048 // The render result record is private to this development IPC boundary.
#pragma warning disable S2696 // The blur suppression flag is deliberately scoped and restored on the UI thread.
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using Sphene.DevBridge.Contracts;
using Sphene.DevBridge.Shared;
using Sphene.Development.DevBridge.Presentation;
using Sphene.PlayerData.Factories;
using Sphene.PlayerData.Pairs;
using Sphene.SpheneConfiguration;
using Sphene.UI.Design;
using Sphene.UI.Panels;
using Sphene.WebAPI.SignalR.Utils;

namespace Sphene.Development.DevBridge.Reference;

/// <summary>
/// Development-only isolated CompactUI reference renderer. The production
/// window type is drawn in a private ImGui context sharing Dalamud's font
/// atlas, rasterized into a draw-list texture owned by this renderer, and
/// encoded through Dalamud's public texture readback service. It never touches
/// the game backbuffer, screen capture, Present, or another overlay's pixels.
/// </summary>
internal sealed class ProductionCompactUiReferenceRenderer : IDisposable
{
    private static readonly Vector4 ReferenceClearColor = new(0f, 0f, 0f, 0f);
    private static readonly Vector2 DefaultSize = new(425f, 720f);
    private static readonly Vector2 MaxSize = new(1024f, 1600f);

    private readonly ILogger<ProductionCompactUiReferenceRenderer> _logger;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IServiceProvider _services;
    private readonly ITextureProvider _textureProvider;
    private readonly ITextureReadbackProvider _textureReadbackProvider;
    private readonly DevBridgePresentationMediaService _mediaService;
    private readonly PairFactory _pairFactory;
    private readonly System.Threading.Lock _pendingLock = new();
    private PendingCapture? _pending;
    private bool _disposed;

    public ProductionCompactUiReferenceRenderer(
        ILogger<ProductionCompactUiReferenceRenderer> logger,
        IDalamudPluginInterface pluginInterface,
        IServiceProvider services,
        ITextureProvider textureProvider,
        ITextureReadbackProvider textureReadbackProvider,
        DevBridgePresentationMediaService mediaService,
        PairFactory pairFactory)
    {
        _logger = logger;
        _pluginInterface = pluginInterface;
        _services = services;
        _textureProvider = textureProvider;
        _textureReadbackProvider = textureReadbackProvider;
        _mediaService = mediaService;
        _pairFactory = pairFactory;
        _pluginInterface.UiBuilder.Draw += OnUiBuilderDraw;
    }

    public Task<string> RenderCompactUiAsync(string fixture, int width, int height, CancellationToken cancellationToken)
    {
        if (!PresentationFixtureData.CreateEnvelopes("standard").ContainsKey(DevBridgePresentationContract.PairsProvider))
            throw new InvalidOperationException("Shared presentation fixture data is unavailable.");
        if (fixture is not ("standard" or "dense" or "empty" or "degraded"))
            throw new ArgumentException("Unsupported fixture.", nameof(fixture));
        width = width <= 0 ? (int)DefaultSize.X : Math.Clamp(width, 320, (int)MaxSize.X);
        height = height <= 0 ? (int)DefaultSize.Y : Math.Clamp(height, 320, (int)MaxSize.Y);

        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingCapture(fixture, width, height, completion);
        lock (_pendingLock)
        {
            if (_pending != null)
                throw new InvalidOperationException("A production reference render is already pending.");
            _pending = pending;
        }

        cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        return completion.Task;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pluginInterface.UiBuilder.Draw -= OnUiBuilderDraw;
        lock (_pendingLock)
        {
            _pending?.Completion.TrySetCanceled();
            _pending = null;
        }
    }

    private void OnUiBuilderDraw()
    {
        PendingCapture? pending;
        lock (_pendingLock)
        {
            pending = _pending;
            _pending = null;
        }
        if (pending == null || _disposed) return;

        try
        {
            var render = RenderIsolatedFrame(pending);
            _ = CompleteCaptureAsync(pending, render);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Isolated CompactUI reference render failed before rasterization");
            pending.Completion.TrySetResult(ErrorJson("render-setup-failed", ex.Message));
        }
    }

    private IsolatedRenderResult RenderIsolatedFrame(PendingCapture pending)
    {
        var stopwatch = Stopwatch.StartNew();
        var logicalSize = new Vector2(pending.Width, pending.Height);
        var ownedPairs = new List<Pair>();
        var presentation = CreateFixturePresentation(pending.Fixture, ownedPairs);
        var fixtureConfig = CreateFixtureConfig(pending.Fixture);
        var priorTheme = SpheneTheme.Current;
        var priorContext = ImGui.GetCurrentContext();
        var sharedAtlas = ImGui.GetIO().Fonts;
        var fixtureContext = ImGui.CreateContext(sharedAtlas);
        var texture = _textureProvider.CreateDrawListTexture("sphene-devbridge-compactui-reference");
        CompactUi? window = null;

        try
        {
            var mainStyle = ImGui.GetStyle();
            ImGui.SetCurrentContext(fixtureContext);
            unsafe
            {
                *ImGui.GetStyle().Handle = *mainStyle.Handle;
            }

            var io = ImGui.GetIO();
            io.DisplaySize = logicalSize;
            io.DisplayFramebufferScale = Vector2.One;
            io.DeltaTime = 1f / 60f;
            io.FontGlobalScale = 1f;
            io.ConfigFlags = ImGuiConfigFlags.None;
            io.BackendFlags = ImGuiBackendFlags.None;
            io.MousePos = new Vector2(-float.MaxValue, -float.MaxValue);
            unsafe
            {
                io.IniFilename = null;
                io.LogFilename = null;
            }

            SpheneTheme.Current = new ThemeConfiguration();
            window = ActivatorUtilities.CreateInstance<CompactUi>(_services, fixtureConfig, presentation);
            window.IsOpen = true;
            window.DisableFadeInFadeOut = true;
            window.Position = Vector2.Zero;
            window.PositionCondition = ImGuiCond.Always;
            window.Size = logicalSize;
            window.SizeCondition = ImGuiCond.Always;

            var windowSystem = new WindowSystem("SpheneDevReference");
            windowSystem.AddWindow(window);

            SpheneUI.Chrome.SetDevReferenceRenderingActive(true);
            try
            {
                // Two frames mirror normal ImGui first-use stabilization while
                // remaining entirely inside the private context.
                for (var frame = 0; frame < 2; frame++)
                {
                    ImGui.NewFrame();
                    windowSystem.Draw();
                    ImGui.Render();
                }
            }
            finally
            {
                SpheneUI.Chrome.SetDevReferenceRenderingActive(false);
            }

            var drawData = ImGui.GetDrawData();
            if (drawData.IsNull || !drawData.Valid || drawData.CmdListsCount == 0)
                throw new InvalidOperationException("The private ImGui frame produced no draw data.");

            texture.Size = logicalSize;
            texture.ClearColor = ReferenceClearColor;
            texture.Draw(drawData);
            stopwatch.Stop();
            return new IsolatedRenderResult(texture, logicalSize, stopwatch.Elapsed.TotalMilliseconds, window, ownedPairs, fixtureConfig);
        }
        catch
        {
            window?.Dispose();
            foreach (var pair in ownedPairs) pair.Dispose();
            fixtureConfig.Dispose();
            texture.Dispose();
            throw;
        }
        finally
        {
            ImGui.SetCurrentContext(priorContext);
            ImGui.DestroyContext(fixtureContext);
            SpheneTheme.Current = priorTheme;
        }
    }

    private async Task CompleteCaptureAsync(PendingCapture pending, IsolatedRenderResult render)
    {
        try
        {
            var encodeStart = Stopwatch.GetTimestamp();
            var pngEncoder = _textureReadbackProvider.GetSupportedImageEncoderInfos()
                .FirstOrDefault(x => x.MimeTypes.Contains("image/png", StringComparer.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Dalamud texture readback does not expose a PNG encoder.");
            using var stream = new MemoryStream();
            await _textureReadbackProvider.SaveToStreamAsync(
                render.Texture,
                pngEncoder.ContainerGuid,
                stream,
                null,
                leaveWrapOpen: false,
                leaveStreamOpen: true,
                CancellationToken.None).ConfigureAwait(false);
            var pngBytes = stream.ToArray();
            if (pngBytes.Length == 0 || pngBytes.Length > 2L * 1024L * 1024L)
                throw new InvalidOperationException("Rendered reference PNG is empty or exceeds the 2 MiB approved-media bound.");

            var now = DateTimeOffset.UtcNow;
            var clientVersion = typeof(ProductionCompactUiReferenceRenderer).Assembly.GetName().Version?.ToString() ?? "unknown";
            var metadata = new ProductionReferenceMetadata(
                ProductionReferenceContract.Schema,
                ProductionReferenceContract.SchemaVersion,
                ProductionReferenceContract.CompactUiWindowId,
                clientVersion,
                render.LogicalSize.X,
                render.LogicalSize.Y,
                (int)render.LogicalSize.X,
                (int)render.LogicalSize.Y,
                1f,
                1f,
                1f,
                "dalamud-shared-font-atlas:game-font+default-font",
                "compact-ui-fixture:" + pending.Fixture,
                "draw-list-texture:transparent-alpha0,blur-disabled",
                now,
                now,
                "dalamud-private-imgui-context",
                render.RenderMilliseconds,
                Stopwatch.GetElapsedTime(encodeStart).TotalMilliseconds,
                "Development-only synthetic fixture rendered by the production CompactUI type in an isolated ImGui context. Not authoritative normal production output.",
                ProductionReferenceContract.KindFixtureIsolated);

            var hash = _mediaService.RegisterProductionReference(pngBytes, metadata)
                ?? throw new InvalidOperationException("Rendered reference failed metadata validation or media bounds.");
            var payload = new ProductionReferenceRenderResult(true, null, hash, metadata);
            pending.Completion.TrySetResult(JsonSerializer.Serialize(payload, ProductionReferenceContract.JsonOptions));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Isolated CompactUI reference readback or registration failed");
            pending.Completion.TrySetResult(ErrorJson("readback-or-registration-failed", ex.Message));
        }
        finally
        {
            render.Window.Dispose();
            foreach (var pair in render.OwnedPairs) pair.Dispose();
            render.FixtureConfig.Dispose();
        }
    }

    private FixtureCompactUiPresentationSource CreateFixturePresentation(string fixtureName, List<Pair> ownedPairs)
    {
        var server = FixtureState<PresentationServerConnectionState>(fixtureName, DevBridgePresentationContract.ServerConnectionProvider)
            ?? throw new InvalidOperationException("Fixture server state is missing.");
        var pairState = FixtureState<PresentationPairsState>(fixtureName, DevBridgePresentationContract.PairsProvider)
            ?? new PresentationPairsState([], 0, 0, 0, false);
        var shellState = FixtureState<PresentationSyncshellsState>(fixtureName, DevBridgePresentationContract.SyncshellsProvider)
            ?? new PresentationSyncshellsState([], false);

        var directPairs = new List<Pair>();
        var groupPairs = new Dictionary<GroupFullInfoDto, List<Pair>>();
        var pairsWithGroups = new Dictionary<Pair, List<GroupFullInfoDto>>();
        var pairIndex = new Dictionary<string, Pair>(StringComparer.Ordinal);
        var groupIndex = new Dictionary<string, GroupFullInfoDto>(StringComparer.Ordinal);

        foreach (var shell in shellState.Syncshells)
        {
            groupIndex[shell.Pseudonym] = CreateGroup(shell);
        }

        foreach (var entry in pairState.DirectPairs)
        {
            var status = Enum.TryParse<IndividualPairStatus>(entry.IndividualPairStatus, true, out var parsed)
                ? parsed
                : entry.IsOneSided ? IndividualPairStatus.OneSided : IndividualPairStatus.Bidirectional;
            var pair = CreatePair(entry, status, entry.GroupPseudonyms.ToList());
            pairIndex[entry.Pseudonym] = pair;
            directPairs.Add(pair);
            ownedPairs.Add(pair);
        }

        foreach (var shell in shellState.Syncshells)
        {
            if (!groupIndex.TryGetValue(shell.Pseudonym, out var group)) continue;
            var members = new List<Pair>();
            foreach (var member in shell.Members)
            {
                if (string.Equals(member.Pseudonym, server.OwnPseudonym, StringComparison.Ordinal)) continue;
                if (!pairIndex.TryGetValue(member.Pseudonym, out var pair))
                {
                    pair = CreatePair(member, shell.Pseudonym);
                    pairIndex[member.Pseudonym] = pair;
                    ownedPairs.Add(pair);
                }
                if (!pair.UserPair.Groups.Contains(shell.Pseudonym, StringComparer.Ordinal))
                    pair.UserPair.Groups.Add(shell.Pseudonym);
                members.Add(pair);
            }
            groupPairs[group] = members;
        }

        foreach (var pair in pairIndex.Values)
        {
            var groups = pair.UserPair.Groups
                .Select(gid => groupIndex.TryGetValue(gid, out var group) ? group : null)
                .Where(group => group != null)
                .Cast<GroupFullInfoDto>()
                .ToList();
            pairsWithGroups[pair] = groups;
        }

        var serverState = ParseServerState(server.ServerState, ServerState.Connected);
        var displayState = ParseServerState(server.DisplayServerState, serverState);
        return new FixtureCompactUiPresentationSource
        {
            MutableDirectPairs = directPairs,
            MutableGroupPairs = groupPairs,
            MutablePairsWithGroups = pairsWithGroups,
            UnseenInboundIndividualPairRequestCount = 0,
            DisplayServerState = displayState,
            ServerState = serverState,
            IsConnected = server.IsConnected,
            IsConnectionPaused = server.IsConnectionPaused,
            HasEverConnected = server.HasEverConnected,
            IsPostGraceUiHoldActive = server.IsPostGraceUiHoldActive,
            PostGraceUiHoldReason = server.PostGraceUiHoldReason ?? string.Empty,
            PostGraceUiHoldStageValue = server.IsPostGraceUiHoldActive ? 2 : 0,
            PostGraceUiHoldElapsed = TimeSpan.Zero,
            InitialConnectElapsed = TimeSpan.Zero,
            IsTransientDisconnectInProgress = false,
            IsCurrentVersion = server.IsCurrentVersion,
            CurrentClientVersion = Version.TryParse(server.CurrentClientVersion, out var version) ? version : new Version(1, 1, 17, 0),
            AuthFailureMessage = server.AuthFailureRedacted ?? string.Empty,
            UID = server.OwnPseudonym ?? "u-fixture-self",
            OwnAlias = server.OwnAliasRedacted,
            OwnDisplayName = server.OwnDisplayNameRedacted,
            DisplayName = server.OwnDisplayNameRedacted ?? server.OwnAliasRedacted ?? "Fixture User",
            ControlledTextureSizeBytes = 0,
            ControlledTextureConversionActive = false,
        };
    }

    private Pair CreatePair(PresentationPairEntry entry, IndividualPairStatus status, List<string> groups)
    {
        var own = UserPermissions.Sticky;
        var other = UserPermissions.NoneSet;
        if (entry.IsPaused) own |= UserPermissions.Paused;
        if (entry.IsPausedByOther) other |= UserPermissions.Paused;
        if (!entry.SyncAnimations) own |= UserPermissions.DisableAnimations;
        if (!entry.SyncSounds) own |= UserPermissions.DisableSounds;
        if (!entry.SyncVfx) own |= UserPermissions.DisableVFX;
        var displayName = entry.DisplayNameRedacted;
        var user = new UserData(entry.Pseudonym, null, false, displayName);
        var dto = new UserFullPairDto(user, status, groups, own, other, true)
        {
            RemoteClientVersion = entry.RemoteClientVersion,
        };
        var pair = _pairFactory.Create(dto);
        pair.ApplyDevFixturePresentationState(entry.IsOnline, entry.IsVisible, entry.IsMutuallyVisible,
            entry.IsOnline ? displayName : string.Empty,
            entry.LastAppliedDataBytes,
            entry.LastAppliedDataTris,
            entry.LastAppliedApproximateVramBytes);
        return pair;
    }

    private Pair CreatePair(PresentationSyncshellMember member, string groupGid)
    {
        var displayName = member.DisplayNameRedacted;
        var user = new UserData(member.Pseudonym, null, false, displayName);
        var own = UserPermissions.Sticky | (member.IsPaused ? UserPermissions.Paused : UserPermissions.NoneSet);
        var dto = new UserFullPairDto(user, IndividualPairStatus.None, [groupGid], own, UserPermissions.NoneSet, true);
        var pair = _pairFactory.Create(dto);
        pair.ApplyDevFixturePresentationState(member.IsOnline, member.IsVisible, member.IsVisible,
            member.IsOnline ? displayName : string.Empty, -1, -1, -1);
        return pair;
    }

    private static GroupFullInfoDto CreateGroup(PresentationSyncshellEntry shell)
    {
        var alias = shell.AliasRedacted;
        var group = new GroupData(shell.Pseudonym, alias);
        var owner = new UserData(shell.Pseudonym + ":owner", null, false, alias + " Owner");
        var infos = shell.Members.ToDictionary(
            member => member.Pseudonym,
            member => member.Role switch
            {
                "Moderator" => GroupPairUserInfo.IsModerator,
                "Pinned" => GroupPairUserInfo.IsPinned,
                "Staff" => GroupPairUserInfo.IsStaff,
                _ => GroupPairUserInfo.None,
            },
            StringComparer.Ordinal);
        var ownInfo = GroupPairUserInfo.None;
        if (shell.IsOwner || shell.IsModerator) ownInfo |= GroupPairUserInfo.IsModerator;
        return new GroupFullInfoDto(group, owner, GroupPermissions.NoneSet,
            GroupUserPreferredPermissions.NoneSet, ownInfo, infos, shell.MemberCount,
            shell.Members.ToDictionary(m => m.Pseudonym,
                m => new UserData(m.Pseudonym, null, false, m.DisplayNameRedacted), StringComparer.Ordinal));
    }

    private static SpheneConfigService CreateFixtureConfig(string fixtureName)
    {
        var config = new SpheneConfigService(Path.Combine(Path.GetTempPath(), "sphene-dev-reference-no-write"));
        var settings = FixtureState<PresentationUiSettingsState>(fixtureName, DevBridgePresentationContract.UiSettingsProvider);
        if (settings == null) return config;
        foreach (var (key, value) in settings.Values)
        {
            var enabled = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            switch (key)
            {
                case "showOfflineUsersSeparately": config.Current.ShowOfflineUsersSeparately = enabled; break;
                case "showSyncshellOfflineUsersSeparately": config.Current.ShowSyncshellOfflineUsersSeparately = enabled; break;
                case "showVisibleUsersSeparately": config.Current.ShowVisibleUsersSeparately = enabled; break;
                case "showSyncshellUsersInVisible": config.Current.ShowSyncshellUsersInVisible = enabled; break;
                case "showVisibleSyncshellUsersOnlyInSyncshells": config.Current.ShowVisibleSyncshellUsersOnlyInSyncshells = enabled; break;
                case "groupUpSyncshells": config.Current.GroupUpSyncshells = enabled; break;
                case "showTransferBars": config.Current.ShowTransferBars = enabled; break;
                case "showTransferWindow": config.Current.ShowTransferWindow = enabled; break;
                case "showUploading": config.Current.ShowUploading = enabled; break;
                case "showUploadingBigText": config.Current.ShowUploadingBigText = enabled; break;
                case "profilePopoutRight": config.Current.ProfilePopoutRight = enabled; break;
                case "profilesShow": config.Current.ProfilesShow = enabled; break;
                case "hubOnboardingHintSeen": config.Current.HubOnboardingHintSeen = enabled; break;
                case "openPopupOnAdd": config.Current.OpenPopupOnAdd = enabled; break;
                case "isIncognitoModeActive": config.Current.IsIncognitoModeActive = enabled; break;
            }
        }
        return config;
    }

    private static T? FixtureState<T>(string fixtureName, string providerId)
    {
        var envelopes = PresentationFixtureData.CreateEnvelopes(fixtureName);
        if (!envelopes.TryGetValue(providerId, out var envelopeJson)) return default;
        var envelope = JsonSerializer.Deserialize<PresentationStateEnvelope>(envelopeJson, DevBridgeIpcContract.CreateJsonOptions());
        if (envelope == null) return default;
        return JsonSerializer.Deserialize<T>(envelope.StateJson, DevBridgeIpcContract.CreateJsonOptions());
    }

    private static ServerState ParseServerState(string? value, ServerState fallback)
        => Enum.TryParse<ServerState>(value, true, out var parsed) ? parsed : fallback;

    private static string ErrorJson(string error, string? detail)
        => JsonSerializer.Serialize(new ProductionReferenceRenderResult(false, string.IsNullOrWhiteSpace(detail) ? error : error + ":" + detail, null, null), ProductionReferenceContract.JsonOptions);

    private sealed record PendingCapture(string Fixture, int Width, int Height, TaskCompletionSource<string> Completion);

    private sealed record IsolatedRenderResult(
        IDrawListTextureWrap Texture,
        Vector2 LogicalSize,
        double RenderMilliseconds,
        CompactUi Window,
        List<Pair> OwnedPairs,
        SpheneConfigService FixtureConfig);
}
