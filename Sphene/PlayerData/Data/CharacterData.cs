using Sphene.API.Data;

using Sphene.API.Data.Enum;

namespace Sphene.PlayerData.Data;

public class CharacterData
{
    public Dictionary<ObjectKind, string> CustomizePlusScale { get; set; } = [];
    public Dictionary<ObjectKind, HashSet<FileReplacement>> FileReplacements { get; set; } = [];
    public Dictionary<ObjectKind, string> GlamourerString { get; set; } = [];
    public string HeelsData { get; set; } = string.Empty;
    public string HonorificData { get; set; } = string.Empty;
    public string ManipulationString { get; set; } = string.Empty;
    public string MoodlesData { get; set; } = string.Empty;
    public string PetNamesData { get; set; } = string.Empty;
    public string BypassEmoteData { get; set; } = string.Empty; // Kept for internal use, not sent to API
    public bool HasBypassEmote { get; set; } = false;
    public uint MinionOrMountTypeId { get; set; } = 0;
    public bool MinionOrMountIsMount { get; set; } = false;

    public void SetFragment(ObjectKind kind, CharacterDataFragment? fragment)
    {
        if (kind == ObjectKind.Player)
        {
            var playerFragment = (fragment as CharacterDataFragmentPlayer);
            HeelsData = playerFragment?.HeelsData ?? string.Empty;
            HonorificData = playerFragment?.HonorificData ?? string.Empty;
            ManipulationString = playerFragment?.ManipulationString ?? string.Empty;
            MoodlesData = playerFragment?.MoodlesData ?? string.Empty;
            PetNamesData = playerFragment?.PetNamesData ?? string.Empty;
            BypassEmoteData = playerFragment?.BypassEmoteData ?? string.Empty;
            HasBypassEmote = !string.IsNullOrEmpty(BypassEmoteData);
        }

        if (fragment is null)
        {
            CustomizePlusScale.Remove(kind);
            FileReplacements.Remove(kind);
            GlamourerString.Remove(kind);
            if (kind == ObjectKind.MinionOrMount)
            {
                MinionOrMountTypeId = 0;
                MinionOrMountIsMount = false;
            }
        }
        else
        {
            CustomizePlusScale[kind] = fragment.CustomizePlusScale;
            FileReplacements[kind] = fragment.FileReplacements;
            GlamourerString[kind] = fragment.GlamourerString;
            if (kind == ObjectKind.MinionOrMount)
            {
                MinionOrMountTypeId = fragment.MinionOrMountTypeId;
                MinionOrMountIsMount = fragment.MinionOrMountIsMount;
            }
        }
    }

    public API.Data.CharacterData ToAPI()
    {
        Dictionary<ObjectKind, List<FileReplacementData>> fileReplacements = FileReplacements
            .OrderBy(k => k.Key)
            .ToDictionary(k => k.Key, k => CreateCanonicalFileReplacementList(k.Value));

        return new API.Data.CharacterData()
        {
            FileReplacements = fileReplacements,
            GlamourerData = GlamourerString.OrderBy(d => d.Key).ToDictionary(d => d.Key, d => d.Value),
            ManipulationData = ManipulationString,
            HeelsData = HeelsData,
            CustomizePlusData = CustomizePlusScale.OrderBy(d => d.Key).ToDictionary(d => d.Key, d => d.Value),
            HonorificData = HonorificData,
            MoodlesData = MoodlesData,
            PetNamesData = PetNamesData,
            HasBypassEmote = HasBypassEmote,
            MinionOrMountTypeId = MinionOrMountTypeId,
            MinionOrMountIsMount = MinionOrMountIsMount
        };
    }

    private static List<FileReplacementData> CreateCanonicalFileReplacementList(HashSet<FileReplacement> replacements)
    {
        return replacements
            .Where(f => f.HasFileReplacement && !f.IsFileSwap)
            .GroupBy(f => f.Hash, StringComparer.OrdinalIgnoreCase)
            .Select(g => new FileReplacementData()
            {
                GamePaths = g.SelectMany(f => f.GamePaths).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.Ordinal).ToArray(),
                Hash = g.First().Hash,
                IsActive = g.Any(f => f.IsActive),
            })
            .Concat(replacements.Where(f => f.IsFileSwap).Select(f => f.ToFileReplacementDto()))
            .OrderBy(f => f.Hash, StringComparer.Ordinal)
            .ThenBy(f => f.FileSwapPath, StringComparer.Ordinal)
            .ThenBy(f => string.Join('\u001f', f.GamePaths.OrderBy(p => p, StringComparer.Ordinal)), StringComparer.Ordinal)
            .ToList();
    }

}
