using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using Sphene.Services.Appearance;
using Sphene.SpheneConfiguration.Configurations;
using ClientFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace Sphene.Services.WorkbenchCapture;

internal sealed class WorkbenchCaptureService
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IClientState _clientState;
    public WorkbenchCaptureService(IDalamudPluginInterface pluginInterface, IClientState clientState)
    {
        _pluginInterface = pluginInterface;
        _clientState = clientState;
    }

    public string CaptureDirectory => Path.Combine(_pluginInterface.ConfigDirectory.FullName, "workbench-captures");

    public static WorkbenchCaptureEligibility EvaluateExport(CharacterInspectorService inspectorService, bool exportRunning)
        => WorkbenchCaptureEligibility.Evaluate(inspectorService.Snapshot, inspectorService.IsRefreshing, exportRunning, serviceAvailable: true, featureAvailable: true);

    public CharacterInspectorWorkbenchCapture BuildCapture(CharacterAppearanceSnapshot snapshot, CharacterInspectorCaptureViewState viewState, AppearanceEquipmentIconService iconService, CharaDataConfig config, bool includeWindowMetrics = true)
    {
        var redacted = WorkbenchCaptureRedactor.RedactSnapshot(snapshot);
        var redactedViewState = viewState with
        {
            SelectedMod = WorkbenchCaptureRedactor.RedactModIdentifier(viewState.SelectedMod),
            ContextualModKey = WorkbenchCaptureRedactor.RedactModIdentifier(viewState.ContextualModKey),
            ExpandedMods = viewState.ExpandedMods.Select(x => WorkbenchCaptureRedactor.RedactModIdentifier(x) ?? x).ToArray(),
        };
        var assets = BuildAssetManifest(snapshot, iconService);
        return new CharacterInspectorWorkbenchCapture(
            CharacterInspectorWorkbenchCapture.ExpectedFormat,
            CharacterInspectorWorkbenchCapture.CurrentSchemaVersion,
            CharacterInspectorWorkbenchCapture.ExpectedCaptureType,
            Guid.NewGuid().ToString("N"),
            DateTime.UtcNow,
            redacted,
            redactedViewState,
            PresentationSettingsFrom(config),
            assets,
            BuildEnvironment(),
            BuildLayoutMetrics(includeWindowMetrics),
            new WorkbenchCaptureRedactionInfo(
                PrivacyRedactionApplied: true,
                Rules: ["character identity pseudonymized", "world/object/native identifiers removed", "mod and resource identifiers pseudonymized", "filesystem paths structurally redacted", "diagnostic free text machine identifiers sanitized"],
                Warnings: ["Capture contains public item names, dye names, mod display names and mod configuration metadata. Review before sharing."]));
    }

    public string WriteCapture(CharacterInspectorWorkbenchCapture capture)
    {
        var file = Path.Combine(CaptureDirectory, $"sphene-inspector-capture-{capture.CreatedUtc:yyyyMMdd-HHmmss}.zip");
        WorkbenchCaptureArchive.Write(file, capture);
        return file;
    }

    private static CharacterInspectorPresentationSettings PresentationSettingsFrom(CharaDataConfig config)
        => new(
            config.AppearanceInspectorAutomaticRefresh,
            config.AppearanceInspectorRememberSelectedSlot,
            config.AppearanceInspectorShowSlotLabels,
            config.AppearanceInspectorShowDyeIndicators,
            config.AppearanceInspectorShowModCounts,
            config.AppearanceInspectorShowEmptySlots,
            config.AppearanceInspectorShowCandidateMods,
            config.AppearanceInspectorShowSharedMods,
            config.AppearanceInspectorShowConfiguredOptions,
            config.AppearanceInspectorAdvancedDetails,
            config.AppearanceInspectorExtendedDiagnostics);

    private WorkbenchCaptureEnvironment BuildEnvironment()
    {
        var spheneVersion = typeof(Plugin).Assembly.GetName().Version?.ToString();
        var dalamudVersion = _pluginInterface.GetType().Assembly.GetName().Version?.ToString();
        var gameVersion = GetGameVersionByReflection();
        var scale = ImGui.GetIO().FontGlobalScale;
        return new WorkbenchCaptureEnvironment(
            Environment.OSVersion.Platform.ToString(),
            spheneVersion,
            dalamudVersion,
            gameVersion,
            _clientState.ClientLanguage.ToString(),
            _pluginInterface.UiLanguage ?? "unknown",
            scale,
            DateTime.UtcNow);
    }

    private static string? GetGameVersionByReflection()
    {
        try
        {
            var frameworkVersion = ResolveFrameworkGameVersion();
            if (!string.IsNullOrWhiteSpace(frameworkVersion)) return frameworkVersion;
            var executablePath = Environment.ProcessPath;
            var gameDirectory = executablePath == null ? null : Path.GetDirectoryName(executablePath);
            if (string.IsNullOrWhiteSpace(gameDirectory)) return null;
            var versionPath = Path.Combine(gameDirectory, "ffxivgame.ver");
            return File.Exists(versionPath) ? File.ReadAllText(versionPath).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static unsafe string ResolveFrameworkGameVersion()
    {
        var framework = ClientFramework.Instance();
        return framework == null ? string.Empty : framework->GameVersionString.Trim();
    }

    private static WorkbenchCaptureLayoutMetrics BuildLayoutMetrics(bool includeWindowMetrics = true)
    {
        var io = ImGui.GetIO();
        var style = ImGui.GetStyle();
        var values = new Dictionary<string, float>(StringComparer.Ordinal)
        {
            ["globalScale"] = io.FontGlobalScale,
            ["fontSize"] = ImGui.GetFontSize(),
            ["lineHeight"] = ImGui.GetTextLineHeight(),
            ["lineHeightWithSpacing"] = ImGui.GetTextLineHeightWithSpacing(),
            ["windowPaddingX"] = style.WindowPadding.X,
            ["windowPaddingY"] = style.WindowPadding.Y,
            ["framePaddingX"] = style.FramePadding.X,
            ["framePaddingY"] = style.FramePadding.Y,
            ["itemSpacingX"] = style.ItemSpacing.X,
            ["itemSpacingY"] = style.ItemSpacing.Y,
            ["probeMediumWidth"] = ImGui.CalcTextSize("Moderately Long Equipment Name").X,
            ["probeDigitsWidth"] = ImGui.CalcTextSize("0123456789").X,
            ["icon44Height"] = 44f * io.FontGlobalScale,
        };
        if (includeWindowMetrics)
        {
            values["windowWidth"] = ImGui.GetWindowWidth();
            values["windowHeight"] = ImGui.GetWindowHeight();
            values["contentRegionWidth"] = ImGui.GetContentRegionAvail().X;
            values["contentRegionHeight"] = ImGui.GetContentRegionAvail().Y;
            values["scrollY"] = ImGui.GetScrollY();
            values["scrollMaxY"] = ImGui.GetScrollMaxY();
        }
        return new WorkbenchCaptureLayoutMetrics(values, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scope"] = includeWindowMetrics
                ? "Captured from the currently drawn Diagnostics window when export was requested."
                : "Captured through the development bridge without window-dependent metrics.",
        });
    }

    private static IReadOnlyList<WorkbenchGameAssetReference> BuildAssetManifest(CharacterAppearanceSnapshot snapshot, AppearanceEquipmentIconService iconService)
    {
        var byKey = new Dictionary<string, WorkbenchGameAssetReference>(StringComparer.Ordinal);
        foreach (var slot in snapshot.Equipment)
        {
            var iconId = slot.EffectiveItem?.IconId;
            if (slot.EffectiveItem is { IdentityKind: AppearanceItemIdentityKind.Normal } && iconId > 0)
            {
                var padded = iconId.Value.ToString("D6");
                var path = $"ui/icon/{padded[..3]}000/{padded}_hr1.tex";
                byKey.TryAdd(path, new WorkbenchGameAssetReference(path, "ItemIcon", path, iconId, HighResolution: true, null, null, null));
            }
            var crop = iconService.TryGetSlotCrop(slot.Slot);
            var partIndex = AppearanceEquipmentIcon.CharacterUldPartIndex(slot.Slot);
            if (partIndex != null)
            {
                var uldKey = AppearanceEquipmentIcon.CharacterTexturePath + "#" + partIndex.Value;
                byKey.TryAdd(uldKey, new WorkbenchGameAssetReference(uldKey, "CharacterSheetSlot", AppearanceEquipmentIcon.CharacterTexturePath, null, true, partIndex, crop, null));
            }
        }
        return byKey.Values.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
    }
}
