#pragma warning disable MA0048 // Appearance identity contracts intentionally live in one cohesive file.
namespace Sphene.Services.Appearance;

public enum AppearanceItemIdentityKind
{
    Normal,
    InvisibleAppearance,
    SmallclothesNpc,
    CustomModel,
    NoApplicableOffHand,
    UnknownSynthetic
}

public sealed record AppearanceItemIdentity(
    AppearanceItemIdentityKind Kind,
    bool IsRecognized,
    bool RequiresGameDataLookup,
    string DisplayName,
    string? ModelType = null,
    ushort? ModelId = null,
    byte? Variant = null)
{
    public static AppearanceItemIdentity Normal { get; } = new(AppearanceItemIdentityKind.Normal, true, true, string.Empty);
}

public static class AppearanceItemIdentityClassifier
{
    private const ulong CustomFlag = 1UL << 48;
    private const ulong BonusItemFlag = 1UL << 49;

    private static readonly byte[] MainHandTypes =
    [
        10, 12, 13, 14, 16, 17, 18, 19, 20, 22, 23, 25, 27, 29, 31, 32, 33, 35, 36,
        38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 60, 62, 64, 66, 68, 69
    ];

    private static readonly byte[] OffHandTypes =
    [
        11, 15, 21, 24, 26, 28, 30, 34, 37, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 61, 63, 67
    ];

    public static AppearanceItemIdentity Classify(AppearanceEquipmentSlot slot, ulong rawId)
    {
        if (rawId == 0)
            return new AppearanceItemIdentity(AppearanceItemIdentityKind.Normal, true, false, "Empty");

        if ((rawId & CustomFlag) != 0)
            return ClassifyCustomModel(slot, rawId);

        if (rawId > uint.MaxValue)
            return new AppearanceItemIdentity(AppearanceItemIdentityKind.UnknownSynthetic, false, false, "Unknown synthetic appearance");

        var id = (uint)rawId;
        var equipSlot = GlamourerEquipSlotValue(slot);
        if (equipSlot != 0 && id == NothingIdForSlot(equipSlot))
            return Invisible();
        if (equipSlot != 0 && id == SmallclothesIdForSlot(equipSlot))
            return new AppearanceItemIdentity(AppearanceItemIdentityKind.SmallclothesNpc, true, false, "Smallclothes (NPC)");

        if (slot == AppearanceEquipmentSlot.OffHand && id == NothingIdForFullType(0))
            return new AppearanceItemIdentity(AppearanceItemIdentityKind.NoApplicableOffHand, true, false, "No off-hand", "0");

        var fullType = FullTypeForNothingId(slot, id);
        if (fullType.HasValue)
            return Invisible(fullType.Value);

        if (id >= uint.MaxValue - 512)
            return new AppearanceItemIdentity(AppearanceItemIdentityKind.UnknownSynthetic, false, false, "Unknown synthetic appearance");

        return AppearanceItemIdentity.Normal;
    }

    public static uint NothingIdForSlot(byte equipSlot) => uint.MaxValue - 128 - equipSlot;
    public static uint SmallclothesIdForSlot(byte equipSlot) => uint.MaxValue - 256 - equipSlot;
    public static uint NothingIdForFullType(byte fullType) => uint.MaxValue - 384 - fullType;

    private static AppearanceItemIdentity Invisible(byte? fullType = null)
        => new(AppearanceItemIdentityKind.InvisibleAppearance, true, false, "Invisible equipment", fullType?.ToString());

    private static AppearanceItemIdentity ClassifyCustomModel(AppearanceEquipmentSlot slot, ulong rawId)
    {
        if ((rawId & BonusItemFlag) != 0)
            return new AppearanceItemIdentity(AppearanceItemIdentityKind.UnknownSynthetic, false, false, "Unsupported bonus item identifier");

        var model = (ushort)(rawId & 0xFFFF);
        var variant = (byte)(rawId >> 32);
        var type = (byte)(rawId >> 40);
        if (!FullTypeMatchesSlot(slot, type))
            return new AppearanceItemIdentity(AppearanceItemIdentityKind.UnknownSynthetic, false, false, "Custom model for another equipment slot");
        return new AppearanceItemIdentity(AppearanceItemIdentityKind.CustomModel, true, false,
            "Custom model appearance", type.ToString(), model, variant);
    }

    private static byte GlamourerEquipSlotValue(AppearanceEquipmentSlot slot) => slot switch
    {
        AppearanceEquipmentSlot.MainHand => 1,
        AppearanceEquipmentSlot.OffHand => 2,
        AppearanceEquipmentSlot.Head => 3,
        AppearanceEquipmentSlot.Body => 4,
        AppearanceEquipmentSlot.Hands => 5,
        AppearanceEquipmentSlot.Legs => 7,
        AppearanceEquipmentSlot.Feet => 8,
        AppearanceEquipmentSlot.Earrings => 9,
        AppearanceEquipmentSlot.Necklace => 10,
        AppearanceEquipmentSlot.Bracelets => 11,
        AppearanceEquipmentSlot.RightRing or AppearanceEquipmentSlot.LeftRing => 12,
        _ => 0
    };

    private static byte? FullTypeForNothingId(AppearanceEquipmentSlot slot, uint id)
    {
        foreach (var type in CandidateFullTypes(slot))
            if (id == NothingIdForFullType(type))
                return type;
        return null;
    }

    private static byte[] CandidateFullTypes(AppearanceEquipmentSlot slot) => slot switch
    {
        AppearanceEquipmentSlot.MainHand => MainHandTypes,
        AppearanceEquipmentSlot.OffHand => OffHandTypes,
        AppearanceEquipmentSlot.Head => [1],
        AppearanceEquipmentSlot.Body => [2],
        AppearanceEquipmentSlot.Hands => [3],
        AppearanceEquipmentSlot.Legs => [4],
        AppearanceEquipmentSlot.Feet => [5],
        AppearanceEquipmentSlot.Earrings => [6],
        AppearanceEquipmentSlot.Necklace => [7],
        AppearanceEquipmentSlot.Bracelets => [8],
        AppearanceEquipmentSlot.RightRing or AppearanceEquipmentSlot.LeftRing => [9],
        _ => []
    };

    private static bool FullTypeMatchesSlot(AppearanceEquipmentSlot slot, byte type)
    {
        var candidates = CandidateFullTypes(slot);
        for (var i = 0; i < candidates.Length; i++)
            if (candidates[i] == type)
                return true;
        return false;
    }
}
