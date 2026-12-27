using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Sphene.UI.Design;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Sphene.Services.Mediator;

public abstract class WindowMediatorSubscriberBase : Window, IMediatorSubscriber, IDisposable
{
    protected readonly ILogger _logger;
    private readonly PerformanceCollectorService _performanceCollectorService;

    protected WindowMediatorSubscriberBase(ILogger logger, SpheneMediator mediator, string name,
        PerformanceCollectorService performanceCollectorService) : base(name)
    {
        _logger = logger;
        Mediator = mediator;
        _performanceCollectorService = performanceCollectorService;
        _logger.LogTrace("Creating {type}", GetType());

        Mediator.Subscribe<UiToggleMessage>(this, (msg) =>
        {
            if (msg.UiType == GetType())
            {
                var wasOpen = IsOpen;
#if SPHENE_DEV_BRIDGE
                Sphene.Development.DevBridge.DevBridgeUiUserInteraction.Report(GetType());
#endif
                _logger.LogDebug("UiToggleMessage received for {type}. Toggling window. Previous IsOpen={wasOpen}", GetType().Name, wasOpen);
                Toggle();
                _logger.LogDebug("Window toggled for {type}. New IsOpen={isOpen}", GetType().Name, IsOpen);
            }
        });
    }

    public SpheneMediator Mediator { get; }

