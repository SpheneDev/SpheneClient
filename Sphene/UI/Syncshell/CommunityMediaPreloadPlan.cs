using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Sphene.API.Dto.Group;

namespace Sphene.UI.Syncshell;

/// <summary>
/// Pure media-reference scan for community pages. Keeping key construction here lets the renderer and the background
/// preparer use the same versioned texture identities without sharing UI-thread state.
/// </summary>
internal static class CommunityMediaPreloadPlan
{
    private static readonly Regex MarkdownMediaHashPattern = new(
        "media:(?<hash>[0-9a-fA-F]{40})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        TimeSpan.FromMilliseconds(100));
    private static readonly ConditionalWeakTable<string, Base64Fingerprint> Base64Fingerprints = new();

    private sealed class Base64Fingerprint(int value)
    {
        public readonly int Value = value;
    }

    /// <summary>Builds the ordered preload plan; identity media comes first so the loading medallion can appear early.</summary>
    public static IReadOnlyList<CommunityMediaAssetPlan> Build(
        SyncshellCommunityDto community, string texturePrefix)
    {
        var assets = new List<CommunityMediaAssetPlan>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var profile = community.Profile;
        var gid = profile.GroupGID;

        void Add(CommunityMediaAssetPlan asset)
        {
            if (asset.MediaHash == null && string.IsNullOrEmpty(asset.Base64))
            {
                return;
            }
            if (seen.Add($"{asset.Kind}|{asset.KeyFactory()}"))
            {
                assets.Add(asset);
            }
        }

        Add(new CommunityMediaAssetPlan(CommunityMediaAssetKind.Avatar,
            profile.AvatarMediaHash, profile.AvatarImageBase64,
            () => AvatarTextureKey(texturePrefix, gid,
                profile.AvatarMediaHash, profile.AvatarImageBase64)));
        Add(new CommunityMediaAssetPlan(CommunityMediaAssetKind.Banner,
            profile.BannerMediaHash, profile.BannerImageBase64,
            () => BannerTextureKey(texturePrefix, gid,
                profile.BannerMediaHash, profile.BannerImageBase64)));

        foreach (var hash in MarkdownMediaHashes(profile.Description))
        {
            AddMarkdown(hash, Add);
        }

        if (community.Events != null)
        {
            foreach (var ev in community.Events)
            {
                var thumbHash = ev.PreviewMediaHash ?? ev.ImageMediaHash;
                var flyerBase64 = ev.PreviewBase64 ?? ev.ImageBase64;
                Add(new CommunityMediaAssetPlan(CommunityMediaAssetKind.EventFlyer,
                    thumbHash, flyerBase64,
                    () => EventFlyerTextureKey(ev.Id, thumbHash, flyerBase64)));
                Add(new CommunityMediaAssetPlan(CommunityMediaAssetKind.EventCover,
                    ev.ImageMediaHash, ev.ImageBase64,
                    () => EventCoverTextureKey(texturePrefix, ev.Id,
                        ev.ImageMediaHash, ev.ImageBase64)));
                foreach (var hash in MarkdownMediaHashes(ev.Description))
                {
                    AddMarkdown(hash, Add);
                }
            }
        }

        if (community.Gallery != null)
        {
            foreach (var image in community.Gallery)
            {
                Add(new CommunityMediaAssetPlan(CommunityMediaAssetKind.Gallery,
                    image.ImageMediaHash, image.ImageBase64,
                    () => GalleryTextureKey(texturePrefix, gid, image.Id,
                        image.ImageMediaHash, image.ImageBase64)));
            }
        }

        if (community.News != null)
        {
            foreach (var post in community.News)
            {
                foreach (var hash in MarkdownMediaHashes(post.Body))
                {
                    AddMarkdown(hash, Add);
                }
            }
        }

        return assets;
    }

    /// <summary>Shared texture-cache key for a community banner.</summary>
    public static string BannerTextureKey(string texturePrefix, string gid,
        string? mediaHash, string? base64)
        => $"{texturePrefix}banner:{gid}:{MediaVersion(mediaHash, base64)}";

    /// <summary>Shared texture-cache key for a community avatar/logo.</summary>
    public static string AvatarTextureKey(string texturePrefix, string gid,
        string? mediaHash, string? base64)
        => $"{texturePrefix}avatar:{gid}:{MediaVersion(mediaHash, base64)}";

    /// <summary>Shared texture-cache key for a gallery image.</summary>
    public static string GalleryTextureKey(string texturePrefix, string gid, long imageId,
        string? mediaHash, string? base64)
        => $"{texturePrefix}gallery:{gid}:{imageId}:{MediaVersion(mediaHash, base64)}";

    /// <summary>Shared texture-cache key for an event detail cover.</summary>
    public static string EventCoverTextureKey(string texturePrefix, long eventId,
        string? mediaHash, string? base64)
        => $"{texturePrefix}event:{eventId}:{MediaVersion(mediaHash, base64)}";

    /// <summary>Shared texture-cache key for the small event flyer. This key intentionally has no host prefix.</summary>
    public static string EventFlyerTextureKey(long eventId,
        string? mediaHash, string? base64)
        => $"eventflyer:{eventId}:{MediaVersion(mediaHash, base64)}";

    /// <summary>Shared texture-cache key for markdown-embedded file-server media.</summary>
    public static string MarkdownTextureKey(string mediaHash)
        => $"mdimg:media:{mediaHash}";

    /// <summary>
    /// Stable texture-cache key segment: content-addressed hashes never change with download state;
    /// legacy base64 gets a cached content fingerprint.
    /// </summary>
    public static string MediaVersion(string? mediaHash, string? base64)
        => mediaHash != null
            ? mediaHash
            : $"b64{base64?.Length ?? 0}x{(base64 == null ? 0 : FingerprintBase64(base64)):x8}";

    /// <summary>Extracts file-server media hashes embedded through markdown image URLs.</summary>
    public static IEnumerable<string> MarkdownMediaHashes(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            yield break;
        }
        foreach (Match match in MarkdownMediaHashPattern.Matches(markdown))
        {
            yield return match.Groups["hash"].Value;
        }
    }

    private static int FingerprintBase64(string value)
        => Base64Fingerprints.GetValue(value,
            static text => new Base64Fingerprint(StringComparer.Ordinal.GetHashCode(text))).Value;

    private static void AddMarkdown(string hash, Action<CommunityMediaAssetPlan> add)
        => add(new CommunityMediaAssetPlan(CommunityMediaAssetKind.Markdown,
            hash, null, () => MarkdownTextureKey(hash)));
}
