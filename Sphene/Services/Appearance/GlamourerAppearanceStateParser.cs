#pragma warning disable MA0048 // Appearance contracts intentionally live in cohesive model files.
using Newtonsoft.Json.Linq;

namespace Sphene.Services.Appearance;

public sealed record GlamourerSlotState(
    AppearanceEquipmentSlot Slot,
    ulong ItemId,
    bool Apply,
    bool ApplyStain,
    byte Stain1,
    byte Stain2);

public sealed record GlamourerVisibilityState(string Key, bool Value, bool Apply);

public sealed record ParsedGlamourerAppearanceState(
    IReadOnlyDictionary<AppearanceEquipmentSlot, GlamourerSlotState> Equipment,
    IReadOnlyDictionary<string, GlamourerVisibilityState> Visibility,
    IReadOnlyList<CustomizationValue> Customization,
    IReadOnlyList<AppearanceMaterialOverride> Materials,
    string RawJson);

public static class GlamourerAppearanceStateParser
{
    private static readonly (string JsonName, AppearanceEquipmentSlot Slot)[] SlotMap =
    [
        ("MainHand", AppearanceEquipmentSlot.MainHand),
        ("OffHand", AppearanceEquipmentSlot.OffHand),
        ("Head", AppearanceEquipmentSlot.Head),
        ("Body", AppearanceEquipmentSlot.Body),
        ("Hands", AppearanceEquipmentSlot.Hands),
        ("Legs", AppearanceEquipmentSlot.Legs),
        ("Feet", AppearanceEquipmentSlot.Feet),
        ("Ears", AppearanceEquipmentSlot.Earrings),
        ("Neck", AppearanceEquipmentSlot.Necklace),
        ("Wrists", AppearanceEquipmentSlot.Bracelets),
        ("FingerR", AppearanceEquipmentSlot.RightRing),
        ("FingerL", AppearanceEquipmentSlot.LeftRing),
    ];

