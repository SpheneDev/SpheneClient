namespace Sphene.Development.DevBridge.Presentation;

internal sealed record PresentationMediaSet(string? AvatarHash, string? BannerHash, string? RowImageHash)
{
    public static readonly PresentationMediaSet Empty = new(null, null, null);
}
