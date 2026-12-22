using System.Runtime.InteropServices;

namespace Sphene.Services.EmoteSync;

/// <summary>
/// Point-in-time copy of a character's emote/pose state as maintained by the game itself
/// (EmoteController + Character.Mode). Reading this struct-state is equally valid for the
/// local player and for natively replicated remote characters, which makes it the shared
/// ground truth for emote synchronization regardless of how the state was produced.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct EmoteStateSnapshot(
    ushort EmoteId,
    byte PoseType,
    byte CPoseState,
    byte Mode,
    byte ModeParam)
{
    // Game mode ids (mirroring CharacterModes in ClientStructs) as plain constants, so this
    // data type stays free of native dependencies and linkable into tooling assemblies.
    public const byte ModeNormal = 1;
    public const byte ModeEmoteLoop = 3;
    public const byte ModeInPositionLoop = 11;

    public static EmoteStateSnapshot Empty { get; } = new(0, 0, 0, ModeNormal, 0);

    public bool IsIdle => EmoteId == 0
        && PoseType == 0
        && Mode != ModeEmoteLoop
        && Mode != ModeInPositionLoop;

    /// <summary>
    /// Persistent states (pose loops, sit/doze modes, furniture positions) keep running until
    /// cancelled and are therefore always safe to restore. One-shot emotes are time-bounded:
    /// restoring them is only meaningful while the original playback would still be running.
    /// </summary>
    public bool IsPersistentState
    {
        get
        {
            if (Mode == ModeEmoteLoop || Mode == ModeInPositionLoop) return true;
            // PoseType families (Sit=2, GroundSit=3, Doze=4, Umbrella=5, Accessory=6, ...) mean a settled pose.
            return PoseType >= 2;
        }
    }
}
