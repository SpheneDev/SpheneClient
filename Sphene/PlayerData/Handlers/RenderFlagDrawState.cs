namespace Sphene.PlayerData.Handlers;

/// <summary>
/// RenderFlags visibility bits carry distinct meanings (FFXIVClientStructs
/// VisibilityFlags: Model = 0x2, Nameplate = 0x800). Only bit 0x800 acts as the
/// transient loading/still-rendering indicator the sync ecosystem waits on; other
/// bits can persist for an object's lifetime. Treating any nonzero combination as
/// "still drawing" blocks cache creation for the full draw timeout even though the
/// model finished loading long before.
/// </summary>
internal static class RenderFlagDrawState
{
    public const int LoadingRenderFlagMask = 1 << 11;

    public static bool IsLoadingRenderFlags(int renderFlags)
    {
        return (renderFlags & LoadingRenderFlagMask) != 0;
    }
}
