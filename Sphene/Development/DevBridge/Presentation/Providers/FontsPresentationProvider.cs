using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Microsoft.Extensions.Logging;
using TerraFX.Interop.DirectX;
using KernelDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Sphene.DevBridge.Contracts;
using Sphene.Services.Mediator;
using System.Text;

namespace Sphene.Development.DevBridge.Presentation.Providers;

/// <summary>Ships the live ImGui font atlas: rasterized texture bytes plus
/// every font's glyph table, metrics and kerning pairs. The Workbench rebuilds
/// native fonts from the glyph entries so text layout and rasterization match
/// production exactly instead of relying on metric-equivalent substitute
/// fonts. Font configuration names can only contain asset file names and
/// sizes - no user data enters this projection.</summary>
[PresentationDependency("fonts.atlas")]
[PresentationDependency("fonts.glyph-tables")]
[PresentationTrigger(typeof(RefreshUiMessage))]
[PresentationTrigger(typeof(StructuralRefreshUiMessage))]
internal sealed unsafe class FontsPresentationProvider : PresentationProviderBase
{
    private readonly DevBridgePresentationMediaService _media;
    private readonly Dalamud.Interface.ManagedFontAtlas.IFontAtlas? _fontAtlas;
    private string? _fingerprint;

    public FontsPresentationProvider(ILogger<FontsPresentationProvider> logger, SpheneMediator mediator, DevBridgePresentationMediaService media, Dalamud.Interface.ManagedFontAtlas.IFontAtlas? fontAtlas)
        : base(logger, mediator)
    {
        _media = media;
        _fontAtlas = fontAtlas;
        SubscribeDirty<RefreshUiMessage>();
        SubscribeDirty<StructuralRefreshUiMessage>();
    }

    public override string ProviderId => DevBridgePresentationContract.FontsProvider;

    protected override void InvalidateCachedContent()
    {
        _fingerprint = null;
        base.InvalidateCachedContent();
    }

    protected override string? BuildStateJson()
    {
        var atlases = CollectAtlases();
        if (atlases.Count == 0)
        {
            RefreshState = "unloaded";
            return null;
        }

        var fingerprint = ComputeFingerprint(atlases);
        if (string.Equals(fingerprint, _fingerprint, StringComparison.Ordinal) && CachedStateJson != null)
        {
            return CachedStateJson;
        }

        RefreshState = "ready";
        IsPartial = false;
        var state = BuildState(atlases);
        var json = Serialize(state);
        _fingerprint = fingerprint;
        return json;
    }

    // GImGui is process-global and other plugins leave their own context
    // current between frames - resolving the atlas through the current context
    // can therefore land on a foreign atlas (seen live: a private context
    // containing only the built-in ProggyClean). Font handles always carry
    // their owning atlas, so distinct ContainerAtlas pointers are the reliable
    // enumeration. Sphene keeps its Lato/game/markdown fonts in the private
    // UiBuilder.FontAtlas, which is invisible to ImGui.GetIO().Fonts.
    private List<ImFontAtlasPtr> CollectAtlases()
    {
        var atlases = new List<ImFontAtlasPtr>();
        void AddFont(ImFontPtr font)
        {
            if (font.IsNull || font.ContainerAtlas.IsNull) return;
            AddAtlas(font.ContainerAtlas);
        }
        void AddAtlas(ImFontAtlasPtr atlas)
        {
            if (atlas.IsNull || atlas.Fonts.Size == 0 || atlas.Textures.Size == 0) return;
            for (var i = 0; i < atlases.Count; i++)
            {
                if (atlases[i].Handle == atlas.Handle) return;
            }
            atlases.Add(atlas);
        }
        // Shared atlas via a core font's container - context-independent.
        AddFont(TryFontPtr(() => UiBuilder.DefaultFont));
        AddFont(TryFontPtr(() => UiBuilder.IconFontFixedWidth));
        AddFont(TryFontPtr(() => UiBuilder.MonoFont));
        // The plugin-private managed atlas carries Sphene's Lato faces and the
        // AXIS game font; it is invisible to ImGui.GetIO().Fonts.
        AddAtlas(TryAtlas(() => _fontAtlas?.ImAtlas ?? default));
        return atlases;
    }

