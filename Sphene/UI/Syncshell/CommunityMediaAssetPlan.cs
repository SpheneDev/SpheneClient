namespace Sphene.UI.Syncshell;

/// <summary>One content-addressed or legacy-inline community image plus the exact cache key shape the renderer uses.</summary>
internal sealed record CommunityMediaAssetPlan(
    CommunityMediaAssetKind Kind,
    string? MediaHash,
    string? Base64,
    Func<string> KeyFactory);
