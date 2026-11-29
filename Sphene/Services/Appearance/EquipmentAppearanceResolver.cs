namespace Sphene.Services.Appearance;

internal static class EquipmentAppearanceResolver
{
    internal sealed record Input(
        IReadOnlyList<InventorySlotCapture> Inventory,
        ParsedGlamourerAppearanceState Glamourer,
        IReadOnlyList<AppearanceModContribution> Mods,
        IReadOnlyList<AppearanceResourceContribution> Resources,
        IReadOnlyList<ObservedModelCapture?> ObservedModels,
        Func<uint, AppearanceValueSource, AppearanceItemReference> ResolveItem,
        Func<byte, AppearanceDye> ResolveDye);

    internal sealed record Issue(
        AppearanceEquipmentSlot Slot,
        string Substage,
        string ExceptionType,
        string SanitizedMessage,
        Exception? Exception = null);

    internal sealed record Result(
        IReadOnlyList<EquipmentSlotAppearance> Slots,
        IReadOnlyList<Issue> Issues)
    {
        public int IncompleteCount => Slots.Count(slot => slot.IsIncomplete);
        public int ResolvedCount => Slots.Count - IncompleteCount;
        public int ItemLookupIssueCount => Issues.Count(issue => string.Equals(issue.Substage, "ItemLookup", StringComparison.Ordinal));
        public int DyeLookupIssueCount => Issues.Count(issue => string.Equals(issue.Substage, "DyeLookup", StringComparison.Ordinal));
    }

    public static Result Resolve(Input input)
    {
        var issues = new List<Issue>();
        var result = new List<EquipmentSlotAppearance>();
        var inventory = BuildInventoryLookup(input.Inventory, issues);
        foreach (var slot in AppearanceSlotInfo.EquipmentOrder)
        {
            try
            {
                result.Add(ResolveSlot(slot, input, inventory, issues));
            }
            catch (Exception ex)
            {
                issues.Add(new Issue(slot, "SlotAssembly", ex.GetType().Name, AppearanceDiagnosticText.Sanitize(ex.Message), ex));
                result.Add(CreateUnavailableSlot(slot, ex));
            }
        }
        return new Result(result, issues);
    }

    private static Dictionary<int, List<InventorySlotCapture>> BuildInventoryLookup(
        IReadOnlyList<InventorySlotCapture> inventory, List<Issue> issues)
    {
        var lookup = new Dictionary<int, List<InventorySlotCapture>>();
        foreach (var capture in inventory)
        {
            if (!lookup.TryGetValue(capture.InventorySlot, out var captures))
            {
                captures = [];
                lookup[capture.InventorySlot] = captures;
            }
            captures.Add(capture);
        }
        foreach (var duplicate in lookup.Where(kvp => kvp.Value.Count > 1))
        {
            issues.Add(new Issue(AppearanceEquipmentSlot.Unknown, "InventoryCapture", "MalformedCapture",
                $"Duplicate inventory capture for slot {duplicate.Key}; first value used"));
        }
        return lookup;
    }

    private static EquipmentSlotAppearance ResolveSlot(
        AppearanceEquipmentSlot slot,
        Input input,
        IReadOnlyDictionary<int, List<InventorySlotCapture>> inventoryLookup,
        List<Issue> issues)
    {
        var issueStart = issues.Count;
        var invIndex = AppearanceSlotInfo.InventoryIndex(slot);
        InventorySlotCapture? inv = null;
        if (invIndex.HasValue && inventoryLookup.TryGetValue(invIndex.Value, out var captures) && captures.Count != 0)
            inv = captures[0];
        input.Glamourer.Equipment.TryGetValue(slot, out var gl);

        var equipped = inv != null && inv.ItemId != 0
            ? ResolveItemValue(slot, inv.ItemId, AppearanceValueSource.Inventory, input, issues)
            : null;
        var nativeGlamour = inv != null && inv.GlamourId != 0
            ? ResolveItemValue(slot, inv.GlamourId, AppearanceValueSource.NativeGlamour, input, issues)
            : null;
        var glItem = gl != null && gl.ItemId > 0 && gl.Apply
            ? ResolveItemValue(slot, gl.ItemId, AppearanceValueSource.Glamourer, input, issues)
            : null;
        var effective = glItem ?? nativeGlamour ?? equipped;
        var observed = ObservedFor(slot, input.ObservedModels);
        var slotMods = input.Mods.Where(m => m.Slots.Contains(slot)).ToArray();
        var slotResources = input.Resources.Where(r => r.Slots.Contains(slot)).ToArray();
        var slotMaterials = input.Glamourer.Materials.Where(m => m.EquipmentSlot == slot).ToArray();
        var visible = slot switch
        {
            AppearanceEquipmentSlot.Head when input.Glamourer.Visibility.TryGetValue("Hat", out var hat) => hat.Value,
            AppearanceEquipmentSlot.MainHand or AppearanceEquipmentSlot.OffHand when input.Glamourer.Visibility.TryGetValue("Weapon", out var weapon) => weapon.Value,
            _ => observed is { ModelId: not 0 } ? observed.IsVisible : null as bool?
        };
        var empty = effective?.IsEmpty ?? inv?.IsEmpty ?? true;
        var nativePrimary = invIndex.HasValue
            ? ResolveDyeValue(slot, inv?.Stain1 ?? 0, input, issues)
            : AppearanceDye.Unavailable;
        var nativeSecondary = invIndex.HasValue
            ? ResolveDyeValue(slot, inv?.Stain2 ?? 0, input, issues)
            : AppearanceDye.Unsupported;
        var effectivePrimary = gl != null && gl.ApplyStain
            ? ResolveDyeValue(slot, gl.Stain1, input, issues)
            : nativePrimary;
        var effectiveSecondary = gl != null && gl.ApplyStain
            ? ResolveDyeValue(slot, gl.Stain2, input, issues)
            : nativeSecondary;
        var provenance = glItem != null
            ? new AppearanceProvenance(AppearanceValueSource.Glamourer, AppearanceConfidence.Confirmed, "Glamourer structured state; observed model identity retained separately")
            : nativeGlamour != null
                ? new AppearanceProvenance(AppearanceValueSource.NativeGlamour, AppearanceConfidence.Confirmed, "Inventory glamour item")
                : new AppearanceProvenance(AppearanceValueSource.Inventory, AppearanceConfidence.Confirmed, "Equipped inventory item");
        return new EquipmentSlotAppearance(slot, equipped, nativeGlamour, glItem, effective,
            observed?.ModelId is > 0 ? observed.ModelId : null,
            observed?.ModelId is > 0 ? observed.Variant : null,
            nativePrimary, nativeSecondary, effectivePrimary, effectiveSecondary,
            gl?.Apply ?? false, gl?.ApplyStain ?? false, visible, empty, false,
            provenance, slotMaterials, slotMods, slotResources,
            issues.Count == issueStart ? null : string.Join("; ", issues.Skip(issueStart).Select(issue => issue.Substage + ": " + issue.SanitizedMessage).Distinct(StringComparer.Ordinal)),
            HasInventoryEvidence: inv != null);
    }