    private static string ComputeFingerprint(IReadOnlyList<ImFontAtlasPtr> atlases)
    {
        var builder = new StringBuilder(128);
        builder.Append(atlases.Count);
        foreach (var atlas in atlases)
        {
            builder.Append(';').Append(atlas.Fonts.Size).Append(';').Append(atlas.Textures.Size);
            for (var i = 0; i < atlas.Fonts.Size; i++)
            {
                var font = atlas.Fonts[i];
                builder.Append(';').Append((long)font.Handle).Append(':').Append(font.Glyphs.Size).Append(':').Append(font.FontSize);
            }
            for (var i = 0; i < atlas.Textures.Size; i++)
            {
                builder.Append(';').Append(i);
            }
        }
        return builder.ToString();
    }

    private PresentationFontsState BuildState(IReadOnlyList<ImFontAtlasPtr> atlases)
    {
        var textures = new List<PresentationFontTexture>();
        var canonMaps = new int[atlases.Count][];
        var diagnostics = new List<string>();
        for (var a = 0; a < atlases.Count; a++)
        {
            var atlas = atlases[a];
            var useColors = atlas.TexPixelsUseColors;
            diagnostics.Add($"atlas{a}: texW={atlas.TexWidth} texH={atlas.TexHeight} textures={atlas.Textures.Size} fonts={atlas.Fonts.Size}");
            var canon = BuildTextureCanon(atlas, a, diagnostics);
            canonMaps[a] = canon;
            for (var i = 0; i < canon.Length; i++)
            {
                if (canon[i] != i) continue;
                var texture = ReadTexture(atlas, i, useColors, a);
                var gpuNote = LastGpuFail is { } g ? $"({g})" : string.Empty;
                diagnostics.Add($"a{a}/t{i}:ship {(texture == null ? "null" + gpuNote : $"{texture.Width}x{texture.Height} {texture.PixelFormat}")}");
                if (texture != null) textures.Add(texture);
            }
        }

        var defaultFont = TryFontPtr(() => UiBuilder.DefaultFont);
        var iconFont = TryFontPtr(() => UiBuilder.IconFontFixedWidth);
        var iconFontPlain = TryFontPtr(() => UiBuilder.IconFont);
        var monoFont = TryFontPtr(() => UiBuilder.MonoFont);
        var spheneIcon = TryHandleFont(() => UI.Design.SpheneUI.IconFont);
        var uidFont = TryHandleFont(() => UI.Design.SpheneUI.UidFont);
        var displayFont = TryHandleFont(() => UI.Design.SpheneUI.DisplayFont);
        var headingFont = TryHandleFont(() => UI.Design.SpheneUI.HeadingFont);
        var gameFont = TryHandleFont(() => UI.Design.SpheneUI.GameFont);

        var fonts = new List<PresentationFontEntry>();
        var defaultIndex = -1;
        var iconIndex = -1;
        var monoIndex = -1;
        for (var a = 0; a < atlases.Count; a++)
        {
            var atlas = atlases[a];
            for (var i = 0; i < atlas.Fonts.Size; i++)
            {
                var font = atlas.Fonts[i];
                string? role = null;
                if (SameFont(font, defaultFont)) { role = "default"; defaultIndex = fonts.Count; }
                else if (SameFont(font, spheneIcon)) { role = "icon"; iconIndex = fonts.Count; }
                else if (SameFont(font, iconFont)) { role = iconIndex < 0 ? "icon" : "icon-fw"; if (iconIndex < 0) iconIndex = fonts.Count; }
                else if (SameFont(font, iconFontPlain)) { role = "icon-plain"; if (iconIndex < 0) iconIndex = fonts.Count; }
                else if (SameFont(font, monoFont)) { role = "mono"; monoIndex = fonts.Count; }
                else if (SameFont(font, uidFont)) role = "uid";
                else if (SameFont(font, displayFont)) role = "display";
                else if (SameFont(font, headingFont)) role = "heading";
                else if (SameFont(font, gameFont)) role = "game";
                fonts.Add(new PresentationFontEntry(
                    i,
                    a,
                    role,
                    ReadDebugName(font),
                    font.FontSize,
                    font.Scale,
                    font.Ascent,
                    font.Descent,
                    font.FallbackChar,
                    font.EllipsisChar,
                    font.DotChar,
                    ReadGlyphs(font, canonMaps[a]),
                    ReadKerning(font)));
            }
        }

        var uv = atlases[0].TexUvWhitePixel;
        var shippedHashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var texture in textures)
        {
            if (texture.MediaHash is { } hash) shippedHashes.Add(hash);
        }
        _media.PruneFontAtlasTexturesExcept(shippedHashes);
        return new PresentationFontsState(
            textures.ToArray(),
            fonts.ToArray(),
            uv.X, uv.Y,
            atlases[0].TexPixelsUseColors,
            defaultIndex,
            iconIndex,
            monoIndex,
            diagnostics.ToArray());
    }

    private PresentationFontTexture? ReadTexture(ImFontAtlasPtr atlas, int index, bool useColors, int atlasIndex)
    {
        byte* pixels;
        int width, height, bytesPerPixel;
        byte[] png;
        string format;
        if (useColors)
        {
            atlas.GetTexDataAsRGBA32(index, &pixels, &width, &height, &bytesPerPixel);
            if (pixels == null || width <= 0 || height <= 0 || bytesPerPixel != 4)
                return ReadTextureEntryPixels(atlas, index, atlasIndex, colored: true);
            var length = checked(width * height * bytesPerPixel);
            var copy = new byte[length];
            System.Runtime.InteropServices.Marshal.Copy((nint)pixels, copy, 0, length);
            png = EncodePng<Rgba32>(copy, width, height);
            format = "rgba32";
        }
        else
        {
            atlas.GetTexDataAsAlpha8(index, &pixels, &width, &height);
            if (pixels == null || width <= 0 || height <= 0)
                return ReadTextureEntryPixels(atlas, index, atlasIndex, colored: false);
            var length = checked(width * height);
            var copy = new byte[length];
            System.Runtime.InteropServices.Marshal.Copy((nint)pixels, copy, 0, length);
            png = EncodePng<L8>(copy, width, height);
            format = "l8";
        }
        var hash = _media.RegisterFontAtlasTexture(png, atlasIndex * 64 + index);
        return hash == null ? null : new PresentationFontTexture(index, atlasIndex, width, height, format, hash);
    }

    private PresentationFontTexture? ReadTextureEntryPixels(ImFontAtlasPtr atlas, int index, int atlasIndex, bool colored)
    {
        if (index >= atlas.Textures.Size) return null;
        var entry = atlas.Textures[index];
        var width = atlas.TexWidth;
        var height = atlas.TexHeight;
        byte[] png;
        string format;
        if (entry.TexPixelsRGBA32 != null && (colored || entry.TexPixelsAlpha8 == null))
        {
            var length = checked(width * height * 4);
            var copy = new byte[length];
            System.Runtime.InteropServices.Marshal.Copy((nint)entry.TexPixelsRGBA32, copy, 0, length);
            png = EncodePng<Rgba32>(copy, width, height);
            format = "rgba32";
        }
        else if (entry.TexPixelsAlpha8 != null)
        {
            var length = checked(width * height);
            var copy = new byte[length];
            System.Runtime.InteropServices.Marshal.Copy((nint)entry.TexPixelsAlpha8, copy, 0, length);
            png = EncodePng<L8>(copy, width, height);
            format = "l8";
        }
        else
        {
            return ReadTextureGpu(entry.TexID.Handle, atlasIndex, index);
        }
        var hash = _media.RegisterFontAtlasTexture(png, atlasIndex * 64 + index);
        return hash == null ? null : new PresentationFontTexture(index, atlasIndex, width, height, format, hash);
    }

    /// <summary>Font texture entries whose CPU-side pixel copy was already
    /// freed after the GPU upload carry a null pixel pointer. Their rasters
    /// still exist on the GPU texture behind TexID - resolve the
    /// ID3D11ShaderResourceView, copy into a staging texture and map it back.</summary>
    private string? LastGpuFail { get; set; }

    private PresentationFontTexture? ReadTextureGpu(ulong texIdHandle, int atlasIndex, int index)
    {
        LastGpuFail = null;
        if (texIdHandle == 0) { LastGpuFail = "gpuNoTexId"; return null; }
        var kernelDevice = KernelDevice.Instance();
        var context = kernelDevice != null ? (ID3D11DeviceContext*)kernelDevice->D3D11DeviceContext : null;
        if (context == null) { LastGpuFail = "gpuNoCtx"; return null; }
        var view = (ID3D11ShaderResourceView*)(nint)texIdHandle;
        ID3D11Resource* resource = null;
        view->GetResource(&resource);
        if (resource == null) { LastGpuFail = "gpuNoRes"; return null; }
        var texIid = TerraFX.Interop.Windows.IID.IID_ID3D11Texture2D;
        ID3D11Texture2D* source = null;
        if ((int)resource->QueryInterface(&texIid, (void**)&source) < 0 || source == null)
        {
            resource->Release();
            LastGpuFail = "gpuNot2D";
            return null;
        }
        D3D11_TEXTURE2D_DESC sourceDesc;
        source->GetDesc(&sourceDesc);
        var width = (int)sourceDesc.Width;
        var height = (int)sourceDesc.Height;
        if (width <= 0 || height <= 0 || sourceDesc.SampleDesc.Count > 1) { source->Release(); resource->Release(); LastGpuFail = $"gpuDims{width}x{height}/msaa{sourceDesc.SampleDesc.Count}"; return null; }
        var bytesPerTexel = sourceDesc.Format switch
        {
            DXGI_FORMAT.DXGI_FORMAT_R8_UNORM or DXGI_FORMAT.DXGI_FORMAT_A8_UNORM => 1,
            DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM or DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM => 4,
            DXGI_FORMAT.DXGI_FORMAT_B4G4R4A4_UNORM => 2,
            _ => 0
        };
        if (bytesPerTexel == 0) { source->Release(); resource->Release(); LastGpuFail = $"gpuFmt{(int)sourceDesc.Format}"; return null; }
        ID3D11Device* device = null;
        context->GetDevice(&device);
        if (device == null) { source->Release(); resource->Release(); LastGpuFail = "gpuNoDev"; return null; }
        var stagingDesc = sourceDesc;
        stagingDesc.MipLevels = 1;
        stagingDesc.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        stagingDesc.BindFlags = 0;
        stagingDesc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        stagingDesc.MiscFlags = 0;
        ID3D11Texture2D* staging = null;
        var hr = device->CreateTexture2D(&stagingDesc, null, &staging);
        if ((int)hr < 0 || staging == null) { source->Release(); resource->Release(); LastGpuFail = $"gpuStage{(int)hr:X8}"; return null; }
        context->CopyResource((ID3D11Resource*)staging, resource);
        D3D11_MAPPED_SUBRESOURCE mapped;
        hr = context->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped);
        byte[] copy;
        if ((int)hr >= 0 && mapped.pData != null)
        {
            var stride = checked(width * bytesPerTexel);
            copy = new byte[checked(height * stride)];
            for (var y = 0; y < height; y++)
                System.Runtime.InteropServices.Marshal.Copy((nint)((byte*)mapped.pData + (nuint)y * mapped.RowPitch), copy, y * stride, stride);
            context->Unmap((ID3D11Resource*)staging, 0);
        }
        else
        {
            copy = [];
            if ((int)hr >= 0) context->Unmap((ID3D11Resource*)staging, 0);
        }
        staging->Release();
        source->Release();
        resource->Release();
        if (copy.Length == 0) { LastGpuFail = $"gpuMap{(int)hr:X8}"; return null; }
        if (sourceDesc.Format == DXGI_FORMAT.DXGI_FORMAT_B4G4R4A4_UNORM)
        {
            var rgba = new byte[checked((long)width * height * 4)];
            for (var i = 0; i < width * height; i++)
            {
                var packed = copy[i * 2] | (copy[i * 2 + 1] << 8);
                rgba[i * 4] = (byte)(((packed >> 8) & 0xF) * 17);
                rgba[i * 4 + 1] = (byte)(((packed >> 4) & 0xF) * 17);
                rgba[i * 4 + 2] = (byte)((packed & 0xF) * 17);
                rgba[i * 4 + 3] = (byte)(((packed >> 12) & 0xF) * 17);
            }
            var png4444 = EncodePng<Rgba32>(rgba, width, height);
            var hash4444 = _media.RegisterFontAtlasTexture(png4444, atlasIndex * 64 + index);
            return hash4444 == null ? null : new PresentationFontTexture(index, atlasIndex, width, height, "rgba32", hash4444);
        }
        if (sourceDesc.Format == DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM)
        {
            for (var i = 0; i + 3 < copy.Length; i += 4) (copy[i], copy[i + 2]) = (copy[i + 2], copy[i]);
        }
        var png = bytesPerTexel == 4 ? EncodePng<Rgba32>(copy, width, height) : EncodePng<L8>(copy, width, height);
        var format = bytesPerTexel == 4 ? "rgba32" : "l8";
        var hash = _media.RegisterFontAtlasTexture(png, atlasIndex * 64 + index);
        return hash == null ? null : new PresentationFontTexture(index, atlasIndex, width, height, format, hash);
    }

    private static bool SameFont(ImFontPtr font, ImFontPtr candidate)
        => !candidate.IsNull && font.Handle == candidate.Handle;

    private static ImFontPtr TryFontPtr(Func<ImFontPtr> getter)
    {
        try { return getter(); } catch { return default; }
    }

    private static ImFontAtlasPtr TryAtlas(Func<ImFontAtlasPtr> getter)
    {
        try { return getter(); } catch { return default; }
    }

    private static ImFontPtr TryHandleFont(Func<Dalamud.Interface.ManagedFontAtlas.IFontHandle> getter)
    {
        try
        {
            var handle = getter();
            if (handle == null) return default;
            using var locked = handle.TryLock(out _);
            return locked == null ? default : locked.ImFont;
        }
        catch { return default; }
    }

    private static string? ReadDebugName(ImFontPtr font)
    {
        try
        {
            var cfg = font.ConfigData;
            if (cfg.IsNull || font.ConfigDataCount <= 0) return null;
            var name = cfg.Name.Trim((byte)0);
            return name.Length == 0 ? null : Encoding.UTF8.GetString(name);
        }
        catch { return null; }
    }

    private static unsafe int[] BuildTextureCanon(ImFontAtlasPtr atlas, int atlasIndex, List<string> diagnostics)
    {
        var size = atlas.Textures.Size;
        var canon = new int[size];
        var seen = new Dictionary<nint, int>(size);
        for (var i = 0; i < size; i++)
        {
            var entry = atlas.Textures[i];
            var px = entry.TexPixelsAlpha8 != null ? (nint)entry.TexPixelsAlpha8
                   : entry.TexPixelsRGBA32 != null ? (nint)entry.TexPixelsRGBA32 : 0;
            var key = px != 0 ? px : (nint)entry.TexID.Handle;
            if (seen.TryGetValue(key, out var first)) canon[i] = first;
            else { seen[key] = i; canon[i] = i; }
            diagnostics.Add($"a{atlasIndex}/t{i}:px={px:x} tid={entry.TexID.Handle:x} -> c{canon[i]}");
        }
        return canon;
    }

    private static float[] ReadGlyphs(ImFontPtr font, int[] texCanon)
    {
        var glyphs = font.Glyphs;
        var data = new float[checked(glyphs.Size * 11)];
        var offset = 0;
        for (var i = 0; i < glyphs.Size; i++)
        {
            var glyph = glyphs[i];
            var texIndex = (int)glyph.TextureIndex;
            if (texIndex >= 0 && texIndex < texCanon.Length) texIndex = texCanon[texIndex];
            var flags = (glyph.Visible != 0 ? 1 : 0) | (glyph.Colored != 0 ? 2 : 0) | (texIndex << 2);
            data[offset++] = glyph.Codepoint;
            data[offset++] = glyph.AdvanceX;
            data[offset++] = glyph.X0;
            data[offset++] = glyph.Y0;
            data[offset++] = glyph.X1;
            data[offset++] = glyph.Y1;
            data[offset++] = glyph.U0;
            data[offset++] = glyph.V0;
            data[offset++] = glyph.U1;
            data[offset++] = glyph.V1;
            data[offset++] = flags;
        }
        return data;
    }

    private static float[] ReadKerning(ImFontPtr font)
    {
        var pairs = font.KerningPairs;
        if (pairs.Size == 0) return [];
        var data = new float[checked(pairs.Size * 3)];
        var offset = 0;
        for (var i = 0; i < pairs.Size; i++)
        {
            var pair = pairs[i];
            data[offset++] = pair.Left;
            data[offset++] = pair.Right;
            data[offset++] = pair.AdvanceXAdjustment;
        }
        return data;
    }

    private static byte[] EncodePng<T>(byte[] pixels, int width, int height) where T : unmanaged, IPixel<T>
    {
        using var image = Image.LoadPixelData<T>(pixels, width, height);
        using var stream = new MemoryStream();
        image.SaveAsPng(stream);
        return stream.ToArray();
    }
}
