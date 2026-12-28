using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using System.Text.Json;

namespace Sphene.Utils;

/// <summary>
/// Builds the mandatory JSON content snapshot attached to every report - the
/// in-content source of truth next to the automatic region capture. What goes in is
/// exactly what the reporter saw: comment body, post title/body, profile bio or the
/// already-decrypted chat text for sealed messages.
/// </summary>
public static class ReportSnapshot
{
    public static string Comment(CommunityCommentDto c) => Serialize(new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["kind"] = "comment",
        ["commentId"] = c.Id,
        ["authorUid"] = c.Author?.UID,
        ["createdAt"] = c.CreatedAt,
        ["body"] = c.Body,
    });

    /// <summary>Post-level snapshot - news/event/chronicle rows from either the
    /// community view (full body) or the feed (title + server-stripped snippet).</summary>
    public static string Post(ReportTargetKind kind, long targetId, string? authorUid,
        string? title, string? body) => Serialize(new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["kind"] = kind.ToString().ToLowerInvariant(),
        ["targetId"] = targetId,
        ["authorUid"] = authorUid,
        ["title"] = title,
        ["body"] = body,
    });

    public static string FeedItem(SyncshellCommunityFeedItemDto item)
        => Serialize(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["kind"] = item.Kind.ToString().ToLowerInvariant(),
            ["targetId"] = item.ItemId ?? item.Id,
            ["subTargetId"] = item.SubItemId,
            ["authorUid"] = item.ActorUid,
            ["authorName"] = item.ActorDisplayName,
            ["timestampUtc"] = item.TimestampUtc,
            ["title"] = item.Title,
            ["snippet"] = item.Snippet,
        });

    public static string Profile(string uid, string? alias, string? description)
        => Serialize(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["kind"] = "profile",
            ["uid"] = uid,
            ["alias"] = alias,
            ["description"] = description,
        });

    /// <summary>Chat report - <paramref name="decryptedText"/> is the locally decrypted
    /// plaintext the reporter saw; the server never receives the wire cipher.</summary>
    public static string ChatMessage(ChatMessageDto msg, string? decryptedText)
        => Serialize(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["kind"] = "chatMessage",
            ["messageId"] = msg.Id,
            ["senderUid"] = msg.Sender.UID,
            ["sentAt"] = msg.SentAt,
            ["messageKind"] = msg.Kind.ToString(),
            ["decryptedBody"] = decryptedText,
        });

    private static string Serialize(Dictionary<string, object?> fields)
        => JsonSerializer.Serialize(fields);
}