    // The DI scope can run the dispose chain more than once - the guard lives here, not in Dispose(bool),
    // so derived overrides are skipped on re-entry too.
    private int _disposed;

    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Dispose(disposing: true);
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Windows that push their own theme scope in PreDraw (e.g.
    /// CompactUI) must not get the general window theme layered on top during DrawInternal.
    /// </summary>
    protected virtual bool AppliesOwnThemeScope => false;

    /// <summary>
    /// Whether the window renders the design-system chrome - themed surface, custom title bar, fold animation -
    /// instead of the native ImGui frame. On by default; overlays opt out.
    /// </summary>
    protected virtual bool UseSpheneChrome => !AppliesOwnThemeScope;

    /// <summary>Whether the title bar shows the fold toggle. Off for auto-resizing windows.</summary>
    protected virtual bool ChromeCollapsible => true;

    /// <summary>
    /// Whether the chrome draws its own title bar - windows starting with a full-width header band (e.g.
    /// the Sphene Hub) return false; that band acts as the drag region.
    /// </summary>
    protected virtual bool ChromeHasTitleBar => true;

    /// <summary>Draws the star-chart backdrop over the window surface, under all content. Opt-in per window.</summary>
    protected virtual bool ChromeWindowPattern => false;

    /// <summary>Whether DrawCollapsedContent replaces DrawInternal for the entire fold animation - only sensible when ChromeHasTitleBar is false.</summary>
    protected virtual bool DrawCollapsedDuringFold => false;

    /// <summary>Collapsed window height in unscaled units - defaults to the chrome title bar height.</summary>
    protected virtual float ChromeCollapsedHeight => SpheneUI.Chrome.TitleBarHeightUnscaled;

    /// <summary>Collapsed window width in unscaled units; 0 keeps the open width.</summary>
    protected virtual float ChromeCollapsedWidth => 0f;

    /// <summary>Content drawn instead of DrawInternal while the window is folded or folding - only used when DrawCollapsedDuringFold is set.</summary>
    protected virtual void DrawCollapsedContent() { }

    /// <summary>Title shown in the chrome title bar - defaults to the window name without its ###id suffix.</summary>
    protected virtual string ChromeTitle
    {
        get
        {
            var name = WindowName;
            var idx = name.IndexOf("##", StringComparison.Ordinal);
            return idx > 0 ? name[..idx] : name;
        }
    }

    /// <summary>Icon drawn left of the chrome title.</summary>
    protected virtual FontAwesomeIcon? ChromeIcon => null;

    /// <summary>Muted text rendered right of the title, before the right buttons.</summary>
    protected virtual string? ChromeTrailingText => null;

    /// <summary>
    /// Optional content drawn in the title bar between the title and the right-side buttons -
    /// receives the zone's min/max screen positions.
    /// </summary>
    protected virtual Action<Vector2, Vector2>? ChromeMiddleContent => null;

    /// <summary>Right-side title bar buttons; defaults to a close button honoring Window.ShowCloseButton.</summary>
    /// <summary>Optional texture drawn instead of ChromeIcon when set.</summary>
    protected virtual IDalamudTextureWrap? ChromeIconTexture => null;

    protected virtual IReadOnlyList<SpheneUI.Chrome.TitleBarButton>? ChromeRightButtons =>
        ShowCloseButton
            ? [new SpheneUI.Chrome.TitleBarButton(FontAwesomeIcon.Times, "Close", () => IsOpen = false)]
            : null;

    private string ChromeId => WindowName;

    /// <summary>Density profile resolved inside Draw - PreDraw runs before Begin so the real window size is unknown.</summary>
    private SpheneUI.DensityProfile _resolvedDensity = SpheneUI.DensityProfile.Compact;

#if SPHENE_DEV_BRIDGE
    private Vector2 _liveCapturePos;
    private Vector2 _liveCaptureSize;
    private ImDrawListPtr _liveCaptureDrawList;
    private float _liveCaptureCornerRounding;
#endif

    public override void PreDraw()
    {
        SpheneUI.Density.PushFrame(_resolvedDensity);
        if (UseSpheneChrome)
        {
            Flags |= ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoCollapse
                | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
                | ImGuiWindowFlags.NoBackground;
            if (ChromeCollapsible)
            {
                SpheneUI.Chrome.UpdateCollapse(this, ChromeId,
                    ChromeCollapsedHeight, ChromeCollapsedWidth);
            }
            SpheneUI.Chrome.FitToWorkArea(this);

            // Native resize grip stays hidden. The chrome draws its own frame.
            ImGui.PushStyleColor(ImGuiCol.ResizeGrip, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.ResizeGripHovered, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.ResizeGripActive, Vector4.Zero);
        }
        base.PreDraw();
    }

    public override void PostDraw()
    {
        SpheneUI.Scrollbar.Flush(WindowName);
        // The capture callback must land after ImGui.End -
        // child-window content is only fully ordered into the command stream once the window end merged it.
#if SPHENE_DEV_BRIDGE
        EmitLiveSurfaceCaptureIfRequested();
#endif
        if (UseSpheneChrome)
        {
            ImGui.PopStyleColor(3);
        }
        base.PostDraw();
        SpheneUI.Density.PopFrame();
    }

    public override void Draw()
    {
        try
        {
            // Window-scope values are only valid between Begin and End -
            // the post-End capture emission must use copies taken inside the scope.
#if SPHENE_DEV_BRIDGE
            _liveCapturePos = ImGui.GetWindowPos();
            _liveCaptureSize = ImGui.GetWindowSize();
            _liveCaptureDrawList = ImGui.GetWindowDrawList();
            ReportDevBridgeUserInteraction();
#endif
            // A throw mid-surface would otherwise strand the split depth - every card after would draw chrome-less.
            SpheneUI.Layout.ChannelSplitReset();
            if (AppliesOwnThemeScope)
            {
#if SPHENE_DEV_BRIDGE
                // Own-scope windows (CompactUI) pushed their theme in PreDraw, so the style already carries the window-family rounding.
                _liveCaptureCornerRounding = DevCaptureCornerRounding();
#endif
                _performanceCollectorService.LogPerformance(this, $"Draw", DrawInternal);
            }
            else
            {
                using var themeScope = SpheneUI.Theme.WindowScope();
                using var densityScope = SpheneUI.Density.AutoWindowScope(out _resolvedDensity);
#if SPHENE_DEV_BRIDGE
                // The silhouette radius is only defined inside the pushed theme scope - the capture emits after the scope popped,
                // so the value is copied here like position and size.
                _liveCaptureCornerRounding = DevCaptureCornerRounding();
#endif
                // Windows that opt out of the chrome must not get a ghost blur rect either.
                if (UseSpheneChrome)
                {
                    SpheneUI.Chrome.ThemedWindowBlur();
                }
                _performanceCollectorService.LogPerformance(this, $"Draw",
                    UseSpheneChrome ? DrawWithChrome : DrawInternal);
            }
#if SPHENE_DEV_BRIDGE
            EmitCaptureSentinelIfPending();
#endif
        }
        catch (Exception ex)
        {
            // One broken window must not abort WindowSystem.Draw and take all following windows down.
            _logger.LogError(ex, "Window {type} ({name}) failed to draw",
                GetType().Name, WindowName);
        }
    }

#if SPHENE_DEV_BRIDGE
    private void ReportDevBridgeUserInteraction()
    {
        var type = GetType();
        if (!Sphene.Development.DevBridge.DevBridgeUiUserInteraction.IsTracked(type)) return;
        var io = ImGui.GetIO();
        var hovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows);
        var focused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
        var clicked = hovered
            && (ImGui.IsMouseClicked(ImGuiMouseButton.Left)
                || ImGui.IsMouseClicked(ImGuiMouseButton.Right)
                || ImGui.IsMouseClicked(ImGuiMouseButton.Middle));
        var wheeled = hovered && MathF.Abs(io.MouseWheel) > float.Epsilon;
        var itemActive = focused && ImGui.IsAnyItemActive();
        if (clicked || wheeled || itemActive)
        {
            Sphene.Development.DevBridge.DevBridgeUiUserInteraction.Report(type);
        }
    }
#endif

