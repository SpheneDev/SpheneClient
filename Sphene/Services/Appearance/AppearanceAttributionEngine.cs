#pragma warning disable MA0048 // Appearance contracts intentionally live in cohesive model files.
namespace Sphene.Services.Appearance;

public sealed record AppearanceObservedResource(
    IReadOnlyList<string> GamePaths,
    string ActualPath,
    string ResourceType,
    string? Name,
    IReadOnlyList<string> ParentNames);

public sealed record AppearanceAttributionInput(
    string? ModRootDirectory,
    IReadOnlyDictionary<string, AppearanceModSettings> ModSettings,
    IReadOnlyList<AppearanceObservedResource> Resources);

public static class AppearanceAttributionEngine
{
    public static (IReadOnlyList<AppearanceResourceContribution> Resources,
        IReadOnlyList<AppearanceModContribution> Mods,
        IReadOnlyList<AppearanceResourceContribution> Shared) Attribute(AppearanceAttributionInput input)
    {
        var resources = new List<AppearanceResourceContribution>();
        var shared = new List<AppearanceResourceContribution>();
        foreach (var observed in input.Resources)
        {
            var normalizedGamePaths = observed.GamePaths.Select(AppearancePathUtility.NormalizePath)
                .Where(p => p.Length != 0).Distinct(StringComparer.Ordinal).ToArray();
            var actual = AppearancePathUtility.NormalizeFileSystemPath(observed.ActualPath);
            var pathEvidence = normalizedGamePaths.Concat([actual]).ToArray();
            var slots = InferSlots(observed, pathEvidence).ToArray();
            var category = AppearancePathUtility.CategoryFromPath(normalizedGamePaths.FirstOrDefault() ?? actual);
            var subjects = InferSubjects(observed, pathEvidence, slots, category).ToArray();
            var directSubjectCount = subjects.Where(s => s.Kind != AppearanceSubjectKind.Shared)
                .Select(s => s.Key).Distinct(StringComparer.Ordinal).Count();
            var relationship = directSubjectCount == 0
                ? subjects.Any(s => s.Kind == AppearanceSubjectKind.Shared) || IsGenerallyShared(pathEvidence, category)
                    ? AppearanceResourceRelationship.Shared
                    : AppearanceResourceRelationship.Unassigned
                : directSubjectCount > 1 || slots.Length > 1 || IsGenerallyShared(pathEvidence, category)
                    ? AppearanceResourceRelationship.Shared
                    : AppearanceResourceRelationship.Direct;
            AppearancePathUtility.TryGetRelativeModDirectory(actual, input.ModRootDirectory ?? string.Empty, out var modDirectory);
            if (modDirectory.Length == 0) modDirectory = null;
            var id = StableResourceId(normalizedGamePaths, actual);
            var evidence = BuildEvidence(observed, slots, subjects, modDirectory);
            var contribution = new AppearanceResourceContribution(id, normalizedGamePaths, actual, category, slots,
                relationship, modDirectory, evidence, observed.ResourceType, observed.Name,
                observed.ParentNames.ToArray(), subjects);
            if (relationship == AppearanceResourceRelationship.Unassigned || relationship == AppearanceResourceRelationship.Shared)
                shared.Add(contribution);
            else
                resources.Add(contribution);
        }

        var all = resources.Concat(shared).ToArray();
        var mods = BuildMods(input.ModSettings, all);
        return (resources, mods, shared);
    }

