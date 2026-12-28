using Dalamud.Bindings.ImGui;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using KernelDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;

namespace Sphene.Services;

/// <summary>
/// Grabs a display-space rectangle from the game's back buffer via the swap chain's ID3D11 objects.
/// Runs on the render thread (UiBuilder.Draw) for a chrome-free capture.
/// </summary>
public sealed unsafe class ScreenCaptureService
{
    private const int KindBgra = 0;
    private const int KindRgba = 1;
    private const int KindR10G10B10A2 = 2;
    private const int KindR16G16B16A16Float = 3;

    private readonly ILogger<ScreenCaptureService> _logger;

    public ScreenCaptureService(ILogger<ScreenCaptureService> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Captures a display-space rect and runs it through the upload pipeline in one step -
    /// the shape every report/presentation consumer wants. Null when the region is empty
    /// or the back buffer was unavailable.
    /// </summary>
    public Utils.ImageUploadProcessor.Prepared? TryPrepare(Vector2 displayMin,
        Vector2 displayMax, string fileName, int maxDimension = 1280)
    {
        if (displayMax.X <= displayMin.X || displayMax.Y <= displayMin.Y) return null;
        if (!TryCapture(displayMin, displayMax, out var rgba, out var w, out var h)) return null;
        return Prepare(rgba, w, h, fileName, maxDimension);
    }

    /// <summary>
    /// Grabs a user-picked display-space rectangle off the composed screen via GDI -
    /// unlike the back-buffer path this includes the ImGui overlay, which is exactly what
    /// a reporter sees and selects. Windows-only; null everywhere else or on failure.
    /// </summary>
    public Utils.ImageUploadProcessor.Prepared? TryGrabScreenRegion(Vector2 displayMin,
        Vector2 displayMax, string fileName, int maxDimension = 1280)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (displayMax.X <= displayMin.X || displayMax.Y <= displayMin.Y) return null;
        try
        {
            var viewport = ImGui.GetMainViewport();
            var relMin = displayMin - viewport.Pos;
            var relMax = displayMax - viewport.Pos;
            // ImGui display coordinates map onto the game client area - resolve the client
            // origin in desktop pixels plus the render-to-client scale (HiDPI aware).
            var hwnd = (nint)viewport.PlatformHandle;
            var origin = new GdiPoint();
            var clientW = viewport.Size.X;
            var clientH = viewport.Size.Y;
            if (hwnd != IntPtr.Zero)
            {
                ClientToScreen(hwnd, ref origin);
                if (GetClientRect(hwnd, out var client))
                {
                    clientW = MathF.Max(1f, client.Right - client.Left);
                    clientH = MathF.Max(1f, client.Bottom - client.Top);
                }
            }
            var sx = clientW / MathF.Max(1f, viewport.Size.X);
            var sy = clientH / MathF.Max(1f, viewport.Size.Y);
            var left = (int)MathF.Round(origin.X + relMin.X * sx);
            var top = (int)MathF.Round(origin.Y + relMin.Y * sy);
            var width = Math.Max(1, (int)MathF.Round((relMax.X - relMin.X) * sx));
            var height = Math.Max(1, (int)MathF.Round((relMax.Y - relMin.Y) * sy));
            return GrabScreenPixels(left, top, width, height, fileName, maxDimension);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Capture] screen-region grab failed");
            return null;
        }
    }

    private Utils.ImageUploadProcessor.Prepared? GrabScreenPixels(int left, int top,
        int width, int height, string fileName, int maxDimension)
    {
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return null;
        IntPtr memDc = IntPtr.Zero;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            bitmap = CreateCompatibleBitmap(screenDc, width, height);
            if (memDc == 0 || bitmap == 0) return null;
            var old = SelectObject(memDc, bitmap);
            if (!BitBlt(memDc, 0, 0, width, height, screenDc, left, top, SrcCopy))
            {
                SelectObject(memDc, old);
                return null;
            }
            SelectObject(memDc, old);
            var bgra = new byte[width * height * 4];
            var info = new GdiBitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<GdiBitmapInfoHeader>(),
                Width = width,
                Height = -height, // top-down rows
                Planes = 1,
                BitCount = 32,
                Compression = 0, // BI_RGB
            };
            if (GetDIBits(memDc, bitmap, 0, (uint)height, bgra, ref info, 0) <= 0)
            {
                return null;
            }
            // GDI delivers BGRA - swizzle to the RGBA the upload pipeline expects.
            for (var i = 0; i < bgra.Length; i += 4)
            {
                (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);
            }
            using var image = SixLabors.ImageSharp.Image
                .LoadPixelData<SixLabors.ImageSharp.PixelFormats.Rgba32>(bgra, width, height);
            return Utils.ImageUploadProcessor.PrepareFromImage(image, fileName, maxDimension);
        }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static Utils.ImageUploadProcessor.Prepared? Prepare(byte[] rgba, int w, int h,
        string fileName, int maxDimension)
    {
        using var image = SixLabors.ImageSharp.Image
            .LoadPixelData<SixLabors.ImageSharp.PixelFormats.Rgba32>(rgba, w, h);
        return Utils.ImageUploadProcessor.PrepareFromImage(image, fileName, maxDimension);
    }

    /// <summary>
    /// Copies the pixels in viewport rect [min, max) into a fresh RGBA32 buffer - ImGui screen-space,
    /// rescaled when buffer and display differ; false on empty/unavailable.
    /// Reads the mid-frame back buffer (game only, no ImGui overlay).
    /// </summary>
    public bool TryCapture(Vector2 displayMin, Vector2 displayMax,
        out byte[] rgbaPixels, out int width, out int height)
    {
        rgbaPixels = [];
        width = 0;
        height = 0;
        var kernelDevice = KernelDevice.Instance();
        var swapChain = kernelDevice != null && kernelDevice->SwapChain != null
            ? (IDXGISwapChain*)kernelDevice->SwapChain->DXGISwapChain
            : null;
        if (swapChain == null)
        {
            return false;
        }
        return TryCaptureRegion(swapChain, displayMin, displayMax,
            out rgbaPixels, out width, out height);
    }

    /// <summary>
    /// Region copy core - reads the mid-frame back buffer (game only, no ImGui overlay).
    /// </summary>
    private bool TryCaptureRegion(IDXGISwapChain* swapChain, Vector2 displayMin,
        Vector2 displayMax, out byte[] rgbaPixels, out int width, out int height)
    {
        rgbaPixels = [];
        width = 0;
        height = 0;

        ID3D11Texture2D* backBuffer = null;
        ID3D11Device* device = null;
        ID3D11DeviceContext* context = null;
        ID3D11Texture2D* staging = null;
        try
        {
            var iid = TerraFX.Interop.Windows.IID.IID_ID3D11Texture2D;
            void* surface = null;
            // Flip-model swap chains rotate back buffers, so a fixed index can read a stale frame -
            // capturing mid-render hits exactly the frame being composed.
            var backBufferIndex = 0u;
            if (OperatingSystem.IsWindowsVersionAtLeast(10))
            {
                var sc3iid = TerraFX.Interop.Windows.IID.IID_IDXGISwapChain3;
                void* sc3raw = null;
                if (swapChain->QueryInterface(&sc3iid, &sc3raw) >= 0 && sc3raw != null)
                {
                    var sc3 = (IDXGISwapChain3*)sc3raw;
                    backBufferIndex = sc3->GetCurrentBackBufferIndex();
                    sc3->Release();
                }
            }
            if (swapChain->GetBuffer(backBufferIndex, &iid, &surface) < 0 || surface == null)
            {
                return false;
            }
            backBuffer = (ID3D11Texture2D*)surface;

            D3D11_TEXTURE2D_DESC desc;
            backBuffer->GetDesc(&desc);
            if (!TryFormatInfo(desc.Format, out var kind, out var bytesPerTexel))
            {
                _logger.LogDebug("[Capture] unsupported back buffer format {Format}",
                    (int)desc.Format);
                return false;
            }

            var viewport = ImGui.GetMainViewport();
            var relMin = displayMin - viewport.Pos;
            var relMax = displayMax - viewport.Pos;
            var sx = desc.Width / MathF.Max(1f, viewport.Size.X);
            var sy = desc.Height / MathF.Max(1f, viewport.Size.Y);
            var left = Math.Clamp((int)MathF.Round(relMin.X * sx), 0, (int)desc.Width);
            var top = Math.Clamp((int)MathF.Round(relMin.Y * sy), 0, (int)desc.Height);
            var right = Math.Clamp((int)MathF.Round(relMax.X * sx), 0, (int)desc.Width);
            var bottom = Math.Clamp((int)MathF.Round(relMax.Y * sy), 0, (int)desc.Height);
            var regionW = right - left;
            var regionH = bottom - top;
            if (regionW <= 0 || regionH <= 0)
            {
                return false;
            }

            backBuffer->GetDevice(&device);
            if (device == null)
            {
                return false;
            }
            device->GetImmediateContext(&context);
            if (context == null)
            {
                return false;
            }

            var stagingDesc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)regionW,
                Height = (uint)regionH,
                MipLevels = 1,
                ArraySize = 1,
                Format = desc.Format,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
                BindFlags = 0,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
                MiscFlags = 0,
            };
            if (device->CreateTexture2D(&stagingDesc, null, &staging) < 0 || staging == null)
            {
                _logger.LogWarning("[Capture] staging allocation failed");
                return false;
            }

            var box = new D3D11_BOX
            {
                left = (uint)left,
                top = (uint)top,
                front = 0,
                right = (uint)right,
                bottom = (uint)bottom,
                back = 1,
            };
            context->CopySubresourceRegion((ID3D11Resource*)staging, 0, 0, 0, 0,
                (ID3D11Resource*)backBuffer, 0, &box);

            D3D11_MAPPED_SUBRESOURCE mapped;
            if (context->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ,
                    0, &mapped) < 0 || mapped.pData == null)
            {
                return false;
            }
            try
            {
                rgbaPixels = ReadPixels(mapped, regionW, regionH, kind, bytesPerTexel);
            }
            finally
            {
                context->Unmap((ID3D11Resource*)staging, 0);
            }
            width = regionW;
            height = regionH;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Capture] screen region capture failed");
            return false;
        }
        finally
        {
            if (staging != null) staging->Release();
            if (context != null) context->Release();
            if (device != null) device->Release();
            if (backBuffer != null) backBuffer->Release();
        }
    }

    private static byte[] ReadPixels(D3D11_MAPPED_SUBRESOURCE mapped, int w, int h,
        int kind, int bytesPerTexel)
    {
        var result = new byte[w * h * 4];
        var rowBuffer = new byte[w * bytesPerTexel];
        for (var y = 0; y < h; y++)
        {
            Marshal.Copy(nint.Add((nint)mapped.pData, y * (int)mapped.RowPitch),
                rowBuffer, 0, rowBuffer.Length);
            var dst = y * w * 4;
            switch (kind)
            {
                case KindBgra:
                    for (var x = 0; x < w; x++)
                    {
                        var s = x * 4;
                        result[dst + s + 0] = rowBuffer[s + 2];
                        result[dst + s + 1] = rowBuffer[s + 1];
                        result[dst + s + 2] = rowBuffer[s + 0];
                        result[dst + s + 3] = 255;
                    }
                    break;
                case KindRgba:
                    for (var x = 0; x < w; x++)
                    {
                        var s = x * 4;
                        result[dst + s + 0] = rowBuffer[s + 0];
                        result[dst + s + 1] = rowBuffer[s + 1];
                        result[dst + s + 2] = rowBuffer[s + 2];
                        result[dst + s + 3] = 255;
                    }
                    break;
                case KindR10G10B10A2:
                    for (var x = 0; x < w; x++)
                    {
                        var packed = BitConverter.ToUInt32(rowBuffer, x * 4);
                        result[dst + x * 4 + 0] = (byte)((packed & 0x3FFu) * 255u / 1023u);
                        result[dst + x * 4 + 1] = (byte)(((packed >> 10) & 0x3FFu) * 255u / 1023u);
                        result[dst + x * 4 + 2] = (byte)(((packed >> 20) & 0x3FFu) * 255u / 1023u);
                        result[dst + x * 4 + 3] = 255;
                    }
                    break;
                default: // R16G16B16A16_FLOAT
                    for (var x = 0; x < w; x++)
                    {
                        var s = x * 8;
                        result[dst + x * 4 + 0] = HalfToByte(BitConverter.ToUInt16(rowBuffer, s + 0));
                        result[dst + x * 4 + 1] = HalfToByte(BitConverter.ToUInt16(rowBuffer, s + 2));
                        result[dst + x * 4 + 2] = HalfToByte(BitConverter.ToUInt16(rowBuffer, s + 4));
                        result[dst + x * 4 + 3] = 255;
                    }
                    break;
            }
        }
        return result;
    }

    private static byte HalfToByte(ushort bits)
        => (byte)Math.Clamp((int)(255f * (float)BitConverter.UInt16BitsToHalf(bits)), 0, 255);

    private static bool TryFormatInfo(DXGI_FORMAT format, out int kind, out int bytesPerTexel)
    {
        switch (format)
        {
            case DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM:
            case DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
                kind = KindBgra;
                bytesPerTexel = 4;
                return true;
            case DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM:
            case DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
                kind = KindRgba;
                bytesPerTexel = 4;
                return true;
            case DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_UNORM:
                kind = KindR10G10B10A2;
                bytesPerTexel = 4;
                return true;
            case DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT:
                kind = KindR16G16B16A16Float;
                bytesPerTexel = 8;
                return true;
            default:
                kind = KindBgra;
                bytesPerTexel = 4;
                return false;
        }
    }

    // ---- GDI screen grab (manual region picker) ----

    private const int SrcCopy = 0x00CC0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiPoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiBitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref GdiPoint lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out GdiRect lpRect);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy,
        IntPtr hdcSrc, int x1, int y1, int rop);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines,
        byte[] lpvBits, ref GdiBitmapInfoHeader lpbmi, uint usage);
}