    public override void OnOpen()
    {
        if (UseSpheneChrome && ChromeCollapsible)
        {
            SpheneUI.Chrome.ResetFold(this, ChromeId);
        }
        base.OnOpen();
    }

    private void DrawWithChrome()
    {
        if (ChromeHasTitleBar)
        {
            SpheneUI.Chrome.TitleBar(ChromeId, ChromeTitle, ChromeIcon,
                rightButtons: ChromeRightButtons, trailingText: ChromeTrailingText,
                collapsible: ChromeCollapsible, leadingTexture: ChromeIconTexture,
                middleContent: ChromeMiddleContent);
        }
        else
        {
            // Without a chrome title bar the content owns the window top - surface and border still come from the chrome.
            var drawList = ImGui.GetWindowDrawList();
            var windowPos = ImGui.GetWindowPos();
            SpheneUI.Chrome.DrawWindowSurface(drawList, windowPos,
                windowPos + ImGui.GetWindowSize(), ImGui.GetStyle().WindowRounding);
        }

        var foldAmount = ChromeCollapsible ? SpheneUI.Chrome.CollapseAmount(ChromeId) : 0f;
        if (ChromeWindowPattern && foldAmount < 1f)
        {
            var drawList = ImGui.GetWindowDrawList();
            var windowPos = ImGui.GetWindowPos();
            SpheneUI.Fx.Constellation(drawList, windowPos, windowPos + ImGui.GetWindowSize());
        }
        if (foldAmount >= 1f || (DrawCollapsedDuringFold && foldAmount > 0f))
        {
            DrawCollapsedContent();
            return;
        }

        using var contentFade = ImRaii.PushStyle(ImGuiStyleVar.Alpha,
            ImGui.GetStyle().Alpha * (1f - MathF.Min(1f, foldAmount * 1.4f)), foldAmount > 0f);
        DrawInternal();
    }

#if SPHENE_DEV_BRIDGE
    private ImDrawListPtr _liveCaptureSentinelDrawList;
    private bool _liveCaptureSentinelValid;
#endif

    // Child windows rasterize after the parent in BeginOrderWithinParent order -
    // a sentinel child begun after all content has the LAST draw list of the subtree,
    // so its capture callback runs after all content but before any window above in z-order.
    // Created only while a capture is pending.
#if SPHENE_DEV_BRIDGE
    /// <summary>Effective corner radius of the window silhouette in the active theme scope.</summary>
    protected virtual float DevCaptureCornerRounding()
        => ImGui.GetStyle().WindowRounding;

