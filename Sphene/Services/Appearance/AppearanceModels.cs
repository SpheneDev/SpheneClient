#pragma warning disable MA0048 // Appearance contracts intentionally live in cohesive model files.
namespace Sphene.Services.Appearance;

public enum AppearanceEquipmentSlot
{
    MainHand,
    OffHand,
    Head,
    Body,
    Hands,
    Legs,
    Feet,
    Earrings,
    Necklace,
    Bracelets,
    LeftRing,
    RightRing,
    Facewear,
    Unknown
}

public enum AppearanceValueSource
{
    Unknown,
    Inventory,
    NativeGlamour,
    Glamourer,
    PenumbraResource,
    PenumbraMeta,
    CustomizePlus,
    SimpleHeels,
    GameDefault,
    Unavailable
}

public enum AppearanceConfidence
{
    Unresolved,
    Candidate,
    Likely,
    Confirmed
}

public enum AppearanceResourceRelationship
{
    Direct,
    Shared,
    Indirect,
    Unassigned
}

public enum AppearanceContributionStatus
{
    Unknown,
    Observed,
    Partial,
    PossibleConflict,
    PossiblyOverridden
}

public enum AppearanceDependencyState
{
    Available,
    Unavailable,
    VersionIncompatible,
    Locked,
    Error
}

public enum AppearanceResourceCategory
{
    Unknown,
    Model,
    Texture,
    Material,
    Metadata,
    Shader,
    Skeleton,
    Physics,
    Animation,
    Other
}

public enum AppearanceSubjectKind
{
    Equipment,
    Hair,
    Face,
    Eyes,
    Skin,
    BodyAppearance,
    MakeupAndMarkings,
    Ears,
    Tail,
    EarsOrTail,
    Visibility,
    ScalingAndPositioning,
    Shared,
    Unassigned,
    Other
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
public readonly record struct AppearanceSubjectReference(AppearanceSubjectKind Kind, AppearanceEquipmentSlot EquipmentSlot)
{
    public static AppearanceSubjectReference Equipment(AppearanceEquipmentSlot slot) => new(AppearanceSubjectKind.Equipment, slot);
    public static AppearanceSubjectReference Of(AppearanceSubjectKind kind) => new(kind, AppearanceEquipmentSlot.Unknown);

    public string Key => Kind == AppearanceSubjectKind.Equipment
        ? "equipment:" + EquipmentSlot
        : "subject:" + Kind;
}

public static class AppearanceSubjectInfo
{
    public static string Label(AppearanceSubjectReference subject) => subject.Kind switch
    {
        AppearanceSubjectKind.Equipment => AppearanceSlotInfo.Label(subject.EquipmentSlot),
        AppearanceSubjectKind.Hair => "Hair",
        AppearanceSubjectKind.Face => "Face",
        AppearanceSubjectKind.Eyes => "Eyes",
        AppearanceSubjectKind.Skin => "Skin",
        AppearanceSubjectKind.BodyAppearance => "Body appearance",
        AppearanceSubjectKind.MakeupAndMarkings => "Makeup and markings",
        AppearanceSubjectKind.Ears => "Ears",
        AppearanceSubjectKind.Tail => "Tail",
        AppearanceSubjectKind.EarsOrTail => "Ears or tail",
        AppearanceSubjectKind.Visibility => "Visibility",
        AppearanceSubjectKind.ScalingAndPositioning => "Scaling and positioning",
        AppearanceSubjectKind.Shared => "Shared appearance resources",
        AppearanceSubjectKind.Unassigned => "Unassigned appearance resources",
        _ => "Other appearance resources"
    };
}

public static class AppearanceSlotInfo
{
    public static readonly AppearanceEquipmentSlot[] EquipmentOrder =
    [
        AppearanceEquipmentSlot.MainHand,
        AppearanceEquipmentSlot.OffHand,
        AppearanceEquipmentSlot.Head,
        AppearanceEquipmentSlot.Body,
        AppearanceEquipmentSlot.Hands,
        AppearanceEquipmentSlot.Legs,
        AppearanceEquipmentSlot.Feet,
        AppearanceEquipmentSlot.Earrings,
        AppearanceEquipmentSlot.Necklace,
        AppearanceEquipmentSlot.Bracelets,
        AppearanceEquipmentSlot.LeftRing,
        AppearanceEquipmentSlot.RightRing,
        AppearanceEquipmentSlot.Facewear,
    ];

