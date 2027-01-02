using Dalamud.Game.ClientState.Objects;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Sphene.FileCache;
using Sphene.Interop;
using Sphene.Interop.Ipc;
using Sphene.SpheneConfiguration;
using Sphene.SpheneConfiguration.Configurations;
using Sphene.PlayerData.Factories;
using Sphene.PlayerData.Pairs;
using Sphene.PlayerData.Services;
using Sphene.Services;
using Sphene.Services.Events;
using Sphene.Services.Mediator;
using Sphene.Services.ServerConfiguration;
using Sphene.UI;
using Sphene.UI.Panels;
using Sphene.UI.Syncshell;
using Sphene.UI.Hub;
using Sphene.UI.CharaDataHub;
using Sphene.UI.Components;
using Sphene.UI.Components.Popup;
using Sphene.UI.Handlers;
using Sphene.WebAPI;
using Sphene.WebAPI.Files;
using Sphene.WebAPI.SignalR;
using Sphene.WebAPI.SignalR.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NReco.Logging.File;
using System.Net.Http.Headers;
using System.Reflection;
using Sphene.Services.CharaData;
using Dalamud.Game;
using ShrinkU.Configuration;
using ShrinkU.Interop;
using ShrinkU.UI;
using System;
using System.Collections;
using System.IO;

namespace Sphene;

public sealed class Plugin : IAsyncDalamudPlugin
{
    private const string StableInternalName = "Sphene";
    private const string TestInternalName = "SpheneTest";

    private IHost _host = null!;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commandManager;
    private readonly IDataManager _gameData;
    private readonly IFramework _framework;
    private readonly IObjectTable _objectTable;
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly IChatGui _chatGui;
    private readonly IGameGui _gameGui;
    private readonly IDtrBar _dtrBar;
    private readonly IPluginLog _pluginLog;
    private readonly ITargetManager _targetManager;
    private readonly INotificationManager _notificationManager;
    private readonly ITextureProvider _textureProvider;
    private readonly ITextureReadbackProvider _textureReadbackProvider;
    private readonly IContextMenu _contextMenu;
    private readonly IGameInteropProvider _gameInteropProvider;
    private readonly IGameConfig _gameConfig;
    private readonly IPartyList _partyList;
    private readonly INamePlateGui _namePlateGui;
    private readonly IGameInventory _gameInventory;

