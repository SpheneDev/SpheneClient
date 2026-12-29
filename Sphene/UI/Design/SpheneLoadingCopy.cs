using System;

namespace Sphene.UI.Design;

/// <summary>The visual/content theme used by shared Sphene loading animations.</summary>
public enum SpheneLoadingTheme
{
    Generic,
    Community,
    Directory,
    Events,
    Comments,
    People,
    Profile,
    Character,
    Media,
    History,
    Release,
    Moderation,
    Roles,
}

/// <summary>Dependency-free deterministic copy rotation for Sphene loading themes.</summary>
public static class SpheneLoadingCopy
{
    private const float FlavorSeconds = 2.8f;

    private static readonly string[] GenericLines =
    [
        "Shuffling aetherial paperwork",
        "Asking the crystal to hurry politely",
        "Convincing bits to travel in formation",
    ];
    private static readonly string[] CommunityLines =
    [
        "Waking up the notice board",
        "Herding venue regulars into alphabetical order",
        "Polishing the guestbook crystals",
        "Checking whether the bard is part of the furniture",
    ];
    private static readonly string[] DirectoryLines =
    [
        "Unfolding the crowd map",
        "Asking every venue to form one orderly queue",
        "Following the loudest bard music",
    ];
    private static readonly string[] EventLines =
    [
        "Teaching meteors to respect a calendar",
        "Color-coding chaos into time slots",
        "Checking whether the venue bard wrote the date down",
    ];
    private static readonly string[] CommentLines =
    [
        "Threading aetherial conversations",
        "Reminding every minion to reply in order",
        "Untangling nested chatter",
    ];
    private static readonly string[] PeopleLines =
    [
        "Counting regulars without waking the AFK ones",
        "Matching faces to Living Memory signatures",
        "Waving everyone onto the stage",
    ];
    private static readonly string[] ProfileLines =
    [
        "Reading the fine print in crystal ink",
        "Combing glamour dust out of the profile card",
        "Looking for the portrait's good side",
    ];
    private static readonly string[] CharacterLines =
    [
        "Cataloguing glamour molecules",
        "Teaching the mannequin to stand still",
        "Measuring aether seams",
    ];
    private static readonly string[] MediaLines =
    [
        "Developing memories in the darkroom",
        "Dusting off the screenshot crystals",
        "Convincing pixels to line up",
    ];
    private static readonly string[] HistoryLines =
    [
        "Reading the package tea leaves",
        "Digging through delivery receipts",
        "Reconstructing who sent which shiny thing",
    ];
    private static readonly string[] ReleaseLines =
    [
        "Translating patch-note runes",
        "Feeding the changelog chocobo",
        "Arranging shiny new buttons in rows",
    ];
    private static readonly string[] ModerationLines =
    [
        "Separating sparkle from shenanigans",
        "Reviewing the incident ledger",
        "Calming down the paperwork elemental",
    ];
    private static readonly string[] RoleLines =
    [
        "Sorting hats by fanciness",
        "Checking who may touch the shiny buttons",
        "Balancing the staff cloak rack",
    ];

    /// <summary>Returns the deterministic rotating flavor line for a loading theme.</summary>
    public static string FlavorLine(SpheneLoadingTheme theme, double elapsedSeconds, string? seed = null)
    {
        var lines = Lines(theme);
        var seedHash = seed == null ? 0L : StableHash(seed);
        var index = (int)((seedHash + (long)(elapsedSeconds / FlavorSeconds)) % lines.Length);
        if (index < 0)
        {
            index += lines.Length;
        }
        return lines[index];
    }

    internal static string[] Lines(SpheneLoadingTheme theme) => theme switch
    {
        SpheneLoadingTheme.Community => CommunityLines,
        SpheneLoadingTheme.Directory => DirectoryLines,
        SpheneLoadingTheme.Events => EventLines,
        SpheneLoadingTheme.Comments => CommentLines,
        SpheneLoadingTheme.People => PeopleLines,
        SpheneLoadingTheme.Profile => ProfileLines,
        SpheneLoadingTheme.Character => CharacterLines,
        SpheneLoadingTheme.Media => MediaLines,
        SpheneLoadingTheme.History => HistoryLines,
        SpheneLoadingTheme.Release => ReleaseLines,
        SpheneLoadingTheme.Moderation => ModerationLines,
        SpheneLoadingTheme.Roles => RoleLines,
        _ => GenericLines,
    };

    private static int StableHash(string value)
    {
        unchecked
        {
            var hash = 17;
            foreach (var c in value)
            {
                hash = hash * 31 + c;
            }
            return hash;
        }
    }
}
