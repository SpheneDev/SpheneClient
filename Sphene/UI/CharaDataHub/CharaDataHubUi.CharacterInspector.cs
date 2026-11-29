using Sphene.Services.Appearance;
using Sphene.SpheneConfiguration.Configurations;
using Dalamud.Interface.Textures.TextureWraps;

namespace Sphene.UI.CharaDataHub;

internal sealed partial class CharaDataHubUi
{
    private bool _inspectorEmbeddedActive;
    private bool _inspectorStandaloneActive;
    private CharacterInspectorView? _inspectorRenderer;

    private CharacterInspectorView InspectorRenderer =>
        _inspectorRenderer ??= new CharacterInspectorView(new InspectorViewHost(this));

    internal void DrawInspectorContent(bool embeddedHost)
    {
        var previousScope = _embeddedScope;
        _embeddedScope = embeddedHost;
        try
        {
            DrawCharacterInspector();
        }
        finally { _embeddedScope = previousScope; }
    }

    internal void DeactivateInspectorSurface(bool embeddedHost) => SetInspectorSurfaceActive(embeddedHost, false);

    private void DrawCharacterInspector()
    {
        SetInspectorSurfaceActive(_embeddedScope, true);
        InspectorRenderer.Draw();
    }

    private string BuildInspectorDiagnosticSummary(CharacterAppearanceSnapshot snapshot)
        => InspectorRenderer.BuildInspectorDiagnosticSummary(snapshot);

    private void SetInspectorSurfaceActive(bool embedded, bool active)
    {
        if (embedded)
        {
            if (_inspectorEmbeddedActive == active) return;
            _inspectorEmbeddedActive = active;
        }
        else
        {
            if (_inspectorStandaloneActive == active) return;
            _inspectorStandaloneActive = active;
        }
        if (active) _characterInspectorService.Activate();
        else _characterInspectorService.Deactivate();
    }

    private sealed class InspectorViewHost(CharaDataHubUi owner) : ICharacterInspectorViewHost
    {
        public CharacterAppearanceSnapshot? Snapshot => owner._characterInspectorService.Snapshot;
        public bool IsRefreshing => owner._characterInspectorService.IsRefreshing;
        public bool AutoRefresh
        {
            get => owner._characterInspectorService.AutoRefresh;
            set => owner._characterInspectorService.AutoRefresh = value;
        }
        public string? LastFailure => owner._characterInspectorService.LastFailure;
        public CharaDataConfig Config => owner._configService.Current;
        public void Refresh() => owner._characterInspectorService.Refresh();
        public void SaveConfig() => owner._configService.Save();
        public void OpenAppearanceSettings() => owner.SetPage(CharaDataPage.AppearanceSettings);
        public IDalamudTextureWrap? SlotIcon(AppearanceEquipmentSlot slot) => owner._appearanceIconService.SlotIcon(slot);
    }
}
