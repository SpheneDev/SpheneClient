#pragma warning disable MA0048 // Appearance presentation contracts intentionally live in one cohesive model file.
namespace Sphene.Services.Appearance;

public sealed record AppearancePresentationOptions(
    bool ShowCandidateContributions = true,
    bool ShowSharedOrIndirect = true,
    bool ShowConfiguredOptions = true);

public sealed record AppearanceResourcePresentation(
    string Id,
    string Label,
    AppearanceResourceCategory Category,
    IReadOnlyList<string> GamePaths,
    string ResolvedPath,
    AppearanceResourceRelationship Relationship,
    string? Evidence,
    IReadOnlyList<AppearanceSubjectReference> Subjects,
    string? ResourceType,
    string? ResourceName,
    IReadOnlyList<string> ParentNames);

public sealed record AppearanceResourceGroupPresentation(
    AppearanceResourceCategory Category,
    IReadOnlyList<AppearanceResourcePresentation> Resources);

public sealed record AppearanceModPresentation(
    string ModKey,
    string ModDirectory,
    string DisplayName,
    AppearanceConfidence Confidence,
    AppearanceResourceRelationship Relationship,
    AppearanceContributionStatus Status,
    IReadOnlyList<AppearanceEquipmentSlot> Slots,
    IReadOnlyList<AppearanceSubjectReference> Subjects,
    IReadOnlyList<AppearanceResourceCategory> Categories,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ConfiguredOptions,
    int Priority,
    bool Enabled,
    bool Inherited,
    bool Temporary,
    IReadOnlyList<string> Evidence,
    IReadOnlyList<AppearanceResourceGroupPresentation> ResourceGroups,
    int ResourceCount);

public sealed record AppearanceModListProjection(
    IReadOnlyList<AppearanceModPresentation> Mods,
    int HiddenContributionCount);

public sealed record AppearanceSubjectPresentation(
    AppearanceSubjectReference Subject,
    string Label,
    IReadOnlyList<CustomizationValue> Customization,
    IReadOnlyList<AppearanceMaterialOverride> MaterialOverrides,
    AppearanceModListProjection Mods,
    int ResourceCount,
    string? IntegrationSummary = null);

public static class AppearancePresentationProjector
{
    public static int DashboardColumnCount(float availableWidth, float scale)
    {
        var gap = 8f * scale;
        var minimum = 240f * scale;
        var columns = (int)MathF.Floor((availableWidth + gap) / (minimum + gap));
        return Math.Clamp(columns, 1, 3);
    }

    public static bool IncludeMod(AppearanceModContribution mod, AppearancePresentationOptions options)
    {
        if (!options.ShowCandidateContributions && mod.Confidence == AppearanceConfidence.Candidate) return false;
        if (!options.ShowSharedOrIndirect && mod.Relationship != AppearanceResourceRelationship.Direct) return false;
        return true;
    }

    public static AppearanceModListProjection ProjectMods(
        CharacterAppearanceSnapshot snapshot,
        IEnumerable<AppearanceModContribution> mods,
        AppearancePresentationOptions options,
        AppearanceSubjectReference? context = null)
    {
        var source = mods.ToArray();
        var visible = source.Where(m => IncludeMod(m, options)).ToArray();
        var projected = visible.Select(m => ProjectMod(snapshot, m, options, context)).ToArray();
        return new AppearanceModListProjection(projected, source.Length - visible.Length);
    }

