using Dalamud.Interface.Textures.TextureWraps;
using Sphene.Services.Appearance;
using Sphene.SpheneConfiguration.Configurations;

namespace Sphene.UI.CharaDataHub;

internal interface ICharacterInspectorViewHost
{
    CharacterAppearanceSnapshot? Snapshot { get; }
    bool IsRefreshing { get; }
    bool AutoRefresh { get; set; }
    string? LastFailure { get; }
    CharaDataConfig Config { get; }
    void Refresh();
    void SaveConfig();
    void OpenAppearanceSettings();
    IDalamudTextureWrap? SlotIcon(AppearanceEquipmentSlot slot);
}
