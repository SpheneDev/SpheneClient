#pragma warning disable MA0048 // Hybrid mod detail contracts intentionally live in one cohesive file.
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using Sphene.Services.Appearance;
using Sphene.UI.Design;
using System.Numerics;

namespace Sphene.UI.Components;

public enum AppearanceModDetailTab
{
    Overview,
    Options,
    Resources,
    Evidence
}

/// <summary>Reusable read-only hybrid mod detail renderer. It draws immutable snapshot projections only; acquisition and IPC remain in services.</summary>
internal static class AppearanceModDetailView
{
    public static void DrawInlinePreview(
        AppearanceModPresentation mod,
        string contextId,
        Action<AppearanceModDetailTab, AppearanceResourceCategory?> openDetail)
    {
        using var id = ImRaii.PushId("modPreview##" + contextId + "##" + mod.ModKey);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        var statusColor = mod.Confidence == AppearanceConfidence.Confirmed ? ImGuiColors.HealerGreen : ImGuiColors.DalamudYellow;
        SpheneUI.Layout.Badge(mod.Status == AppearanceContributionStatus.Observed ? "Observed contribution" : mod.Confidence + " contribution", statusColor);
        ImGui.SameLine();
        SpheneUI.Text.Muted(mod.Relationship + " · " + mod.ResourceCount + " resource" + (mod.ResourceCount == 1 ? string.Empty : "s"));
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);

