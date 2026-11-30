using System.Security.Cryptography;
using System.Text;

namespace Sphene.Development.DevBridge.Presentation;

/// <summary>
/// Trusted-live identity projection policy. By explicit owner decision the
/// trusted local Live preview mirrors exactly what the production UI shows:
/// real preferred names, real status messages, real group aliases and real
/// cached profile media for every user Sphene already knows. This projection
/// is memory-only and is stripped at every persistence, capture, export and
/// replay boundary - the privacy protection lives at those boundaries, not in
/// the live projection itself. Synthetic substitutes remain as fallback only
/// when production itself has no real value. The approval file never leaves
/// the plugin.
/// </summary>
internal static class DevBridgePresentationPolicy
{
    private static readonly string[] FirstNames =
    [
        "Aurelia", "Kael", "Miri", "Tova", "Ellen", "Rin", "Sera", "Noah",
        "Ilya", "Mina", "Aldo", "Yuki", "Nadia", "Theo", "Livia", "Ren",
        "Aya", "Corin", "Mira", "Sabin", "Lio", "Nia", "Emil", "Rosa",
    ];
    private static readonly string[] LastNames =
    [
        "Vey", "Thorne", "Alberic", "Moonweave", "Fairwind", "Kitsune", "Vale",
        "Ravenna", "Starfall", "Ondine", "Brightlance", "Mistral", "Noven",
        "Silvain", "Emberhart", "Lumen", "Astrape", "Wolfe", "Cendre", "Halcyon",
    ];
    private static readonly string[] ShellNames =
    [
        "Crystal Reverie", "Limsa Lanterns", "Aetheric Circle", "Moonlit Parade",
        "Wanderers Rest", "Crimson Compass", "Starlit Atelier", "Golden Wyverns",
        "Azure Symphony", "Twilight Gatherers", "Silver Sanctuary", "Hidden Harbor",
    ];

    public static string DisplayName(string? uid, string? actualPreferredName, bool isOwner)
    {
        if (!string.IsNullOrWhiteSpace(actualPreferredName)) return actualPreferredName;
        return SyntheticName(uid, actualPreferredName, "user");
    }

    public static string? StatusMessage(string? uid, string? actualStatus, bool isOwner)
    {
        if (string.IsNullOrWhiteSpace(actualStatus)) return null;
        return actualStatus;
    }

    public static string? ProfileTheme(string? uid, string? actualTheme, bool isOwner)
    {
        if (string.IsNullOrWhiteSpace(actualTheme)) return null;
        return actualTheme;
    }

    public static string GroupAlias(string? gid, string? actualAlias)
    {
        if (!string.IsNullOrWhiteSpace(actualAlias)) return actualAlias;
        return SyntheticGroupName(gid, actualAlias);
    }

    public static string? GroupNote(string? gid, string? actualNote)
    {
        if (string.IsNullOrWhiteSpace(actualNote)) return null;
        return actualNote;
    }

    public static bool AllowsMedia(string? uid, bool isOwner)
        => true;

    private static string SyntheticName(string? uid, string? actualName, string kind)
    {
        var hash = Hash(PresentationSanitizer.Pseudonym(uid) + ":" + kind);
        var targetLength = Math.Clamp(actualName?.Length ?? 12, 6, 28);
        var best = string.Empty;
        var bestDistance = int.MaxValue;
        for (var i = 0; i < 8; i++)
        {
            var first = FirstNames[(hash[0] + i * 5) % FirstNames.Length];
            var last = LastNames[(hash[1] + i * 7) % LastNames.Length];
            var candidate = first + " " + last;
            var distance = Math.Abs(candidate.Length - targetLength);
            if (distance < bestDistance)
            {
                best = candidate;
                bestDistance = distance;
            }
        }
        return best;
    }

    private static string SyntheticGroupName(string? gid, string? actualAlias)
    {
        var hash = Hash(PresentationSanitizer.GroupPseudonym(gid) + ":group");
        var targetLength = Math.Clamp(actualAlias?.Length ?? 16, 8, 32);
        var best = ShellNames[0];
        var bestDistance = int.MaxValue;
        for (var i = 0; i < ShellNames.Length; i++)
        {
            var candidate = ShellNames[(hash[0] + i) % ShellNames.Length];
            var distance = Math.Abs(candidate.Length - targetLength);
            if (distance < bestDistance)
            {
                best = candidate;
                bestDistance = distance;
            }
        }
        return best;
    }

    internal static byte[] Hash(string value)
        => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
