using Microsoft.Extensions.Logging;
using Sphene.DevBridge.Contracts;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration;
using Sphene.UI.Design;
using System.Text.Json;

namespace Sphene.Development.DevBridge.Presentation.Providers;

/// <summary>Projects an allowlist of non-sensitive UI-affecting settings.
/// Credentials, secret keys, server endpoints and personal notes never enter
/// this projection.</summary>
[PresentationDependency("settings.values")]
[PresentationDependency("settings.census-state")]
[PresentationDependency("settings.allowlist-audit")]
[PresentationDependency("settings.theme")]
[PresentationDependency("pair.display-alias")]
[PresentationDependency("cui.filter-prefs")]
[PresentationTrigger(typeof(RefreshUiMessage))]
[PresentationTrigger(typeof(StructuralRefreshUiMessage))]
[PresentationTrigger(typeof(CompactUiChange))]
internal sealed class UiSettingsPresentationProvider : PresentationProviderBase
{
    private readonly SpheneConfigService _configService;

    public UiSettingsPresentationProvider(ILogger<UiSettingsPresentationProvider> logger, SpheneMediator mediator, SpheneConfigService configService)
        : base(logger, mediator)
    {
        _configService = configService;
        SubscribeDirty<RefreshUiMessage>();
        SubscribeDirty<StructuralRefreshUiMessage>();
        SubscribeDirty<CompactUiChange>();
    }

    public override string ProviderId => DevBridgePresentationContract.UiSettingsProvider;

    protected override string? BuildStateJson()
    {
        RefreshState = "ready";
        IsPartial = false;
        var config = _configService.Current;
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["showOfflineUsersSeparately"] = config.ShowOfflineUsersSeparately ? "true" : "false",
            ["showSyncshellOfflineUsersSeparately"] = config.ShowSyncshellOfflineUsersSeparately ? "true" : "false",
            ["showVisibleUsersSeparately"] = config.ShowVisibleUsersSeparately ? "true" : "false",
            ["showSyncshellUsersInVisible"] = config.ShowSyncshellUsersInVisible ? "true" : "false",
            ["showVisibleSyncshellUsersOnlyInSyncshells"] = config.ShowVisibleSyncshellUsersOnlyInSyncshells ? "true" : "false",
            ["groupUpSyncshells"] = config.GroupUpSyncshells ? "true" : "false",
            ["showTransferBars"] = config.ShowTransferBars ? "true" : "false",
            ["showTransferWindow"] = config.ShowTransferWindow ? "true" : "false",
            ["showUploading"] = config.ShowUploading ? "true" : "false",
            ["showUploadingBigText"] = config.ShowUploadingBigText ? "true" : "false",
            ["profilePopoutRight"] = config.ProfilePopoutRight ? "true" : "false",
            ["profilesShow"] = config.ProfilesShow ? "true" : "false",
            ["showOnlineNotifications"] = config.ShowOnlineNotifications ? "true" : "false",
            ["reopenSpheneHubOnStartup"] = config.ReopenSpheneHubOnStartup ? "true" : "false",
            ["spheneHubWasOpen"] = config.SpheneHubWasOpen ? "true" : "false",
            ["hubOnboardingHintSeen"] = config.HubOnboardingHintSeen ? "true" : "false",
            ["enableRightClickMenus"] = config.EnableRightClickMenus ? "true" : "false",
            ["openPopupOnAdd"] = config.OpenPopupOnAdd ? "true" : "false",
            ["isIncognitoModeActive"] = config.IsIncognitoModeActive ? "true" : "false",
        };
        if (DevBridgeCompactUiGeometry.Valid)
        {
            values["compactWindowWidth"] = DevBridgeCompactUiGeometry.Size.X.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            values["compactWindowHeight"] = DevBridgeCompactUiGeometry.Size.Y.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            values["compactWindowPosX"] = DevBridgeCompactUiGeometry.Position.X.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            values["compactWindowPosY"] = DevBridgeCompactUiGeometry.Position.Y.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            values["fontGlobalScale"] = DevBridgeCompactUiGeometry.FontGlobalScale.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }
        if (DevBridgeCompactUiGeometry.FontSizeEffective > 0.1f)
        {
            values["fontSizeEffective"] = DevBridgeCompactUiGeometry.FontSizeEffective.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            values["framebufferScaleX"] = DevBridgeCompactUiGeometry.FramebufferScale.X.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            values["framebufferScaleY"] = DevBridgeCompactUiGeometry.FramebufferScale.Y.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            for (var i = 0; i < DevBridgeCompactUiGeometry.TextMeasures.Length; i++)
            {
                var (text, size) = DevBridgeCompactUiGeometry.TextMeasures[i];
                values[$"fontMeasure.{text}.width"] = size.X.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
                values[$"fontMeasure.{text}.height"] = size.Y.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        if (DevBridgeCompactUiGeometry.GameFontTextMeasures is { } gameMeasures)
        {
            values["gameFontSizeEffective"] = DevBridgeCompactUiGeometry.GameFontSizeEffective.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            foreach (var (text, size) in gameMeasures)
            {
                values[$"gameFontMeasure.{text}.width"] = size.X.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
                values[$"gameFontMeasure.{text}.height"] = size.Y.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        string? themeJson = null;
        try
        {
            themeJson = JsonSerializer.Serialize(SpheneTheme.Current, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                Converters = { new Vector4JsonConverter(), new Vector2JsonConverter() },
            });
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Development ui-settings projection could not serialize the active theme");
            themeJson = null;
        }
        return Serialize(new PresentationUiSettingsState(values.ToArray())
        {
            ThemeName = config.SelectedTheme,
            ThemeJson = themeJson,
        });
    }
}
