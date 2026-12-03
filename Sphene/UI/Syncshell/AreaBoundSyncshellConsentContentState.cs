using Sphene.API.Dto.Group;

namespace Sphene.UI.Syncshell;

/// <summary>Mutable view state for the area-bound syncshell consent composition.</summary>
public sealed class AreaBoundSyncshellConsentContentState
{
    public required AreaBoundSyncshellDto Syncshell { get; init; }
    public bool RequiresRulesAcceptance { get; init; }
    public bool IsFirstCityRun { get; init; }
    public bool IsPublicCitySyncshell { get; init; }
    public bool RulesAccepted { get; set; }
    public bool AutoShowConsent { get; set; }
    public bool EnableCityJoinRequests { get; set; }
    public string ErrorMessage { get; set; } = string.Empty;
    public bool AcceptClicked { get; set; }
    public bool DeclineClicked { get; set; }
    public bool SettingsChanged { get; set; }

    public void ResetActions()
    {
        AcceptClicked = false;
        DeclineClicked = false;
        SettingsChanged = false;
    }
}

