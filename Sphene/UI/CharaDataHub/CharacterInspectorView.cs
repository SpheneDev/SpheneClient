using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Sphene.Services.Appearance;
using Sphene.Services.WorkbenchCapture;
using Sphene.UI.Components;
using Sphene.UI.Design;
#if SPHENE_UI_WORKBENCH
using Sphene.UI.Workbench.Scenes;
#endif
using System.Numerics;

namespace Sphene.UI.CharaDataHub;

/// <summary>
/// Production Character Inspector renderer. Acquisition, activation and host
/// navigation stay outside this type so the same renderer can execute in the
/// plugin and in the development Workbench with deterministic fixtures.
/// </summary>
internal sealed class CharacterInspectorView
{
    private readonly ICharacterInspectorViewHost _host;

    internal CharacterInspectorView(ICharacterInspectorViewHost host)
    {
        _host = host;
    }

    private enum InspectorView { Equipment, Appearance, Mods }
    private enum InspectorSlotFilter { All, Modified, Uncertain }
    private enum InspectorModListFilter { All, Observed, Candidates }
    private enum ContextModOrigin { None, Equipment, Appearance }

    private InspectorView _inspectorView;
    private InspectorSlotFilter _inspectorFilter;
    private string _inspectorScrollDiagnostics = "ScrollDiagnostics=not yet captured";
    private float _lastInspectorScrollY;
    private AppearanceEquipmentSlot _inspectorSelectedSlot = AppearanceEquipmentSlot.Body;
    private string? _inspectorSelectedSubjectKey;
    private bool _inspectorSelectionInitialized;
    private string? _inspectorSelectedMod;
    private string _inspectorModFilter = string.Empty;
    private InspectorModListFilter _inspectorModListFilter;
    private AppearanceModDetailTab _modsDetailTab = AppearanceModDetailTab.Overview;
    private string? _inspectorContextModKey;
    private ContextModOrigin _inspectorContextModOrigin;
    private AppearanceModDetailTab _inspectorContextModTab = AppearanceModDetailTab.Overview;
    private AppearanceResourceCategory? _inspectorContextResourceFocus;
    private readonly HashSet<string> _inspectorExpandedMods = new(StringComparer.Ordinal);
    private bool _equipmentNarrowDetail;
    private bool _appearanceSubjectDetailOpen;
    private float _pendingInspectorScrollRestore = -1f;
    private float _inspectorReturnScrollY = -1f;
    private int _pendingInspectorScrollFrames;
    internal AppearanceEquipmentSlot SelectedSlotForDiagnostics => _inspectorSelectedSlot;
    internal int ExpandedModCountForDiagnostics => _inspectorExpandedMods.Count;
    internal string ScrollDiagnosticsForDiagnostics => _inspectorScrollDiagnostics;

    internal CharacterInspectorCaptureViewState CaptureViewState()
        => new(
            _inspectorView.ToString(),
            _inspectorFilter.ToString(),
            _inspectorSelectedSlot.ToString(),
            _inspectorSelectedSubjectKey,
            _inspectorSelectedMod,
            _modsDetailTab.ToString(),
            _inspectorModFilter,
            _inspectorModListFilter.ToString(),
            _inspectorContextModKey,
            _inspectorContextModOrigin.ToString(),
            _inspectorContextModTab.ToString(),
            _inspectorContextResourceFocus?.ToString(),
            _inspectorExpandedMods.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            _equipmentNarrowDetail,
            _appearanceSubjectDetailOpen,
            _lastInspectorScrollY);

    internal void RestoreViewState(CharacterInspectorCaptureViewState state)
    {
        _inspectorView = ParseEnum(state.ActiveTab, InspectorView.Equipment);
        _inspectorFilter = ParseEnum(state.SlotFilter, InspectorSlotFilter.All);
        _inspectorSelectedSlot = ParseEnum(state.SelectedSlot, AppearanceEquipmentSlot.Body);
        _inspectorSelectedSubjectKey = state.SelectedAppearanceSubject;
        _inspectorSelectedMod = state.SelectedMod;
        _modsDetailTab = ParseEnum(state.ModsDetailTab, AppearanceModDetailTab.Overview);
        _inspectorModFilter = state.ModSearchText ?? string.Empty;
        _inspectorModListFilter = ParseEnum(state.ModListFilter, InspectorModListFilter.All);
        _inspectorContextModKey = state.ContextualModKey;
        _inspectorContextModOrigin = ParseEnum(state.ContextualModOrigin, ContextModOrigin.None);
        _inspectorContextModTab = ParseEnum(state.ContextualModDetailTab, AppearanceModDetailTab.Overview);
        _inspectorContextResourceFocus = Enum.TryParse<AppearanceResourceCategory>(state.ContextualResourceFocus, out var category) ? category : null;
        _inspectorExpandedMods.Clear();
        foreach (var mod in state.ExpandedMods) _inspectorExpandedMods.Add(mod);
        _equipmentNarrowDetail = state.EquipmentNarrowDetail;
        _appearanceSubjectDetailOpen = state.AppearanceSubjectDetailOpen;
        _inspectorSelectionInitialized = true;
        if (state.ScrollY > 0f)
        {
            _pendingInspectorScrollRestore = state.ScrollY;
            _pendingInspectorScrollFrames = 3;
        }
    }

    private static T ParseEnum<T>(string? value, T fallback) where T : struct
        => Enum.TryParse<T>(value, out var parsed) ? parsed : fallback;

    internal void Draw()
    {
        InitializeInspectorSelection();
        var snapshot = _host.Snapshot;
        DrawInspectorHeader(snapshot);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        var index = (int)_inspectorView;
        if (SpheneUI.Controls.Segmented("inspectorViews", ref index, ["Equipment", "Appearance", "Mods"]))
            _inspectorView = (InspectorView)index;
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("inspector-view-tabs", "clickable");
#endif
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        if (snapshot == null)
        {
            SpheneUI.Layout.Callout(_host.IsRefreshing
                ? "Inspecting the local character..."
                : "No character appearance snapshot is available. Log in and press Refresh.",
                FontAwesomeIcon.InfoCircle, ImGuiColors.DalamudGrey);
            return;
        }

        if (snapshot.IsStale)
            SpheneUI.Layout.Callout(snapshot.RefreshState, FontAwesomeIcon.ExclamationTriangle, ImGuiColors.DalamudYellow, "Stale snapshot");
        else if (snapshot.IsPartial)
            SpheneUI.Layout.Callout("Some appearance sources were unavailable. Unknown values are shown explicitly rather than treated as absent.",
                FontAwesomeIcon.InfoCircle, ImGuiColors.DalamudYellow, "Partial snapshot");

        var viewportHeight = ImGui.GetContentRegionAvail().Y;
        if (viewportHeight < 80f * SpheneUI.Scale)
        {
            DrawInspectorViewContent(snapshot);
            return;
        }

        using (var scrollChild = ImRaii.Child("inspectorContentScroll", new Vector2(0f, viewportHeight), false))
        {
            if (!scrollChild) return;
#if SPHENE_UI_WORKBENCH
            var scrollViewportMin = ImGui.GetWindowPos();
            WorkbenchLayoutProbeSink.Probe("inspector-scroll-viewport", scrollViewportMin, scrollViewportMin + ImGui.GetWindowSize(), "scroll-viewport");
#endif
            var contentStartY = ImGui.GetCursorPosY();
            var wheelBefore = ImGui.GetIO().MouseWheel;
            var scrollBefore = ImGui.GetScrollY();
            if (_pendingInspectorScrollRestore >= 0f && _pendingInspectorScrollFrames > 0)
            {
                ImGui.SetScrollY(_pendingInspectorScrollRestore);
                _pendingInspectorScrollFrames--;
                if (_pendingInspectorScrollFrames == 0) _pendingInspectorScrollRestore = -1f;
            }
            DrawInspectorViewContent(snapshot);
            var contentEndY = ImGui.GetCursorPosY();
            var scrollY = ImGui.GetScrollY();
            _lastInspectorScrollY = scrollY;
            var scrollMaxY = ImGui.GetScrollMaxY();
            var wheelAfter = ImGui.GetIO().MouseWheel;
            _inspectorScrollDiagnostics =
                $"ScrollOwner=inspectorContentScroll; ViewportHeight={viewportHeight:0.#}; ContentHeight={contentEndY - contentStartY:0.#}; " +
                $"ScrollY={scrollY:0.#}; ScrollMaxY={scrollMaxY:0.#}; Wheel={wheelBefore:0.##}->{wheelAfter:0.##}; " +
                $"Hovered={ImGui.IsWindowHovered()}; Flags=DefaultChildScrollbar; ScrollDelta={scrollY - scrollBefore:0.#}";
        }
    }

