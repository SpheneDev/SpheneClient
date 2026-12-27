using Sphene.API.Dto.Group;

namespace Sphene.Services.Mediator;

public record OpenSyncshellCommunityMessage(SyncshellCommunityDto Community, GroupFullInfoDto? GroupFullInfo,
    bool JoinPopup, bool PreviewAsVisitor = false,
    /// <summary>Optional request identity - re-validated at open so a queued request superseded by a profile switch is dropped.</summary>
    Func<bool>? IsStillValid = null) : MessageBase;
