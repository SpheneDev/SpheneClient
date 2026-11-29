using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;

namespace Sphene.Development.DevBridge.Reference;

/// <summary>
/// Development-only bridge between the normal production CompactUI draw and a
/// pending live-surface capture request. The production window calls
/// <see cref="EmitIfRequested"/> at the end of its own draw on frames where the
/// window actually emitted content; the pending request appends an
/// ImDrawCallback to the viewport foreground draw list. When Dalamud's ImGui
/// renderer executes that command - strictly after every window draw list -
/// the game backbuffer already contains the fully composited window, so the
/// recorded copy sees the exact pixels the owner sees: real theme, fonts,
/// icons, media and state.
/// </summary>
internal static unsafe class DevBridgeLiveSurfaceCapture
{
    private static readonly System.Threading.Lock Gate = new();
    private static readonly ImDrawCallback CaptureCallback = OnCaptureExecuted;
    private static PendingRequest? _pending;

    public sealed record PendingRequest(
        Func<Vector2, Vector2, LiveSurfacePixels?> CaptureRegion,
        Func<Dictionary<string, long>> ProviderGenerations,
        Func<string?> ThemeName,
        TaskCompletionSource<LiveSurfaceCaptureResult> Completion);

    public sealed record LiveSurfacePixels(byte[] Rgba, int Width, int Height);

    public sealed record LiveSurfaceCaptureResult(
        bool Ok,
        string? Error,
        LiveSurfacePixels? Pixels,
        Vector2 Position,
        Vector2 LogicalSize,
        float UiScale,
        Vector2 FramebufferScale,
        string? ThemeName,
        IReadOnlyDictionary<string, long> Generations,
        double ImGuiTimeSeconds);

    /// <summary>Arms a single capture request. Only one may be pending.</summary>
    public static bool BeginPending(PendingRequest request)
    {
        lock (Gate)
        {
            if (_pending != null) return false;
            _pending = request;
            return true;
        }
    }

    /// <summary>Cancels a pending request that was never emitted, for example
    /// because the window did not draw before the caller's timeout.</summary>
    public static void CancelPending(PendingRequest request)
    {
        lock (Gate)
        {
            if (ReferenceEquals(_pending, request)) _pending = null;
        }
    }

    /// <summary>Called at the end of the production CompactUI window draw while
    /// the real window draw list is still current. A pending request consumes
    /// exactly one draw: the callback is appended to the viewport FOREGROUND
    /// draw list, which the renderer consumes strictly after every window draw
    /// list - so the window surface, border ring, child content and any
    /// separately drawn popout window are guaranteed to be issued before the
    /// copy. Foreground commands appended by later-drawn widgets still render
    /// after the callback and are excluded. The caller must only invoke this
    /// when the window actually emitted its body content (BeginChild open);
    /// skipped frames leave the request pending for the next draw.</summary>
    public static void EmitIfRequested(Vector2 windowPos, Vector2 windowSize)
    {
        PendingRequest? request;
        lock (Gate)
        {
            request = _pending;
            _pending = null;
        }
        if (request == null) return;

        CaptureToken token;
        try
        {
            var io = ImGui.GetIO();
            token = new CaptureToken(
                request,
                windowPos,
                windowPos + windowSize,
                windowSize,
                io.FontGlobalScale,
                io.DisplayFramebufferScale,
                SafeInvoke(request.ThemeName),
                SafeInvoke(request.ProviderGenerations),
                ImGui.GetTime());
        }
        catch (Exception ex)
        {
            request.Completion.TrySetResult(Failed("capture-metadata-failed", ex));
            return;
        }

        var handle = GCHandle.Alloc(token);
        try
        {
            ImGui.GetForegroundDrawList().AddCallback(CaptureCallback, (void*)GCHandle.ToIntPtr(handle));
        }
        catch (Exception ex)
        {
            handle.Free();
            request.Completion.TrySetResult(Failed("callback-registration-failed", ex));
        }
    }

    private static void OnCaptureExecuted(ImDrawList* parentList, ImDrawCmd* cmd)
    {
        GCHandle handle;
        try
        {
            handle = GCHandle.FromIntPtr((IntPtr)cmd->UserCallbackData);
        }
        catch
        {
            return;
        }
        if (!handle.IsAllocated || handle.Target is not CaptureToken token) return;
        try
        {
            var pixels = token.Request.CaptureRegion(token.Min, token.Max);
            if (pixels == null || pixels.Rgba.Length == 0 || pixels.Width <= 0 || pixels.Height <= 0)
            {
                token.Request.Completion.TrySetResult(new LiveSurfaceCaptureResult(
                    false, "capture-unavailable", null, token.Min, token.LogicalSize,
                    token.UiScale, token.FramebufferScale, token.ThemeName, token.Generations,
                    token.ImGuiTimeSeconds));
                return;
            }
            token.Request.Completion.TrySetResult(new LiveSurfaceCaptureResult(
                true, null, pixels, token.Min, token.LogicalSize, token.UiScale,
                token.FramebufferScale, token.ThemeName, token.Generations,
                token.ImGuiTimeSeconds));
        }
        catch (Exception ex)
        {
            token.Request.Completion.TrySetResult(Failed("capture-failed", ex));
        }
        finally
        {
            handle.Free();
        }
    }

    private static string? SafeInvoke(Func<string?> value)
    {
        try { return value(); } catch { return null; }
    }

    private static Dictionary<string, long> SafeInvoke(Func<Dictionary<string, long>> value)
    {
        try { return value(); } catch { return []; }
    }

    private static LiveSurfaceCaptureResult Failed(string error, Exception ex)
        => new(false, error + ":" + ex.GetType().Name, null, Vector2.Zero, Vector2.Zero, 1f, Vector2.One, null, new Dictionary<string, long>(StringComparer.Ordinal), 0d);

    private sealed record CaptureToken(
        PendingRequest Request,
        Vector2 Min,
        Vector2 Max,
        Vector2 LogicalSize,
        float UiScale,
        Vector2 FramebufferScale,
        string? ThemeName,
        IReadOnlyDictionary<string, long> Generations,
        double ImGuiTimeSeconds);
}