    public static string Label(AppearanceEquipmentSlot slot) => slot switch
    {
        AppearanceEquipmentSlot.MainHand => "Main Hand",
        AppearanceEquipmentSlot.OffHand => "Off Hand",
        AppearanceEquipmentSlot.Head => "Head",
        AppearanceEquipmentSlot.Body => "Body",
        AppearanceEquipmentSlot.Hands => "Hands",
        AppearanceEquipmentSlot.Legs => "Legs",
        AppearanceEquipmentSlot.Feet => "Feet",
        AppearanceEquipmentSlot.Earrings => "Earrings",
        AppearanceEquipmentSlot.Necklace => "Necklace",
        AppearanceEquipmentSlot.Bracelets => "Bracelets",
        AppearanceEquipmentSlot.LeftRing => "Left Ring",
        AppearanceEquipmentSlot.RightRing => "Right Ring",
        AppearanceEquipmentSlot.Facewear => "Facewear",
        _ => "Unknown"
    };

    public static int? InventoryIndex(AppearanceEquipmentSlot slot) => slot switch
    {
        AppearanceEquipmentSlot.MainHand => 0,
        AppearanceEquipmentSlot.OffHand => 1,
        AppearanceEquipmentSlot.Head => 2,
        AppearanceEquipmentSlot.Body => 3,
        AppearanceEquipmentSlot.Hands => 4,
        AppearanceEquipmentSlot.Legs => 6,
        AppearanceEquipmentSlot.Feet => 7,
        AppearanceEquipmentSlot.Earrings => 8,
        AppearanceEquipmentSlot.Necklace => 9,
        AppearanceEquipmentSlot.Bracelets => 10,
        AppearanceEquipmentSlot.RightRing => 11,
        AppearanceEquipmentSlot.LeftRing => 12,
        _ => null
    };
}

public sealed record AppearanceProvenance(
    AppearanceValueSource Source,
    AppearanceConfidence Confidence,
    string Evidence,
    bool IsUncertain = false);

public sealed record AppearanceItemReference(
    ulong ItemId,
    string? Name,
    uint IconId,
    AppearanceValueSource Source,
    bool IsAmbiguous = false,
    AppearanceItemIdentityKind IdentityKind = AppearanceItemIdentityKind.Normal,
    string? IdentityEvidence = null,
    ushort? SyntheticModelId = null,
    byte? SyntheticVariant = null)
{
        public bool IsEmpty => ItemId == 0;
    public bool IsSpecialAppearance => IdentityKind is AppearanceItemIdentityKind.InvisibleAppearance or AppearanceItemIdentityKind.SmallclothesNpc or AppearanceItemIdentityKind.CustomModel;
    public string DisplayName => IsEmpty ? "Empty" : string.IsNullOrWhiteSpace(Name) ? $"Item {ItemId}" : Name!;
}

public sealed record AppearanceDye(byte StainId, string? Name, uint ColorRgb, bool IsSupported, bool IsAvailable)
{
    public static AppearanceDye None { get; } = new(0, null, 0, true, true);
    public static AppearanceDye Unsupported { get; } = new(0, null, 0, false, true);
    public static AppearanceDye Unavailable { get; } = new(0, null, 0, true, false);
    public bool HasDye => IsAvailable && IsSupported && StainId != 0;
}

public sealed record AppearanceMaterialOverride(
    uint Key,
    string SlotLabel,
    AppearanceEquipmentSlot? EquipmentSlot,
    byte DrawObjectType,
    byte SlotIndex,
    byte MaterialIndex,
    byte RowIndex,
    bool Enabled,
    bool Revert,
    string Mode,
    float DiffuseR,
    float DiffuseG,
    float DiffuseB,
    float SpecularR,
    float SpecularG,
    float SpecularB,
    float EmissiveR,
    float EmissiveG,
    float EmissiveB,
    IReadOnlyDictionary<string, float> ScalarValues,
    string RawJson)
{
    public string MaterialLabel => $"Material {(char)(MaterialIndex + 'A')} · Row {RowIndex / 2 + 1}{(char)(RowIndex % 2 + 'A')}";
}

public sealed record AppearanceModSettings(
    string Directory,
    string DisplayName,
    bool Enabled,
    int Priority,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Options,
    bool Inherited,
    bool Temporary);

public sealed record AppearanceResourceContribution(
    string Id,
    IReadOnlyList<string> GamePaths,
    string ActualPath,
    AppearanceResourceCategory Category,
    IReadOnlyList<AppearanceEquipmentSlot> Slots,
    AppearanceResourceRelationship Relationship,
    string? ModDirectory,
    string? Evidence,
    string? ResourceType = null,
    string? ResourceName = null,
    IReadOnlyList<string>? ParentNames = null,
    IReadOnlyList<AppearanceSubjectReference>? Subjects = null)
{
    public bool IsSharedResource => Relationship is AppearanceResourceRelationship.Shared or AppearanceResourceRelationship.Indirect;
    public string ModKey => AppearancePathUtility.NormalizePath(ModDirectory);
    public IReadOnlyList<AppearanceSubjectReference> SubjectsOrEmpty => Subjects ?? [];
    public IReadOnlyList<string> ParentNamesOrEmpty => ParentNames ?? [];
}

public sealed record AppearanceModContribution(
    string ModDirectory,
    string DisplayName,
    AppearanceConfidence Confidence,
    AppearanceResourceRelationship Relationship,
    AppearanceContributionStatus Status,
    IReadOnlyList<AppearanceEquipmentSlot> Slots,
    IReadOnlyList<AppearanceResourceCategory> Categories,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ConfiguredOptions,
    int Priority,
    bool Enabled,
    bool Inherited,
    bool Temporary,
    IReadOnlyList<string> Evidence,
    IReadOnlyList<string> ResourceIds,
    IReadOnlyList<AppearanceSubjectReference>? Subjects = null)
{
    public string ModKey => AppearancePathUtility.NormalizePath(ModDirectory);
    public IReadOnlyList<AppearanceSubjectReference> SubjectsOrEmpty => Subjects ?? [];
}

public sealed record EquipmentSlotAppearance(
    AppearanceEquipmentSlot Slot,
    AppearanceItemReference? EquippedItem,
    AppearanceItemReference? NativeGlamourItem,
    AppearanceItemReference? GlamourerItem,
    AppearanceItemReference? EffectiveItem,
    ushort? ModelId,
    byte? Variant,
    AppearanceDye NativePrimaryDye,
    AppearanceDye NativeSecondaryDye,
    AppearanceDye EffectivePrimaryDye,
    AppearanceDye EffectiveSecondaryDye,
    bool GlamourerItemApply,
    bool GlamourerStainApply,
    bool? IsVisible,
    bool IsEmpty,
    bool IsHidden,
    AppearanceProvenance Provenance,
    IReadOnlyList<AppearanceMaterialOverride> MaterialOverrides,
    IReadOnlyList<AppearanceModContribution> ModContributions,
    IReadOnlyList<AppearanceResourceContribution> Resources,
    string? ResolutionError = null,
    bool HasInventoryEvidence = false)
{
    public bool IsIncomplete => !string.IsNullOrWhiteSpace(ResolutionError);
}

public sealed record CustomizationValue(
    string Key,
    string Label,
    string Value,
    bool Apply,
    string Group,
    AppearanceProvenance Provenance);

public sealed record AppearanceDependencyStatus(string Name, AppearanceDependencyState State, string Detail);

public sealed record CharacterAppearanceSnapshot(
    int SchemaVersion,
    long Generation,
    DateTime CreatedUtc,
    string CharacterName,
    uint? HomeWorldId,
    int? ObjectIndex,
    nint ObjectAddress,
    bool IsStale,
    bool IsPartial,
    string RefreshState,
    IReadOnlyDictionary<string, AppearanceDependencyStatus> Dependencies,
    Guid? PenumbraCollectionId,
    string? PenumbraCollectionName,
    IReadOnlyList<EquipmentSlotAppearance> Equipment,
    IReadOnlyList<CustomizationValue> Customization,
    IReadOnlyList<AppearanceMaterialOverride> UnassignedMaterialOverrides,
    IReadOnlyList<AppearanceModContribution> ModContributions,
    IReadOnlyList<AppearanceResourceContribution> SharedResources,
    string? CustomizePlusData,
    string? HeelsData,
    IReadOnlyDictionary<string, string>? SectionErrors = null,
    bool ResourceCoverageComplete = true,
    int ObservedResourceCount = 0,
    IReadOnlyList<string>? DiagnosticLines = null,
    IReadOnlyList<AppearanceResourceContribution>? AppearanceResources = null)
{
    public const int CurrentSchemaVersion = 2;

    public IReadOnlyDictionary<string, string> SectionErrorsOrEmpty => SectionErrors ?? System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;

    public IReadOnlyList<string> DiagnosticLinesOrEmpty => DiagnosticLines ?? [];

    public IReadOnlyList<AppearanceResourceContribution> AppearanceResourcesOrEmpty => AppearanceResources ?? [];

    public EquipmentSlotAppearance? Slot(AppearanceEquipmentSlot slot)
    {
        for (var i = 0; i < Equipment.Count; i++)
            if (Equipment[i].Slot == slot)
                return Equipment[i];
        return null;
    }
}