    private static string StableResourceId(IReadOnlyList<string> gamePaths, string actual)
    {
        unchecked
        {
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            var hash = offset;
            foreach (var c in string.Join('\n', gamePaths) + "\n" + actual)
            {
                hash ^= c;
                hash *= prime;
            }
            return "r" + hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static IReadOnlyList<AppearanceModContribution> BuildMods(
        IReadOnlyDictionary<string, AppearanceModSettings> settings,
        IReadOnlyList<AppearanceResourceContribution> resources)
    {
        var settingsByKey = new Dictionary<string, AppearanceModSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in settings)
            settingsByKey.TryAdd(AppearancePathUtility.NormalizePath(kvp.Key), kvp.Value);

        var result = new List<AppearanceModContribution>();
        foreach (var group in resources.Where(r => !string.IsNullOrEmpty(r.ModDirectory))
                     .GroupBy(r => r.ModKey, StringComparer.Ordinal))
        {
            var hasSettings = settingsByKey.TryGetValue(group.Key, out var modSettings);
            var canonicalDirectory = hasSettings ? modSettings!.Directory : group.First().ModDirectory!;
            var displayName = hasSettings ? modSettings!.DisplayName : canonicalDirectory;
            var slots = group.SelectMany(r => r.Slots).Distinct().OrderBy(s => s.ToString(), StringComparer.Ordinal).ToArray();
            var subjects = group.SelectMany(r => r.SubjectsOrEmpty)
                .GroupBy(s => s.Key, StringComparer.Ordinal)
                .Select(g => g.First())
                .OrderBy(s => AppearanceSubjectInfo.Label(s), StringComparer.Ordinal)
                .ToArray();
            var categories = group.Select(r => r.Category).Where(c => c != AppearanceResourceCategory.Other).Distinct().ToArray();
            var directCount = group.Count(r => r.Relationship == AppearanceResourceRelationship.Direct);
            var confidence = directCount > 0 && group.Any(r => r.SubjectsOrEmpty.Count(s => s.Kind != AppearanceSubjectKind.Shared) == 1)
                ? AppearanceConfidence.Confirmed
                : directCount > 0
                    ? AppearanceConfidence.Likely
                    : AppearanceConfidence.Candidate;
            var overlapping = group.SelectMany(r => r.GamePaths)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .GroupBy(path => path, StringComparer.Ordinal)
                .Where(g => resources.Where(r => r.GamePaths.Contains(g.Key, StringComparer.Ordinal)).Select(x => x.ModKey).Distinct(StringComparer.Ordinal).Count() > 1)
                .ToArray();
            var status = !hasSettings ? AppearanceContributionStatus.Unknown : overlapping.Any() ? AppearanceContributionStatus.PossibleConflict : AppearanceContributionStatus.Observed;
            var evidence = group.Select(r => r.Evidence).Where(e => !string.IsNullOrEmpty(e)).Cast<string>().Distinct(StringComparer.Ordinal).Take(12).ToList();
            if (!hasSettings) evidence.Insert(0, "mod directory identified from the resolved path; collection settings unavailable");
            var relationship = group.All(r => r.Relationship == AppearanceResourceRelationship.Unassigned)
                ? AppearanceResourceRelationship.Unassigned
                : group.Any(r => r.Relationship is AppearanceResourceRelationship.Shared or AppearanceResourceRelationship.Indirect)
                    ? AppearanceResourceRelationship.Shared
                    : AppearanceResourceRelationship.Direct;
            result.Add(new AppearanceModContribution(canonicalDirectory, displayName, confidence,
                relationship, status, slots, categories,
                hasSettings ? modSettings!.Options : new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal),
                hasSettings ? modSettings!.Priority : 0, hasSettings && modSettings!.Enabled,
                hasSettings && modSettings!.Inherited, hasSettings && modSettings!.Temporary,
                evidence, group.Select(r => r.Id).ToArray(), subjects));
        }

        return result.OrderByDescending(m => m.Confidence).ThenBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string? BuildEvidence(AppearanceObservedResource observed, AppearanceEquipmentSlot[] slots,
        IReadOnlyList<AppearanceSubjectReference> subjects, string? modDirectory)
    {
        var parts = new List<string>();
        if (slots.Length != 0) parts.Add("equipment slot inferred from " + string.Join("/", slots.Select(AppearanceSlotInfo.Label)));
        var nonEquipment = subjects.Where(s => s.Kind != AppearanceSubjectKind.Equipment).ToArray();
        if (nonEquipment.Length != 0) parts.Add("appearance subject inferred from " + string.Join("/", nonEquipment.Select(AppearanceSubjectInfo.Label).Distinct(StringComparer.Ordinal)));
        if (!string.IsNullOrEmpty(observed.Name)) parts.Add("resource node " + observed.Name);
        if (observed.ParentNames.Count != 0) parts.Add("hierarchy " + string.Join(" > ", observed.ParentNames.TakeLast(3)));
        if (modDirectory != null) parts.Add("resolved path inside mod directory");
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private static bool IsGenerallyShared(string[] paths, AppearanceResourceCategory category)
    {
        if (category is AppearanceResourceCategory.Skeleton or AppearanceResourceCategory.Shader or AppearanceResourceCategory.Physics or AppearanceResourceCategory.Animation)
            return true;
        return paths.Any(p => p.Contains("/common/", StringComparison.Ordinal) || p.Contains("/share/", StringComparison.Ordinal));
    }

    private static IEnumerable<AppearanceSubjectReference> InferSubjects(AppearanceObservedResource resource,
        string[] normalizedPaths, IReadOnlyList<AppearanceEquipmentSlot> slots, AppearanceResourceCategory category)
    {
        var found = new Dictionary<string, AppearanceSubjectReference>(StringComparer.Ordinal);
        foreach (var slot in slots)
            found[AppearanceSubjectReference.Equipment(slot).Key] = AppearanceSubjectReference.Equipment(slot);
        foreach (var path in normalizedPaths)
            foreach (var subject in SubjectsFromPath(path))
                found[subject.Key] = subject;
        foreach (var name in resource.ParentNames.Concat(resource.Name is null ? [] : [resource.Name]))
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            foreach (var subject in SubjectsFromNodeName(name))
                found[subject.Key] = subject;
        }
        if (found.Count == 0 && IsGenerallyShared(normalizedPaths, category))
            found[AppearanceSubjectReference.Of(AppearanceSubjectKind.Shared).Key] = AppearanceSubjectReference.Of(AppearanceSubjectKind.Shared);
        return found.Values;
    }

    public static IEnumerable<AppearanceSubjectReference> SubjectsFromPath(string normalizedPath)
    {
        var p = AppearancePathUtility.NormalizePath(normalizedPath);
        if (p.Length == 0) yield break;
        var equipmentContext = p.Contains("/equipment/", StringComparison.Ordinal) || p.Contains("/weapon/", StringComparison.Ordinal);
        if (!equipmentContext)
        {
            if (p.Contains("/obj/hair/", StringComparison.Ordinal) || p.Contains("/hair/", StringComparison.Ordinal) || p.Contains("_hair", StringComparison.Ordinal))
                yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.Hair);
            if (p.Contains("/obj/face/", StringComparison.Ordinal) || p.Contains("/face/", StringComparison.Ordinal) || p.Contains("_face", StringComparison.Ordinal))
                yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.Face);
            if (p.Contains("/obj/eye/", StringComparison.Ordinal) || p.Contains("/eye/", StringComparison.Ordinal) || p.Contains("iris", StringComparison.Ordinal) || p.Contains("_eye", StringComparison.Ordinal))
                yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.Eyes);
            if (p.Contains("facepaint", StringComparison.Ordinal) || p.Contains("face_paint", StringComparison.Ordinal) || p.Contains("decal", StringComparison.Ordinal) || p.Contains("tattoo", StringComparison.Ordinal))
                yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.MakeupAndMarkings);
            if (p.Contains("/obj/tail/", StringComparison.Ordinal) || p.Contains("_tail", StringComparison.Ordinal))
                yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.Tail);
            if (p.Contains("/obj/ear/", StringComparison.Ordinal) || p.Contains("_ears", StringComparison.Ordinal))
                yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.Ears);
            if (p.Contains("/skin/", StringComparison.Ordinal) || p.Contains("_skin", StringComparison.Ordinal))
                yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.Skin);
            if (p.Contains("/obj/body/", StringComparison.Ordinal) || p.Contains("/body/b", StringComparison.Ordinal))
                yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.BodyAppearance);
        }
        if (p.Contains("/common/", StringComparison.Ordinal) || p.Contains("/share/", StringComparison.Ordinal))
            yield return AppearanceSubjectReference.Of(AppearanceSubjectKind.Shared);
    }

    public static IEnumerable<AppearanceSubjectReference> SubjectsFromNodeName(string name)
    {
        if (!name.StartsWith("Model #", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("IMC #", StringComparison.OrdinalIgnoreCase)) yield break;
        var digits = new string(name.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
        if (!int.TryParse(digits, out var index)) yield break;
        var subject = index switch
        {
            10 => AppearanceSubjectReference.Of(AppearanceSubjectKind.Hair),
            11 => AppearanceSubjectReference.Of(AppearanceSubjectKind.Face),
            12 => AppearanceSubjectReference.Of(AppearanceSubjectKind.EarsOrTail),
            15 => AppearanceSubjectReference.Of(AppearanceSubjectKind.BodyAppearance),
            _ => default
        };
        if (subject.Kind != default || index is 10 or 11 or 12 or 15) yield return subject;
    }

    public static IEnumerable<AppearanceEquipmentSlot> InferSlots(AppearanceObservedResource resource, string[] normalizedPaths)
    {
        var found = new HashSet<AppearanceEquipmentSlot>();
        foreach (var path in normalizedPaths)
        {
            foreach (var slot in SlotsFromPath(path)) found.Add(slot);
        }

        foreach (var name in resource.ParentNames.Concat(resource.Name is null ? [] : [resource.Name]))
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            foreach (var slot in SlotsFromNodeName(name)) found.Add(slot);
        }

        return found;
    }

    public static IEnumerable<AppearanceEquipmentSlot> SlotsFromPath(string normalizedPath)
    {
        var p = AppearancePathUtility.NormalizePath(normalizedPath);
        if (p.Length == 0) yield break;
        if (p.Contains("/weapon/", StringComparison.Ordinal))
        {
            // Weapon paths do not reliably encode handedness. Node hierarchy supplies this where available.
            yield return AppearanceEquipmentSlot.MainHand;
            yield break;
        }

        if (!p.Contains("/equipment/", StringComparison.Ordinal)) yield break;
        if (p.Contains("_head", StringComparison.Ordinal) || p.Contains("/head/", StringComparison.Ordinal)) yield return AppearanceEquipmentSlot.Head;
        if (p.Contains("_body", StringComparison.Ordinal) || p.Contains("/body/", StringComparison.Ordinal) || p.Contains("_top", StringComparison.Ordinal)) yield return AppearanceEquipmentSlot.Body;
        if (p.Contains("_hand", StringComparison.Ordinal) || p.Contains("_hands", StringComparison.Ordinal) || p.Contains("_glv", StringComparison.Ordinal)) yield return AppearanceEquipmentSlot.Hands;
        if (p.Contains("_leg", StringComparison.Ordinal) || p.Contains("_legs", StringComparison.Ordinal) || p.Contains("_dwn", StringComparison.Ordinal)) yield return AppearanceEquipmentSlot.Legs;
        if (p.Contains("_feet", StringComparison.Ordinal) || p.Contains("_foot", StringComparison.Ordinal) || p.Contains("_sho", StringComparison.Ordinal)) yield return AppearanceEquipmentSlot.Feet;
        if (p.Contains("_ear", StringComparison.Ordinal)) yield return AppearanceEquipmentSlot.Earrings;
        if (p.Contains("_neck", StringComparison.Ordinal)) yield return AppearanceEquipmentSlot.Necklace;
        if (p.Contains("_wrist", StringComparison.Ordinal)) yield return AppearanceEquipmentSlot.Bracelets;
        if (p.Contains("_ring", StringComparison.Ordinal) || p.Contains("_finger", StringComparison.Ordinal))
        {
            yield return AppearanceEquipmentSlot.LeftRing;
            yield return AppearanceEquipmentSlot.RightRing;
        }
        if (p.Contains("glasses", StringComparison.Ordinal) || p.Contains("facewear", StringComparison.Ordinal)) yield return AppearanceEquipmentSlot.Facewear;
    }

    public static IEnumerable<AppearanceEquipmentSlot> SlotsFromNodeName(string name)
    {
        if (name.StartsWith("Weapon #0", StringComparison.OrdinalIgnoreCase)) yield return AppearanceEquipmentSlot.MainHand;
        if (name.StartsWith("Weapon #1", StringComparison.OrdinalIgnoreCase)) yield return AppearanceEquipmentSlot.OffHand;
        if (!name.StartsWith("Model #", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("IMC #", StringComparison.OrdinalIgnoreCase)) yield break;
        var digits = new string(name.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
        if (!int.TryParse(digits, out var index)) yield break;
        var slot = index switch
        {
            0 => AppearanceEquipmentSlot.Head,
            1 => AppearanceEquipmentSlot.Body,
            2 => AppearanceEquipmentSlot.Hands,
            3 => AppearanceEquipmentSlot.Legs,
            4 => AppearanceEquipmentSlot.Feet,
            5 => AppearanceEquipmentSlot.Earrings,
            6 => AppearanceEquipmentSlot.Necklace,
            7 => AppearanceEquipmentSlot.Bracelets,
            8 => AppearanceEquipmentSlot.RightRing,
            9 => AppearanceEquipmentSlot.LeftRing,
            16 => AppearanceEquipmentSlot.Facewear,
            _ => AppearanceEquipmentSlot.Unknown
        };
        if (slot != AppearanceEquipmentSlot.Unknown) yield return slot;
    }
}
