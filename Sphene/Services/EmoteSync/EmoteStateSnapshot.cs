using System.Runtime.InteropServices;

namespace Sphene.Services.EmoteSync;

/// <summary>
/// Point-in-time copy of a character's emote/pose state as the game maintains it -
/// valid for the local player and replicated remotes; the shared ground truth for emote sync.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly record struct EmoteStateSnapshot(
    ushort EmoteId,
    byte PoseType,
    byte CPoseState,
    byte Mode,
    byte ModeParam)
{
    // Game mode ids (mirroring CharacterModes in ClientStructs) as plain constants,
    // so this type stays free of native dependencies and linkable into tooling assemblies.
    public const byte ModeNormal = 1;
    public const byte ModeEmoteLoop = 3;
    public const byte ModeInPositionLoop = 11;

    public static EmoteStateSnapshot Empty { get; } = new(0, 0, 0, ModeNormal, 0);

    public bool IsIdle => EmoteId == 0
        && PoseType == 0
        && Mode != ModeEmoteLoop
        && Mode != ModeInPositionLoop;

    /// <summary>
    /// Persistent states (pose loops, sit/doze, furniture) run until cancelled and are always safe to restore;
    /// one-shots only matter during their original window.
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
