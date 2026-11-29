using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin;
using Sphene.Services.WorkbenchCapture;
using Microsoft.Extensions.Logging;

namespace Sphene.Services.Appearance;

internal sealed class AppearanceEquipmentIconService : IDisposable
{
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ILogger<AppearanceEquipmentIconService> _logger;
    private readonly Dictionary<int, IDalamudTextureWrap?> _parts = [];
    private bool _loadAttempted;
    private bool _loadFailed;

    public AppearanceEquipmentIconService(IDalamudPluginInterface pluginInterface, ILogger<AppearanceEquipmentIconService> logger)
    {
        _pluginInterface = pluginInterface;
        _logger = logger;
    }

    public IDalamudTextureWrap? SlotIcon(AppearanceEquipmentSlot slot)
    {
        var part = AppearanceEquipmentIcon.CharacterUldPartIndex(slot);
        if (part == null) return null;
        EnsureLoaded();
        return _parts.TryGetValue(part.Value, out var wrap) ? wrap : null;
    }

    private void EnsureLoaded()
    {
        if (_loadAttempted) return;
        _loadAttempted = true;
        try
        {
            using var uld = _pluginInterface.UiBuilder.LoadUld(AppearanceEquipmentIcon.CharacterUldPath);
            if (!uld.Valid)
            {
                _loadFailed = true;
                _logger.LogDebug("Character sheet slot icon ULD could not be loaded: {Path}", AppearanceEquipmentIcon.CharacterUldPath);
                return;
            }

            foreach (var slot in AppearanceSlotInfo.EquipmentOrder)
            {
                var part = AppearanceEquipmentIcon.CharacterUldPartIndex(slot);
                if (part == null || _parts.ContainsKey(part.Value)) continue;
                try
                {
                    _parts[part.Value] = uld.LoadTexturePart(AppearanceEquipmentIcon.CharacterTexturePath, part.Value);
                }
                catch (Exception ex)
                {
                    _parts[part.Value] = null;
                    _logger.LogDebug(ex, "Character sheet slot texture part {Part} could not be loaded", part.Value);
                }
            }
        }
        catch (Exception ex)
        {
            _loadFailed = true;
            _logger.LogDebug(ex, "Character sheet slot icon acquisition failed");
        }
    }



    private static string TextureEntryPath(char[] path)
    {
        var length = Array.IndexOf(path, '\0');
        return new string(path, 0, length < 0 ? path.Length : length);
    }

    internal WorkbenchUldCrop? TryGetSlotCrop(AppearanceEquipmentSlot slot)
    {
        var configuredPartIndex = AppearanceEquipmentIcon.CharacterUldPartIndex(slot);
        if (configuredPartIndex == null) return null;
        try
        {
            using var uld = _pluginInterface.UiBuilder.LoadUld(AppearanceEquipmentIcon.CharacterUldPath);
            var normalizedTexturePath = AppearanceEquipmentIcon.CharacterTexturePath.Replace("_hr1", string.Empty, StringComparison.Ordinal);
            uint textureId = 0;
            foreach (var asset in uld.Uld?.AssetData ?? [])
            {
                var assetPath = asset.Path;
                if (TextureEntryPath(assetPath).Equals(normalizedTexturePath, StringComparison.OrdinalIgnoreCase))
                {
                    textureId = asset.Id;
                    break;
                }
            }
            if (textureId == 0) return null;
            var parts = new List<Lumina.Data.Parsing.Uld.UldRoot.PartData>();
            foreach (var root in uld.Uld?.Parts ?? [])
                foreach (var part in root.Parts ?? [])
                    if (part.TextureId == textureId) parts.Add(part);
            var partIndex = configuredPartIndex.Value;
            if (partIndex < 0 || partIndex >= parts.Count) return null;
            var selected = parts[partIndex];
            return new WorkbenchUldCrop(selected.U * 2, selected.V * 2, selected.W * 2, selected.H * 2, HighResolution: true);
        }
        catch
        {
            return null;
        }
    }

    public bool Unavailable => _loadAttempted && _loadFailed;

    public void Dispose()
    {
        foreach (var wrap in _parts.Values)
            wrap?.Dispose();
        _parts.Clear();
    }
}