    public static AppearanceModPresentation ProjectMod(
        CharacterAppearanceSnapshot snapshot,
        AppearanceModContribution mod,
        AppearancePresentationOptions options,
        AppearanceSubjectReference? context = null)
    {
        var resources = AllResources(snapshot)
            .Where(r => string.Equals(r.ModKey, mod.ModKey, StringComparison.Ordinal) || mod.ResourceIds.Contains(r.Id, StringComparer.Ordinal))
            .Where(r => context == null || ResourceMatchesSubject(r, context.Value))
            .Select(ProjectResource)
            .OrderBy(r => r.Category)
            .ThenBy(r => r.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var groups = resources.GroupBy(r => r.Category)
            .OrderBy(g => CategoryOrder(g.Key))
            .Select(g => new AppearanceResourceGroupPresentation(g.Key, g.ToArray()))
            .ToArray();
        var configuredOptions = options.ShowConfiguredOptions
            ? mod.ConfiguredOptions
            : new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        return new AppearanceModPresentation(mod.ModKey, mod.ModDirectory, mod.DisplayName, mod.Confidence,
            mod.Relationship, mod.Status, mod.Slots, mod.SubjectsOrEmpty, mod.Categories,
            configuredOptions, mod.Priority, mod.Enabled, mod.Inherited, mod.Temporary,
            mod.Evidence, groups, resources.Length);
    }

    public static IReadOnlyList<AppearanceSubjectPresentation> ProjectAppearanceSubjects(
        CharacterAppearanceSnapshot snapshot,
        AppearancePresentationOptions options)
    {
        var subjects = new Dictionary<string, SubjectBuilder>(StringComparer.Ordinal);
        foreach (var value in snapshot.Customization)
        {
            var subject = SubjectForCustomization(value);
            if (subject.HasValue) Builder(subjects, subject.Value).Customization.Add(value);
        }
        foreach (var material in snapshot.UnassignedMaterialOverrides)
        {
            foreach (var subject in SubjectsForMaterial(material))
                Builder(subjects, subject).Materials.Add(material);
        }

        var allResources = AllResources(snapshot).ToArray();
        foreach (var resource in allResources)
        {
            var explicitSubjects = resource.SubjectsOrEmpty.Where(s => s.Kind != AppearanceSubjectKind.Equipment).ToArray();
            if (explicitSubjects.Length == 0)
            {
                var fallback = resource.Relationship == AppearanceResourceRelationship.Unassigned
                    ? AppearanceSubjectReference.Of(AppearanceSubjectKind.Unassigned)
                    : AppearanceSubjectReference.Of(AppearanceSubjectKind.Shared);
                Builder(subjects, fallback).Resources.Add(resource);
            }
            else
            {
                foreach (var subject in explicitSubjects)
                    Builder(subjects, subject).Resources.Add(resource);
            }
        }

        foreach (var mod in snapshot.ModContributions)
        {
            var modSubjects = mod.SubjectsOrEmpty.Where(s => s.Kind != AppearanceSubjectKind.Equipment).ToArray();
            if (modSubjects.Length == 0)
            {
                if (mod.Relationship == AppearanceResourceRelationship.Unassigned)
                    Builder(subjects, AppearanceSubjectReference.Of(AppearanceSubjectKind.Unassigned)).Mods.Add(mod);
                else if (mod.Relationship == AppearanceResourceRelationship.Shared)
                    Builder(subjects, AppearanceSubjectReference.Of(AppearanceSubjectKind.Shared)).Mods.Add(mod);
            }
            else
            {
                foreach (var subject in modSubjects)
                    Builder(subjects, subject).Mods.Add(mod);
            }
        }

        if (!string.IsNullOrEmpty(snapshot.CustomizePlusData) || !string.IsNullOrEmpty(snapshot.HeelsData))
        {
            var scaling = Builder(subjects, AppearanceSubjectReference.Of(AppearanceSubjectKind.ScalingAndPositioning));
            scaling.IntegrationSummary = "Customize+: " + (snapshot.CustomizePlusData != null ? "active data reported" : "no active data")
                + " · SimpleHeels: " + (snapshot.HeelsData != null ? "active offset reported" : "no active offset");
        }

        return subjects.Values.Select(b =>
        {
            var mods = ProjectMods(snapshot, b.Mods, options, b.Subject);
            var resourceCount = b.Resources.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count();
            return new AppearanceSubjectPresentation(b.Subject, AppearanceSubjectInfo.Label(b.Subject),
                b.Customization, b.Materials, mods, resourceCount, b.IntegrationSummary);
        }).Where(s => s.Customization.Count != 0 || s.MaterialOverrides.Count != 0 || s.Mods.Mods.Count != 0 || s.ResourceCount != 0 || s.IntegrationSummary != null)
          .OrderBy(s => SubjectOrder(s.Subject.Kind))
          .ThenBy(s => s.Label, StringComparer.Ordinal)
          .ToArray();
    }

    public static IReadOnlyList<AppearanceResourceContribution> AllResources(CharacterAppearanceSnapshot snapshot)
    {
        var result = new Dictionary<string, AppearanceResourceContribution>(StringComparer.Ordinal);
        var source = snapshot.AppearanceResourcesOrEmpty.Count != 0
            ? snapshot.AppearanceResourcesOrEmpty
            : snapshot.Equipment.SelectMany(e => e.Resources).Concat(snapshot.SharedResources).ToArray();
        foreach (var resource in source)
            result.TryAdd(resource.Id, resource);
        return result.Values.ToArray();
    }

    public static bool ResourceMatchesSubject(AppearanceResourceContribution resource, AppearanceSubjectReference subject)
    {
        if (subject.Kind == AppearanceSubjectKind.Equipment)
            return resource.Slots.Contains(subject.EquipmentSlot);
        if (subject.Kind == AppearanceSubjectKind.Shared)
            return resource.Relationship == AppearanceResourceRelationship.Shared || resource.SubjectsOrEmpty.Any(s => s.Kind == AppearanceSubjectKind.Shared);
        if (subject.Kind == AppearanceSubjectKind.Unassigned)
            return resource.Relationship == AppearanceResourceRelationship.Unassigned || resource.SubjectsOrEmpty.Count == 0;
        return resource.SubjectsOrEmpty.Any(s => string.Equals(s.Key, subject.Key, StringComparison.Ordinal));
    }

    public static AppearanceSubjectReference? SubjectForCustomization(CustomizationValue value)
    {
        if (string.Equals(value.Group, "Visibility", StringComparison.Ordinal)) return AppearanceSubjectReference.Of(AppearanceSubjectKind.Visibility);
        if (string.Equals(value.Group, "Advanced parameters", StringComparison.Ordinal)) return AppearanceSubjectReference.Of(AppearanceSubjectKind.ScalingAndPositioning);
        if (string.Equals(value.Group, "Hair", StringComparison.Ordinal)) return AppearanceSubjectReference.Of(AppearanceSubjectKind.Hair);
        if (string.Equals(value.Group, "Face", StringComparison.Ordinal)) return AppearanceSubjectReference.Of(AppearanceSubjectKind.Face);
        if (string.Equals(value.Group, "Eyes", StringComparison.Ordinal)) return AppearanceSubjectReference.Of(AppearanceSubjectKind.Eyes);
        if (string.Equals(value.Group, "Makeup and markings", StringComparison.Ordinal)) return AppearanceSubjectReference.Of(AppearanceSubjectKind.MakeupAndMarkings);
        if (string.Equals(value.Key, "SkinColor", StringComparison.Ordinal)) return AppearanceSubjectReference.Of(AppearanceSubjectKind.Skin);
        if (string.Equals(value.Group, "Body and skin", StringComparison.Ordinal) || value.Key is "Race" or "Gender" or "Tribe" or "BodyType" or "Height" or "BustSize")
            return AppearanceSubjectReference.Of(AppearanceSubjectKind.BodyAppearance);
        return null;
    }

    public static IEnumerable<AppearanceSubjectReference> SubjectsForMaterial(AppearanceMaterialOverride material)
    {
        if (material.DrawObjectType == 1)
        {
            if (material.SlotIndex == 10) yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.Hair);
            else if (material.SlotIndex == 11) yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.Face);
            else if (material.SlotIndex == 12) yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.EarsOrTail);
            else if (material.SlotIndex == 15) yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.BodyAppearance);
        }
    }

    private static AppearanceResourcePresentation ProjectResource(AppearanceResourceContribution resource)
        => new(resource.Id, ResourceLabel(resource), resource.Category, resource.GamePaths, resource.ActualPath,
            resource.Relationship, resource.Evidence, resource.SubjectsOrEmpty,
            resource.ResourceType, resource.ResourceName, resource.ParentNamesOrEmpty);

    public static string ResourceLabel(AppearanceResourceContribution resource)
    {
        var path = resource.GamePaths.FirstOrDefault() ?? resource.ActualPath;
        var file = Path.GetFileName(path);
        var lower = path.ToLowerInvariant();
        if (lower.EndsWith("_d.tex", StringComparison.Ordinal)) return "Diffuse map";
        if (lower.EndsWith("_n.tex", StringComparison.Ordinal)) return "Normal map";
        if (lower.EndsWith("_m.tex", StringComparison.Ordinal)) return "Mask map";
        if (lower.EndsWith("_i.tex", StringComparison.Ordinal)) return "Index map";
        if (resource.Category == AppearanceResourceCategory.Model) return string.IsNullOrWhiteSpace(file) ? "Equipment model" : file;
        if (!string.IsNullOrWhiteSpace(resource.ResourceName) && !resource.ResourceName.StartsWith("Model #", StringComparison.OrdinalIgnoreCase))
            return resource.ResourceName;
        return string.IsNullOrWhiteSpace(file) ? resource.Category + " resource" : file;
    }

    private static int CategoryOrder(AppearanceResourceCategory category) => category switch
    {
        AppearanceResourceCategory.Model => 0,
        AppearanceResourceCategory.Material => 1,
        AppearanceResourceCategory.Texture => 2,
        AppearanceResourceCategory.Skeleton => 3,
        AppearanceResourceCategory.Physics => 4,
        AppearanceResourceCategory.Metadata => 5,
        AppearanceResourceCategory.Shader => 6,
        AppearanceResourceCategory.Animation => 7,
        _ => 9
    };

    private static int SubjectOrder(AppearanceSubjectKind kind) => kind switch
    {
        AppearanceSubjectKind.Hair => 0,
        AppearanceSubjectKind.Face => 1,
        AppearanceSubjectKind.Eyes => 2,
        AppearanceSubjectKind.Skin => 3,
        AppearanceSubjectKind.BodyAppearance => 4,
        AppearanceSubjectKind.MakeupAndMarkings => 5,
        AppearanceSubjectKind.Ears => 6,
        AppearanceSubjectKind.Tail => 7,
        AppearanceSubjectKind.EarsOrTail => 8,
        AppearanceSubjectKind.Visibility => 9,
        AppearanceSubjectKind.ScalingAndPositioning => 10,
        AppearanceSubjectKind.Shared => 11,
        AppearanceSubjectKind.Unassigned => 12,
        _ => 20
    };

    private static SubjectBuilder Builder(Dictionary<string, SubjectBuilder> subjects, AppearanceSubjectReference subject)
    {
        if (!subjects.TryGetValue(subject.Key, out var builder))
        {
            builder = new SubjectBuilder(subject);
            subjects[subject.Key] = builder;
        }
        return builder;
    }

    private sealed class SubjectBuilder(AppearanceSubjectReference subject)
    {
        public AppearanceSubjectReference Subject { get; } = subject;
        public List<CustomizationValue> Customization { get; } = [];
        public List<AppearanceMaterialOverride> Materials { get; } = [];
        public List<AppearanceModContribution> Mods { get; } = [];
        public List<AppearanceResourceContribution> Resources { get; } = [];
        public string? IntegrationSummary { get; set; }
    }
}