    public static ParsedGlamourerAppearanceState Parse(JObject? state)
    {
        var equipment = new Dictionary<AppearanceEquipmentSlot, GlamourerSlotState>();
        var visibility = new Dictionary<string, GlamourerVisibilityState>(StringComparer.Ordinal);
        var customization = new List<CustomizationValue>();
        var materials = new List<AppearanceMaterialOverride>();
        var raw = state?.ToString(Newtonsoft.Json.Formatting.None) ?? string.Empty;
        if (state == null)
            return new(equipment, visibility, customization, materials, raw);

        if (state["Equipment"] is JObject equipmentObject)
        {
            foreach (var (jsonName, slot) in SlotMap)
            {
                if (equipmentObject[jsonName] is not JObject slotObject) continue;
                equipment[slot] = new GlamourerSlotState(slot,
                    ULongValue(slotObject, "ItemId"),
                    BoolValue(slotObject, "Apply"),
                    BoolValue(slotObject, "ApplyStain"),
                    ByteValue(slotObject, "Stain1"),
                    ByteValue(slotObject, "Stain2"));
            }

            foreach (var key in new[] { "Hat", "VieraEars", "Visor", "Weapon" })
            {
                if (equipmentObject[key] is not JObject quad) continue;
                var value = BoolValue(quad, "Show") || BoolValue(quad, "IsToggled") || BoolValue(quad, "Value");
                visibility[key] = new GlamourerVisibilityState(key, value, BoolValue(quad, "Apply"));
            }
        }

        foreach (var visible in visibility.Values)
        {
            customization.Add(new CustomizationValue("Visibility." + visible.Key, visible.Key + " visibility",
                visible.Value ? "Visible" : "Hidden", visible.Apply, "Visibility",
                new AppearanceProvenance(AppearanceValueSource.Glamourer, AppearanceConfidence.Confirmed,
                    "Glamourer visibility state", !visible.Apply)));
        }

        if (state["Bonus"] is JObject bonusObject && bonusObject["Glasses"] is JObject glasses)
        {
            equipment[AppearanceEquipmentSlot.Facewear] = new GlamourerSlotState(AppearanceEquipmentSlot.Facewear,
                UIntValue(glasses, "BonusId"), BoolValue(glasses, "Apply"), false, 0, 0);
        }

        if (state["Customize"] is JObject customizeObject)
        {
            foreach (var prop in customizeObject.Properties())
            {
                if (prop.Name is "ModelId" or "Array" or "Wetness") continue;
                if (prop.Value is not JObject entry) continue;
                var value = UIntValue(entry, "Value");
                customization.Add(new CustomizationValue(prop.Name, FriendlyCustomizationName(prop.Name), value.ToString(),
                    BoolValue(entry, "Apply"), CustomizeGroup(prop.Name),
                    new AppearanceProvenance(AppearanceValueSource.Glamourer, AppearanceConfidence.Likely,
                        "Glamourer structured state", !BoolValue(entry, "Apply"))));
            }
        }

        if (state["Parameters"] is JObject parameterObject)
        {
            foreach (var prop in parameterObject.Properties())
            {
                if (prop.Value is not JObject entry) continue;
                var parts = new List<string>();
                foreach (var valueProp in entry.Properties())
                {
                    if (string.Equals(valueProp.Name, "Apply", StringComparison.Ordinal)) continue;
                    if (valueProp.Value is JValue v) parts.Add(valueProp.Name + "=" + v.ToString());
                }
                customization.Add(new CustomizationValue("Parameter." + prop.Name, FriendlyParameterName(prop.Name), string.Join(", ", parts),
                    BoolValue(entry, "Apply"), "Advanced parameters",
                    new AppearanceProvenance(AppearanceValueSource.Glamourer, AppearanceConfidence.Likely,
                        "Glamourer structured parameter state", !BoolValue(entry, "Apply"))));
            }
        }

        if (state["Materials"] is JObject materialObject)
        {
            foreach (var prop in materialObject.Properties())
            {
                if (!uint.TryParse(prop.Name, System.Globalization.NumberStyles.HexNumber, null, out var key)
                    && !uint.TryParse(prop.Name, System.Globalization.NumberStyles.Integer, null, out key)) continue;
                if (prop.Value is not JObject entry) continue;
                materials.Add(ParseMaterial(key, entry));
            }
        }

        return new(equipment, visibility, customization, materials, raw);
    }

    private static AppearanceMaterialOverride ParseMaterial(uint key, JObject entry)
    {
        var drawType = (byte)(key >> 24);
        var slotIndex = (byte)(key >> 16);
        var materialIndex = (byte)(key >> 8);
        var rowIndex = (byte)key;
        var slotLabel = MaterialSlotLabel(drawType, slotIndex);
        var equipSlot = MaterialEquipmentSlot(drawType, slotIndex);
        var scalars = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var prop in entry.Properties())
        {
            if (string.Equals(prop.Name, "Enabled", StringComparison.Ordinal) || string.Equals(prop.Name, "Revert", StringComparison.Ordinal) || string.Equals(prop.Name, "Mode", StringComparison.Ordinal)) continue;
            if (prop.Value is JValue value && float.TryParse(value.ToString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var f))
                scalars[prop.Name] = f;
        }

