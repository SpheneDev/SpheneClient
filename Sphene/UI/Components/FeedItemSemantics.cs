using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;

namespace Sphene.UI.Components;

/// <summary>
/// Dependency-free feed-row decisions: which timestamp the right edge carries,
/// whether scheduled start enters the context line, the reaction-kind parse contract.
/// </summary>
public static class FeedItemSemantics
{
    /// <summary>
    /// Event rows sort by scheduled start (timestampUtc);
    /// activityUtc carries real activity time when the server provides it -
    /// returns which times to render (relative activity + labeled scheduled start).
    /// </summary>
    public static (bool ShowRelativeActivity, bool ShowStartInContext) EventTimes(
        DateTime timestampUtc, DateTime? activityUtc)
        => (activityUtc != null, activityUtc != timestampUtc);

    /// <summary>
    /// Resolves the reaction emoji a feed row carries - post-migration servers emit the glyph, older rows the enum name;
    /// null when nothing recognizable.
    /// </summary>
    public static string? ReactionEmoji(string? snippet)
    {
        if (string.IsNullOrEmpty(snippet)) return null;
        if (Enum.TryParse(snippet, out ReactionKind kind) && Enum.IsDefined(kind))
        {
            return ReactionEmojiMap.ForKind(kind);
        }
        for (var i = 0; i < snippet.Length; i++)
        {
            if (snippet[i] > 0x7F) return snippet;
        }
        return null;
    }

    /// <summary>
    /// Maps a reaction host kind onto the feed-row kind it patches - NOT a cast (the feed enum inserts Photo at 2).
    /// Null when no feed row exists.
    /// </summary>
    public static SyncshellFeedItemKind? FeedKindForReactionHost(int hostKind)
        => hostKind switch
        {
            (int)ReactionTargetKind.News => SyncshellFeedItemKind.News,
            (int)ReactionTargetKind.Event => SyncshellFeedItemKind.Event,
            (int)ReactionTargetKind.Blog => SyncshellFeedItemKind.Blog,
            _ => null,
        };

    /// <summary>
    /// A Chronicle list row identifies the post by Id -
    /// activity rows identify the host separately from the comment or reaction that generated them.
    /// </summary>
    public static (string Owner, long PostId)? ChronicleTarget(SyncshellCommunityFeedItemDto item)
    {
        if (item.Kind is not (SyncshellFeedItemKind.Blog or SyncshellFeedItemKind.Comment or SyncshellFeedItemKind.Reaction))
            return null;
        var owner = item.TargetOwnerUid ?? item.ActorUid;
        var id = item.ItemId ?? (item.Kind == SyncshellFeedItemKind.Blog ? item.Id : (long?)null);
        return owner != null && id.HasValue ? (owner, id.Value) : null;
    }

    /// <summary>
    /// Server reaction rows arrive titled "Reaction on {target}" - renders as the activity phrase "Reacted to {target}";
    /// any other title passes through unchanged.
    /// </summary>
    public static string ReactionAction(string title)
        => title.StartsWith("Reaction on ", StringComparison.Ordinal)
            ? "Reacted to " + title[12..]
            : title;
}