    private void DrawInspectorViewContent(CharacterAppearanceSnapshot snapshot)
    {
        switch (_inspectorView)
        {
            case InspectorView.Equipment: DrawInspectorEquipment(snapshot); break;
            case InspectorView.Appearance: DrawInspectorAppearance(snapshot); break;
            case InspectorView.Mods: DrawInspectorMods(snapshot); break;
        }
    }

    private void InitializeInspectorSelection()
    {
        if (_inspectorSelectionInitialized) return;
        _inspectorSelectionInitialized = true;
        if (_host.Config.AppearanceInspectorRememberSelectedSlot
            && Enum.TryParse<AppearanceEquipmentSlot>(_host.Config.AppearanceInspectorSelectedSlot, out var slot)
            && slot != AppearanceEquipmentSlot.Unknown)
            _inspectorSelectedSlot = slot;
    }

    private void SelectInspectorSlot(AppearanceEquipmentSlot slot)
    {
        _inspectorSelectedSlot = slot;
        if (!_host.Config.AppearanceInspectorRememberSelectedSlot) return;
        _host.Config.AppearanceInspectorSelectedSlot = slot.ToString();
        _host.SaveConfig();
    }

    private AppearancePresentationOptions InspectorPresentationOptions()
        => new(_host.Config.AppearanceInspectorShowCandidateMods,
            _host.Config.AppearanceInspectorShowSharedMods,
            _host.Config.AppearanceInspectorShowConfiguredOptions);

    private void DrawInspectorHeader(CharacterAppearanceSnapshot? snapshot)
    {
        SpheneUI.Layout.HeadedSurface("Character Inspector", () =>
        {
            var scale = SpheneUI.Scale;
            var width = SpheneUI.Controls.BoundedAvailX();
            var rowY = ImGui.GetCursorPosY();
            var rowX = ImGui.GetCursorPosX();
            var character = snapshot?.CharacterName ?? "No character snapshot";
            var freshness = snapshot == null
                ? "Read-only inspection of the local character appearance"
                : $"Collection: {snapshot.PenumbraCollectionName ?? "Unavailable"} · Updated {snapshot.CreatedUtc.ToLocalTime():HH:mm:ss}";
            SpheneUI.Text.Plain(character);
            ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
            SpheneUI.Text.Muted(freshness);

            var autoTextWidth = ImGui.CalcTextSize("Auto refresh").X + 30f * scale;
            var refreshWidth = SpheneUI.Controls.SmallButtonWidth("Refresh");
            var iconWidth = ImGui.GetFrameHeight();
            var controlWidth = autoTextWidth + refreshWidth + iconWidth * 2f + SpheneUI.Spacing.X8.Scaled * 3f;
            var wide = width > 560f * scale;
            if (!wide) ImGui.NewLine();
            else
            {
                ImGui.SetCursorPosY(rowY);
                ImGui.SetCursorPosX(rowX + width - controlWidth);
            }

            var auto = _host.AutoRefresh;
            if (SpheneUI.Controls.Checkbox("Auto refresh##inspector", ref auto))
                _host.AutoRefresh = auto;
            ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
            if (SpheneUI.Controls.SmallButton("Refresh##inspector")) _host.Refresh();
            ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
            if (SpheneUI.Controls.IconButton("##inspectorSettings", FontAwesomeIcon.Cog))
                _host.OpenAppearanceSettings();
            SpheneUI.AttachTooltip("Open Appearance Settings and Diagnostics.");
            ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
            SpheneUI.Controls.IconButton("##inspectorHelp", FontAwesomeIcon.Question);
            SpheneUI.AttachTooltip("Read-only local inspection. Glamourer and Penumbra are never modified. Confidence labels explain how strong the evidence is.");

            if (!string.IsNullOrEmpty(_host.LastFailure))
                SpheneUI.Layout.Callout("Some information could not be refreshed completely. Affected details are marked in the Inspector.", FontAwesomeIcon.ExclamationTriangle, ImGuiColors.DalamudYellow);
            else if (snapshot?.IsPartial == true)
                SpheneUI.Text.Muted("Some optional appearance information is incomplete; affected slots and sections are marked individually.");
        }, FontAwesomeIcon.Search);
    }

