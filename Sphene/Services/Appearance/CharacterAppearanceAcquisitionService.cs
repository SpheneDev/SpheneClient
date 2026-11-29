using Dalamud.Game.Inventory;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Objects.SubKinds;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Sphene.Interop.Ipc;
using Microsoft.Extensions.Logging;
using Penumbra.Api;
using static FFXIVClientStructs.FFXIV.Client.Game.Character.DrawDataContainer;

namespace Sphene.Services.Appearance;

internal sealed class CharacterAppearanceAcquisitionService
{
    private readonly ILogger<CharacterAppearanceAcquisitionService> _logger;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly IGameInventory _gameInventory;
    private readonly IDataManager _gameData;
    private readonly IpcManager _ipcManager;
    private readonly Dictionary<uint, (string? Name, uint Icon)> _itemCache = new();
    private readonly Dictionary<byte, (string? Name, uint Color)> _stainCache = new();
    private string? _lastEquipmentWarningSignature;
    private DateTime _lastEquipmentWarningUtc = DateTime.MinValue;

    public CharacterAppearanceAcquisitionService(ILogger<CharacterAppearanceAcquisitionService> logger,
        DalamudUtilService dalamudUtil, IGameInventory gameInventory, IDataManager gameData, IpcManager ipcManager)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _gameInventory = gameInventory;
        _gameData = gameData;
        _ipcManager = ipcManager;
    }

    public bool PenumbraAvailable => _ipcManager.Penumbra.APIAvailable;
    public bool GlamourerAvailable => _ipcManager.Glamourer.APIAvailable;

    public async Task<CharacterAppearanceSnapshot?> CaptureAsync(long generation, CancellationToken token, CharacterInspectorRefreshOrigin origin)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var actor = await CaptureActorAsync().ConfigureAwait(false);
        if (actor == null) return null;

        var dependencies = new Dictionary<string, AppearanceDependencyStatus>(StringComparer.Ordinal)
        {
            ["Penumbra"] = new("Penumbra", PenumbraAvailable ? AppearanceDependencyState.Available : AppearanceDependencyState.Unavailable, PenumbraAvailable ? "IPC available" : "IPC unavailable"),
            ["Glamourer"] = new("Glamourer", GlamourerAvailable ? AppearanceDependencyState.Available : AppearanceDependencyState.Unavailable, GlamourerAvailable ? "IPC available" : "IPC unavailable"),
            ["Inventory"] = new("Inventory", AppearanceDependencyState.Available, "Dalamud inventory service"),
            ["CustomizePlus"] = new("CustomizePlus", _ipcManager.CustomizePlus.APIAvailable ? AppearanceDependencyState.Available : AppearanceDependencyState.Unavailable, _ipcManager.CustomizePlus.APIAvailable ? "IPC available" : "IPC unavailable"),
            ["SimpleHeels"] = new("SimpleHeels", _ipcManager.Heels.APIAvailable ? AppearanceDependencyState.Available : AppearanceDependencyState.Unavailable, _ipcManager.Heels.APIAvailable ? "IPC available" : "IPC unavailable")
        };

        var inventory = await CaptureStage("InventoryCapture", CaptureInventoryAsync, errors, []).ConfigureAwait(false);
        var glamourerResult = await CaptureStage("GlamourerState", () => _ipcManager.Glamourer.GetStructuredStateAsync(actor.ObjectIndex), errors, (false, null)).ConfigureAwait(false);
        ParsedGlamourerAppearanceState glamourer;
        try { glamourer = GlamourerAppearanceStateParser.Parse(glamourerResult.State); }
        catch (Exception ex) { errors["GlamourerParsing"] = ex.GetType().Name + ": " + ex.Message; _logger.LogDebug(ex, "Character Inspector Glamourer parsing failed"); glamourer = GlamourerAppearanceStateParser.Parse(null); }
        if (!glamourerResult.Success && GlamourerAvailable)
            dependencies["Glamourer"] = new("Glamourer", AppearanceDependencyState.Locked, "Structured state unavailable, locked, or invalid for the actor");

        Guid? collectionId = null;
        string? collectionName = null;
        ResourceTreeDto? tree = null;
        Dictionary<string, (bool Enabled, int Priority, Dictionary<string, List<string>> Options, bool Inherited, bool Temporary)> settings = [];
        Dictionary<string, string> modNames = [];
        if (PenumbraAvailable)
        {
            var collection = await CaptureStage("PenumbraCollection", () => _ipcManager.Penumbra.GetCollectionForObjectAsync(actor.ObjectIndex), errors, (false, false, Guid.Empty, string.Empty)).ConfigureAwait(false);
            if (collection.Item1)
            {
                collectionId = collection.Item3;
                collectionName = collection.Item4;
                tree = await CaptureStage("PenumbraResources", () => _ipcManager.Penumbra.GetResourceTreeAsync(actor.ObjectIndex), errors, null as ResourceTreeDto).ConfigureAwait(false);
                settings = await CaptureStage("PenumbraSettings", () => _ipcManager.Penumbra.GetAllModSettingsAsync(collection.Item3), errors, new Dictionary<string, (bool Enabled, int Priority, Dictionary<string, List<string>> Options, bool Inherited, bool Temporary)>(StringComparer.Ordinal)).ConfigureAwait(false);
                modNames = await CaptureStage("PenumbraSettings", () => _ipcManager.Penumbra.GetModListAsync(), errors, new Dictionary<string, string>(StringComparer.Ordinal)).ConfigureAwait(false);
            }
            else if (!errors.ContainsKey("PenumbraCollection")) errors["PenumbraCollection"] = "No valid effective collection returned for the actor";
        }

        token.ThrowIfCancellationRequested();
        var modSettings = new Dictionary<string, AppearanceModSettings>(StringComparer.Ordinal);
        foreach (var kvp in settings)
        {
            modNames.TryGetValue(kvp.Key, out var displayName);
            modSettings[kvp.Key] = new AppearanceModSettings(kvp.Key, string.IsNullOrWhiteSpace(displayName) ? kvp.Key : displayName,
                kvp.Value.Enabled, kvp.Value.Priority, kvp.Value.Options.ToDictionary(x => x.Key, x => (IReadOnlyList<string>)x.Value.ToArray(), StringComparer.Ordinal), kvp.Value.Inherited, kvp.Value.Temporary);
        }

        AppearanceObservedResource[] observed = [];
        var coverageComplete = true;
        try { observed = FlattenResourceTree(tree).GroupBy(r => string.Join("\n", r.GamePaths) + "\n" + r.ActualPath, StringComparer.Ordinal).Select(g => g.First()).ToArray(); }
        catch (Exception ex) { errors["PenumbraResources"] = ex.GetType().Name + ": " + ex.Message; coverageComplete = false; _logger.LogDebug(ex, "Character Inspector resource traversal failed"); }

        (IReadOnlyList<AppearanceResourceContribution> Resources, IReadOnlyList<AppearanceModContribution> Mods, IReadOnlyList<AppearanceResourceContribution> Shared) attribution = ([], [], []);
        try { attribution = AppearanceAttributionEngine.Attribute(new AppearanceAttributionInput(_ipcManager.Penumbra.ModDirectory, modSettings, observed)); }
        catch (Exception ex) { errors["ResourceAttribution"] = ex.GetType().Name + ": " + ex.Message; _logger.LogDebug(ex, "Character Inspector attribution failed"); }

        var equipmentResolution = EquipmentAppearanceResolver.Resolve(new EquipmentAppearanceResolver.Input(
            inventory, glamourer, attribution.Mods, attribution.Resources.Concat(attribution.Shared).ToArray(), actor.Models, Item, Dye));
        var equipment = equipmentResolution.Slots;
        if (equipmentResolution.Issues.Count != 0)
        {
            errors["GameDataResolution"] = $"{equipmentResolution.IncompleteCount} incomplete slot(s), {equipmentResolution.Issues.Count} resolution issue(s)";
            LogEquipmentIssues(equipmentResolution, generation, origin);
        }

        string? customize = null;
        if (_ipcManager.CustomizePlus.APIAvailable)
        {
            customize = await CaptureStage("CustomizePlus", async () => string.IsNullOrEmpty(await _ipcManager.CustomizePlus.GetScaleAsync(actor.Address).ConfigureAwait(false)) ? null : "active", errors, null as string).ConfigureAwait(false);
        }
        string? heels = null;
        if (_ipcManager.Heels.APIAvailable)
        {
            heels = await CaptureStage("SimpleHeels", async () => string.IsNullOrWhiteSpace(await _ipcManager.Heels.GetOffsetAsync().ConfigureAwait(false)) ? null : "active", errors, null as string).ConfigureAwait(false);
        }

        var allAssignedMaterials = equipment.SelectMany(e => e.MaterialOverrides).Select(m => m.Key).ToHashSet();
        var unassigned = glamourer.Materials.Where(m => !allAssignedMaterials.Contains(m.Key)).ToArray();
        var partial = errors.Count != 0 || glamourerResult.State == null || tree == null;
        var state = errors.Count == 0 ? partial ? "Partial" : "Current" : "Partial - " + string.Join(", ", errors.Keys.OrderBy(x => x, StringComparer.Ordinal));
        var allAttributedResources = attribution.Resources.Concat(attribution.Shared).ToArray();
        var equipmentAssociatedCount = allAttributedResources.Count(r => r.Slots.Count != 0);
        var appearanceAssociatedCount = allAttributedResources.Count(r => r.SubjectsOrEmpty.Any(subject => subject.Kind != AppearanceSubjectKind.Equipment));
        var sharedCount = allAttributedResources.Count(r => r.Relationship == AppearanceResourceRelationship.Shared);
        var unassignedCount = allAttributedResources.Count(r => r.Relationship == AppearanceResourceRelationship.Unassigned);
        var unresolvedOriginCount = allAttributedResources.Count(r => string.IsNullOrEmpty(r.ModDirectory));
        var firstIssue = equipmentResolution.Issues.FirstOrDefault();
        var diagnosticLines = new List<string>
        {
            "ActorCapture=Captured",
            $"InventoryCapture={(errors.ContainsKey("InventoryCapture") ? "Failed" : "Captured")}; Slots={inventory.Length}",
            $"GlamourerState={(glamourerResult.Success ? "Captured" : "Unavailable")}; Parsing={(errors.ContainsKey("GlamourerParsing") ? "Failed" : "Completed")}",
            $"Penumbra={(PenumbraAvailable ? "IPC available" : "IPC unavailable")}; Collection={(collectionId.HasValue ? "Resolved" : "Unavailable")}; Resources={(tree != null ? "Captured" : "Unavailable")}",
            $"ItemLookup={(equipmentResolution.ItemLookupIssueCount == 0 ? "Completed" : $"Incomplete ({equipmentResolution.ItemLookupIssueCount})")}",
            $"DyeLookup={(equipmentResolution.DyeLookupIssueCount == 0 ? "Completed" : $"Incomplete ({equipmentResolution.DyeLookupIssueCount})")}",
            $"EquipmentSlots={equipmentResolution.ResolvedCount}/{equipment.Count} resolved; Incomplete={equipmentResolution.IncompleteCount}",
            $"ResourceAttribution={(errors.ContainsKey("ResourceAttribution") ? "Failed" : "Completed")}; Resources={observed.Length}; CoverageComplete={coverageComplete}",
            $"AttributionCounts=Observed:{observed.Length}/Equipment:{equipmentAssociatedCount}/Appearance:{appearanceAssociatedCount}/Shared:{sharedCount}/Unassigned:{unassignedCount}/Mods:{attribution.Mods.Count}/UnresolvedOrigins:{unresolvedOriginCount}",
            $"CaptureCounts=Equipment:{equipment.Count}/Customization:{glamourer.Customization.Count}/MaterialOverrides:{glamourer.Materials.Count}/Errors:{errors.Count}",
            "SnapshotPublication=Ready",
            $"LastUnexpectedError={(firstIssue == null ? "None" : firstIssue.Substage + "/" + firstIssue.Slot + "/" + firstIssue.ExceptionType + ": " + firstIssue.SanitizedMessage)}"
        };
        return new CharacterAppearanceSnapshot(CharacterAppearanceSnapshot.CurrentSchemaVersion, generation, DateTime.UtcNow,
            actor.Name, actor.HomeWorldId, actor.ObjectIndex, actor.Address, false, partial, state, dependencies,
            collectionId, collectionName, equipment, glamourer.Customization, unassigned, attribution.Mods, attribution.Shared,
            customize, heels, errors, coverageComplete, observed.Length, diagnosticLines,
            attribution.Resources.Concat(attribution.Shared).ToArray());
    }

    private void LogEquipmentIssues(EquipmentAppearanceResolver.Result resolution, long generation, CharacterInspectorRefreshOrigin origin)
    {
        var first = resolution.Issues.FirstOrDefault(issue => issue.Exception != null) ?? resolution.Issues[0];
        var signature = first.Slot + "/" + first.Substage + "/" + first.ExceptionType + "/" + first.SanitizedMessage;
        var now = DateTime.UtcNow;
        if (string.Equals(_lastEquipmentWarningSignature, signature, StringComparison.Ordinal)
            && (now - _lastEquipmentWarningUtc).TotalSeconds < 30)
            return;
        _lastEquipmentWarningSignature = signature;
        _lastEquipmentWarningUtc = now;
        var diagnostic = AppearanceDiagnosticText.FormatEquipmentIssue("GameDataResolution", first.Substage, first.Slot, first.ExceptionType, first.SanitizedMessage, origin.ToString(), generation)
            + $" | ResolvedSlots={resolution.ResolvedCount} | IncompleteSlots={resolution.IncompleteCount} | TotalIssues={resolution.Issues.Count}";
        _logger.LogWarning(first.Exception, "{Diagnostic}", diagnostic);
    }

    private async Task<T> CaptureStage<T>(string stage, Func<Task<T>> capture, Dictionary<string, string> errors, T fallback)
    {
        try { return await capture().ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            errors[stage] = ex.GetType().Name + ": " + ex.Message;
            _logger.LogDebug(ex, "Character Inspector acquisition stage {Stage} failed", stage);
            return fallback;
        }
    }

    private async Task<ActorCapture?> CaptureActorAsync()
    {
        try
        {
            return await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                var p = _dalamudUtil.GetPlayerCharacter();
                return p == null || !p.IsValid() ? null : CaptureActorUnsafe(p);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Character Inspector actor capture failed"); return null; }
    }

    private static unsafe ActorCapture CaptureActorUnsafe(IPlayerCharacter player)
    {
        var models = new ObservedModelCapture?[12];
        for (var i = 0; i < models.Length; i++) models[i] = new ObservedModelCapture(0, 0, 0, 0, false);
        var isHuman = false;
        var character = (Character*)player.Address;
        var draw = (CharacterBase*)((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)player.Address)->DrawObject;
        if (draw != null && draw->GetModelType() == CharacterBase.ModelType.Human)
        {
            isHuman = true;
            var human = (Human*)draw;
            var armorBytes = new ReadOnlySpan<byte>(&human->Head, 40);
            for (var i = 0; i < 10; i++)
            {
                var offset = i * 4;
                var modelId = (ushort)(armorBytes[offset] | (armorBytes[offset + 1] << 8));
                models[i] = new(modelId, armorBytes[offset + 2], 0, 0, true);
            }
            ref var mh = ref character->DrawData.Weapon(WeaponSlot.MainHand);
            ref var oh = ref character->DrawData.Weapon(WeaponSlot.OffHand);
            var mw = (Weapon*)mh.DrawData.DrawObject;
            var ow = (Weapon*)oh.DrawData.DrawObject;
            if ((nint)mw != 0) models[10] = new(mw->ModelSetId, (byte)mw->Variant, mw->Stain0, mw->Stain1, true);
            if ((nint)ow != 0) models[11] = new(ow->ModelSetId, (byte)ow->Variant, ow->Stain0, ow->Stain1, true);
        }
        return new(player.Name.TextValue, player.HomeWorld.RowId, player.ObjectIndex, player.Address, models, isHuman);
    }

    private async Task<InventorySlotCapture[]> CaptureInventoryAsync()
        => await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            var items = _gameInventory.GetInventoryItems(GameInventoryType.EquippedItems);
            var result = new InventorySlotCapture[items.Length];
            for (var i = 0; i < items.Length; i++)
            {
                var item = items[i];
                var stains = item.Stains.ToArray();
                result[i] = new InventorySlotCapture((int)item.InventorySlot, item.BaseItemId, item.GlamourId, stains.Length > 0 ? stains[0] : (byte)0, stains.Length > 1 ? stains[1] : (byte)0, item.IsEmpty);
            }
            return result;
        }).ConfigureAwait(false);

    private AppearanceItemReference Item(uint itemId, AppearanceValueSource source)
    {
        if (!_itemCache.TryGetValue(itemId, out var data))
        {
            string? name = null; uint icon = 0; var rowFound = false;
            try { if (_gameData.GetExcelSheet<Lumina.Excel.Sheets.Item>()?.TryGetRow(itemId, out var row) == true) { rowFound = true; name = row.Name.ToString(); icon = row.Icon; } }
            catch (Exception ex) { _logger.LogDebug(ex, "Failed to resolve item {ItemId}", itemId); }
            data = (name, icon); if (rowFound && _itemCache.Count < 2048) _itemCache[itemId] = data;
        }
        return new AppearanceItemReference(itemId, data.Name, data.Icon, source);
    }

    private AppearanceDye Dye(byte stainId)
    {
        if (stainId == 0) return AppearanceDye.None;
        if (!_stainCache.TryGetValue(stainId, out var data))
        {
            string? name = null; uint color = 0; var rowFound = false;
            try { if (_gameData.GetExcelSheet<Lumina.Excel.Sheets.Stain>()?.TryGetRow(stainId, out var row) == true) { rowFound = true; name = row.Name.ToString(); color = row.Color; } }
            catch (Exception ex) { _logger.LogDebug(ex, "Failed to resolve stain {StainId}", stainId); }
            data = (name, color); if (rowFound && _stainCache.Count < 256) _stainCache[stainId] = data;
        }
        return new AppearanceDye(stainId, data.Name, data.Color, true, data.Name != null);
    }

    private static IEnumerable<AppearanceObservedResource> FlattenResourceTree(ResourceTreeDto? tree)
    {
        if (tree?.Nodes == null) yield break;
        foreach (var node in tree.Nodes) foreach (var item in FlattenNode(node, [])) yield return item;
    }

    private static IEnumerable<AppearanceObservedResource> FlattenNode(ResourceNodeDto node, IReadOnlyList<string> parents)
    {
        var paths = string.IsNullOrWhiteSpace(node.GamePath) ? [] : new[] { node.GamePath! };
        yield return new AppearanceObservedResource(paths, node.ActualPath ?? string.Empty, node.Type.ToString(), node.Name, parents);
        var nextParents = parents.Concat(string.IsNullOrWhiteSpace(node.Name) ? [] : [node.Name!]).ToArray();
        if (node.Children == null) yield break;
        foreach (var child in node.Children) foreach (var item in FlattenNode(child, nextParents)) yield return item;
    }
}
