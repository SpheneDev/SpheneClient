using Dalamud.Game.ClientState.Objects.Types;
using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.PlayerData.Handlers;
using Sphene.PlayerData.Pairs;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Sphene.Utils;

public static class VariousExtensions
{
    public static string ToByteString(this int bytes, bool addSuffix = true)
    {
        string[] suffix = ["B", "KiB", "MiB", "GiB", "TiB"];
        int i;
        double dblSByte = bytes;
        for (i = 0; i < suffix.Length && bytes >= 1024; i++, bytes /= 1024)
        {
            dblSByte = bytes / 1024.0;
        }

        return addSuffix ? $"{dblSByte:0.00} {suffix[i]}" : $"{dblSByte:0.00}";
    }

    public static string ToByteString(this long bytes, bool addSuffix = true)
    {
        string[] suffix = ["B", "KiB", "MiB", "GiB", "TiB"];
        int i;
        double dblSByte = bytes;
        for (i = 0; i < suffix.Length && bytes >= 1024; i++, bytes /= 1024)
        {
            dblSByte = bytes / 1024.0;
        }

        return addSuffix ? $"{dblSByte:0.00} {suffix[i]}" : $"{dblSByte:0.00}";
    }

    public static void CancelDispose(this CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
            cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // swallow it
        }
    }

    public static CancellationTokenSource CancelRecreate(this CancellationTokenSource? cts)
    {
        cts?.CancelDispose();
        return new CancellationTokenSource();
    }

    public static Dictionary<ObjectKind, HashSet<PlayerChanges>> CheckUpdatedData(this CharacterData newData, Guid applicationBase,
        CharacterData? oldData, ILogger logger, PairHandler cachedPlayer, bool forceApplyCustomization, bool forceApplyMods)
    {
        oldData ??= new();
        var charaDataToUpdate = new Dictionary<ObjectKind, HashSet<PlayerChanges>>();
        foreach (ObjectKind objectKind in Enum.GetValues<ObjectKind>())
        {
            charaDataToUpdate[objectKind] = [];
            oldData.FileReplacements.TryGetValue(objectKind, out var existingFileReplacements);
            newData.FileReplacements.TryGetValue(objectKind, out var newFileReplacements);
            oldData.GlamourerData.TryGetValue(objectKind, out var existingGlamourerData);
            newData.GlamourerData.TryGetValue(objectKind, out var newGlamourerData);

            bool hasNewButNotOldFileReplacements = newFileReplacements != null && existingFileReplacements == null;
            bool hasOldButNotNewFileReplacements = existingFileReplacements != null && newFileReplacements == null;

            bool hasNewButNotOldGlamourerData = newGlamourerData != null && existingGlamourerData == null;
            bool hasOldButNotNewGlamourerData = existingGlamourerData != null && newGlamourerData == null;

            bool hasNewAndOldFileReplacements = newFileReplacements != null && existingFileReplacements != null;
            bool hasNewAndOldGlamourerData = newGlamourerData != null && existingGlamourerData != null;

            if (hasNewButNotOldFileReplacements || hasOldButNotNewFileReplacements || hasNewButNotOldGlamourerData || hasOldButNotNewGlamourerData)
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Some new data arrived: NewButNotOldFiles:{hasNewButNotOldFileReplacements}," +
                    " OldButNotNewFiles:{hasOldButNotNewFileReplacements}, NewButNotOldGlam:{hasNewButNotOldGlamourerData}, OldButNotNewGlam:{hasOldButNotNewGlamourerData}) => {change}, {change2}",
                    applicationBase,
                    cachedPlayer, objectKind, hasNewButNotOldFileReplacements, hasOldButNotNewFileReplacements, hasNewButNotOldGlamourerData, hasOldButNotNewGlamourerData, PlayerChanges.ModFiles, PlayerChanges.Glamourer);
                if (hasNewButNotOldFileReplacements || hasOldButNotNewFileReplacements)
                {
                    charaDataToUpdate[objectKind].Add(PlayerChanges.ModFiles);
                    charaDataToUpdate[objectKind].Add(PlayerChanges.ForcedRedraw);
                }
                if (hasNewButNotOldGlamourerData || hasOldButNotNewGlamourerData)
                {
                    charaDataToUpdate[objectKind].Add(PlayerChanges.Glamourer);
                }
            }
            else
            {
                if (hasNewAndOldFileReplacements)
                {
                    bool listsAreEqual = oldData.FileReplacements[objectKind].SequenceEqual(newData.FileReplacements[objectKind], PlayerData.Data.FileReplacementDataComparer.Instance);
                    if (!listsAreEqual || forceApplyMods || forceApplyCustomization)
                    {
                        logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (FileReplacements not equal or forced) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.ModFiles);
                        charaDataToUpdate[objectKind].Add(PlayerChanges.ModFiles);
                        if (forceApplyMods || forceApplyCustomization || objectKind != ObjectKind.Player)
                        {
                            charaDataToUpdate[objectKind].Add(PlayerChanges.ForcedRedraw);
                        }
                        else
                        {
                            var existingFace = (existingFileReplacements ?? Enumerable.Empty<FileReplacementData>()).Where(g => g.GamePaths.Any(p => p.Contains("/face/", StringComparison.OrdinalIgnoreCase)))
                                .OrderBy(g => string.IsNullOrEmpty(g.Hash) ? g.FileSwapPath : g.Hash, StringComparer.OrdinalIgnoreCase).ToList();
                            var existingHair = (existingFileReplacements ?? Enumerable.Empty<FileReplacementData>()).Where(g => g.GamePaths.Any(p => p.Contains("/hair/", StringComparison.OrdinalIgnoreCase)))
                                .OrderBy(g => string.IsNullOrEmpty(g.Hash) ? g.FileSwapPath : g.Hash, StringComparer.OrdinalIgnoreCase).ToList();
                            var existingTail = (existingFileReplacements ?? Enumerable.Empty<FileReplacementData>()).Where(g => g.GamePaths.Any(p => p.Contains("/tail/", StringComparison.OrdinalIgnoreCase)))
                                .OrderBy(g => string.IsNullOrEmpty(g.Hash) ? g.FileSwapPath : g.Hash, StringComparer.OrdinalIgnoreCase).ToList();
                            var newFace = (newFileReplacements ?? Enumerable.Empty<FileReplacementData>()).Where(g => g.GamePaths.Any(p => p.Contains("/face/", StringComparison.OrdinalIgnoreCase)))
                                .OrderBy(g => string.IsNullOrEmpty(g.Hash) ? g.FileSwapPath : g.Hash, StringComparer.OrdinalIgnoreCase).ToList();
                            var newHair = (newFileReplacements ?? Enumerable.Empty<FileReplacementData>()).Where(g => g.GamePaths.Any(p => p.Contains("/hair/", StringComparison.OrdinalIgnoreCase)))
                                .OrderBy(g => string.IsNullOrEmpty(g.Hash) ? g.FileSwapPath : g.Hash, StringComparer.OrdinalIgnoreCase).ToList();
                            var newTail = (newFileReplacements ?? Enumerable.Empty<FileReplacementData>()).Where(g => g.GamePaths.Any(p => p.Contains("/tail/", StringComparison.OrdinalIgnoreCase)))
                                .OrderBy(g => string.IsNullOrEmpty(g.Hash) ? g.FileSwapPath : g.Hash, StringComparer.OrdinalIgnoreCase).ToList();
                            var existingTransients = (existingFileReplacements ?? Enumerable.Empty<FileReplacementData>()).Where(HasResidentNonModelPath)
                                .OrderBy(g => string.IsNullOrEmpty(g.Hash) ? g.FileSwapPath : g.Hash, StringComparer.OrdinalIgnoreCase).ToList();
                            var newTransients = (newFileReplacements ?? Enumerable.Empty<FileReplacementData>()).Where(HasResidentNonModelPath)
                                .OrderBy(g => string.IsNullOrEmpty(g.Hash) ? g.FileSwapPath : g.Hash, StringComparer.OrdinalIgnoreCase).ToList();

                            logger.LogTrace("[BASE-{appbase}] ExistingFace: {of}, NewFace: {fc}; ExistingHair: {eh}, NewHair: {nh}; ExistingTail: {et}, NewTail: {nt}; ExistingTransient: {etr}, NewTransient: {ntr}", applicationBase,
                                existingFace.Count, newFace.Count, existingHair.Count, newHair.Count, existingTail.Count, newTail.Count, existingTransients.Count, newTransients.Count);

                            var differentFace = !existingFace.SequenceEqual(newFace, PlayerData.Data.FileReplacementDataComparer.Instance);
                            var differentHair = !existingHair.SequenceEqual(newHair, PlayerData.Data.FileReplacementDataComparer.Instance);
                            var differentTail = !existingTail.SequenceEqual(newTail, PlayerData.Data.FileReplacementDataComparer.Instance);
                            var differenTransients = !existingTransients.SequenceEqual(newTransients, PlayerData.Data.FileReplacementDataComparer.Instance);
                            if (differentFace || differentHair || differentTail || differenTransients)
                            {
                                logger.LogDebug("[BASE-{appbase}] Different Subparts: Face: {face}, Hair: {hair}, Tail: {tail}, Transients: {transients} => {change} | {diffDetail}", applicationBase,
                                    differentFace, differentHair, differentTail, differenTransients, PlayerChanges.ForcedRedraw,
                                    differenTransients ? DescribeReplacementDiff(existingTransients, newTransients) : string.Empty);
                                charaDataToUpdate[objectKind].Add(PlayerChanges.ForcedRedraw);
                            }
                            else if (!listsAreEqual)
                            {
                                // the file sets differ but only in playback-resolved leaf entries
                                // (scd/avfx/atex) or not at all - log the noise shape once per
                                // application so sender-side flapping stays attributable without
                                // ever redrawing the object for it.
                                logger.LogDebug("[BASE-{appbase}] File replacements differ without redraw-relevant subparts for {object}/{kind} | {diffDetail}", applicationBase,
                                    cachedPlayer, objectKind,
                                    DescribeReplacementDiff(
                                        (existingFileReplacements ?? Enumerable.Empty<FileReplacementData>()).OrderBy(g => string.IsNullOrEmpty(g.Hash) ? g.FileSwapPath : g.Hash, StringComparer.OrdinalIgnoreCase).ToList(),
                                        (newFileReplacements ?? Enumerable.Empty<FileReplacementData>()).OrderBy(g => string.IsNullOrEmpty(g.Hash) ? g.FileSwapPath : g.Hash, StringComparer.OrdinalIgnoreCase).ToList()));
                            }
                        }
                    }
                }

                if (hasNewAndOldGlamourerData)
                {
                    bool glamourerDataDifferent = !string.Equals(oldData.GlamourerData[objectKind], newData.GlamourerData[objectKind], StringComparison.Ordinal);
                    if (glamourerDataDifferent || forceApplyCustomization)
                    {
                        logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Glamourer different or forced) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Glamourer);
                        charaDataToUpdate[objectKind].Add(PlayerChanges.Glamourer);
                    }
                }
                else if (forceApplyCustomization && newGlamourerData != null)
                {
                    logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Glamourer forced reapply) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Glamourer);
                    charaDataToUpdate[objectKind].Add(PlayerChanges.Glamourer);
                }
            }

            oldData.CustomizePlusData.TryGetValue(objectKind, out var oldCustomizePlusData);
            newData.CustomizePlusData.TryGetValue(objectKind, out var newCustomizePlusData);

            oldCustomizePlusData ??= string.Empty;
            newCustomizePlusData ??= string.Empty;

            bool customizeDataDifferent = !string.Equals(oldCustomizePlusData, newCustomizePlusData, StringComparison.Ordinal);
            if (customizeDataDifferent || (forceApplyCustomization && !string.IsNullOrEmpty(newCustomizePlusData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff customize data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Customize);
                charaDataToUpdate[objectKind].Add(PlayerChanges.Customize);
            }

            if (objectKind != ObjectKind.Player) continue;

            bool manipDataDifferent = !string.Equals(oldData.ManipulationData, newData.ManipulationData, StringComparison.Ordinal);
            if (manipDataDifferent || forceApplyMods || forceApplyCustomization)
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff manip data or forced) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.ModManip);
                charaDataToUpdate[objectKind].Add(PlayerChanges.ModManip);
            }

            bool heelsOffsetDifferent = !string.Equals(oldData.HeelsData, newData.HeelsData, StringComparison.Ordinal);
            if (heelsOffsetDifferent || (forceApplyCustomization && !string.IsNullOrEmpty(newData.HeelsData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff heels data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Heels);
                charaDataToUpdate[objectKind].Add(PlayerChanges.Heels);
            }

            bool honorificDataDifferent = !string.Equals(oldData.HonorificData, newData.HonorificData, StringComparison.Ordinal);
            if (honorificDataDifferent || (forceApplyCustomization && !string.IsNullOrEmpty(newData.HonorificData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff honorific data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Honorific);
                charaDataToUpdate[objectKind].Add(PlayerChanges.Honorific);
            }

            bool moodlesDataDifferent = !string.Equals(oldData.MoodlesData, newData.MoodlesData, StringComparison.Ordinal);
            if (moodlesDataDifferent || (forceApplyCustomization && !string.IsNullOrEmpty(newData.MoodlesData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff moodles data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.Moodles);
                charaDataToUpdate[objectKind].Add(PlayerChanges.Moodles);
            }

            bool petNamesDataDifferent = !string.Equals(oldData.PetNamesData, newData.PetNamesData, StringComparison.Ordinal);
            if (petNamesDataDifferent || (forceApplyCustomization && !string.IsNullOrEmpty(newData.PetNamesData)))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff petnames data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.PetNames);
                charaDataToUpdate[objectKind].Add(PlayerChanges.PetNames);
            }

            bool bypassEmoteDataDifferent = oldData.HasBypassEmote != newData.HasBypassEmote;
            if (bypassEmoteDataDifferent || (forceApplyCustomization && newData.HasBypassEmote))
            {
                logger.LogDebug("[BASE-{appBase}] Updating {object}/{kind} (Diff BypassEmote data) => {change}", applicationBase, cachedPlayer, objectKind, PlayerChanges.BypassEmote);
                charaDataToUpdate[objectKind].Add(PlayerChanges.BypassEmote);
            }
        }

        foreach (KeyValuePair<ObjectKind, HashSet<PlayerChanges>> data in charaDataToUpdate.ToList())
        {
            if (!data.Value.Any()) charaDataToUpdate.Remove(data.Key);
            else charaDataToUpdate[data.Key] = [.. data.Value.OrderByDescending(p => (int)p)];
        }

        return charaDataToUpdate;
    }

    public static T DeepClone<T>(this T obj)
    {
        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(obj))!;
    }

    public static unsafe int? ObjectTableIndex(this IGameObject? gameObject)
    {
        if (gameObject == null || gameObject.Address == IntPtr.Zero)
        {
            return null;
        }

        return ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)gameObject.Address)->ObjectIndex;
    }

    private static bool HasResidentNonModelPath(FileReplacementData replacement)
    {
        // runtime-resolved leaf types (scd/avfx/atex/pap/tmb) resolve when the sound, vfx or
        // animation actually plays and re-request through natural playback triggers - their
        // presence or absence never requires an object redraw. only structural non-model
        // resources held by the object itself (sklb/phyt and friends) count.
        foreach (var gamePath in replacement.GamePaths)
        {
            if (gamePath.EndsWith("mdl", StringComparison.OrdinalIgnoreCase)
                || gamePath.EndsWith("tex", StringComparison.OrdinalIgnoreCase)
                || gamePath.EndsWith("mtrl", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase)
                || gamePath.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)
                || gamePath.EndsWith(".atex", StringComparison.OrdinalIgnoreCase)
                || gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)
                || gamePath.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static string DescribeReplacementDiff(List<FileReplacementData> existing, List<FileReplacementData> updated)
    {
        var existingKeys = new Dictionary<string, FileReplacementData>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in existing)
        {
            var key = item.GamePaths.FirstOrDefault() ?? item.Hash;
            if (!existingKeys.ContainsKey(key)) existingKeys[key] = item;
        }

        var updatedKeys = new Dictionary<string, FileReplacementData>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in updated)
        {
            var key = item.GamePaths.FirstOrDefault() ?? item.Hash;
            if (!updatedKeys.ContainsKey(key)) updatedKeys[key] = item;
        }

        var added = new List<string>();
        var removed = new List<string>();
        var changed = new List<string>();
        foreach (var item in updatedKeys)
        {
            if (!existingKeys.ContainsKey(item.Key) && added.Count < 4)
            {
                added.Add(item.Key);
            }
            else if (existingKeys.ContainsKey(item.Key)
                && !PlayerData.Data.FileReplacementDataComparer.Instance.Equals(existingKeys[item.Key], item.Value)
                && changed.Count < 4)
            {
                changed.Add(item.Key);
            }
        }
        foreach (var item in existingKeys)
        {
            if (!updatedKeys.ContainsKey(item.Key) && removed.Count < 4) removed.Add(item.Key);
        }

        return $"added=[{string.Join(",", added)}] removed=[{string.Join(",", removed)}] changed=[{string.Join(",", changed)}] counts={existing.Count}->{updated.Count}";
    }
}
