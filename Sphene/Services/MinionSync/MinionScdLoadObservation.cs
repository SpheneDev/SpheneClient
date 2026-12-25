namespace Sphene.Services.MinionSync;

/// <summary>One observed scd resource load for a pair, newest first in the debug view.</summary>
public record MinionScdLoadObservation(
    string GamePath,
    DateTime LoadUtc,
    bool ResolvedToMod,
    bool WasPlayerAttributed,
    nint ObjectAddress);
