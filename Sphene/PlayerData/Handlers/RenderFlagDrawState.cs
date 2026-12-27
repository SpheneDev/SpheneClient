namespace Sphene.PlayerData.Handlers;

/// <summary>
/// RenderFlags visibility bits mean different things (Model=0x2, Nameplate=0x800) -
/// only 0x800 is the transient still-rendering indicator; other bits can persist for an object's lifetime.
/// </summary>
internal static class RenderFlagDrawState
{
    public const int LoadingRenderFlagMask = 1 << 11;

    public static bool IsLoadingRenderFlags(int renderFlags)
    {
        return (renderFlags & LoadingRenderFlagMask) != 0;
    }
}