    private static AppearanceItemReference ResolveItemValue(
        AppearanceEquipmentSlot slot,
        ulong itemId,
        AppearanceValueSource source,
        Input input,
        List<Issue> issues)
    {
        var identity = AppearanceItemIdentityClassifier.Classify(slot, itemId);
        if (!identity.RequiresGameDataLookup)
        {
            if (!identity.IsRecognized)
                issues.Add(new Issue(slot, "ItemLookup", "UnknownItemIdentifier", $"Unrecognized synthetic or custom item identifier {itemId}"));
            return new AppearanceItemReference(itemId, identity.DisplayName, 0, source,
                IdentityKind: identity.Kind, IdentityEvidence: identity.ModelType,
                SyntheticModelId: identity.ModelId, SyntheticVariant: identity.Variant);
        }
        if (itemId > uint.MaxValue)
        {
            issues.Add(new Issue(slot, "ItemLookup", "UnsupportedItemIdentifier", $"Unsupported item identifier {itemId}"));
            return new AppearanceItemReference(itemId, null, 0, source);
        }
        try
        {
            var reference = input.ResolveItem((uint)itemId, source);
            if (itemId != 0 && string.IsNullOrWhiteSpace(reference.Name))
                issues.Add(new Issue(slot, "ItemLookup", "MissingGameDataRow", $"No item name or icon row available for item {itemId}"));
            return reference;
        }
        catch (Exception ex)
        {
            issues.Add(new Issue(slot, "ItemLookup", ex.GetType().Name, AppearanceDiagnosticText.Sanitize(ex.Message), ex));
            return new AppearanceItemReference(itemId, null, 0, source);
        }
    }

    private static AppearanceDye ResolveDyeValue(
        AppearanceEquipmentSlot slot,
        byte stainId,
        Input input,
        List<Issue> issues)
    {
        if (stainId == 0) return AppearanceDye.None;
        try
        {
            var dye = input.ResolveDye(stainId);
            if (!dye.IsAvailable)
                issues.Add(new Issue(slot, "DyeLookup", "MissingGameDataRow", $"No stain row available for stain {stainId}"));
            return dye;
        }
        catch (Exception ex)
        {
            issues.Add(new Issue(slot, "DyeLookup", ex.GetType().Name, AppearanceDiagnosticText.Sanitize(ex.Message), ex));
            return new AppearanceDye(stainId, null, 0, true, false);
        }
    }

    private static ObservedModelCapture? ObservedFor(AppearanceEquipmentSlot slot, IReadOnlyList<ObservedModelCapture?> models)
    {
        var index = slot switch
        {
            AppearanceEquipmentSlot.Head => 0,
            AppearanceEquipmentSlot.Body => 1,
            AppearanceEquipmentSlot.Hands => 2,
            AppearanceEquipmentSlot.Legs => 3,
            AppearanceEquipmentSlot.Feet => 4,
            AppearanceEquipmentSlot.Earrings => 5,
            AppearanceEquipmentSlot.Necklace => 6,
            AppearanceEquipmentSlot.Bracelets => 7,
            AppearanceEquipmentSlot.RightRing => 8,
            AppearanceEquipmentSlot.LeftRing => 9,
            AppearanceEquipmentSlot.MainHand => 10,
            AppearanceEquipmentSlot.OffHand => 11,
            _ => -1
        };
        return index >= 0 && index < models.Count ? models[index] : null;
    }

    private static EquipmentSlotAppearance CreateUnavailableSlot(AppearanceEquipmentSlot slot, Exception ex)
    {
        var provenance = new AppearanceProvenance(AppearanceValueSource.Unavailable, AppearanceConfidence.Unresolved,
            "Slot resolution failed; no displayed value inferred");
        return new EquipmentSlotAppearance(slot, null, null, null, null, null, null,
            AppearanceDye.Unavailable, AppearanceDye.Unavailable, AppearanceDye.Unavailable, AppearanceDye.Unavailable,
            false, false, null, false, false, provenance, [], [], [],
            ex.GetType().Name + ": " + AppearanceDiagnosticText.Sanitize(ex.Message));
    }
}