        var groups = mod.ResourceGroups.ToArray();
        if (groups.Length == 1)
        {
            var group = groups[0];
            if (DrawCompactResourceSummary(CategoryLabel(group.Category), group.Resources.Count, CategoryIcon(group.Category)))
                openDetail(AppearanceModDetailTab.Resources, group.Category);
        }
        else if (groups.Length != 0)
        {
            var width = SpheneUI.Controls.BoundedAvailX();
            var gap = SpheneUI.Spacing.X8.Scaled;
            var verticalGap = SpheneUI.Spacing.X4.Scaled;
            var columns = Math.Min(3, groups.Length);
            var tileWidth = MathF.Max(88f * SpheneUI.Scale, (width - gap * (columns - 1)) / columns);
            var tileHeight = 72f * SpheneUI.Scale;
            var origin = ImGui.GetCursorScreenPos();
            for (var i = 0; i < groups.Length; i++)
            {
                var column = i % columns;
                var row = i / columns;
                ImGui.SetCursorScreenPos(origin + new Vector2(column * (tileWidth + gap), row * (tileHeight + verticalGap)));
                var group = groups[i];
                if (DrawCountTile(CategoryLabel(group.Category), group.Resources.Count, CategoryIcon(group.Category), tileWidth))
                    openDetail(AppearanceModDetailTab.Resources, group.Category);
            }
            var rows = (groups.Length + columns - 1) / columns;
            ImGui.SetCursorScreenPos(origin + new Vector2(0f, rows * tileHeight + (rows - 1) * verticalGap));
        }

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        if (DrawActionRow("Explore mod", "Options, resources and evidence", FontAwesomeIcon.ArrowRight))
            openDetail(AppearanceModDetailTab.Options, null);
    }

    public static void DrawFullDetail(
        AppearanceModPresentation mod,
        string contextId,
        bool contextual,
        AppearanceModDetailTab activeTab,
        Action<AppearanceModDetailTab> setTab,
        AppearanceResourceCategory? focusResourceGroup,
        Action<AppearanceEquipmentSlot>? openEquipmentSlot,
        Action<AppearanceSubjectReference>? openAppearanceSubject,
        Action<string>? openCompleteMod)
    {
        using var id = ImRaii.PushId("modFull##" + contextId + "##" + mod.ModKey);
        var tab = (int)activeTab;
        if (SpheneUI.Controls.Segmented("modDetailTabs", ref tab, ["Overview", "Options", "Resources", "Evidence"]))
            setTab((AppearanceModDetailTab)tab);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        switch (activeTab)
        {
            case AppearanceModDetailTab.Overview:
                DrawOverview(mod, contextual, openEquipmentSlot, openAppearanceSubject);
                break;
            case AppearanceModDetailTab.Options:
                DrawOptions(mod);
                break;
            case AppearanceModDetailTab.Resources:
                DrawResources(mod, focusResourceGroup);
                break;
            case AppearanceModDetailTab.Evidence:
                DrawEvidence(mod);
                break;
        }

        if (contextual && openCompleteMod != null)
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            if (SpheneUI.Icons.TextButton(FontAwesomeIcon.ArrowRight, "Open complete mod view", width: SpheneUI.Controls.BoundedAvailX()))
                openCompleteMod(mod.ModKey);
        }
    }

    private static void DrawOverview(
        AppearanceModPresentation mod,
        bool contextual,
        Action<AppearanceEquipmentSlot>? openEquipmentSlot,
        Action<AppearanceSubjectReference>? openAppearanceSubject)
    {
        SpheneUI.Layout.HeadedSurface("Affected areas", () =>
        {
            var any = false;
            foreach (var slot in mod.Slots)
            {
                any = true;
                if (DrawNavigationRow(AppearanceSlotInfo.Label(slot), "Equipment", FontAwesomeIcon.Vest))
                    openEquipmentSlot?.Invoke(slot);
            }
            foreach (var subject in mod.Subjects.Where(s => s.Kind != AppearanceSubjectKind.Equipment).Distinct())
            {
                any = true;
                if (DrawNavigationRow(AppearanceSubjectInfo.Label(subject), "Appearance", SubjectIcon(subject.Kind)))
                    openAppearanceSubject?.Invoke(subject);
            }
            if (!any) SpheneUI.Text.Muted(contextual ? "No affected areas remain in this context." : "No direct affected area could be confirmed.");
        }, FontAwesomeIcon.LayerGroup);

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        SpheneUI.Layout.HeadedSurface("Resources", () =>
        {
            SpheneUI.Text.Plain(mod.ResourceCount.ToString());
            SpheneUI.Text.Muted("associated resource" + (mod.ResourceCount == 1 ? string.Empty : "s") + (contextual ? " in this context" : string.Empty));
        }, FontAwesomeIcon.FileArchive);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        SpheneUI.Layout.HeadedSurface("Mod configuration", () =>
        {
            SpheneUI.Text.Muted("Collection configuration · read-only");
            SpheneUI.Text.Plain(mod.ConfiguredOptions.Count == 0
                ? "No configured option values are available."
                : mod.ConfiguredOptions.Count + " option group" + (mod.ConfiguredOptions.Count == 1 ? string.Empty : "s") + " available in the Options tab.");
        }, FontAwesomeIcon.SlidersH);
    }

    private static void DrawOptions(AppearanceModPresentation mod)
    {
        SpheneUI.Layout.HeadedSurface("Configured options", () =>
        {
            SpheneUI.Text.Muted("Collection-wide configuration · read-only. Configuration alone is not proof that every option is effective in this context.");
            if (mod.ConfiguredOptions.Count == 0)
            {
                SpheneUI.Text.Muted("No configured option values are available.");
                return;
            }
            foreach (var group in mod.ConfiguredOptions)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                SpheneUI.Text.Plain(group.Key);
                DrawPassiveChipWrap(group.Value);
            }
        }, FontAwesomeIcon.SlidersH);
    }

    private static void DrawResources(AppearanceModPresentation mod, AppearanceResourceCategory? focusResourceGroup)
    {
        SpheneUI.Layout.HeadedSurface("Used resources", () =>
        {
            SpheneUI.Text.Muted(contextualResourceNote(mod));
            if (mod.ResourceGroups.Count == 0)
            {
                SpheneUI.Text.Muted("No resources match this context.");
                return;
            }
            foreach (var group in mod.ResourceGroups)
            {
                var defaultOpen = focusResourceGroup.HasValue && group.Category == focusResourceGroup.Value;
                if (!SpheneUI.Controls.CollapsibleSection(CategoryLabel(group.Category) + $" ({group.Resources.Count})##" + mod.ModKey + group.Category, defaultOpen)) continue;
                foreach (var resource in group.Resources)
                    DrawResource(resource);
            }
        }, FontAwesomeIcon.FileArchive);
    }

    private static string contextualResourceNote(AppearanceModPresentation mod)
        => mod.ResourceCount == 0 ? "No resources match this context." : "Grouped original and replacement resource evidence.";

    private static void DrawEvidence(AppearanceModPresentation mod)
    {
        SpheneUI.Layout.HeadedSurface("Attribution evidence", () =>
        {
            DrawEvidenceRow("Contribution status", mod.Status.ToString());
            DrawEvidenceRow("Relationship", mod.Relationship + ", per resource where mixed");
            DrawEvidenceRow("Confidence", mod.Confidence + "; evidence-based, candidate and unresolved distinctions retained");
            DrawEvidenceRow("Settings source", mod.Evidence.Any(e => e.Contains("settings unavailable", StringComparison.OrdinalIgnoreCase))
                ? "Path correlation; collection settings unavailable"
                : "Effective Penumbra collection" + (mod.Inherited ? " · inherited" : string.Empty) + (mod.Temporary ? " · temporary" : string.Empty));
            DrawEvidenceRow("Priority", mod.Priority.ToString());
            DrawEvidenceRow("Mod directory", mod.ModDirectory);
            if (mod.Evidence.Count != 0)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                foreach (var evidence in mod.Evidence)
                    SpheneUI.Text.MutedWrapped(evidence);
            }
        }, FontAwesomeIcon.Search);
    }

    private static void DrawEvidenceRow(string label, string value)
    {
        SpheneUI.Text.Muted(label);
        ImGui.SameLine(220f * SpheneUI.Scale);
        SpheneUI.Text.Plain(value);
    }

    private static void DrawResource(AppearanceResourcePresentation resource)
    {
        using var resourceId = ImRaii.PushId(resource.Id);
        if (!SpheneUI.Controls.CollapsibleSection(resource.Label + "##resource")) return;
        var subjectText = resource.Subjects.Count == 0
            ? "Unassigned"
            : string.Join(", ", resource.Subjects.Select(AppearanceSubjectInfo.Label).Distinct(StringComparer.Ordinal));
        SpheneUI.Text.Muted($"{resource.Category} · {resource.Relationship} · {subjectText}");
        if (!string.IsNullOrWhiteSpace(resource.ResourceType) || !string.IsNullOrWhiteSpace(resource.ResourceName))
            SpheneUI.Text.Muted("Sampler: " + (resource.ResourceType ?? "unknown") + (string.IsNullOrWhiteSpace(resource.ResourceName) ? string.Empty : " · " + resource.ResourceName));
        foreach (var path in resource.GamePaths)
        {
            SpheneUI.Text.MutedWrapped("Original game path: " + path);
            if (SpheneUI.Controls.SmallButton("Copy game path##copyGame" + resource.Id + StringComparer.Ordinal.GetHashCode(path))) ImGui.SetClipboardText(path);
        }
        SpheneUI.Text.MutedWrapped("Resolved mod path: " + resource.ResolvedPath);
        if (SpheneUI.Controls.SmallButton("Copy resolved path##copyResolved" + resource.Id)) ImGui.SetClipboardText(resource.ResolvedPath);
        if (resource.ParentNames.Count != 0)
            SpheneUI.Text.MutedWrapped("Hierarchy: " + string.Join(" > ", resource.ParentNames));
        if (!string.IsNullOrWhiteSpace(resource.Evidence))
            SpheneUI.Text.MutedWrapped("Evidence: " + resource.Evidence);
    }

    private static bool DrawNavigationRow(string title, string secondary, FontAwesomeIcon icon)
    {
        var scale = SpheneUI.Scale;
        var width = SpheneUI.Controls.BoundedAvailX();
        var height = 48f * scale;
        var start = ImGui.GetCursorScreenPos();
        var clicked = SpheneUI.Controls.Selectable("##nav" + title + secondary, false, size: new Vector2(width, height));
        var end = ImGui.GetCursorScreenPos();
        var iconSize = 28f * scale;
        ImGui.SetCursorScreenPos(start + new Vector2(10f * scale, (height - iconSize) * 0.5f));
        SpheneUI.Icons.Icon(icon, SpheneUI.Colors.Accent);
        ImGui.SetCursorScreenPos(start + new Vector2(48f * scale, 8f * scale));
        SpheneUI.Text.Plain(title);
        ImGui.SetCursorScreenPos(start + new Vector2(48f * scale, 27f * scale));
        SpheneUI.Text.Muted(secondary);
        ImGui.SetCursorScreenPos(new Vector2(start.X + width - 22f * scale, start.Y + 16f * scale));
        SpheneUI.Icons.Icon(FontAwesomeIcon.ChevronRight, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        ImGui.SetCursorScreenPos(end);
        return clicked;
    }

    private static bool DrawCompactResourceSummary(string label, int count, FontAwesomeIcon icon)
    {
        var scale = SpheneUI.Scale;
        var width = SpheneUI.Controls.BoundedAvailX();
        var height = 42f * scale;
        var start = ImGui.GetCursorScreenPos();
        var clicked = SpheneUI.Controls.Selectable("##resourceSummary" + label, false, size: new Vector2(width, height));
        var end = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(start + new Vector2(10f * scale, 10f * scale));
        SpheneUI.Icons.Icon(icon, SpheneUI.Colors.Accent);
        ImGui.SetCursorScreenPos(start + new Vector2(42f * scale, 6f * scale));
        SpheneUI.Text.Plain(label);
        ImGui.SetCursorScreenPos(start + new Vector2(42f * scale, 24f * scale));
        SpheneUI.Text.Muted(count + " resource" + (count == 1 ? string.Empty : "s"));
        ImGui.SetCursorScreenPos(new Vector2(start.X + width - 22f * scale, start.Y + 13f * scale));
        SpheneUI.Icons.Icon(FontAwesomeIcon.ChevronRight, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        ImGui.SetCursorScreenPos(end);
        return clicked;
    }

    private static bool DrawActionRow(string title, string secondary, FontAwesomeIcon icon)
    {
        var scale = SpheneUI.Scale;
        var width = SpheneUI.Controls.BoundedAvailX();
        var height = 44f * scale;
        var start = ImGui.GetCursorScreenPos();
        var clicked = SpheneUI.Controls.Selectable("##action" + title, false, size: new Vector2(width, height));
        var hovered = ImGui.IsItemHovered();
        var end = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        var accent = SpheneUI.Colors.Accent;
        var fill = new Vector4(accent.X, accent.Y, accent.Z, hovered ? 0.22f : 0.14f);
        drawList.AddRectFilled(start, start + new Vector2(width, height), ImGui.GetColorU32(fill), 6f * scale);
        drawList.AddRect(start, start + new Vector2(width, height), ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, hovered ? 0.55f : 0.35f)), 6f * scale, ImDrawFlags.None, MathF.Max(1f, scale));
        ImGui.SetCursorScreenPos(start + new Vector2(12f * scale, 12f * scale));
        SpheneUI.Icons.Icon(icon, SpheneUI.Colors.Accent);
        ImGui.SetCursorScreenPos(start + new Vector2(44f * scale, 7f * scale));
        SpheneUI.Text.Plain(title);
        ImGui.SetCursorScreenPos(start + new Vector2(44f * scale, 25f * scale));
        SpheneUI.Text.Muted(secondary);
        ImGui.SetCursorScreenPos(new Vector2(start.X + width - 24f * scale, start.Y + 14f * scale));
        SpheneUI.Icons.Icon(FontAwesomeIcon.ChevronRight, SpheneUI.Colors.Accent);
        ImGui.SetCursorScreenPos(end);
        return clicked;
    }

    private static bool DrawCountTile(string label, int count, FontAwesomeIcon icon, float width)
    {
        var scale = SpheneUI.Scale;
        var height = 72f * scale;
        var start = ImGui.GetCursorScreenPos();
        var clicked = SpheneUI.Controls.Selectable("##count" + label, false, size: new Vector2(width, height));
        var end = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(new Vector2(start.X + width * 0.5f - 8f * scale, start.Y + 9f * scale));
        SpheneUI.Icons.Icon(icon, SpheneUI.Colors.Accent);
        var countText = count.ToString();
        var countWidth = ImGui.CalcTextSize(countText).X;
        ImGui.SetCursorScreenPos(new Vector2(start.X + (width - countWidth) * 0.5f, start.Y + 28f * scale));
        SpheneUI.Text.Plain(countText);
        var labelWidth = ImGui.CalcTextSize(label).X;
        ImGui.SetCursorScreenPos(new Vector2(start.X + MathF.Max(6f * scale, (width - labelWidth) * 0.5f), start.Y + 50f * scale));
        SpheneUI.Text.Muted(label);
        ImGui.SetCursorScreenPos(end);
        return clicked;
    }

    private static void DrawPassiveChipWrap(IReadOnlyList<string> values)
    {
        var lineStartX = ImGui.GetCursorScreenPos().X;
        var right = lineStartX + SpheneUI.Controls.BoundedAvailX();
        foreach (var value in values)
        {
            var available = right - lineStartX;
            var display = SpheneUI.Text.Ellipsize(value, MathF.Max(20f * SpheneUI.Scale, available - 14f * SpheneUI.Scale));
            var width = SpheneUI.Layout.BadgeWidth(display);
            var pos = ImGui.GetCursorScreenPos();
            if (pos.X + width > right && pos.X > lineStartX + 1f)
            {
                ImGui.NewLine();
                lineStartX = ImGui.GetCursorScreenPos().X;
                right = lineStartX + SpheneUI.Controls.BoundedAvailX();
            }
            SpheneUI.Layout.Badge(display, SpheneUI.Colors.Accent);
            if (!string.Equals(display, value, StringComparison.Ordinal) && ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                SpheneUI.Text.Plain(value);
                ImGui.EndTooltip();
            }
            ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
        }
        ImGui.NewLine();
    }

    public static FontAwesomeIcon SubjectIcon(AppearanceSubjectKind kind) => kind switch
    {
        AppearanceSubjectKind.Hair => FontAwesomeIcon.Cut,
        AppearanceSubjectKind.Face => FontAwesomeIcon.Smile,
        AppearanceSubjectKind.Eyes => FontAwesomeIcon.Eye,
        AppearanceSubjectKind.Skin => FontAwesomeIcon.Palette,
        AppearanceSubjectKind.BodyAppearance => FontAwesomeIcon.User,
        AppearanceSubjectKind.MakeupAndMarkings => FontAwesomeIcon.PenFancy,
        AppearanceSubjectKind.Ears or AppearanceSubjectKind.Tail or AppearanceSubjectKind.EarsOrTail => FontAwesomeIcon.Paw,
        AppearanceSubjectKind.Visibility => FontAwesomeIcon.EyeSlash,
        AppearanceSubjectKind.ScalingAndPositioning => FontAwesomeIcon.ExpandArrowsAlt,
        AppearanceSubjectKind.Shared or AppearanceSubjectKind.Unassigned => FontAwesomeIcon.LayerGroup,
        _ => FontAwesomeIcon.UserEdit
    };

    private static FontAwesomeIcon CategoryIcon(AppearanceResourceCategory category) => category switch
    {
        AppearanceResourceCategory.Model => FontAwesomeIcon.Cube,
        AppearanceResourceCategory.Material => FontAwesomeIcon.Adjust,
        AppearanceResourceCategory.Texture => FontAwesomeIcon.Image,
        AppearanceResourceCategory.Skeleton => FontAwesomeIcon.Bone,
        AppearanceResourceCategory.Physics => FontAwesomeIcon.WaveSquare,
        AppearanceResourceCategory.Metadata => FontAwesomeIcon.FileAlt,
        AppearanceResourceCategory.Shader => FontAwesomeIcon.Magic,
        AppearanceResourceCategory.Animation => FontAwesomeIcon.Running,
        _ => FontAwesomeIcon.File
    };

    private static string CategoryLabel(AppearanceResourceCategory category) => category switch
    {
        AppearanceResourceCategory.Model => "Models",
        AppearanceResourceCategory.Material => "Materials",
        AppearanceResourceCategory.Texture => "Textures",
        AppearanceResourceCategory.Skeleton => "Skeletons",
        AppearanceResourceCategory.Physics => "Physics",
        AppearanceResourceCategory.Metadata => "Metadata",
        AppearanceResourceCategory.Shader => "Shaders",
        AppearanceResourceCategory.Animation => "Animations",
        _ => "Other resources"
    };
}