    public Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commandManager, IDataManager gameData,
        IFramework framework, IObjectTable objectTable, IClientState clientState, ICondition condition, IChatGui chatGui,
        IGameGui gameGui, IDtrBar dtrBar, IPluginLog pluginLog, ITargetManager targetManager, INotificationManager notificationManager,
        ITextureProvider textureProvider, IContextMenu contextMenu, IGameInteropProvider gameInteropProvider, IGameConfig gameConfig,
        IPartyList partyList, INamePlateGui namePlateGui, IGameInventory gameInventory, ITextureReadbackProvider textureReadbackProvider)
    {
        _pluginInterface = pluginInterface;
        _commandManager = commandManager;
        _gameData = gameData;
        _framework = framework;
        _objectTable = objectTable;
        _clientState = clientState;
        _condition = condition;
        _chatGui = chatGui;
        _gameGui = gameGui;
        _dtrBar = dtrBar;
        _pluginLog = pluginLog;
        _targetManager = targetManager;
        _notificationManager = notificationManager;
        _textureProvider = textureProvider;
        _textureReadbackProvider = textureReadbackProvider;
        _contextMenu = contextMenu;
        _gameInteropProvider = gameInteropProvider;
        _gameConfig = gameConfig;
        _partyList = partyList;
        _namePlateGui = namePlateGui;
        _gameInventory = gameInventory;
    }

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        var otherName = string.Equals(_pluginInterface.InternalName, TestInternalName, StringComparison.OrdinalIgnoreCase)
            ? StableInternalName
            : TestInternalName;

        if (IsOtherVariantLoaded(otherName))
        {
            _chatGui.PrintError($"[{_pluginInterface.InternalName}] Cannot load while {otherName} is active. Disabling...");
            _pluginLog.Warning("Mutual exclusion: {Other} is already loaded. Self-disabling {Self}.", otherName, _pluginInterface.InternalName);
            _ = Task.Run(async () => await DisableSelfAsync().ConfigureAwait(false));
            return;
        }

        if (!Directory.Exists(_pluginInterface.ConfigDirectory.FullName))
            Directory.CreateDirectory(_pluginInterface.ConfigDirectory.FullName);
        Sphene.UI.Components.AreaArt.ConfigDir = _pluginInterface.ConfigDirectory.FullName;
        var traceDir = Path.Join(_pluginInterface.ConfigDirectory.FullName, "tracelog");
        if (!Directory.Exists(traceDir))
            Directory.CreateDirectory(traceDir);

        foreach (var file in Directory.EnumerateFiles(traceDir)
            .Select(f => new FileInfo(f))
            .OrderByDescending(f => f.LastWriteTimeUtc).Skip(9))
        {
            int attempts = 0;
            bool deleted = false;
            while (!deleted && attempts < 5)
            {
                try
                {
                    file.Delete();
                    deleted = true;
                }
                catch
                {
                    attempts++;
                    Thread.Sleep(500);
                }
            }
        }

        var supportDiagnosticsRing = new SupportDiagnosticsRing();

        _host = new HostBuilder()
        .UseContentRoot(_pluginInterface.ConfigDirectory.FullName)
        .ConfigureLogging(lb =>
        {
            lb.ClearProviders();
            lb.AddDalamudLogging(_pluginLog, _gameData.HasModifiedGameDataFiles);
            lb.AddFile(Path.Combine(traceDir, $"sphene-trace-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.log"), (opt) =>
            {
                opt.Append = true;
                opt.RollingFilesConvention = FileLoggerOptions.FileRollingConvention.Ascending;
                opt.MinLevel = LogLevel.Trace;
                opt.FileSizeLimitBytes = 50 * 1024 * 1024;
            });
            lb.AddProvider(new SupportDiagnosticsRingProvider(supportDiagnosticsRing));
            lb.SetMinimumLevel(LogLevel.Trace);
        })
        .ConfigureServices(collection =>
        {
            collection.AddSingleton(new WindowSystem("Sphene"));
            collection.AddSingleton<FileDialogManager>();
            collection.AddSingleton(new Dalamud.Localization("Sphene.Localization.", "", useEmbedded: true));
            collection.AddSingleton(_commandManager);
            collection.AddSingleton(_framework);
            collection.AddSingleton(_pluginInterface);
            collection.AddSingleton(_gameConfig);
            collection.AddSingleton(_partyList);
            collection.AddSingleton(_namePlateGui);
            collection.AddSingleton(_objectTable);
            collection.AddSingleton(_clientState);
            collection.AddSingleton(_gameGui);
            collection.AddSingleton(_gameData);
            collection.AddSingleton(_gameInventory);
            collection.AddSingleton(_textureProvider);
            collection.AddSingleton(_textureReadbackProvider);
            collection.AddSingleton(_gameInteropProvider);

            // ShrinkU integration services and windows
            collection.AddSingleton<Microsoft.Extensions.Logging.ILogger>(s => s.GetRequiredService<ILoggerFactory>().CreateLogger("ShrinkU"));
            collection.AddSingleton<ShrinkUConfigService>(s =>
            {
                var logger = s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>();
                var cfgSvc = new ShrinkUConfigService(_pluginInterface, logger);
                try
                {
                    var spheneCfg = s.GetRequiredService<SpheneConfigService>();
                    var cache = spheneCfg.Current.CacheFolder;
                    if (!string.IsNullOrWhiteSpace(cache))
                    {
                        var target = Path.Combine(cache, "texture_backups");
                        var current = cfgSvc.Current.BackupFolderPath ?? string.Empty;
                        var defaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ShrinkU", "Backups");
                        var isDefault = string.Equals(current, defaultPath, StringComparison.OrdinalIgnoreCase);

                        if (!cfgSvc.Current.FirstRunCompleted || isDefault || string.IsNullOrWhiteSpace(current))
                        {
                            try { Directory.CreateDirectory(target); }
                            catch (UnauthorizedAccessException ex) { logger.LogDebug(ex, "Access denied creating ShrinkU backup directory {path}", target); }
                            catch (IOException ex) { logger.LogDebug(ex, "IO error creating ShrinkU backup directory {path}", target); }
                            catch (Exception ex) { logger.LogDebug(ex, "Failed to create ShrinkU backup directory {path}", target); }
                            cfgSvc.Current.BackupFolderPath = target;
                            cfgSvc.Current.FirstRunCompleted = true;
                            try { cfgSvc.Save(); }
                            catch (IOException ex) { logger.LogDebug(ex, "IO error saving ShrinkU configuration after setting backup path"); }
                            catch (Exception ex) { logger.LogDebug(ex, "Failed to save ShrinkU configuration after setting backup path"); }
                            logger.LogDebug("Configured ShrinkU backup path to Sphene texture_backups: {path}", target);
                        }
                    }
                }
                catch (InvalidOperationException ex) { logger.LogDebug(ex, "Failed to resolve required service for ShrinkU configuration integration"); }
                catch (Exception ex) { logger.LogDebug(ex, "Failed to initialize ShrinkU configuration integration"); }
                return cfgSvc;
            });
            collection.AddSingleton<ShrinkU.Services.PenumbraIpc>(s =>
            {
                var logger = s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>();
                var ipc = new ShrinkU.Services.PenumbraIpc(_pluginInterface, logger);
                try
                {
                    var configure = ipc.GetType().GetMethod("ConfigureGameInterop");
                    if (configure == null)
                    {
                        logger.LogWarning("Integrated ShrinkU assembly does not expose game-ready scan configuration; a full game restart may be required to unload the stale assembly");
                    }
                    else
                    {
                        configure.Invoke(ipc, new object[] { _framework, _clientState, _objectTable, _condition });
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to configure ShrinkU game interop");
                }
                return ipc;
            });
            collection.AddSingleton<ShrinkU.Services.DebugTraceService>(s => new ShrinkU.Services.DebugTraceService(1000));
            collection.AddSingleton<ShrinkU.Services.ModStateService>(s => new ShrinkU.Services.ModStateService(
                s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                s.GetRequiredService<ShrinkUConfigService>(),
                s.GetRequiredService<ShrinkU.Services.DebugTraceService>()));
            collection.AddSingleton<ShrinkU.Services.TextureBackupService>(s => new ShrinkU.Services.TextureBackupService(
                s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                s.GetRequiredService<ShrinkUConfigService>(),
                s.GetRequiredService<ShrinkU.Services.PenumbraIpc>(),
                s.GetRequiredService<ShrinkU.Services.ModStateService>()));
            collection.AddSingleton<ShrinkU.Services.TextureConversionService>(s => new ShrinkU.Services.TextureConversionService(
                s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                s.GetRequiredService<ShrinkU.Services.PenumbraIpc>(),
                s.GetRequiredService<ShrinkU.Services.TextureBackupService>(),
                s.GetRequiredService<ShrinkUConfigService>(),
                s.GetRequiredService<ShrinkU.Services.ModStateService>(),
                s.GetRequiredService<ShrinkU.Services.TextureInventoryService>()));
            collection.AddSingleton<ShrinkU.Services.PenumbraFolderWatcherService>(s => new ShrinkU.Services.PenumbraFolderWatcherService(
                s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                s.GetRequiredService<ShrinkU.Services.PenumbraIpc>(),
                s.GetRequiredService<ShrinkU.Services.ModStateService>()));
            collection.AddSingleton<ShrinkU.Services.BackupFolderWatcherService>(s => new ShrinkU.Services.BackupFolderWatcherService(
                s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                s.GetRequiredService<ShrinkUConfigService>(),
                s.GetRequiredService<ShrinkU.Services.TextureBackupService>()));
            collection.AddSingleton<ShrinkU.Services.ChangelogService>(s => new ShrinkU.Services.ChangelogService(
                s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                new System.Net.Http.HttpClient(),
                s.GetRequiredService<ShrinkUConfigService>()));
            collection.AddSingleton<ShrinkU.UI.ReleaseChangelogUI>(s => new ShrinkU.UI.ReleaseChangelogUI(
                _pluginInterface,
                s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                s.GetRequiredService<ShrinkUConfigService>(),
                s.GetRequiredService<ShrinkU.Services.ChangelogService>()));
            collection.AddSingleton<ShrinkU.UI.DebugUI>(s => new ShrinkU.UI.DebugUI(
                s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                s.GetRequiredService<ShrinkUConfigService>(),
                s.GetRequiredService<ShrinkU.Services.DebugTraceService>(),
                s.GetRequiredService<ShrinkU.Services.PenumbraFolderWatcherService>(),
                s.GetRequiredService<ShrinkU.Services.BackupFolderWatcherService>(),
                s.GetRequiredService<ShrinkU.Services.TextureConversionService>(),
                s.GetRequiredService<ShrinkU.Services.ModStateService>()));
            collection.AddSingleton<ShrinkU.UI.StartupProgressUI>(s => new ShrinkU.UI.StartupProgressUI(
                s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                s.GetRequiredService<ShrinkUConfigService>(),
                s.GetRequiredService<ShrinkU.Services.TextureConversionService>(),
                s.GetRequiredService<ShrinkU.Services.TextureBackupService>()));
            collection.AddSingleton<SettingsUI>(s => new SettingsUI(
                s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                s.GetRequiredService<ShrinkUConfigService>(),
                s.GetRequiredService<ShrinkU.Services.TextureConversionService>(),
                s.GetRequiredService<ShrinkU.Services.TextureBackupService>(),
                s.GetRequiredService<ShrinkU.Services.ModStateService>(),
                () => s.GetRequiredService<ShrinkU.UI.ReleaseChangelogUI>().IsOpen = true,
                s.GetRequiredService<ShrinkU.Services.DebugTraceService>(),
                () => s.GetRequiredService<ShrinkU.UI.DebugUI>().IsOpen = true));
            collection.AddSingleton<ShrinkU.Services.TextureInventoryService>(s => new ShrinkU.Services.TextureInventoryService(
                s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                s.GetRequiredService<ShrinkU.Services.PenumbraIpc>()));
            collection.AddSingleton<ConversionUI>(s => new ConversionUI(
                s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                s.GetRequiredService<ShrinkUConfigService>(),
                s.GetRequiredService<ShrinkU.Services.TextureConversionService>(),
                s.GetRequiredService<ShrinkU.Services.TextureBackupService>(),
                () => s.GetRequiredService<SettingsUI>().IsOpen = true,
                s.GetRequiredService<ShrinkU.Services.ModStateService>(),
                new ShrinkU.Services.ConversionCacheService(
                    s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                    s.GetRequiredService<ShrinkUConfigService>(),
                    s.GetRequiredService<ShrinkU.Services.TextureBackupService>(),
                    s.GetRequiredService<ShrinkU.Services.ModStateService>()
                ),
                s.GetRequiredService<ShrinkU.Services.DebugTraceService>(),
                s.GetRequiredService<ShrinkU.Services.TextureInventoryService>()));
            collection.AddSingleton<FirstRunSetupUI>(s =>
            {
                var ui = new FirstRunSetupUI(
                    s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>(),
                    s.GetRequiredService<ShrinkUConfigService>());
                ui.OnCompleted = () =>
                {
                    try { s.GetRequiredService<ConversionUI>().IsOpen = true; }
                    catch (InvalidOperationException ex) { s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>().LogDebug(ex, "ConversionUI not registered, cannot open after FirstRunSetup completion"); }
                    catch (Exception ex) { s.GetRequiredService<Microsoft.Extensions.Logging.ILogger>().LogDebug(ex, "Failed to open ConversionUI after FirstRunSetup completion"); }
                };
                return ui;
            });
            collection.AddSingleton<ShrinkUHostService>();

            // add sphene related singletons
            collection.AddSingleton<SpheneMediator>();
            collection.AddSingleton<FileCacheManager>();
            collection.AddSingleton<ServerConfigurationManager>();
            collection.AddSingleton(s => new SessionContentGate(
                s.GetRequiredService<ILogger<SessionContentGate>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<ServerConfigurationManager>(),
                s.GetRequiredService<SpheneConfigService>(),
                _pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton<ApiController>();
            collection.AddSingleton<PerformanceCollectorService>();
            collection.AddSingleton<HubFactory>();
            collection.AddSingleton<FileUploadManager>();
            collection.AddSingleton<FileTransferOrchestrator>();
            collection.AddSingleton<SphenePlugin>();
            collection.AddSingleton<SpheneProfileManager>();
            collection.AddSingleton<GameObjectHandlerFactory>();
            collection.AddSingleton<FileDownloadManagerFactory>();
            collection.AddSingleton<PairHandlerFactory>();
            collection.AddSingleton<PairFactory>();
            collection.AddSingleton<VisibilityGateService>();
            collection.AddSingleton<XivDataAnalyzer>();
            collection.AddSingleton<CharacterAnalyzer>();
            collection.AddSingleton<TokenProvider>();
            collection.AddSingleton<PluginWarningNotificationService>();
            collection.AddSingleton<UpdateCheckService>();
            collection.AddSingleton<LoginHandler>();
            collection.AddSingleton<LodestoneAvatarService>();
            collection.AddSingleton<FileCompactor>();
            collection.AddSingleton<TagHandler>();
            collection.AddSingleton<IdDisplayHandler>();
            collection.AddSingleton<PlayerPerformanceService>();
            collection.AddSingleton<TransientResourceManager>();
            collection.AddSingleton<Services.Appearance.AppearanceEquipmentIconService>();
            collection.AddSingleton<Services.Appearance.CharacterAppearanceAcquisitionService>();
            collection.AddSingleton<Services.Appearance.CharacterInspectorService>();
            collection.AddSingleton(s => new Services.WorkbenchCapture.WorkbenchCaptureService(_pluginInterface, _clientState));
#if SPHENE_DEV_BRIDGE
            collection.AddSingleton(s => new Development.DevBridge.Presentation.DevBridgePresentationMediaService());
            collection.AddSingleton<Development.DevBridge.Presentation.ISupportReportForwarder>(s => s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationMediaService>());
            collection.AddSingleton<Development.DevBridge.Reference.ProductionCompactUiReferenceRenderer>();
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.ServerConnectionPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.ServerConnectionPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<ApiController>(),
                s.GetRequiredService<SpheneProfileManager>(),
                s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationMediaService>(),
                s.GetRequiredService<CharacterAnalyzer>(),
                s.GetRequiredService<AreaBoundSyncshellService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.PairsPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.PairsPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<PairManager>(),
                s.GetRequiredService<ApiController>(),
                s.GetRequiredService<SpheneProfileManager>(),
                s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationMediaService>(),
                s.GetService<LocalPairEmoteForceSyncService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.SyncshellsPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.SyncshellsPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<PairManager>(),
                s.GetRequiredService<ApiController>(),
                s.GetRequiredService<SpheneProfileManager>(),
                s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationMediaService>(),
                s.GetRequiredService<AreaBoundSyncshellService>(),
                s.GetRequiredService<ServerConfigurationManager>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.NotificationsPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.NotificationsPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<NotificationInboxService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.UiSettingsPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.UiSettingsPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<SpheneConfigService>(),
                s.GetRequiredService<ServerConfigurationManager>(),
                s.GetRequiredService<Services.SupporterNameplateService>(),
                s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationMediaService>(),
                s.GetRequiredService<Services.SupporterIconService>(),
                s.GetRequiredService<PlayerPerformanceConfigService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.PluginsPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.PluginsPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<Sphene.Interop.Ipc.IpcManager>(),
                _pluginInterface,
                s.GetRequiredService<SpheneConfigService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.EventsPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.EventsPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.CommunityFeedPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.CommunityFeedPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<CommunityFeedService>(),
                s.GetRequiredService<ApiController>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.NewsChangelogPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.NewsChangelogPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<AnnouncementService>(),
                s.GetRequiredService<ApiController>(),
                s.GetRequiredService<ChangelogService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.GameStatePresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.GameStatePresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<DalamudUtilService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.HousingPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.HousingPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<HousingOwnershipService>(),
                s.GetRequiredService<DalamudUtilService>(),
                s.GetRequiredService<ApiController>(),
                s.GetRequiredService<AreaBoundSyncshellService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.PairRequestsPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.PairRequestsPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<PairManager>(),
                s.GetRequiredService<ApiController>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.ChatPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.ChatPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<ChatService>(),
                s.GetRequiredService<ApiController>(),
                s.GetRequiredService<PairManager>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.CommentsPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.CommentsPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.TransfersPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.TransfersPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<Sphene.WebAPI.Files.FileUploadManager>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.CharacterDataPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.CharacterDataPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<CharaDataManager>(),
                s.GetRequiredService<ApiController>(),
                s.GetRequiredService<CharacterAnalyzer>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.ModSharingPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.ModSharingPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<Sphene.WebAPI.Files.FileTransferOrchestrator>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.StorageCachePresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.StorageCachePresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<Sphene.FileCache.FileCacheManager>(),
                s.GetRequiredService<SpheneConfigService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.ProfilesPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.ProfilesPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<SpheneProfileManager>(),
                s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationMediaService>(),
                s.GetRequiredService<ApiController>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.CommunityProfilesPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.CommunityProfilesPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<ApiController>(),
                s.GetRequiredService<PairManager>(),
                s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationMediaService>(),
                s.GetRequiredService<CommunityMediaClientService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.CommunityMediaPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.CommunityMediaPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<CommunityMediaClientService>(),
                s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationMediaService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.LifestreamPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.LifestreamPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<Sphene.Interop.Ipc.IpcCallerLifestream>(),
                s.GetRequiredService<LifestreamTravelService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.DiagnosticsPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.DiagnosticsPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<PerformanceCollectorService>(),
                s.GetRequiredService<SessionAcknowledgmentManager>(),
                s.GetRequiredService<SpheneConfigService>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.ClientLogsPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.ClientLogsPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<Dalamud.Plugin.IDalamudPluginInterface>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.FontsPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.FontsPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationMediaService>(),
                _pluginInterface.UiBuilder.FontAtlas,
                s.GetRequiredService<Dalamud.Plugin.IDalamudPluginInterface>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.Providers.WindowInteractionPresentationProvider(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.Providers.WindowInteractionPresentationProvider>>(),
                s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton(s => new Development.DevBridge.Presentation.DevBridgePresentationRegistry(
                s.GetRequiredService<ILogger<Development.DevBridge.Presentation.DevBridgePresentationRegistry>>(),
                _framework,
                new Development.DevBridge.Presentation.IPresentationProvider[]
                {
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.ServerConnectionPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.PairsPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.SyncshellsPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.NotificationsPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.UiSettingsPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.PluginsPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.EventsPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.CommunityFeedPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.NewsChangelogPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.GameStatePresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.HousingPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.PairRequestsPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.ChatPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.CommentsPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.TransfersPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.CharacterDataPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.ModSharingPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.StorageCachePresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.ProfilesPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.CommunityProfilesPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.CommunityMediaPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.LifestreamPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.DiagnosticsPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.ClientLogsPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.FontsPresentationProvider>(),
                    s.GetRequiredService<Development.DevBridge.Presentation.Providers.WindowInteractionPresentationProvider>(),
                }));
            collection.AddSingleton(s => new Development.DevBridge.Reference.ProductionLiveSurfaceCaptureService(
                s.GetRequiredService<ILogger<Development.DevBridge.Reference.ProductionLiveSurfaceCaptureService>>(),
                s.GetRequiredService<ScreenCaptureService>(),
                s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationMediaService>(),
                s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationRegistry>(),
                s.GetRequiredService<SpheneConfiguration.SpheneConfigService>()));
            collection.AddSingleton(s => new Development.DevBridge.DevBridgeIpcService(
                s.GetRequiredService<ILogger<Development.DevBridge.DevBridgeIpcService>>(),
                _pluginInterface,
                s.GetRequiredService<Services.Appearance.CharacterInspectorService>(),
                s.GetRequiredService<Services.WorkbenchCapture.WorkbenchCaptureService>(),
                s.GetRequiredService<DalamudUtilService>(),
                s.GetRequiredService<Services.Appearance.AppearanceEquipmentIconService>(),
                s.GetRequiredService<SpheneConfiguration.CharaDataConfigService>(),
                s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationRegistry>(),
                s.GetRequiredService<Development.DevBridge.Presentation.DevBridgePresentationMediaService>(),
                s.GetRequiredService<Development.DevBridge.Reference.ProductionCompactUiReferenceRenderer>(),
                s.GetRequiredService<Development.DevBridge.Reference.ProductionLiveSurfaceCaptureService>()));
#endif

            collection.AddSingleton<CharaDataManager>();
            collection.AddSingleton<CharaDataFileHandler>();
            collection.AddSingleton<CharaDataCharacterHandler>();
            collection.AddSingleton<CharaDataNearbyManager>();
            collection.AddSingleton<CharaDataGposeTogetherManager>();
            collection.AddSingleton<TextureBackupService>();
            collection.AddSingleton<GameSoundManager>();
            collection.AddSingleton(s => new HousingOwnershipService(
                s.GetRequiredService<ILogger<HousingOwnershipService>>(),
                s.GetRequiredService<DalamudUtilService>(),
                s.GetRequiredService<SpheneConfigService>(),
                s.GetRequiredService<ApiController>(),
                _condition,
                s.GetRequiredService<SessionContentGate>()));

            collection.AddSingleton(s => new VfxSpawnManager(s.GetRequiredService<ILogger<VfxSpawnManager>>(),
                _gameInteropProvider, s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton((s) => new BlockedCharacterHandler(s.GetRequiredService<ILogger<BlockedCharacterHandler>>(), _gameInteropProvider));
            collection.AddSingleton((s) => new IpcProvider(s.GetRequiredService<ILogger<IpcProvider>>(),
                _pluginInterface,
                s.GetRequiredService<CharaDataManager>(),
                s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton<SelectPairForTagUi>();
            collection.AddSingleton((s) => new EventAggregator(_pluginInterface.ConfigDirectory.FullName,
                s.GetRequiredService<ILogger<EventAggregator>>(), s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton((s) => new DalamudUtilService(s.GetRequiredService<ILogger<DalamudUtilService>>(),
                _clientState, _objectTable, _framework, _gameGui, _condition, _gameData, _targetManager, _gameConfig, _partyList,
                s.GetRequiredService<BlockedCharacterHandler>(), s.GetRequiredService<SpheneMediator>(), s.GetRequiredService<PerformanceCollectorService>(),
                s.GetRequiredService<SpheneConfigService>()));
            collection.AddSingleton((s) => new CharacterStatusService(s.GetRequiredService<ILogger<CharacterStatusService>>(),
                _objectTable, _condition, _gameData, s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton((s) => new DtrEntry(s.GetRequiredService<ILogger<DtrEntry>>(), _dtrBar, s.GetRequiredService<SpheneConfigService>(),
                s.GetRequiredService<SpheneMediator>(), s.GetRequiredService<PairManager>(), s.GetRequiredService<ApiController>()));
            collection.AddSingleton<Lazy<ApiController>>(s => new Lazy<ApiController>(() => s.GetRequiredService<ApiController>()));
            collection.AddSingleton<Lazy<PairManager>>(s => new Lazy<PairManager>(() => s.GetRequiredService<PairManager>()));
            collection.AddSingleton<Lazy<SpheneProfileManager>>(s => new Lazy<SpheneProfileManager>(() => s.GetRequiredService<SpheneProfileManager>()));
            collection.AddSingleton<Lazy<VisibleUserDataDistributor>>(s => new Lazy<VisibleUserDataDistributor>(() => s.GetRequiredService<VisibleUserDataDistributor>()));
            collection.AddSingleton<Lazy<AreaBoundSyncshellService>>(s => new Lazy<AreaBoundSyncshellService>(() => s.GetRequiredService<AreaBoundSyncshellService>()));
            collection.AddSingleton(s => new AcknowledgmentTimeoutManager(s.GetRequiredService<ILogger<AcknowledgmentTimeoutManager>>(),
                s.GetRequiredService<SpheneMediator>(), s.GetRequiredService<Lazy<ApiController>>(), s.GetRequiredService<Lazy<PairManager>>(),
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<SpheneConfigService>(),
                s.GetRequiredService<SessionAcknowledgmentManager>(),
                s.GetRequiredService<Lazy<VisibleUserDataDistributor>>()));
            collection.AddSingleton(s => new PairManager(s.GetRequiredService<ILogger<PairManager>>(), s.GetRequiredService<PairFactory>(),
                s.GetRequiredService<SpheneConfigService>(), s.GetRequiredService<SpheneMediator>(), _contextMenu,
                s.GetRequiredService<Lazy<ApiController>>(), s.GetRequiredService<SessionAcknowledgmentManager>(), s.GetRequiredService<MessageService>(),
                s.GetRequiredService<AcknowledgmentTimeoutManager>(), s.GetRequiredService<Lazy<AreaBoundSyncshellService>>(),
                s.GetRequiredService<VisibilityGateService>(), s.GetRequiredService<PairCharacterCacheConfigService>(),
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<PlayerPerformanceConfigService>(),
                s.GetRequiredService<ServerConfigurationManager>(), s.GetRequiredService<Lazy<SpheneProfileManager>>()));
#if SPHENE_EMOTE_SYNC
            collection.AddSingleton<LocalPairEmoteForceSyncService>();
#endif
            collection.AddSingleton<Services.EmoteSync.NativeEmoteCallGuard>();
            collection.AddSingleton<Services.EmoteSync.EmoteStateSyncService>();
            collection.AddSingleton<Services.EmoteSync.EmoteStateReconcileService>();
            collection.AddSingleton<Services.LookAtSync.PairLookAtRestoreService>();
            collection.AddSingleton<Services.EmoteSync.IEmoteSyncDebugData, Services.EmoteSync.EmoteSyncDebugData>();
            collection.AddSingleton<Services.MinionSync.IMinionMountSyncDebugData, Services.MinionSync.MinionMountSyncDebugData>();
            collection.AddSingleton(s => new EnhancedAcknowledgmentManager(s.GetRequiredService<ILogger<EnhancedAcknowledgmentManager>>(),
                s.GetRequiredService<Lazy<ApiController>>().Value, s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<SpheneMediator>(),
                new AcknowledgmentConfiguration(), s.GetRequiredService<SessionAcknowledgmentManager>()));
            collection.AddSingleton<RedrawManager>();
            collection.AddSingleton((s) => new IpcCallerPenumbra(s.GetRequiredService<ILogger<IpcCallerPenumbra>>(), _pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<SpheneMediator>(), s.GetRequiredService<RedrawManager>()));
            collection.AddSingleton((s) => new IpcCallerGlamourer(s.GetRequiredService<ILogger<IpcCallerGlamourer>>(), _pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<SpheneMediator>(), s.GetRequiredService<RedrawManager>()));
            collection.AddSingleton((s) => new IpcCallerCustomize(s.GetRequiredService<ILogger<IpcCallerCustomize>>(), _pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton((s) => new IpcCallerHeels(s.GetRequiredService<ILogger<IpcCallerHeels>>(), _pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton((s) => new IpcCallerHonorific(s.GetRequiredService<ILogger<IpcCallerHonorific>>(), _pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton((s) => new IpcCallerMoodles(s.GetRequiredService<ILogger<IpcCallerMoodles>>(), _pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton((s) => new IpcCallerPetNames(s.GetRequiredService<ILogger<IpcCallerPetNames>>(), _pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton((s) => new IpcCallerBypassEmote(s.GetRequiredService<ILogger<IpcCallerBypassEmote>>(), _pluginInterface,
                s.GetRequiredService<DalamudUtilService>(), s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<SpheneConfigService>()));
            collection.AddSingleton((s) => new IpcCallerBrio(s.GetRequiredService<ILogger<IpcCallerBrio>>(), _pluginInterface,
                s.GetRequiredService<DalamudUtilService>()));
            collection.AddSingleton((s) => new IpcCallerLifestream(s.GetRequiredService<ILogger<IpcCallerLifestream>>(), _pluginInterface));
            collection.AddSingleton((s) => new IpcManager(s.GetRequiredService<ILogger<IpcManager>>(),
                s.GetRequiredService<SpheneMediator>(), s.GetRequiredService<IpcCallerPenumbra>(), s.GetRequiredService<IpcCallerGlamourer>(),
                s.GetRequiredService<IpcCallerCustomize>(), s.GetRequiredService<IpcCallerHeels>(), s.GetRequiredService<IpcCallerHonorific>(),
                s.GetRequiredService<IpcCallerMoodles>(), s.GetRequiredService<IpcCallerPetNames>(), s.GetRequiredService<IpcCallerBypassEmote>(),
                s.GetRequiredService<IpcCallerBrio>(), s.GetRequiredService<IpcCallerLifestream>()));
            collection.AddSingleton((s) => new LifestreamTravelService(s.GetRequiredService<ILogger<LifestreamTravelService>>(),
                s.GetRequiredService<SpheneMediator>(), s.GetRequiredService<IpcCallerLifestream>(),
                s.GetRequiredService<DalamudUtilService>()));
            collection.AddSingleton((s) => new MessageService(s.GetRequiredService<ILogger<MessageService>>(), _notificationManager, s.GetRequiredService<SpheneConfigService>(), s.GetRequiredService<SpheneMediator>(), s.GetRequiredService<SessionContentGate>()));
            collection.AddSingleton((s) => new AcknowledgmentBatchingService(
                s.GetRequiredService<ILogger<AcknowledgmentBatchingService>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<MessageService>()));
            collection.AddSingleton((s) => new NotificationService(s.GetRequiredService<ILogger<NotificationService>>(),
                s.GetRequiredService<SpheneMediator>(), s.GetRequiredService<DalamudUtilService>(),
                _notificationManager, _chatGui, s.GetRequiredService<SpheneConfigService>(),
                s.GetRequiredService<FileDownloadManagerFactory>(),
                s.GetRequiredService<ShrinkU.Services.TextureBackupService>(),
                s.GetRequiredService<ServerConfigurationManager>(),
                s.GetRequiredService<GameSoundManager>()));
            collection.AddSingleton((s) =>
            {
                var httpClient = new HttpClient();
                var ver = Assembly.GetExecutingAssembly().GetName().Version;
                httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Sphene", ver!.Major + "." + ver!.Minor + "." + ver!.Build));
                return httpClient;
            });
            collection.AddSingleton((s) => new SpheneConfigService(_pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new ServerConfigService(_pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new NotesConfigService(_pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new ServerTagConfigService(_pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new TransientConfigService(_pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new PairCharacterCacheConfigService(_pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new XivDataStorageService(_pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new PlayerPerformanceConfigService(_pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new CharaDataConfigService(_pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton((s) => new ActiveMismatchTrackerService(
                s.GetRequiredService<ILogger<ActiveMismatchTrackerService>>(),
                _pluginInterface.ConfigDirectory.FullName));
            collection.AddHostedService(s => s.GetRequiredService<ActiveMismatchTrackingHandler>());
            collection.AddSingleton(s => new ActiveMismatchTrackingHandler(
                s.GetRequiredService<ILogger<ActiveMismatchTrackingHandler>>(),
                s.GetRequiredService<ActiveMismatchTrackerService>(),
                s.GetRequiredService<PairManager>(),
                s.GetRequiredService<SpheneConfigService>(),
                s.GetRequiredService<SpheneMediator>()));
            collection.AddSingleton<AreaBoundSyncshellService>();
            collection.AddSingleton<CitySyncshellService>();
            collection.AddSingleton<IConfigService<ISpheneConfiguration>>(s => s.GetRequiredService<SpheneConfigService>());
            collection.AddSingleton<IConfigService<ISpheneConfiguration>>(s => s.GetRequiredService<ServerConfigService>());
            collection.AddSingleton<IConfigService<ISpheneConfiguration>>(s => s.GetRequiredService<NotesConfigService>());
            collection.AddSingleton<IConfigService<ISpheneConfiguration>>(s => s.GetRequiredService<ServerTagConfigService>());
            collection.AddSingleton<IConfigService<ISpheneConfiguration>>(s => s.GetRequiredService<TransientConfigService>());
            collection.AddSingleton<IConfigService<ISpheneConfiguration>>(s => s.GetRequiredService<PairCharacterCacheConfigService>());
            collection.AddSingleton<IConfigService<ISpheneConfiguration>>(s => s.GetRequiredService<XivDataStorageService>());
            collection.AddSingleton<IConfigService<ISpheneConfiguration>>(s => s.GetRequiredService<PlayerPerformanceConfigService>());
            collection.AddSingleton<IConfigService<ISpheneConfiguration>>(s => s.GetRequiredService<CharaDataConfigService>());
            collection.AddSingleton<ConfigurationMigrator>();
            collection.AddSingleton<ConfigurationSaveService>();
            collection.AddSingleton<ConfigBackupService>();

            collection.AddSingleton<HubFactory>();
            
            // Add reliability services
            collection.AddSingleton<ConnectionHealthMonitor>();
            collection.AddSingleton<CircuitBreakerService>();

            // add scoped services
            collection.AddScoped<DrawEntityFactory>();
            collection.AddScoped<CacheMonitor>();
            collection.AddScoped<UiFactory>();
            collection.AddScoped<SelectTagForPairUi>();
            collection.AddScoped<SettingsUi>();
            collection.AddScoped<ICompactUiPresentationSource, LiveCompactUiPresentationSource>();
            collection.AddScoped<SupporterNameplateStudioUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, CompactUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, SpheneIcon>();
            collection.AddScoped<WindowMediatorSubscriberBase, IntroUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, IdentitySetupUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, DownloadUi>();
            collection.AddScoped<DataAnalysisUi>();
            collection.AddScoped<JoinSyncshellUI>();
            collection.AddScoped<UI.Housing.HousingPageView>();
            collection.AddScoped<UI.Hub.MyReportsView>();
            collection.AddScoped<CreateSyncshellUI>();
            collection.AddScoped<WindowMediatorSubscriberBase, EventViewerUI>();
            collection.AddScoped<CharaDataHubUi>();
            collection.AddScoped<ISupportReportSubmitter, SupportReportService>();
            collection.AddSingleton(supportDiagnosticsRing);
            collection.AddScoped<StatusDebugUi>();
#if SPHENE_DEV_BRIDGE
            collection.AddScoped<Development.DevBridge.AdminDashboardUi>();
            collection.AddScoped<WindowMediatorSubscriberBase>(s => s.GetRequiredService<Development.DevBridge.AdminDashboardUi>());
#endif
            collection.AddScoped<StatusDebugLogPopupUi>();
            collection.AddScoped<WindowMediatorSubscriberBase>(s => s.GetRequiredService<StatusDebugLogPopupUi>());
            collection.AddScoped<WindowMediatorSubscriberBase, NewOptionsUi>();
            collection.AddScoped<PenumbraSendModUi>();
            collection.AddScoped<WindowMediatorSubscriberBase>(s => s.GetRequiredService<PenumbraSendModUi>());
            collection.AddScoped<PenumbraReceiveModUi>();
            collection.AddScoped<WindowMediatorSubscriberBase>(s => s.GetRequiredService<PenumbraReceiveModUi>());
            collection.AddScoped<ModPackageHistoryUi>();
            collection.AddScoped<WindowMediatorSubscriberBase>(s => s.GetRequiredService<ModPackageHistoryUi>());
            collection.AddScoped<ModSharingUi>();
            collection.AddScoped<SpheneHubUi>();
            collection.AddScoped<WindowMediatorSubscriberBase>(s => s.GetRequiredService<SpheneHubUi>());

            collection.AddScoped<WindowMediatorSubscriberBase, PairRequestsUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, TextureConversionUi>();

            collection.AddScoped<WindowMediatorSubscriberBase, AreaBoundSyncshellConsentUI>();
            collection.AddScoped<WindowMediatorSubscriberBase, BypassEmoteModePromptUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, AreaBoundSyncshellSelectionUI>();
            collection.AddSingleton<CitySyncshellExplanationUI>((s) =>
            {
                var logger = s.GetRequiredService<ILogger<CitySyncshellExplanationUI>>();
                logger.LogDebug("CitySyncshellExplanationUI factory method called - creating instance");
                var mediator = s.GetRequiredService<SpheneMediator>();
                var performanceService = s.GetRequiredService<PerformanceCollectorService>();
                var configService = s.GetRequiredService<SpheneConfigService>();
                var areaBoundSyncshellService = s.GetRequiredService<AreaBoundSyncshellService>();
                var instance = new CitySyncshellExplanationUI(logger, mediator, performanceService, configService, areaBoundSyncshellService);
                logger.LogDebug("CitySyncshellExplanationUI factory method completed - instance created");
                return instance;
            });
            collection.AddSingleton<WindowMediatorSubscriberBase>(s => s.GetRequiredService<CitySyncshellExplanationUI>());
            collection.AddScoped<WindowMediatorSubscriberBase, SyncshellImageViewerUI>();
            collection.AddScoped<WindowMediatorSubscriberBase, EventPreviewUi>();
            collection.AddScoped<WindowMediatorSubscriberBase, Sphene.UI.Chronicles.ChroniclePreviewUi>();
            collection.AddSingleton<WindowMediatorSubscriberBase, UpdateNotificationUi>((s) => new UpdateNotificationUi(
                s.GetRequiredService<ILogger<UpdateNotificationUi>>(),
                s.GetRequiredService<UiSharedService>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<PerformanceCollectorService>(),
                s.GetRequiredService<ICommandManager>(),
                s.GetRequiredService<IServiceScopeFactory>()));
            collection.AddSingleton((s) => new ReleaseChangelogUi(
                s.GetRequiredService<ILogger<ReleaseChangelogUi>>(),
                s.GetRequiredService<UiSharedService>(),
                s.GetRequiredService<SpheneConfigService>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<PerformanceCollectorService>(),
                s.GetRequiredService<ChangelogService>()));
            collection.AddSingleton<WindowMediatorSubscriberBase>(s => s.GetRequiredService<ReleaseChangelogUi>());

            collection.AddSingleton<ScreenCaptureService>();
            collection.AddSingleton<GameUiVisibility>();
            collection.AddScoped<PhotoStudioUi>();
            collection.AddScoped<WindowMediatorSubscriberBase>(s => s.GetRequiredService<PhotoStudioUi>());
            collection.AddScoped<EditProfileUi>((s) => new EditProfileUi(
                s.GetRequiredService<ApiController>()));
            collection.AddScoped<WindowMediatorSubscriberBase, PopupHandler>();
            collection.AddScoped<IPopupHandler, BanUserPopupHandler>();
            collection.AddScoped<IPopupHandler, CensusPopupHandler>();
            collection.AddScoped<IPopupHandler, ContentReportPopupHandler>();
            collection.AddScoped<CacheCreationService>();
            collection.AddScoped<PlayerDataFactory>();
            collection.AddSingleton<VisibleUserDataDistributor>();
            
            // Enhanced Acknowledgment System
            collection.AddSingleton<AcknowledgmentConfiguration>();
            collection.AddScoped<WindowMediatorSubscriberBase, AcknowledgmentMonitorUI>();
            collection.AddSingleton<SessionAcknowledgmentManager>(s => 
            {
                var lazyPairManager = new Lazy<PairManager>(() => s.GetRequiredService<PairManager>());
                return new SessionAcknowledgmentManager(
                    s.GetRequiredService<ILogger<SessionAcknowledgmentManager>>(),
                    s.GetRequiredService<SpheneMediator>(),
                    userData => lazyPairManager.Value.GetPairForUser(userData),
                    s.GetRequiredService<MessageService>(),
                    s.GetRequiredService<AcknowledgmentBatchingService>()
                );
            });
            collection.AddSingleton<IconUpdateService>();
            collection.AddSingleton<HalloweenEasterEggService>();
            collection.AddSingleton<SupporterIconService>();
            collection.AddSingleton<SupporterNameplateService>();
            collection.AddSingleton<NotificationInboxService>();
            collection.AddSingleton<CrashReportDetectionService>();
            collection.AddSingleton<CommunityFeedService>();
            collection.AddSingleton<PublicProfileService>();
            collection.AddSingleton<CommunityMediaClientService>();
            collection.AddSingleton(s => new AnnouncementService(s.GetRequiredService<ILogger<AnnouncementService>>(),
                s.GetRequiredService<SpheneMediator>(), s.GetRequiredService<ApiController>(),
                s.GetRequiredService<HttpClient>(), _pluginInterface.ConfigDirectory.FullName,
                s.GetRequiredService<SessionContentGate>(),
                s.GetRequiredService<CommunityMediaClientService>()));
            collection.AddSingleton<ChatService>();
            collection.AddSingleton(s => new Services.Gifs.KlipyGifProvider(
                s.GetRequiredService<ILogger<Services.Gifs.KlipyGifProvider>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<SpheneConfigService>(),
                _pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton<Services.Gifs.IGifProvider>(
                p => p.GetRequiredService<Services.Gifs.KlipyGifProvider>());
            collection.AddSingleton(s => new Services.E2ee.ChatKeyStore(
                s.GetRequiredService<ILogger<Services.E2ee.ChatKeyStore>>(),
                _pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton(s => new Services.E2ee.ChatCryptoService(
                s.GetRequiredService<ILogger<Services.E2ee.ChatCryptoService>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<ApiController>(),
                s.GetRequiredService<Services.E2ee.ChatKeyStore>(),
                _pluginInterface.ConfigDirectory.FullName,
                s.GetRequiredService<SessionContentGate>()));
            collection.AddSingleton(s => new Services.E2ee.ChatKeyVaultService(
                s.GetRequiredService<ILogger<Services.E2ee.ChatKeyVaultService>>(),
                s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<ApiController>(),
                s.GetRequiredService<Services.E2ee.ChatKeyStore>(),
                s.GetRequiredService<Services.E2ee.ChatCryptoService>(),
                s.GetRequiredService<ServerConfigurationManager>(),
                _pluginInterface.ConfigDirectory.FullName,
                s.GetRequiredService<SessionContentGate>()));
            
#if SPHENE_DEV_BRIDGE
            collection.AddScoped(s => new Development.DevBridge.DevBridgeUiStateRestoreService(
                s.GetRequiredService<ILogger<Development.DevBridge.DevBridgeUiStateRestoreService>>(),
                _pluginInterface,
                s.GetServices<WindowMediatorSubscriberBase>(),
                s.GetRequiredService<PairManager>(),
                s.GetRequiredService<ApiController>(),
                s.GetRequiredService<Dalamud.Plugin.Services.IFramework>()));
#endif
            collection.AddScoped((s) => new UiService(s.GetRequiredService<ILogger<UiService>>(), _pluginInterface.UiBuilder, s.GetRequiredService<SpheneConfigService>(),
                s.GetRequiredService<WindowSystem>(), s.GetServices<WindowMediatorSubscriberBase>(),
                s.GetRequiredService<UiFactory>(),
                s.GetRequiredService<FileDialogManager>(), s.GetRequiredService<SpheneMediator>(),
                s.GetRequiredService<IFramework>()));
            collection.AddScoped((s) => new CommandManagerService(_commandManager, s.GetRequiredService<PerformanceCollectorService>(),
                s.GetRequiredService<ServerConfigurationManager>(), s.GetRequiredService<CacheMonitor>(), s.GetRequiredService<ApiController>(),
                s.GetRequiredService<SpheneMediator>(), s.GetRequiredService<SpheneConfigService>()));
            collection.AddScoped((s) => new UiSharedService(s.GetRequiredService<ILogger<UiSharedService>>(), s.GetRequiredService<IpcManager>(), s.GetRequiredService<ApiController>(),
                s.GetRequiredService<CacheMonitor>(), s.GetRequiredService<FileDialogManager>(), s.GetRequiredService<SpheneConfigService>(), s.GetRequiredService<DalamudUtilService>(),
                _pluginInterface, _textureProvider, s.GetRequiredService<Dalamud.Localization>(), s.GetRequiredService<ServerConfigurationManager>(), s.GetRequiredService<TokenProvider>(),
                s.GetRequiredService<SpheneMediator>()));
            collection.AddScoped((s) => new PluginInstallerService(s.GetRequiredService<ILogger<PluginInstallerService>>(), s.GetRequiredService<IpcManager>(),
                _pluginInterface, s.GetRequiredService<SpheneMediator>()));

            collection.AddHostedService(p => p.GetRequiredService<ConfigurationSaveService>());
            collection.AddHostedService(p => p.GetRequiredService<SpheneMediator>());
            collection.AddHostedService(p => p.GetRequiredService<NotificationService>());
            collection.AddHostedService(p => p.GetRequiredService<FileCacheManager>());
            collection.AddHostedService(p => p.GetRequiredService<ConfigurationMigrator>());
            collection.AddHostedService(p => p.GetRequiredService<DalamudUtilService>());
            collection.AddHostedService(p => p.GetRequiredService<CharacterStatusService>());
            collection.AddHostedService(p => p.GetRequiredService<PerformanceCollectorService>());
            collection.AddHostedService(p => p.GetRequiredService<DtrEntry>());
            collection.AddHostedService(p => p.GetRequiredService<EventAggregator>());
            collection.AddHostedService(p => p.GetRequiredService<IpcProvider>());
#if SPHENE_DEV_BRIDGE
            collection.AddHostedService(p => p.GetRequiredService<Development.DevBridge.DevBridgeIpcService>());
#endif
            collection.AddHostedService(p => p.GetRequiredService<LoginHandler>());
            collection.AddHostedService(p => p.GetRequiredService<LodestoneAvatarService>());
            collection.AddHostedService(p => p.GetRequiredService<UpdateCheckService>());
            collection.AddSingleton(s => new ChangelogService(s.GetRequiredService<ILogger<ChangelogService>>(),
                s.GetRequiredService<HttpClient>(), _pluginInterface.ConfigDirectory.FullName));
            collection.AddSingleton<ReleaseChangelogStartupService>();
            collection.AddHostedService(p => p.GetRequiredService<ReleaseChangelogStartupService>());
            collection.AddHostedService(p => p.GetRequiredService<ShrinkUHostService>());
            // Initialize CitySyncshellExplanationUI early as hosted service to ensure it's created before CitySyncshellService
            collection.AddHostedService(p => 
            {
                _ = p.GetRequiredService<CitySyncshellExplanationUI>();
                return new DummyHostedService();
            });
            collection.AddHostedService(p =>
            {
                _ = p.GetRequiredService<IconUpdateService>();
                return new DummyHostedService();
            });
            collection.AddHostedService(p =>
            {
                _ = p.GetRequiredService<EnhancedAcknowledgmentManager>();
                return new DummyHostedService();
            });
            collection.AddHostedService(p => p.GetRequiredService<AreaBoundSyncshellService>());
            collection.AddHostedService(p => p.GetRequiredService<CitySyncshellService>());
            collection.AddHostedService(p => p.GetRequiredService<HalloweenEasterEggService>());
            collection.AddHostedService(p => p.GetRequiredService<SupporterNameplateService>());
            collection.AddHostedService(p => p.GetRequiredService<NotificationInboxService>());
            collection.AddHostedService(p => p.GetRequiredService<CrashReportDetectionService>());
            collection.AddHostedService(p => p.GetRequiredService<Services.EmoteSync.EmoteStateSyncService>());
            collection.AddHostedService(p => p.GetRequiredService<Services.EmoteSync.EmoteStateReconcileService>());
            collection.AddHostedService(p => p.GetRequiredService<Services.LookAtSync.PairLookAtRestoreService>());
            collection.AddHostedService(p => p.GetRequiredService<CommunityFeedService>());
            collection.AddHostedService(p => p.GetRequiredService<PublicProfileService>());
            collection.AddHostedService(p => p.GetRequiredService<AnnouncementService>());
            collection.AddHostedService(p => p.GetRequiredService<ChatService>());
            collection.AddHostedService(p => p.GetRequiredService<Services.Gifs.KlipyGifProvider>());
            collection.AddHostedService(p => p.GetRequiredService<Services.E2ee.ChatCryptoService>());
            collection.AddHostedService(p => p.GetRequiredService<Services.E2ee.ChatKeyVaultService>());
            collection.AddHostedService(p => p.GetRequiredService<SphenePlugin>());
            collection.AddSingleton<CharacterIdentityService>();
            collection.AddHostedService(p => p.GetRequiredService<CharacterIdentityService>());
        })
        .Build();

        var startTask = _host.StartAsync();
        await startTask.ConfigureAwait(false);
        _ = startTask.ContinueWith(t =>
        {
            var logger = _host.Services.GetService<ILogger<Plugin>>();
            logger?.LogCritical(t.Exception, "Host StartAsync failed");
        }, TaskContinuationOptions.OnlyOnFaulted);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync().ConfigureAwait(false);
            _host.Dispose();
        }
    }

    private bool IsOtherVariantLoaded(string otherName)
    {
        foreach (var plugin in _pluginInterface.InstalledPlugins)
        {
            var internalNameProp = plugin.GetType().GetProperty("InternalName");
            var internalName = internalNameProp?.GetValue(plugin)?.ToString();
            if (!string.Equals(internalName, otherName, StringComparison.OrdinalIgnoreCase))
                continue;

            var isLoadedProp = plugin.GetType().GetProperty("IsLoaded");
            if (isLoadedProp?.GetValue(plugin) is bool isLoaded && isLoaded)
            {
                return true;
            }
        }

        return false;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S3011:Reflection should not be used to increase accessibility of classes, methods, or fields", Justification = "Accessing internal Dalamud methods for plugin management.")]
    private async Task DisableSelfAsync()
    {
        try
        {
            var assembly = typeof(IDalamudPluginInterface).Assembly;
            var serviceType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "Service`1", StringComparison.Ordinal) && t.IsGenericType);
            var pluginManagerType = assembly.DefinedTypes.FirstOrDefault(t => string.Equals(t.Name, "PluginManager", StringComparison.Ordinal));

            if (serviceType == null || pluginManagerType == null)
            {
                _pluginLog.Warning("Could not find Service<> or PluginManager types for self-disable.");
                return;
            }

            var pluginManagerService = serviceType.MakeGenericType(pluginManagerType);
            var pluginManagerGetter = pluginManagerService.GetMethod("Get", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (pluginManagerGetter == null)
            {
                _pluginLog.Warning("Could not find Service.Get() method for PluginManager.");
                return;
            }

            var pluginManager = pluginManagerGetter.Invoke(null, null);
            if (pluginManager == null)
            {
                _pluginLog.Warning("Could not retrieve PluginManager instance.");
                return;
            }

            var installedPluginsProp = pluginManagerType.GetProperty("InstalledPlugins", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (installedPluginsProp == null)
            {
                _pluginLog.Warning("Could not find InstalledPlugins property.");
                return;
            }

            var installedPlugins = installedPluginsProp.GetValue(pluginManager) as IEnumerable;
            if (installedPlugins == null)
            {
                _pluginLog.Warning("InstalledPlugins is null.");
                return;
            }

            foreach (var plugin in installedPlugins)
            {
                var nameProp = plugin.GetType().GetProperty("InternalName");
                var currentName = nameProp?.GetValue(plugin)?.ToString();
                if (!string.Equals(currentName, _pluginInterface.InternalName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isLoadedProp = plugin.GetType().GetProperty("IsLoaded");
                if (isLoadedProp?.GetValue(plugin) is bool isLoaded && !isLoaded)
                {
                    return;
                }

                var unloadMethod = plugin.GetType().GetMethod("UnloadAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (unloadMethod == null)
                {
                    _pluginLog.Warning("Could not find UnloadAsync on LocalPlugin.");
                    return;
                }

                object? result;
                var parameters = unloadMethod.GetParameters();
                if (parameters.Length == 0)
                {
                    result = unloadMethod.Invoke(plugin, null);
                }
                else if (parameters.Length == 1)
                {
                    var paramType = parameters[0].ParameterType;
                    object? paramValue = paramType.IsEnum
                        ? Enum.Parse(paramType, "WaitBeforeDispose")
                        : Activator.CreateInstance(paramType);
                    result = unloadMethod.Invoke(plugin, new[] { paramValue });
                }
                else
                {
                    result = null;
                }

                if (result is Task task) await task.ConfigureAwait(false);
                return;
            }
        }
        catch (TargetInvocationException ex)
        {
            _pluginLog.Error(ex, "Failed to disable self via reflection: target invocation failed.");
        }
        catch (MissingMethodException ex)
        {
            _pluginLog.Error(ex, "Failed to disable self via reflection: missing method.");
        }
        catch (AmbiguousMatchException ex)
        {
            _pluginLog.Error(ex, "Failed to disable self via reflection: ambiguous match.");
        }
        catch (Exception ex)
        {
            _pluginLog.Error(ex, "Failed to disable self via reflection.");
        }
    }
}
