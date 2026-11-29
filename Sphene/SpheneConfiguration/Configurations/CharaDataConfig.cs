using Sphene.SpheneConfiguration.Models;

namespace Sphene.SpheneConfiguration.Configurations;

public class CharaDataConfig : ISpheneConfiguration
{
    public bool OpenSpheneHubOnGposeStart { get; set; } = false;
    public string LastSavedCharaDataLocation { get; set; } = string.Empty;
    public Dictionary<string, CharaDataFavorite> FavoriteCodes { get; set; } = [];
    public bool DownloadMcdDataOnConnection { get; set; } = true;
    public int Version { get; set; } = 0;
    public bool NearbyOwnServerOnly { get; set; } = false;
    public bool NearbyIgnoreHousingLimitations { get; set; } = false;
    public bool NearbyDrawWisps { get; set; } = true;
    public int NearbyDistanceFilter { get; set; } = 100;
    public bool NearbyShowOwnData { get; set; } = false;
    public bool ShowHelpTexts { get; set; } = true;
    public bool NearbyShowAlways { get; set; } = false;

    public bool AppearanceInspectorAutomaticRefresh { get; set; } = true;
    public bool AppearanceInspectorRememberSelectedSlot { get; set; } = true;
    public string AppearanceInspectorSelectedSlot { get; set; } = "Body";
    public bool AppearanceInspectorShowSlotLabels { get; set; } = true;
    public bool AppearanceInspectorShowDyeIndicators { get; set; } = true;
    public bool AppearanceInspectorShowModCounts { get; set; } = true;
    public bool AppearanceInspectorShowEmptySlots { get; set; } = true;
    public bool AppearanceInspectorShowCandidateMods { get; set; } = true;
    public bool AppearanceInspectorShowSharedMods { get; set; } = true;
    public bool AppearanceInspectorShowConfiguredOptions { get; set; } = true;
    public bool AppearanceInspectorAdvancedDetails { get; set; } = false;
    public bool AppearanceInspectorExtendedDiagnostics { get; set; } = false;

    public void ResetAppearanceInspectorSettings()
    {
        AppearanceInspectorAutomaticRefresh = true;
        AppearanceInspectorRememberSelectedSlot = true;
        AppearanceInspectorSelectedSlot = "Body";
        AppearanceInspectorShowSlotLabels = true;
        AppearanceInspectorShowDyeIndicators = true;
        AppearanceInspectorShowModCounts = true;
        AppearanceInspectorShowEmptySlots = true;
        AppearanceInspectorShowCandidateMods = true;
        AppearanceInspectorShowSharedMods = true;
        AppearanceInspectorShowConfiguredOptions = true;
        AppearanceInspectorAdvancedDetails = false;
        AppearanceInspectorExtendedDiagnostics = false;
    }
}
