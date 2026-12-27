using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace Sphene.Services.EmoteSync;

/// <summary>
/// Native acquisition for <see cref="EmoteStateSnapshot"/>.
/// Separated from the data type so the snapshot itself stays free of ClientStructs dependencies and linkable into
/// tooling.
/// </summary>
public static class EmoteStateSnapshotNative
{
    public static unsafe EmoteStateSnapshot ReadFrom(nint characterAddress)
    {
        var character = (Character*)characterAddress;
        var controller = &character->EmoteController;
        return new EmoteStateSnapshot(
            controller->EmoteId,
            (byte)controller->CurrentPoseType,
            controller->CPoseState,
            (byte)character->Mode,
            character->ModeParam);
    }
}
