#pragma warning disable MA0048 // Equipment icon contracts intentionally live in one cohesive file.
namespace Sphene.Services.Appearance;

public enum AppearanceEquipmentIconKind
{
    Missing,
    ItemIcon,
    CharacterSheetSlotTexture
}

public sealed record AppearanceEquipmentIconChoice(
    AppearanceEquipmentIconKind Kind,
    uint ItemIconId,
    int? CharacterUldPartIndex,
    bool ShowHiddenIndicator,
    bool ShowUncertaintyIndicator);

public static class AppearanceEquipmentIcon
{
    public const string CharacterUldPath = "ui/uld/Character.uld";
    public const string CharacterTexturePath = "ui/uld/Character_hr1.tex";

    public static int? CharacterUldPartIndex(AppearanceEquipmentSlot slot) => slot switch
    {
        AppearanceEquipmentSlot.MainHand => 17,
        AppearanceEquipmentSlot.OffHand => 18,
        AppearanceEquipmentSlot.Head => 19,
        AppearanceEquipmentSlot.Body => 20,
        AppearanceEquipmentSlot.Hands => 21,
        AppearanceEquipmentSlot.Legs => 23,
        AppearanceEquipmentSlot.Feet => 24,
        AppearanceEquipmentSlot.Earrings => 25,
        AppearanceEquipmentSlot.Necklace => 26,
        AppearanceEquipmentSlot.Bracelets => 27,
        AppearanceEquipmentSlot.LeftRing => 28,
        AppearanceEquipmentSlot.RightRing => 28,
        AppearanceEquipmentSlot.Facewear => 55,
        _ => null
    };

    public static AppearanceEquipmentIconChoice Select(EquipmentSlotAppearance slot)
    {
        var item = slot.EffectiveItem;
        var normalItemIcon = item is { IdentityKind: AppearanceItemIdentityKind.Normal, IconId: > 0 };
        var hidden = slot.IsHidden || slot.IsVisible == false;
        var uncertain = item == null
            || item.IdentityKind == AppearanceItemIdentityKind.UnknownSynthetic
            || slot.IsIncomplete
            || (item.IconId == 0 && item.IdentityKind == AppearanceItemIdentityKind.Normal && !item.IsEmpty);
        if (normalItemIcon)
        {
            return new AppearanceEquipmentIconChoice(AppearanceEquipmentIconKind.ItemIcon, item!.IconId, null,
                hidden, uncertain);
        }

        return new AppearanceEquipmentIconChoice(AppearanceEquipmentIconKind.CharacterSheetSlotTexture,
            0, CharacterUldPartIndex(slot.Slot), false, uncertain);
    }
}
