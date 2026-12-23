namespace Sphene.Services.MinionSync;

/// <summary>Debug view of one pair's minion/mount correlation state, safe for UI consumption.</summary>
public record MinionMountPairDebugInfo(
    string Uid,
    bool ObjectLive,
    string? ObjectTypeKey,
    string ObjectName,
    bool HasTypedData,
    string? NewestDataTypeKey,
    string? DesiredHash,
    string? AppliedHash,
    string AppliedObjectName,
    bool ReapplyInProgress,
    bool AwaitingTypeData,
    bool HasAnyMinionData,
    bool Mismatch,
    string Status);