        return new AppearanceMaterialOverride(key, slotLabel, equipSlot, drawType, slotIndex, materialIndex, rowIndex,
            BoolValue(entry, "Enabled"), BoolValue(entry, "Revert"), entry?["Mode"]?.ToString() ?? string.Empty,
            FloatValue(entry, "DiffuseR"), FloatValue(entry, "DiffuseG"), FloatValue(entry, "DiffuseB"),
            FloatValue(entry, "SpecularR"), FloatValue(entry, "SpecularG"), FloatValue(entry, "SpecularB"),
            FloatValue(entry, "EmissiveR"), FloatValue(entry, "EmissiveG"), FloatValue(entry, "EmissiveB"),
            scalars, entry?.ToString(Newtonsoft.Json.Formatting.None) ?? string.Empty);
    }

    public static string MaterialSlotLabel(byte drawType, byte slotIndex) => (drawType, slotIndex) switch
    {
        (2, 0) => "Main Hand",
        (3, 0) => "Off Hand",
        (1, < 10) => AppearanceSlotInfo.Label((AppearanceEquipmentSlot)(slotIndex + 2)),
        (1, 10) => "Hair",
        (1, 11) => "Face",
        (1, 12) => "Tail / Ear",
        (1, 13) => "Connector 1",
        (1, 14) => "Connector 2",
        (1, 15) => "Body 3",
        (1, 16) => "Facewear",
        (1, 17) => "Unknown bonus slot",
        _ => $"Object {drawType} slot {slotIndex}"
    };

    public static AppearanceEquipmentSlot? MaterialEquipmentSlot(byte drawType, byte slotIndex) => (drawType, slotIndex) switch
    {
        (2, 0) => AppearanceEquipmentSlot.MainHand,
        (3, 0) => AppearanceEquipmentSlot.OffHand,
        (1, < 10) => (AppearanceEquipmentSlot)(slotIndex + 2),
        (1, 16) => AppearanceEquipmentSlot.Facewear,
        _ => null
    };

    public static string FriendlyCustomizationName(string key) => key switch
    {
        "Race" => "Race", "Gender" => "Gender", "BodyType" => "Body type", "Height" => "Height",
        "Tribe" => "Clan", "Face" => "Face", "HairStyle" => "Hairstyle", "HairHighlight" => "Hair highlights",
        "SkinColor" => "Skin color", "EyeColor" => "Eye color", "HairColor" => "Hair color",
        "HairColor2" => "Hair highlight color", "Highlights" => "Highlights", "FacialFeature1" => "Facial feature 1",
        "FacialFeature2" => "Facial feature 2", "FacialFeature3" => "Facial feature 3", "FacialFeature4" => "Facial feature 4",
        "FacialFeature5" => "Facial feature 5", "FacialFeature6" => "Facial feature 6", "FacialFeature7" => "Facial feature 7",
        "LegacyTattoo" => "Legacy mark", "TattooColor" => "Tattoo color", "Eyebrows" => "Eyebrows", "EyeColor2" => "Limbal ring color",
        "EyeShape" => "Eye shape", "SmallIris" => "Small iris", "Nose" => "Nose", "Jaw" => "Jaw", "Mouth" => "Mouth",
        "LipColor" => "Lip color", "BustSize" => "Bust size", "FacePaint" => "Face paint", "FacePaintColor" => "Face paint color",
        _ => key
    };

    private static string FriendlyParameterName(string key)
        => string.Concat(key.Select(c => char.IsUpper(c) ? " " + c : c.ToString())).Trim();

    private static string CustomizeGroup(string key) => key switch
    {
        "HairStyle" or "HairHighlight" or "HairColor" or "HairColor2" or "Highlights" => "Hair",
        "Face" or "Eyebrows" or "EyeShape" or "SmallIris" or "Nose" or "Jaw" or "Mouth" => "Face",
        "EyeColor" or "EyeColor2" => "Eyes",
        "SkinColor" or "BodyType" or "Height" or "BustSize" => "Body and skin",
        "LipColor" or "FacePaint" or "FacePaintColor" or "TattooColor" or "LegacyTattoo" => "Makeup and markings",
        _ => "Character creation"
    };

    private static bool BoolValue(JObject obj, string name)
    {
        if (obj[name] is not JValue v || v.Type == JTokenType.Null) return false;
        try { return v.Value<bool>(); } catch { return bool.TryParse(v.ToString(), out var b) && b; }
    }

    private static uint UIntValue(JObject obj, string name)
        => obj[name] is JValue v && uint.TryParse(v.ToString(), out var ret) ? ret : 0;

    private static ulong ULongValue(JObject obj, string name)
        => obj[name] is JValue v && ulong.TryParse(v.ToString(), out var ret) ? ret : 0;

    private static byte ByteValue(JObject obj, string name)
        => obj[name] is JValue v && byte.TryParse(v.ToString(), out var ret) ? ret : (byte)0;

    private static float FloatValue(JObject? obj, string name)
        => obj != null && obj[name] is JValue v && float.TryParse(v.ToString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var ret) ? ret : 0f;
}