    // Capture logging is transition-based - per-frame lines would only flood the log bridge.
    private int _captureSentinelLogState;

    private void EmitCaptureSentinelIfPending()
    {
        _liveCaptureSentinelDrawList = default;
        _liveCaptureSentinelValid = false;
        if (!Development.DevBridge.Reference.DevBridgeLiveSurfaceCapture.HasPendingFor(
                GetType().Name, WindowName))
        {
            _captureSentinelLogState = 0;
            return;
        }
        const ImGuiWindowFlags sentinelFlags = ImGuiWindowFlags.NoInputs
            | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoScrollbar
            | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav
            | ImGuiWindowFlags.NoDecoration;
        // The end-of-content cursor sits below the visible window bottom for scrollable windows -
        // a child begun there is fully clipped and never enters the frame draw data.
        // The sentinel is pinned to the window's top-left interior instead: always inside the parent clip rect,
        // too small to grow CursorMaxPos.
        ImGui.SetCursorScreenPos(ImGui.GetWindowPos() + new Vector2(2f, 2f));
        if (ImGui.BeginChild("##livecapture-sentinel", new Vector2(4f, 4f), false, sentinelFlags))
        {
            _liveCaptureSentinelDrawList = ImGui.GetWindowDrawList();
            // AddCallback dereferences the last command even on an empty list -
            // a primitive keeps the buffer valid. Negative coordinates rasterize outside the viewport.
            _liveCaptureSentinelDrawList.AddRectFilled(
                new Vector2(-32f, -32f), new Vector2(-31f, -31f), 0xFF000000);
            _liveCaptureSentinelValid = true;
            if (_captureSentinelLogState != 1)
            {
                _captureSentinelLogState = 1;
                _logger.LogDebug("capture-sentinel: begun ok for {name}", WindowName);
            }
        }
        else
        {
            if (_captureSentinelLogState != 2)
            {
                _captureSentinelLogState = 2;
                _logger.LogDebug("capture-sentinel: BeginChild returned false for {name}", WindowName);
            }
        }
        ImGui.EndChild();
    }

    private void EmitLiveSurfaceCaptureIfRequested()
    {
        if (!IsOpen) return;
        var windowPos = _liveCapturePos;
        var windowSize = _liveCaptureSize;
        Development.DevBridge.Presentation.DevBridgeWindowGeometryInteraction.Report(
            GetType().Name, WindowName, windowPos, windowSize);
        // Folding/folded windows are transient states - a mid-fold frame would replace a good capture with garbage.
        if (ChromeCollapsible && SpheneUI.Chrome.CollapseAmount(ChromeId) > 0.001f) return;
        if (windowSize.X < 20f || windowSize.Y < 20f) return;
        if (Development.DevBridge.Reference.DevBridgeLiveSurfaceCapture.HasPendingFor(
                GetType().Name, WindowName))
        {
            // Without a valid sentinel the alternatives are worse than no capture (parent list fires before child content; foreground list is occlusion-vulnerable).
            // Leave the request pending - the service retries.
            if (!_liveCaptureSentinelValid) return;
            _logger.LogDebug("capture-emit: {name} pos={pos} size={size}",
                WindowName, windowPos, windowSize);
        }
        Development.DevBridge.Reference.DevBridgeLiveSurfaceCapture.EmitIfRequested(
            GetType().Name, WindowName, windowPos, windowSize,
            _liveCaptureSentinelValid ? _liveCaptureSentinelDrawList : _liveCaptureDrawList,
            _liveCaptureCornerRounding);
    }
#endif

    protected abstract void DrawInternal();

    public virtual Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    protected virtual void Dispose(bool disposing)
    {
        _logger.LogTrace("Disposing {type}", GetType());

        Mediator.UnsubscribeAll(this);
    }
}
