using System.Security.Cryptography;
using System.Text;
using Sphene.Services.Appearance;

namespace Sphene.Services.WorkbenchCapture;

public static class WorkbenchCaptureRedactor
{
    public static CharacterAppearanceSnapshot RedactSnapshot(CharacterAppearanceSnapshot snapshot)
    {
        var modIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var resourceIds = new Dictionary<string, string>(StringComparer.Ordinal);
        string ModId(string? value)
        {
            var key = AppearancePathUtility.NormalizePath(value);
            if (key.Length == 0) return key;
            if (!modIds.TryGetValue(key, out var redacted))
            {
                redacted = StableId("mod", key);
                modIds[key] = redacted;
            }
            return redacted;
        }
        string ResourceId(string value)
        {
            if (!resourceIds.TryGetValue(value, out var redacted))
            {
                redacted = StableId("resource", value);
                resourceIds[value] = redacted;
            }
            return redacted;
        }

        AppearanceModContribution RedactMod(AppearanceModContribution mod)
            => mod with
            {
                ModDirectory = ModId(mod.ModDirectory),
                ResourceIds = mod.ResourceIds.Select(ResourceId).ToArray(),
                Evidence = mod.Evidence.Select(x => SanitizeFreeText(x) ?? string.Empty).ToArray(),
            };
        AppearanceResourceContribution RedactResource(AppearanceResourceContribution resource)
            => resource with
            {
                Id = ResourceId(resource.Id),
                ActualPath = RedactPath(resource.ActualPath),
                ModDirectory = ModId(resource.ModDirectory),
                Evidence = SanitizeFreeText(resource.Evidence),
                ResourceName = SanitizeFreeText(resource.ResourceName),
                ParentNames = resource.ParentNamesOrEmpty.Select(x => SanitizeFreeText(x) ?? string.Empty).ToArray(),
            };

        var equipment = snapshot.Equipment.Select(slot => slot with
        {
            MaterialOverrides = slot.MaterialOverrides.Select(material => material with { RawJson = SanitizeFreeText(material.RawJson) ?? string.Empty }).ToArray(),
            ModContributions = slot.ModContributions.Select(RedactMod).ToArray(),
            Resources = slot.Resources.Select(RedactResource).ToArray(),
            ResolutionError = SanitizeFreeText(slot.ResolutionError),
        }).ToArray();

        return snapshot with
        {
            CharacterName = RedactDisplayText(snapshot.CharacterName),
            HomeWorldId = null,
            ObjectIndex = null,
            ObjectAddress = nint.Zero,
            PenumbraCollectionId = snapshot.PenumbraCollectionId.HasValue ? StableGuid(snapshot.PenumbraCollectionId.Value) : null,
            PenumbraCollectionName = snapshot.PenumbraCollectionName == null ? null : RedactDisplayText(snapshot.PenumbraCollectionName),
            Equipment = equipment,
            UnassignedMaterialOverrides = snapshot.UnassignedMaterialOverrides.Select(material => material with { RawJson = SanitizeFreeText(material.RawJson) ?? string.Empty }).ToArray(),
            ModContributions = snapshot.ModContributions.Select(RedactMod).ToArray(),
            SharedResources = snapshot.SharedResources.Select(RedactResource).ToArray(),
            SectionErrors = snapshot.SectionErrorsOrEmpty.ToDictionary(x => x.Key, x => SanitizeFreeText(x.Value) ?? string.Empty, StringComparer.Ordinal),
            DiagnosticLines = snapshot.DiagnosticLinesOrEmpty.Select(x => SanitizeFreeText(x) ?? string.Empty).ToArray(),
            AppearanceResources = snapshot.AppearanceResourcesOrEmpty.Select(RedactResource).ToArray(),
        };
    }


    public static string? RedactModIdentifier(string? modIdentifier)
    {
        var normalized = AppearancePathUtility.NormalizePath(modIdentifier);
        return normalized.Length == 0 ? null : StableId("mod", normalized);
    }

    public static string RedactDisplayText(string value)
    {
        var chars = value.Select(ch => char.IsWhiteSpace(ch) || char.IsPunctuation(ch) || char.IsSymbol(ch) || char.IsDigit(ch)
            ? ch
            : ch <= 0x7F ? 'x' : '字').ToArray();
        return new string(chars);
    }

    public static string RedactPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var output = new StringBuilder(path.Length);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(path));
        var hashIndex = 0;
        foreach (var ch in path)
        {
            if (ch is '/' or '\\' or '.' or '-' or '_' or ':' || char.IsWhiteSpace(ch)) output.Append(ch);
            else if (char.IsDigit(ch)) output.Append((char)('0' + hash[hashIndex++ % hash.Length] % 10));
            else output.Append((char)('a' + hash[hashIndex++ % hash.Length] % 26));
        }
        var result = output.ToString();
        var extension = Path.GetExtension(path);
        if (extension.Length > 0 && !result.EndsWith(extension, StringComparison.OrdinalIgnoreCase) && result.Length >= extension.Length)
            result = result[..^extension.Length] + extension;
        return result;
    }

    public static string? SanitizeFreeText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var result = text;
        var user = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(user)) result = result.Replace(user, "user", StringComparison.OrdinalIgnoreCase);
        return result.Replace(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "~", StringComparison.OrdinalIgnoreCase);
    }

    public static string StableId(string prefix, string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return prefix + "-" + Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    private static Guid StableGuid(Guid input)
    {
        var hash = SHA256.HashData(input.ToByteArray());
        var bytes = hash.AsSpan(0, 16).ToArray();
        return new Guid(bytes);
    }
}
