using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Sphene.Services;
using Sphene.Services.Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Diagnostics;
using Sphene.UI.Design;

namespace Sphene.UI.Panels;

public class UpdateNotificationUi : WindowMediatorSubscriberBase
{
    private readonly UiSharedService _uiShared;
    private new readonly ILogger<UpdateNotificationUi> _logger;
    private readonly ICommandManager _commandManager;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private UpdateInfo? _updateInfo;
    private bool _updateStarted;

    public UpdateNotificationUi(ILogger<UpdateNotificationUi> logger, UiSharedService uiShared,
        SpheneMediator mediator, PerformanceCollectorService performanceCollectorService,
        ICommandManager commandManager, IServiceScopeFactory serviceScopeFactory)
        : base(logger, mediator, "Sphene Update Available", performanceCollectorService)
    {
        _logger = logger;
        _uiShared = uiShared;
        _commandManager = commandManager;
        _serviceScopeFactory = serviceScopeFactory;
        IsOpen = false;
        ShowCloseButton = false;
        RespectCloseHotkey = false;

        SizeConstraints = new WindowSizeConstraints()
        {
            MinimumSize = new Vector2(500, 300),
            MaximumSize = new Vector2(600, 800),
        };

        Mediator.Subscribe<ShowUpdateNotificationMessage>(this, (msg) =>
        {
            _updateInfo = msg.UpdateInfo;
            _updateStarted = false;
        });
    }
    
    protected override void DrawInternal()
    {
        if (_updateInfo == null || !_updateInfo.IsUpdateAvailable)
        {
            IsOpen = false;
            return;
        }
        
        if (_uiShared.IsInGpose) return;

        if (SpheneUI.Layout.BeginScrollArea("update-content", ImGui.GetContentRegionAvail(),
                contentPadding: Vector2.Zero))
        {
            DrawUpdateContent();
        }
        SpheneUI.Layout.EndScrollArea();
    }

    private void DrawUpdateContent()
    {
        var updateKind = _updateInfo!.IsTestBuildUpdate ? "Testbuild Update" : "Update";
        var latestVersionLabel = _updateInfo.IsTestBuildUpdate ? "Latest Testbuild Version:" : "Latest Version:";

        // Header
        SpheneUI.Layout.PageHeader($"{updateKind} Available!", "updatenotif", () =>
        {
            SpheneUI.Text.MutedWrapped(_updateInfo.IsTestBuildUpdate
                ? "A newer testbuild version of Sphene is available for download."
                : "A new version of Sphene is available for download.", ImGui.GetCursorPosX() + 320f * SpheneUI.Scale);
        });

        // Version info
        SpheneUI.Layout.SectionCard(() =>
        {
            using var table = SpheneUI.Tables.Begin("VersionTable", 2, ImGuiTableFlags.None);
            if (table.Success)
            {
                SpheneUI.Tables.Column("Label", ImGuiTableColumnFlags.WidthFixed, 120);
                SpheneUI.Tables.Column("Version", ImGuiTableColumnFlags.WidthStretch);

                SpheneUI.Tables.BeginRow();
                SpheneUI.Text.Muted("Current Version:");
                SpheneUI.Tables.NextColumn();
                SpheneUI.Text.Colored(_updateInfo.CurrentVersion.ToString(), ImGuiColors.DalamudYellow);

                SpheneUI.Tables.BeginRow();
                SpheneUI.Text.Muted(latestVersionLabel);
                SpheneUI.Tables.NextColumn();
                SpheneUI.Text.Colored(_updateInfo.LatestVersion.ToString(), ImGuiColors.HealerGreen);
            }
        }, title: "Versions", icon: FontAwesomeIcon.CodeBranch);

        // Instructions
        SpheneUI.Text.Wrapped(
            "This update is already known to Dalamud and can be installed right away. " +
            "Use Update Now below (or the Update button next to Sphene on the Settings plugins page).");

        // Reload note
        SpheneUI.Layout.Callout(
            "The update installs through Dalamud's own update path - the plugin reloads automatically once it finishes.",
            FontAwesomeIcon.InfoCircle, ImGuiColors.HealerGreen);

        SpheneUI.Layout.Separator();
        
        // Buttons

        using (ImRaii.Disabled(_updateStarted))
        {
            if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Download, _updateStarted ? "Updating..." : "Update Now"))
            {
                _updateStarted = true;
                IsOpen = false;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // PluginInstallerService is scoped - resolve it on a
                        // dedicated scope; the update itself unloads this
                        // plugin, which also tears the scope down.
                        using var scope = _serviceScopeFactory.CreateScope();
                        var installer = scope.ServiceProvider.GetRequiredService<PluginInstallerService>();
                        await installer.UpdatePluginViaReflectionAsync(installer.SelfInternalName).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to start plugin self-update");
                    }
                });
            }
        }
        SpheneUI.AttachTooltip("Installs the pending update through Dalamud - the plugin reloads automatically.");

        if (!string.IsNullOrEmpty(_updateInfo.DownloadUrl))
        {
            ImGui.SameLine();
            if (SpheneUI.Icons.TextButton(FontAwesomeIcon.ExternalLinkAlt, "Plugin Installer"))
            {
                try
                {
                    // Open Dalamud Plugin Installer
                    _commandManager.ProcessCommand("/xlplugins");
                    _logger.LogInformation("Opened Dalamud Plugin Installer");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to open Dalamud Plugin Installer");
                }
            }
        }

        ImGui.SameLine();
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Clock, "Remind Me Later"))
        {
            IsOpen = false;
        }
        
        SpheneUI.Layout.VerticalSpace();

        // Footer note
        SpheneUI.Icons.Icon(FontAwesomeIcon.InfoCircle, SpheneUI.Colors.TextMuted);
        ImGui.SameLine();
        SpheneUI.Text.Muted("This notification will appear again on next login if the update is still available.");
    }
}