    internal string BuildInspectorDiagnosticSummary(CharacterAppearanceSnapshot snapshot)
    {
        var lines = new List<string>
        {
            "Sphene Character Inspector diagnostic summary",
            $"Generation={snapshot.Generation}; CreatedUtc={snapshot.CreatedUtc:O}; State={snapshot.RefreshState}; Partial={snapshot.IsPartial}; Stale={snapshot.IsStale}",
            $"Character={snapshot.CharacterName}; WorldId={(snapshot.HomeWorldId?.ToString() ?? "unknown")}; ObjectIndex={(snapshot.ObjectIndex?.ToString() ?? "unknown")}"
        };
        lines.AddRange(snapshot.DiagnosticLinesOrEmpty);
        foreach (var error in snapshot.SectionErrorsOrEmpty.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
            lines.Add($"SectionError/{error.Key}={error.Value}");
        lines.Add(_inspectorScrollDiagnostics);
        return string.Join('\n', lines);
    }

    private void DrawInspectorEquipment(CharacterAppearanceSnapshot snapshot)
    {
        var filterIndex = (int)_inspectorFilter;
        if (SpheneUI.Controls.Segmented("inspectorSlotFilter", ref filterIndex, ["All", "Modified", "Uncertain"]))
            _inspectorFilter = (InspectorSlotFilter)filterIndex;
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("equipment-slot-filter", "clickable");
#endif
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        var slots = snapshot.Equipment.Where(IncludeSlot).ToArray();
        var wide = ImGui.GetContentRegionAvail().X >= 720f * SpheneUI.Scale;
        if (wide)
        {
            using var columns = SpheneUI.Layout.BeginWeightedCardColumns("inspectorMasterDetail", [0.4f, 0.6f]);
            if (!columns) return;
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            DrawInspectorEquipmentList(slots);
            ImGui.TableSetColumnIndex(1);
            DrawSelectedInspectorSlot(snapshot, slots);
        }
        else if (!_equipmentNarrowDetail && _inspectorContextModOrigin != ContextModOrigin.Equipment)
        {
            DrawInspectorEquipmentList(slots);
        }
        else
        {
            if (_inspectorContextModOrigin != ContextModOrigin.Equipment && SpheneUI.Icons.TextButton(FontAwesomeIcon.ArrowLeft, "Equipment list"))
                _equipmentNarrowDetail = false;
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawSelectedInspectorSlot(snapshot, slots);
        }
    }

    private void DrawInspectorEquipmentList(EquipmentSlotAppearance[] slots)
    {
        SpheneUI.Layout.HeadedSurface("Equipment", () =>
        {
            DrawEquipmentGroup("Weapons", slots, AppearanceEquipmentSlot.MainHand, AppearanceEquipmentSlot.OffHand);
            DrawEquipmentGroup("Armor", slots, AppearanceEquipmentSlot.Head, AppearanceEquipmentSlot.Body, AppearanceEquipmentSlot.Hands,
                AppearanceEquipmentSlot.Legs, AppearanceEquipmentSlot.Feet);
            DrawEquipmentGroup("Accessories", slots, AppearanceEquipmentSlot.Earrings, AppearanceEquipmentSlot.Necklace,
                AppearanceEquipmentSlot.Bracelets, AppearanceEquipmentSlot.RightRing, AppearanceEquipmentSlot.LeftRing);
            DrawEquipmentGroup("Facewear", slots, AppearanceEquipmentSlot.Facewear);
            if (slots.Length == 0) SpheneUI.Text.Muted("No slots match this filter.");
        }, FontAwesomeIcon.Vest, count: slots.Length);
    }

    private void DrawEquipmentGroup(string label, EquipmentSlotAppearance[] slots, params AppearanceEquipmentSlot[] groupSlots)
    {
        var any = false;
        foreach (var slot in groupSlots)
        {
            var entry = slots.FirstOrDefault(x => x.Slot == slot);
            if (entry == null) continue;
            if (!any)
            {
                SpheneUI.Text.Colored(label, SpheneUI.Colors.TextSecondary);
                any = true;
            }
            DrawInspectorSlotRow(entry);
        }
    }

    private void DrawSelectedInspectorSlot(CharacterAppearanceSnapshot snapshot, EquipmentSlotAppearance[] slots)
    {
        var selected = snapshot.Slot(_inspectorSelectedSlot);
        if (selected == null || !slots.Contains(selected)) selected = slots.FirstOrDefault();
        if (selected != null) DrawInspectorSlotDetail(snapshot, selected);
    }

    private void OpenContextMod(string modKey, ContextModOrigin origin, AppearanceModDetailTab tab, AppearanceResourceCategory? resourceFocus)
    {
        _inspectorContextModKey = modKey;
        _inspectorContextModOrigin = origin;
        _inspectorContextModTab = tab;
        _inspectorContextResourceFocus = resourceFocus;
        _inspectorReturnScrollY = ImGui.GetScrollY();
    }

    private void CloseContextMod()
    {
        _inspectorContextModKey = null;
        _inspectorContextModOrigin = ContextModOrigin.None;
        _inspectorContextResourceFocus = null;
        _pendingInspectorScrollRestore = _inspectorReturnScrollY;
        _pendingInspectorScrollFrames = 2;
    }

    private void DrawContextModBackButton(string label)
    {
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.ArrowLeft, label)) CloseContextMod();
    }

    private bool IncludeSlot(EquipmentSlotAppearance slot)
    {
        if (!_host.Config.AppearanceInspectorShowEmptySlots && slot.IsEmpty
            && slot.HasInventoryEvidence && !slot.IsIncomplete
            && slot.EffectiveItem?.IdentityKind != AppearanceItemIdentityKind.UnknownSynthetic) return false;
        return _inspectorFilter switch
        {
            InspectorSlotFilter.Modified => slot.ModContributions.Count != 0 || slot.GlamourerItem != null || slot.MaterialOverrides.Count != 0,
            InspectorSlotFilter.Uncertain => slot.ModContributions.Any(m => m.Confidence < AppearanceConfidence.Confirmed) || slot.Provenance.IsUncertain,
            _ => true
        };
    }

    private void DrawEquipmentIcon(EquipmentSlotAppearance slot, float size)
    {
        var choice = AppearanceEquipmentIcon.Select(slot);
        if (choice.Kind == AppearanceEquipmentIconKind.ItemIcon)
        {
            var itemIcon = SpheneUI.Media.GameIcon(choice.ItemIconId);
            if (itemIcon != null)
            {
                SpheneUI.Media.Image(itemIcon, new Vector2(size));
                return;
            }
        }
        var slotIcon = _host.SlotIcon(slot.Slot);
        if (slotIcon != null) SpheneUI.Media.Image(slotIcon, new Vector2(size));
        else SpheneUI.Media.Placeholder(new Vector2(size), FontAwesomeIcon.Vest);
    }

    private void DrawInspectorSlotRow(EquipmentSlotAppearance slot)
    {
        using var id = ImRaii.PushId("slot" + slot.Slot);
        var scale = SpheneUI.Scale;
        var iconSize = 40f * scale;
        var rowHeight = 56f * scale;
        var rowWidth = SpheneUI.Controls.BoundedAvailX();
        var rowStart = ImGui.GetCursorScreenPos();

        var clicked = SpheneUI.Controls.Selectable("##row", _inspectorSelectedSlot == slot.Slot,
            size: new Vector2(rowWidth, rowHeight));
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("equipment-row-" + slot.Slot, "clickable");
#endif
        var hovered = ImGui.IsItemHovered();
        var rowEndCursor = ImGui.GetCursorScreenPos();
        if (clicked)
        {
            SelectInspectorSlot(slot.Slot);
            if (ImGui.GetContentRegionAvail().X < 720f * scale) _equipmentNarrowDetail = true;
        }

        var iconPos = rowStart + new Vector2(4f * scale, (rowHeight - iconSize) * 0.5f);
        ImGui.SetCursorScreenPos(iconPos);
        DrawEquipmentIcon(slot, iconSize);

        var count = slot.ModContributions.Count(m => m.Confidence >= AppearanceConfidence.Likely);
        var candidates = slot.ModContributions.Count(m => m.Confidence == AppearanceConfidence.Candidate);
        var state = slot.EffectiveItem?.IdentityKind switch
        {
            AppearanceItemIdentityKind.InvisibleAppearance => "Invisible",
            AppearanceItemIdentityKind.NoApplicableOffHand => "No off-hand",
            AppearanceItemIdentityKind.CustomModel => "Custom model",
            AppearanceItemIdentityKind.SmallclothesNpc => "Smallclothes",
            AppearanceItemIdentityKind.UnknownSynthetic => "Uncertain",
            _ when slot.IsEmpty => "Empty",
            _ => null
        };
        var secondaryParts = new List<string>();
        if (_host.Config.AppearanceInspectorShowSlotLabels) secondaryParts.Add(AppearanceSlotInfo.Label(slot.Slot));
        if (state != null) secondaryParts.Add(state);
        else if ((slot.IsHidden || slot.IsVisible == false) && slot.EffectiveItem?.IdentityKind == AppearanceItemIdentityKind.Normal) secondaryParts.Add("Hidden");
        if (_host.Config.AppearanceInspectorShowDyeIndicators && slot.EffectivePrimaryDye.HasDye) secondaryParts.Add("Dye 1");
        if (_host.Config.AppearanceInspectorShowDyeIndicators && slot.EffectiveSecondaryDye.HasDye) secondaryParts.Add("Dye 2");
        if (_host.Config.AppearanceInspectorShowModCounts && count + candidates != 0) secondaryParts.Add($"{count} mod{(count == 1 ? "" : "s")}" + (candidates > 0 ? $" +{candidates}?" : ""));
        if (slot.IsIncomplete) secondaryParts.Add("incomplete");
        var secondary = string.Join(" · ", secondaryParts);

        var trailingReserve = 88f * scale;
        var textX = rowStart.X + iconSize + 14f * scale;
        var textWidth = MathF.Max(20f * scale, rowStart.X + rowWidth - textX - trailingReserve);
        var lineHeight = ImGui.GetTextLineHeight();
        var textMin = new Vector2(textX, rowStart.Y + 3f * scale);
        var textMax = new Vector2(textX + textWidth, rowStart.Y + rowHeight - 2f * scale);
        ImGui.PushClipRect(textMin, textMax, true);
        ImGui.SetCursorScreenPos(textMin);
        SpheneUI.Text.Plain(SpheneUI.Text.Ellipsize(slot.EffectiveItem?.DisplayName ?? "Unknown", textWidth));
        ImGui.SetCursorScreenPos(new Vector2(textX, textMin.Y + lineHeight + 2f * scale));
        SpheneUI.Text.Muted(SpheneUI.Text.Ellipsize(secondary, textWidth));
        ImGui.PopClipRect();
        var trailingX = rowStart.X + rowWidth - trailingReserve + 8f * scale;
        var trailingY = rowStart.Y + 20f * scale;
        if (_host.Config.AppearanceInspectorShowDyeIndicators)
        {
            ImGui.SetCursorScreenPos(new Vector2(trailingX, trailingY));
            SpheneUI.Controls.ColorChip("##rowDye1" + slot.Slot, DyeColor(slot.EffectivePrimaryDye), 11f * scale);
            ImGui.SetCursorScreenPos(new Vector2(trailingX + 15f * scale, trailingY));
            SpheneUI.Controls.ColorChip("##rowDye2" + slot.Slot, DyeColor(slot.EffectiveSecondaryDye), 11f * scale);
        }
        if (_host.Config.AppearanceInspectorShowModCounts && count + candidates != 0)
        {
            ImGui.SetCursorScreenPos(new Vector2(trailingX + 38f * scale, trailingY - 3f * scale));
            SpheneUI.Icons.Icon(FontAwesomeIcon.Cube, ImGui.GetColorU32(ImGuiCol.TextDisabled));
            ImGui.SetCursorScreenPos(new Vector2(trailingX + 54f * scale, trailingY - 2f * scale));
            SpheneUI.Text.Muted((count + candidates).ToString());
        }
        ImGui.SetCursorScreenPos(rowEndCursor);
        if (hovered) DrawInspectorItemTooltip(slot);
    }

    private static void DrawInspectorItemTooltip(EquipmentSlotAppearance slot)
    {
        ImGui.BeginTooltip();
        SpheneUI.Text.Plain(slot.EffectiveItem?.DisplayName ?? "Unknown item");
        SpheneUI.Text.Muted(AppearanceSlotInfo.Label(slot.Slot));
        if (slot.EquippedItem != null && slot.EffectiveItem?.ItemId != slot.EquippedItem.ItemId)
            SpheneUI.Text.Muted($"Equipped: {slot.EquippedItem.DisplayName} · Displayed: {slot.EffectiveItem?.DisplayName ?? "Unknown"}");
        DrawDyeTooltipLine("Primary dye", slot.EffectivePrimaryDye);
        DrawDyeTooltipLine("Secondary dye", slot.EffectiveSecondaryDye);
        var ordered = slot.ModContributions.OrderByDescending(m => m.Confidence).Take(5).ToArray();
        foreach (var mod in ordered)
            SpheneUI.Text.Muted($"{mod.DisplayName} · {mod.Confidence} · {mod.Status}");
        if (slot.ModContributions.Count > ordered.Length)
            SpheneUI.Text.Muted($"+{slot.ModContributions.Count - ordered.Length} more · select the slot for details");
        if (slot.MaterialOverrides.Count != 0)
            SpheneUI.Text.Muted($"{slot.MaterialOverrides.Count} material override(s)");
        if (slot.ModContributions.Any(m => m.Confidence != AppearanceConfidence.Confirmed))
            SpheneUI.Text.Muted("Attribution is incomplete or uncertain.");
        ImGui.EndTooltip();
    }

    private static void DrawDyeTooltipLine(string label, AppearanceDye dye)
    {
        if (!dye.IsAvailable) SpheneUI.Text.Muted(label + ": unavailable" + (dye.StainId == 0 ? "" : " (stain " + dye.StainId + ")"));
        else if (!dye.IsSupported) SpheneUI.Text.Muted(label + ": unsupported");
        else if (!dye.HasDye) SpheneUI.Text.Muted(label + ": none");
        else SpheneUI.Text.Muted(label + ": " + (dye.Name ?? "Dye " + dye.StainId));
    }

    private void DrawInspectorSlotDetail(CharacterAppearanceSnapshot snapshot, EquipmentSlotAppearance slot)
    {
        if (_inspectorContextModOrigin == ContextModOrigin.Equipment && !string.IsNullOrEmpty(_inspectorContextModKey))
        {
            var modsForContext = AppearancePresentationProjector.ProjectMods(snapshot, slot.ModContributions,
                InspectorPresentationOptions(), AppearanceSubjectReference.Equipment(slot.Slot));
            var contextMod = modsForContext.Mods.FirstOrDefault(m => string.Equals(m.ModKey, _inspectorContextModKey, StringComparison.Ordinal));
            if (contextMod != null)
            {
                DrawContextModBackButton("Back to item");
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
                DrawContextModDetail(contextMod, "equipment-" + slot.Slot, AppearanceSlotInfo.Label(slot.Slot) + " · contextual contribution");
                return;
            }
            CloseContextMod();
        }

        var itemName = slot.EffectiveItem?.DisplayName ?? "Unknown appearance";
        SpheneUI.Layout.HeadedSurface(itemName, () =>
        {
            var detailIconSize = 48f * SpheneUI.Scale;
            DrawEquipmentIcon(slot, detailIconSize);
            ImGui.SameLine();
            var identityRowStart = ImGui.GetCursorScreenPos();
            var identityWidth = SpheneUI.Controls.BoundedAvailX();
            using (ImRaii.Group())
            {
                SpheneUI.Text.Muted(AppearanceSlotInfo.Label(slot.Slot));
                var provenance = slot.Provenance.IsUncertain ? "uncertain evidence" : slot.Provenance.Confidence.ToString().ToLowerInvariant() + " evidence";
                SpheneUI.Text.Muted(provenance);
            }
            var modCount = slot.ModContributions.Count;
            var countText = modCount + " mod" + (modCount == 1 ? string.Empty : "s");
            var materialText = slot.MaterialOverrides.Count + " material row" + (slot.MaterialOverrides.Count == 1 ? string.Empty : "s");
            var metaX = identityRowStart.X + identityWidth - 150f * SpheneUI.Scale;
            ImGui.SetCursorScreenPos(new Vector2(metaX, identityRowStart.Y + 2f * SpheneUI.Scale));
            SpheneUI.Icons.Icon(FontAwesomeIcon.Cube, SpheneUI.Colors.Accent);
            ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
            SpheneUI.Text.Muted(countText);
            ImGui.SetCursorScreenPos(new Vector2(metaX, identityRowStart.Y + 22f * SpheneUI.Scale));
            SpheneUI.Icons.Icon(FontAwesomeIcon.Palette, SpheneUI.Colors.Accent);
            ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
            SpheneUI.Text.Muted(materialText);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            if (SpheneUI.Controls.CollapsibleSection("Item information##itemInfo" + slot.Slot))
            {
                DrawItemLayer("Actually equipped", slot.EquippedItem);
                DrawItemLayer("Native glamour", slot.NativeGlamourItem);
                DrawItemLayer("Glamourer item", slot.GlamourerItem);
                DrawItemLayer("Effective displayed", slot.EffectiveItem);
                if (slot.IsIncomplete) SpheneUI.Text.Muted("Resolution incomplete: " + slot.ResolutionError);
                if (slot.IsVisible.HasValue) SpheneUI.Text.Plain("Visibility: " + (slot.IsVisible.Value ? "Visible" : "Hidden"));
            }
        }, FontAwesomeIcon.Vest);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        SpheneUI.Layout.HeadedSurface("Colors", () =>
        {
            var dyeGap = SpheneUI.Spacing.X8.Scaled;
            var dyeWidth = MathF.Max(120f * SpheneUI.Scale, (SpheneUI.Controls.BoundedAvailX() - dyeGap) * 0.5f);
            DrawDyeVisualTile("Dye 1", slot.EffectivePrimaryDye, dyeWidth);
            ImGui.SameLine(0f, dyeGap);
            DrawDyeVisualTile("Dye 2", slot.EffectiveSecondaryDye, dyeWidth);
            if (slot.NativePrimaryDye.StainId != slot.EffectivePrimaryDye.StainId || slot.NativePrimaryDye.IsAvailable != slot.EffectivePrimaryDye.IsAvailable)
                SpheneUI.Text.Muted("Native dye 1: " + DyeText(slot.NativePrimaryDye));
            if (slot.NativeSecondaryDye.StainId != slot.EffectiveSecondaryDye.StainId || slot.NativeSecondaryDye.IsAvailable != slot.EffectiveSecondaryDye.IsAvailable)
                SpheneUI.Text.Muted("Native dye 2: " + DyeText(slot.NativeSecondaryDye));
            if (slot.MaterialOverrides.Count != 0)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                if (SpheneUI.Controls.CollapsibleSection("Material colors · " + slot.MaterialOverrides.Count + " modified row" + (slot.MaterialOverrides.Count == 1 ? string.Empty : "s") + "##materials" + slot.Slot))
                    foreach (var material in slot.MaterialOverrides) DrawMaterial(material);
                else
                {
                    foreach (var material in slot.MaterialOverrides.Take(1))
                    {
                        SpheneUI.Controls.ColorChip("##matpreviewd" + material.Key, new Vector4(material.DiffuseR, material.DiffuseG, material.DiffuseB, 1f), 14f * SpheneUI.Scale);
                        ImGui.SameLine();
                        SpheneUI.Controls.ColorChip("##matpreviews" + material.Key, new Vector4(material.SpecularR, material.SpecularG, material.SpecularB, 1f), 14f * SpheneUI.Scale);
                        ImGui.SameLine();
                        SpheneUI.Controls.ColorChip("##matpreviewe" + material.Key, new Vector4(material.EmissiveR, material.EmissiveG, material.EmissiveB, 1f), 14f * SpheneUI.Scale);
                    }
                    ImGui.NewLine();
                }
            }
            else SpheneUI.Text.Muted("No material overrides reported for this item.");
        }, FontAwesomeIcon.Palette);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        var mods = AppearancePresentationProjector.ProjectMods(snapshot, slot.ModContributions,
            InspectorPresentationOptions(), AppearanceSubjectReference.Equipment(slot.Slot));
        SpheneUI.Layout.HeadedSurface("Mod contributions", () =>
        {
            if (mods.Mods.Count == 0)
            {
                SpheneUI.Text.Muted("No mod contribution evidence for this slot.");
            }
            foreach (var mod in mods.Mods)
            {
                var expanded = _inspectorExpandedMods.Contains(mod.ModKey);
                if (DrawInspectorModContributionRow(mod, expanded) )
                {
                    if (expanded) _inspectorExpandedMods.Remove(mod.ModKey);
                    else _inspectorExpandedMods.Add(mod.ModKey);
                    expanded = !expanded;
                }
                if (expanded)
                {
                    AppearanceModDetailView.DrawInlinePreview(mod, "equipment-" + slot.Slot,
                        (tab, focus) => OpenContextMod(mod.ModKey, ContextModOrigin.Equipment, tab, focus));
                }
            }
            if (mods.HiddenContributionCount != 0)
                SpheneUI.Text.Muted($"{mods.HiddenContributionCount} candidate or shared contribution(s) hidden by current settings.");
        }, FontAwesomeIcon.PuzzlePiece, count: mods.Mods.Count);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        SpheneUI.Layout.HeadedSurface("Advanced item information", () =>
        {
            if (SpheneUI.Controls.CollapsibleSection("Identifiers & unresolved evidence##advanced" + slot.Slot, _host.Config.AppearanceInspectorAdvancedDetails))
            {
                SpheneUI.Text.Muted($"Provenance: {slot.Provenance.Source} · {slot.Provenance.Confidence} · {slot.Provenance.Evidence}");
                if (slot.ModelId.HasValue) SpheneUI.Text.Muted($"Observed model: {slot.ModelId.Value}" + (slot.Variant.HasValue ? $" · variant {slot.Variant.Value}" : string.Empty));
                SpheneUI.Text.Muted($"Apply flags: item {slot.GlamourerItemApply}, stain {slot.GlamourerStainApply}. Flags describe configured Glamourer state, not proof of the originating action.");
                var unresolved = slot.Resources.Where(r => string.IsNullOrEmpty(r.ModDirectory)).ToArray();
                if (unresolved.Length == 0)
                {
                    SpheneUI.Text.Muted("No unresolved item-level resource evidence. Attributed resource paths are available inside each contributing mod.");
                }
                else
                {
                    foreach (var res in unresolved)
                        SpheneUI.Text.MutedWrapped($"{res.Category} · {string.Join(", ", res.GamePaths)} → {res.ActualPath} · {res.Evidence}");
                }
            }
        }, FontAwesomeIcon.FileAlt);
    }

    private void DrawContextModDetail(AppearanceModPresentation mod, string contextId, string contextLabel)
    {
        SpheneUI.Layout.HeadedSurface(mod.DisplayName, () =>
        {
            SpheneUI.Text.Muted(contextLabel);
            SpheneUI.Text.Muted($"{mod.Status} · {mod.Confidence} confidence · priority {mod.Priority}");
            AppearanceModDetailView.DrawFullDetail(mod, contextId, true,
                _inspectorContextModTab, tab => _inspectorContextModTab = tab,
                _inspectorContextResourceFocus,
                slot => { CloseContextMod(); SelectInspectorSlot(slot); _inspectorView = InspectorView.Equipment; _equipmentNarrowDetail = true; },
                subject => { CloseContextMod(); _inspectorSelectedSubjectKey = subject.Key; _appearanceSubjectDetailOpen = true; _inspectorView = InspectorView.Appearance; },
                key => { CloseContextMod(); _inspectorSelectedMod = key; _inspectorView = InspectorView.Mods; });
        }, FontAwesomeIcon.PuzzlePiece);
    }

    private static bool DrawInspectorModContributionRow(AppearanceModPresentation mod, bool expanded)
    {
        var scale = SpheneUI.Scale;
        var rowHeight = 48f * scale;
        var rowWidth = SpheneUI.Controls.BoundedAvailX();
        var rowStart = ImGui.GetCursorScreenPos();
        var clicked = SpheneUI.Controls.Selectable("##contribution" + mod.ModKey, expanded, size: new Vector2(rowWidth, rowHeight));
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("inspector-mod-" + mod.ModKey, "clickable");
#endif
        var rowEndCursor = ImGui.GetCursorScreenPos();
        var iconSize = 28f * scale;
        ImGui.SetCursorScreenPos(rowStart + new Vector2(10f * scale, (rowHeight - iconSize) * 0.5f));
        SpheneUI.Icons.Icon(FontAwesomeIcon.Cube, SpheneUI.Colors.Accent);
        ImGui.SetCursorScreenPos(rowStart + new Vector2(48f * scale, 7f * scale));
        SpheneUI.Text.Plain(mod.DisplayName);
        ImGui.SetCursorScreenPos(rowStart + new Vector2(48f * scale, 27f * scale));
        SpheneUI.Text.Muted(string.Join(" · ", mod.Categories.Select(c => c.ToString()).Distinct(StringComparer.Ordinal)));
        ImGui.SetCursorScreenPos(new Vector2(rowStart.X + rowWidth - 22f * scale, rowStart.Y + 15f * scale));
        SpheneUI.Icons.Icon(expanded ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        ImGui.SetCursorScreenPos(rowEndCursor);
        return clicked;
    }

    private static void DrawItemLayer(string label, AppearanceItemReference? item)
    {
        if (item == null) SpheneUI.Text.Muted(label + ": unavailable");
        else SpheneUI.Text.Plain($"{label}: {item.DisplayName} ({item.ItemId})");
    }

    private static void DrawDyeVisualTile(string label, AppearanceDye effective, float width)
    {
        var scale = SpheneUI.Scale;
        var height = 48f * scale;
        var start = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));
        var max = start + new Vector2(width, height);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(start, max, ImGui.GetColorU32(ImGuiCol.FrameBg), 6f * scale);
        drawList.AddRect(start, max, ImGui.GetColorU32(ImGuiCol.Border), 6f * scale, ImDrawFlags.None, MathF.Max(1f, scale));

        var chipSize = 26f * scale;
        var chipMin = start + new Vector2(9f * scale, (height - chipSize) * 0.5f);
        var chipMax = chipMin + new Vector2(chipSize);
        var color = DyeColor(effective);
        drawList.AddRectFilled(chipMin, chipMax, ImGui.GetColorU32(color), 4f * scale);
        drawList.AddRect(chipMin, chipMax, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.28f)), 4f * scale, ImDrawFlags.None, MathF.Max(1f, scale));
        var textX = start.X + 44f * scale;
        drawList.AddText(new Vector2(textX, start.Y + 7f * scale), ImGui.GetColorU32(ImGuiCol.Text), label);
        drawList.AddText(new Vector2(textX, start.Y + 27f * scale), ImGui.GetColorU32(ImGuiCol.TextDisabled), DyeText(effective));
    }

    private static string DyeText(AppearanceDye dye)
    {
        if (!dye.IsAvailable) return "Unavailable" + (dye.StainId == 0 ? "" : " (stain " + dye.StainId + ")");
        if (!dye.IsSupported) return "Unsupported channel";
        if (!dye.HasDye) return "No dye";
        return dye.Name ?? "Dye " + dye.StainId;
    }

    private static Vector4 DyeColor(AppearanceDye dye)
    {
        if (!dye.HasDye) return new Vector4(0.18f, 0.18f, 0.2f, 1f);
        var color = dye.ColorRgb;
        var r = ((color >> 16) & 0xFF) / 255f;
        var g = ((color >> 8) & 0xFF) / 255f;
        var b = (color & 0xFF) / 255f;
        return new Vector4(r, g, b, 1f);
    }

    private static void DrawMaterial(AppearanceMaterialOverride material)
    {
        var size = 14f * SpheneUI.Scale;
        SpheneUI.Controls.ColorChip("##matdiff" + material.Key, new Vector4(material.DiffuseR, material.DiffuseG, material.DiffuseB, 1f), size);
        ImGui.SameLine();
        SpheneUI.Controls.ColorChip("##matspec" + material.Key, new Vector4(material.SpecularR, material.SpecularG, material.SpecularB, 1f), size);
        ImGui.SameLine();
        SpheneUI.Controls.ColorChip("##matemiss" + material.Key, new Vector4(material.EmissiveR, material.EmissiveG, material.EmissiveB, 1f), size);
        ImGui.SameLine();
        SpheneUI.Text.Plain($"{material.SlotLabel} · {material.MaterialLabel} · {(material.Enabled ? "Enabled" : "Configured")}");
        SpheneUI.AttachTooltip("Color chips: diffuse, specular, emissive. These are shader inputs, not final rendered pixels.");
        SpheneUI.Text.Muted($"D {material.DiffuseR:0.###}/{material.DiffuseG:0.###}/{material.DiffuseB:0.###} · S {material.SpecularR:0.###}/{material.SpecularG:0.###}/{material.SpecularB:0.###} · E {material.EmissiveR:0.###}/{material.EmissiveG:0.###}/{material.EmissiveB:0.###} · mode {material.Mode}");
    }

    private void DrawInspectorAppearance(CharacterAppearanceSnapshot snapshot)
    {
        var subjects = AppearancePresentationProjector.ProjectAppearanceSubjects(snapshot, InspectorPresentationOptions());
        if (_inspectorContextModOrigin == ContextModOrigin.Appearance && !string.IsNullOrEmpty(_inspectorContextModKey))
        {
            var subject = subjects.FirstOrDefault(x => string.Equals(x.Subject.Key, _inspectorSelectedSubjectKey, StringComparison.Ordinal));
            var contextMod = subject?.Mods.Mods.FirstOrDefault(m => string.Equals(m.ModKey, _inspectorContextModKey, StringComparison.Ordinal));
            if (subject != null && contextMod != null)
            {
                DrawContextModBackButton("Back to " + subject.Label);
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
                DrawContextModDetail(contextMod, "appearance-" + subject.Subject.Key, subject.Label + " · contextual contribution");
                return;
            }
            CloseContextMod();
        }

        if (!_appearanceSubjectDetailOpen)
        {
            DrawAppearanceDashboard(subjects);
            return;
        }

        DrawAppearanceSubjectDetail(snapshot, subjects);
    }

    private void DrawAppearanceDashboard(IReadOnlyList<AppearanceSubjectPresentation> subjects)
    {
        SpheneUI.Text.Plain("Character appearance");
        ImGui.SameLine();
        SpheneUI.Text.Muted("Select an area to inspect");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        var primary = subjects.Where(x => x.Subject.Kind is not (AppearanceSubjectKind.Shared or AppearanceSubjectKind.Unassigned)).ToArray();
        var secondary = subjects.Where(x => x.Subject.Kind is AppearanceSubjectKind.Shared or AppearanceSubjectKind.Unassigned).ToArray();
        if (primary.Length == 0 && secondary.Length == 0)
        {
            SpheneUI.Layout.Callout("No appearance customization, material override or non-equipment mod evidence is available in this snapshot.", FontAwesomeIcon.InfoCircle, ImGuiColors.DalamudGrey);
            return;
        }

        var available = SpheneUI.Controls.BoundedAvailX();
        var columns = AppearancePresentationProjector.DashboardColumnCount(available, SpheneUI.Scale);
        var gap = SpheneUI.Spacing.X8.Scaled;
        var tileWidth = (available - gap * (columns - 1)) / columns;
        for (var i = 0; i < primary.Length; i++)
        {
            if (i > 0)
            {
                if (i % columns == 0) ImGui.NewLine();
                else ImGui.SameLine(0f, gap);
            }
            if (DrawAppearanceDashboardTile(primary[i], tileWidth))
            {
                _inspectorSelectedSubjectKey = primary[i].Subject.Key;
                _appearanceSubjectDetailOpen = true;
                _inspectorReturnScrollY = ImGui.GetScrollY();
            }
        }

        if (secondary.Length != 0)
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            SpheneUI.Layout.HeadedSurface("Additional resources", () =>
            {
                foreach (var subject in secondary)
                {
                    if (DrawAppearanceDashboardTile(subject, SpheneUI.Controls.BoundedAvailX(), compact: true))
                    {
                        _inspectorSelectedSubjectKey = subject.Subject.Key;
                        _appearanceSubjectDetailOpen = true;
                        _inspectorReturnScrollY = ImGui.GetScrollY();
                    }
                }
            }, FontAwesomeIcon.LayerGroup, count: secondary.Length);
        }
    }

    private static bool DrawAppearanceDashboardTile(AppearanceSubjectPresentation subject, float width, bool compact = false)
    {
        using var id = ImRaii.PushId("appearanceTile" + subject.Subject.Key);
        var scale = SpheneUI.Scale;
        var height = compact ? 58f * scale : 132f * scale;
        var start = ImGui.GetCursorScreenPos();
        var clicked = SpheneUI.Controls.Selectable("##tile", false, size: new Vector2(width, height));
        var hovered = ImGui.IsItemHovered();
        var max = start + new Vector2(width, height);
        var drawList = ImGui.GetWindowDrawList();
        var accent = SpheneUI.Colors.Accent;
        var fill = hovered ? new Vector4(accent.X, accent.Y, accent.Z, 0.13f) : ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBg];
        drawList.AddRectFilled(start, max, ImGui.GetColorU32(fill), 7f * scale);
        drawList.AddRect(start, max, ImGui.GetColorU32(hovered ? new Vector4(accent.X, accent.Y, accent.Z, 0.55f) : new Vector4(1f, 1f, 1f, 0.11f)), 7f * scale, ImDrawFlags.None, MathF.Max(1f, scale));

        var icon = AppearanceModDetailView.SubjectIcon(subject.Subject.Kind);
        using (SpheneUI.Icons.PushFont())
            drawList.AddText(start + new Vector2(12f * scale, compact ? 17f * scale : 12f * scale), ImGui.GetColorU32(accent), icon.ToIconString());
        var textColor = ImGui.GetColorU32(ImGuiCol.Text);
        var mutedColor = ImGui.GetColorU32(ImGuiCol.TextDisabled);
        if (compact)
        {
            drawList.AddText(start + new Vector2(44f * scale, 10f * scale), textColor, subject.Label);
            drawList.AddText(start + new Vector2(44f * scale, 31f * scale), mutedColor, "Qualified resource evidence");
        }
        else
        {
            drawList.AddText(start + new Vector2(12f * scale, 54f * scale), textColor, subject.Label);
            drawList.AddText(start + new Vector2(12f * scale, 75f * scale), mutedColor, AppearanceSubjectDescription(subject.Subject.Kind));
            var bottomY = start.Y + height - 27f * scale;
            var material = subject.MaterialOverrides.FirstOrDefault();
            if (material != null)
            {
                var swatch = 14f * scale;
                var d0 = new Vector2(start.X + 12f * scale, bottomY);
                var s0 = d0 + new Vector2(swatch + 5f * scale, 0f);
                drawList.AddRectFilled(d0, d0 + new Vector2(swatch), ImGui.GetColorU32(new Vector4(material.DiffuseR, material.DiffuseG, material.DiffuseB, 1f)), 3f * scale);
                drawList.AddRectFilled(s0, s0 + new Vector2(swatch), ImGui.GetColorU32(new Vector4(material.SpecularR, material.SpecularG, material.SpecularB, 1f)), 3f * scale);
                drawList.AddText(new Vector2(s0.X + swatch + 7f * scale, bottomY), mutedColor, "View properties");
            }
            else drawList.AddText(new Vector2(start.X + 12f * scale, bottomY), mutedColor, "View properties");
            var count = subject.Mods.Mods.Count;
            if (count != 0)
            {
                using (SpheneUI.Icons.PushFont())
                    drawList.AddText(new Vector2(start.X + width - 34f * scale, bottomY), mutedColor, FontAwesomeIcon.Cube.ToIconString());
                drawList.AddText(new Vector2(start.X + width - 18f * scale, bottomY), mutedColor, count.ToString());
            }
        }
        using (SpheneUI.Icons.PushFont())
            drawList.AddText(new Vector2(start.X + width - 20f * scale, start.Y + (compact ? 20f : 18f) * scale), mutedColor, FontAwesomeIcon.ChevronRight.ToIconString());
        return clicked;
    }

    private static string AppearanceSubjectDescription(AppearanceSubjectKind kind) => kind switch
    {
        AppearanceSubjectKind.Hair => "Style & highlights",
        AppearanceSubjectKind.Face => "Features & makeup",
        AppearanceSubjectKind.Eyes => "Iris & colors",
        AppearanceSubjectKind.Skin => "Color & textures",
        AppearanceSubjectKind.BodyAppearance => "Character model & resources",
        AppearanceSubjectKind.MakeupAndMarkings => "Decals & features",
        AppearanceSubjectKind.Visibility => "Equipment visibility",
        AppearanceSubjectKind.ScalingAndPositioning => "Customize+ & SimpleHeels",
        _ => "Appearance evidence"
    };

    private void DrawAppearanceSubjectDetail(CharacterAppearanceSnapshot snapshot, IReadOnlyList<AppearanceSubjectPresentation> subjects)
    {
        var subject = subjects.FirstOrDefault(x => string.Equals(x.Subject.Key, _inspectorSelectedSubjectKey, StringComparison.Ordinal));
        if (subject == null)
        {
            _appearanceSubjectDetailOpen = false;
            DrawAppearanceDashboard(subjects);
            return;
        }
        _inspectorSelectedSubjectKey = subject.Subject.Key;
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.ArrowLeft, "Appearance overview"))
        {
            _appearanceSubjectDetailOpen = false;
            _pendingInspectorScrollRestore = _inspectorReturnScrollY;
            _pendingInspectorScrollFrames = 2;
            return;
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        SpheneUI.Layout.HeadedSurface(subject.Label, () =>
        {
            SpheneUI.Icons.Icon(AppearanceModDetailView.SubjectIcon(subject.Subject.Kind), SpheneUI.Colors.Accent);
            ImGui.SameLine();
            SpheneUI.Text.Muted(AppearanceSubjectDescription(subject.Subject.Kind));
            if (!string.IsNullOrWhiteSpace(subject.IntegrationSummary)) SpheneUI.Text.Plain(subject.IntegrationSummary);
        }, AppearanceModDetailView.SubjectIcon(subject.Subject.Kind), count: subject.ResourceCount);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        if (subject.Customization.Count != 0)
        {
            SpheneUI.Layout.HeadedSurface("Current appearance", () =>
            {
                foreach (var value in subject.Customization)
                {
                    SpheneUI.Text.Muted(value.Label);
                    ImGui.SameLine(220f * SpheneUI.Scale);
                    SpheneUI.Text.Plain(value.Value + (value.Apply ? string.Empty : " (configured, not applied)"));
                }
            }, FontAwesomeIcon.List);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        }

        if (subject.MaterialOverrides.Count != 0)
        {
            SpheneUI.Layout.HeadedSurface("Material overrides", () =>
            {
                foreach (var material in subject.MaterialOverrides) DrawMaterial(material);
            }, FontAwesomeIcon.Palette, count: subject.MaterialOverrides.Count);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        }

        SpheneUI.Layout.HeadedSurface("Mod contributions", () =>
        {
            if (subject.Mods.Mods.Count == 0) SpheneUI.Text.Muted("No mod contribution evidence for this subject.");
            foreach (var mod in subject.Mods.Mods)
            {
                var expanded = _inspectorExpandedMods.Contains("appearance" + subject.Subject.Key + mod.ModKey);
                if (DrawInspectorModContributionRow(mod, expanded))
                {
                    var key = "appearance" + subject.Subject.Key + mod.ModKey;
                    if (expanded) _inspectorExpandedMods.Remove(key); else _inspectorExpandedMods.Add(key);
                    expanded = !expanded;
                }
                if (expanded)
                    AppearanceModDetailView.DrawInlinePreview(mod, "appearance-" + subject.Subject.Key,
                        (tab, focus) => OpenContextMod(mod.ModKey, ContextModOrigin.Appearance, tab, focus));
            }
            if (subject.Mods.HiddenContributionCount != 0)
                SpheneUI.Text.Muted($"{subject.Mods.HiddenContributionCount} candidate or shared contribution(s) hidden by current settings.");
        }, FontAwesomeIcon.PuzzlePiece, count: subject.Mods.Mods.Count);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        SpheneUI.Layout.HeadedSurface("Advanced information", () =>
        {
            if (SpheneUI.Controls.CollapsibleSection("Technical evidence##appearanceSubjectEvidence", _host.Config.AppearanceInspectorAdvancedDetails))
            {
                var resources = AppearancePresentationProjector.AllResources(snapshot)
                    .Where(r => AppearancePresentationProjector.ResourceMatchesSubject(r, subject.Subject) && string.IsNullOrEmpty(r.ModDirectory))
                    .Take(40).ToArray();
                if (resources.Length == 0) SpheneUI.Text.Muted("No unresolved subject-level resource evidence. Attributed resource paths are available inside contributing mods.");
                foreach (var resource in resources)
                    SpheneUI.Text.MutedWrapped($"{resource.Category} · {AppearancePresentationProjector.ResourceLabel(resource)} · {string.Join(", ", resource.GamePaths)} → {resource.ActualPath}");
            }
        }, FontAwesomeIcon.FileAlt);
    }

    private void DrawInspectorMods(CharacterAppearanceSnapshot snapshot)
    {
        SpheneUI.Controls.InputTextWithHint("##inspectorModFilter", "Search mods...", ref _inspectorModFilter, 128);
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("mods-search-input", "input");
#endif
        var filterIndex = (int)_inspectorModListFilter;
        if (SpheneUI.Controls.Segmented("inspectorModListFilter", ref filterIndex, ["All", "Observed", "Candidates"]))
            _inspectorModListFilter = (InspectorModListFilter)filterIndex;
#if SPHENE_UI_WORKBENCH
        WorkbenchLayoutProbeSink.ProbeCurrentItem("mods-list-filter", "clickable");
#endif
        var projection = AppearancePresentationProjector.ProjectMods(snapshot, snapshot.ModContributions, InspectorPresentationOptions());
        var mods = projection.Mods.Where(m => IncludeModInLibrary(m)).ToArray();
        if (projection.HiddenContributionCount != 0)
            SpheneUI.Text.Muted($"{projection.HiddenContributionCount} candidate or shared contribution(s) hidden by current settings.");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        var wide = ImGui.GetContentRegionAvail().X >= 720f * SpheneUI.Scale;
        if (wide)
        {
            using var columns = SpheneUI.Layout.BeginWeightedCardColumns("inspectorModsMasterDetail", [0.4f, 0.6f]);
            if (!columns) return;
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            DrawInspectorModList(mods);
            ImGui.TableSetColumnIndex(1);
            DrawSelectedInspectorMod(mods);
        }
        else
        {
            DrawInspectorModList(mods);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawSelectedInspectorMod(mods);
        }
    }

    private bool IncludeModInLibrary(AppearanceModPresentation mod)
    {
        var matchesFilter = _inspectorModListFilter switch
        {
            InspectorModListFilter.Observed => mod.Status == AppearanceContributionStatus.Observed,
            InspectorModListFilter.Candidates => mod.Confidence == AppearanceConfidence.Candidate,
            _ => true
        };
        if (!matchesFilter) return false;
        return string.IsNullOrWhiteSpace(_inspectorModFilter)
            || mod.DisplayName.Contains(_inspectorModFilter, StringComparison.OrdinalIgnoreCase)
            || mod.ModDirectory.Contains(_inspectorModFilter, StringComparison.OrdinalIgnoreCase);
    }

    private void DrawInspectorModList(AppearanceModPresentation[] mods)
    {
        SpheneUI.Layout.HeadedSurface("Appearance mods", () =>
        {
            foreach (var mod in mods)
            {
                using var id = ImRaii.PushId("mod" + mod.ModKey);
                DrawInspectorModRow(mod);
            }
            if (mods.Length == 0) SpheneUI.Text.Muted("No appearance-related mod evidence matches this filter.");
        }, FontAwesomeIcon.Cube, count: mods.Length);
    }

    private void DrawInspectorModRow(AppearanceModPresentation mod)
    {
        var scale = SpheneUI.Scale;
        var rowHeight = 58f * scale;
        var rowWidth = SpheneUI.Controls.BoundedAvailX();
        var rowStart = ImGui.GetCursorScreenPos();
        var selected = string.Equals(_inspectorSelectedMod, mod.ModKey, StringComparison.Ordinal);
        if (SpheneUI.Controls.Selectable("##modrow", selected, size: new Vector2(rowWidth, rowHeight)))
            _inspectorSelectedMod = mod.ModKey;
        var rowEndCursor = ImGui.GetCursorScreenPos();
        var iconSize = 30f * scale;
        ImGui.SetCursorScreenPos(rowStart + new Vector2(8f * scale, (rowHeight - iconSize) * 0.5f));
        SpheneUI.Icons.Icon(FontAwesomeIcon.Cube, SpheneUI.Colors.Accent);
        ImGui.SetCursorScreenPos(rowStart + new Vector2(48f * scale, 7f * scale));
        SpheneUI.Text.Plain(mod.DisplayName);
        ImGui.SetCursorScreenPos(rowStart + new Vector2(48f * scale, 27f * scale));
        SpheneUI.Text.Muted(mod.ResourceCount + " resources · " + (mod.Status == AppearanceContributionStatus.Observed ? "Observed" : "Possible"));
        ImGui.SetCursorScreenPos(rowStart + new Vector2(48f * scale, 44f * scale));
        var x = rowStart.X + 48f * scale;
        var y = rowStart.Y + 42f * scale;
        var icons = mod.Slots.Take(3).ToArray();
        for (var i = 0; i < icons.Length; i++)
        {
            var texture = _host.SlotIcon(icons[i]);
            if (texture == null) continue;
            ImGui.SetCursorScreenPos(new Vector2(x + i * 18f * scale, y));
            SpheneUI.Media.Image(texture, new Vector2(15f * scale));
        }
        if (mod.Subjects.Any(subject => subject.Kind != AppearanceSubjectKind.Equipment))
        {
            ImGui.SetCursorScreenPos(new Vector2(x + icons.Length * 18f * scale + 4f * scale, y));
            var kind = mod.Subjects.First(subject => subject.Kind != AppearanceSubjectKind.Equipment).Kind;
            SpheneUI.Icons.Icon(AppearanceModDetailView.SubjectIcon(kind), ImGui.GetColorU32(ImGuiCol.TextDisabled));
        }
        ImGui.SetCursorScreenPos(new Vector2(rowStart.X + rowWidth - 22f * scale, rowStart.Y + 20f * scale));
        SpheneUI.Icons.Icon(FontAwesomeIcon.ChevronRight, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        ImGui.SetCursorScreenPos(rowEndCursor);
    }

    private void DrawSelectedInspectorMod(AppearanceModPresentation[] mods)
    {
        var mod = mods.FirstOrDefault(m => string.Equals(m.ModKey, _inspectorSelectedMod, StringComparison.Ordinal)) ?? mods.FirstOrDefault();
        if (mod == null) return;
        _inspectorSelectedMod = mod.ModKey;
        SpheneUI.Layout.HeadedSurface(mod.DisplayName, () =>
        {
            SpheneUI.Text.Muted("Complete mod view");
            SpheneUI.Text.Muted($"{mod.Status} · {mod.Confidence} confidence · priority {mod.Priority}");
            AppearanceModDetailView.DrawFullDetail(mod, "mods", false,
                _modsDetailTab, tab => _modsDetailTab = tab, null,
                slot => { SelectInspectorSlot(slot); _equipmentNarrowDetail = true; _inspectorView = InspectorView.Equipment; },
                subject => { _inspectorSelectedSubjectKey = subject.Key; _appearanceSubjectDetailOpen = true; _inspectorView = InspectorView.Appearance; },
                null);
        }, FontAwesomeIcon.Cube, count: mod.ResourceCount);
    }

}
