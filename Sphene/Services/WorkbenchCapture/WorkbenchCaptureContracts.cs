#pragma warning disable MA0048 // Capture contracts intentionally live in one cohesive, versioned contract file.
using Sphene.Services.Appearance;

namespace Sphene.Services.WorkbenchCapture;

public sealed record CharacterInspectorCaptureViewState(
    string ActiveTab,
    string SlotFilter,
    string SelectedSlot,
    string? SelectedAppearanceSubject,
    string? SelectedMod,
    string ModsDetailTab,
    string ModSearchText,
    string ModListFilter,
    string? ContextualModKey,
    string ContextualModOrigin,
    string ContextualModDetailTab,
    string? ContextualResourceFocus,
    IReadOnlyList<string> ExpandedMods,
    bool EquipmentNarrowDetail,
    bool AppearanceSubjectDetailOpen,
    float ScrollY)
{
    public static CharacterInspectorCaptureViewState Default { get; } = new(
        "Equipment", "All", "Body", null, null, "Overview", string.Empty, "All",
        null, "None", "Overview", null, [], false, false, 0f);
}

public sealed record CharacterInspectorPresentationSettings(
    bool AutomaticRefresh,
    bool RememberSelectedSlot,
    bool ShowSlotLabels,
    bool ShowDyeIndicators,
    bool ShowModCounts,
    bool ShowEmptySlots,
    bool ShowCandidateMods,
    bool ShowSharedMods,
    bool ShowConfiguredOptions,
    bool AdvancedDetails,
    bool ExtendedDiagnostics);

public sealed record WorkbenchUldCrop(int U, int V, int Width, int Height, bool HighResolution);

public sealed record WorkbenchGameAssetReference(
    string Key,
    string Kind,
    string GamePath,
    uint? IconId,
    bool HighResolution,
    int? UldPartIndex,
    WorkbenchUldCrop? UldCrop,
    string? GameVersion);

public sealed record WorkbenchCaptureEnvironment(
    string? OperatingSystem,
    string? SpheneVersion,
    string? DalamudVersion,
    string? GameVersion,
    string GameLanguage,
    string UiLanguage,
    float GlobalUiScale,
    DateTime CapturedUtc);

public sealed record WorkbenchCaptureLayoutMetrics(
    IReadOnlyDictionary<string, float> Values,
    IReadOnlyDictionary<string, string> Notes);

public sealed record WorkbenchCaptureRedactionInfo(
    bool PrivacyRedactionApplied,
    IReadOnlyList<string> Rules,
    IReadOnlyList<string> Warnings);

public sealed record CharacterInspectorWorkbenchCapture(
    string Format,
    int SchemaVersion,
    string CaptureType,
    string CaptureId,
    DateTime CreatedUtc,
    CharacterAppearanceSnapshot Snapshot,
    CharacterInspectorCaptureViewState ViewState,
    CharacterInspectorPresentationSettings PresentationSettings,
    IReadOnlyList<WorkbenchGameAssetReference> RequiredAssets,
    WorkbenchCaptureEnvironment Environment,
    WorkbenchCaptureLayoutMetrics LayoutMetrics,
    WorkbenchCaptureRedactionInfo Redaction)
{
    public const string ExpectedFormat = "sphene.workbench.capture";
    public const int CurrentSchemaVersion = 1;
    public const string ExpectedCaptureType = "CharacterInspector";
}

public sealed record WorkbenchCaptureValidationResult(bool IsValid, IReadOnlyList<string> Errors)
{
    public static WorkbenchCaptureValidationResult Valid { get; } = new(true, []);
}
