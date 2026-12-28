using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.UI.Design;
using Sphene.Utils;
using System.Numerics;

namespace Sphene.UI.Components.Popup;

/// <summary>
/// Content-report dialog - reason picker plus free-text details for every reportable
/// surface (comments, posts, profiles, chat). The mandatory JSON content snapshot is the
/// evidence anchor; screenshots are optional and fully user-driven: a screen-region pick
/// ("Capture a screen region") plus a second, file-picked image.
/// </summary>
public sealed class ContentReportPopupHandler : IPopupHandler
{
    private static readonly string[] ReasonLabels = ["Spam", "Harassment", "NSFW", "Other"];
    private const int DetailsMaxLength = 1000;
    private const float RegionPickMinSize = 8f;

    private readonly FileDialogManager _fileDialogManager;
    private readonly ScreenCaptureService _screenCapture;
    private readonly ILogger<ContentReportPopupHandler> _logger;

    private ReportCreateDto _template = null!;
    private Func<ReportCreateDto, Task<bool>> _submit = null!;
    private ImageUploadProcessor.Prepared? _capture;
    private ImageUploadProcessor.Prepared? _evidence;
    private Helpers.Emoji.EmojiEditQueue _detailsEmojiQueue = new();
    private int _reasonIndex;
    private string _details = string.Empty;
    private bool _busy;
    private bool _picking;
    private string? _error;
    private string? _captureError;

    // Manual region capture: the popup closes, a fullscreen picker overlay takes a drag
    // rect, one clean frame presents without overlay, then GDI grabs the pixels.
    private bool _regionPicking;
    private bool _regionDragging;
    private Vector2 _regionDragStart;
    private Vector2 _grabMin;
    private Vector2 _grabMax;
    private int _grabDelay;
    private Task<ImageUploadProcessor.Prepared?>? _grabTask;
    private bool _reopenRequested;

    public ContentReportPopupHandler(FileDialogManager fileDialogManager,
        ScreenCaptureService screenCapture,
        ILogger<ContentReportPopupHandler> logger)
    {
        _fileDialogManager = fileDialogManager;
        _screenCapture = screenCapture;
        _logger = logger;
    }

    public Vector2 PopupSize => new(500, 540);

    public bool ShowClose => true;

    public void Open(OpenContentReportPopupMessage message)
    {
        _template = message.Template;
        _submit = message.Submit;
        _evidence = message.Evidence;
        _capture = null;
        _reasonIndex = (int)message.Template.Reason;
        _details = string.Empty;
        _busy = false;
        _picking = false;
        _error = null;
        _captureError = null;
        _regionPicking = false;
        _regionDragging = false;
        _grabDelay = 0;
        _grabTask = null;
        _reopenRequested = false;
    }

    public bool ConsumeReopenRequest()
    {
        var reopen = _reopenRequested;
        _reopenRequested = false;
        return reopen;
    }

    public void DrawContent()
    {
        SpheneUI.Text.Wrapped($"Report {KindLabel(_template.TargetKind)}");
        SpheneUI.Text.MutedWrapped(KindHint(_template.TargetKind));
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        var reason = _reasonIndex;
        if (SpheneUI.Controls.Segmented("report-reason", ref reason, ReasonLabels,
                SpheneUI.Controls.BoundedAvailX()))
        {
            _reasonIndex = reason;
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        var availX = SpheneUI.Controls.BoundedAvailX();
        SpheneUI.Text.Muted("Details (optional)");
        SpheneUI.Controls.InputTextMultiline("##report-details", ref _details,
            DetailsMaxLength, new Vector2(availX, 64f * SpheneUI.Scale),
            ImGuiInputTextFlags.CallbackAlways,
            Helpers.Emoji.EmojiEditQueue.OnCallback, ref _detailsEmojiQueue);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);

        DrawCaptureSection(availX);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
        DrawEvidenceSection(availX);

        if (_error != null)
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            SpheneUI.Text.ColoredWrapped(_error, SpheneUI.Palette.Warning);
        }

        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        var clicked = SpheneUI.Controls.DialogButtons("report-submit",
            _busy ? "Sending..." : "Send report", "Cancel");
        if (clicked == 2 || (clicked == 1 && _busy))
        {
            ImGui.CloseCurrentPopup();
            return;
        }
        if (clicked == 1 && !_busy)
        {
            Submit();
        }
    }

    /// <summary>
    /// Fullscreen region picker while the popup stays hidden - the drag draws on the
    /// foreground list above every window; releasing the left button takes the rect,
    /// right-click or Esc cancels and reopens the dialog.
    /// </summary>
    public void DrawOverlay()
    {
        if (_regionPicking)
        {
            DrawRegionPicker();
            return;
        }
        if (_grabDelay > 0)
        {
            if (--_grabDelay == 0)
            {
                var min = _grabMin;
                var max = _grabMax;
                _grabTask = Task.Run(
                    () => _screenCapture.TryGrabScreenRegion(min, max, "report-capture.png"));
            }
            return;
        }
        if (_grabTask is { } grabTask)
        {
            if (!grabTask.IsCompleted) return;
            _grabTask = null;
            if (grabTask.Status == TaskStatus.RanToCompletion && grabTask.Result != null)
            {
                _capture = grabTask.Result;
                _captureError = null;
            }
            else
            {
                _captureError = "The screen capture failed - you can try again or attach a file instead.";
            }
            _reopenRequested = true;
        }
    }

    private void DrawRegionPicker()
    {
        var io = ImGui.GetIO();
        var viewport = ImGui.GetMainViewport();

        // Invisible fullscreen window - topmost while picking - swallows every click so
        // the selection drag never hits the UI below.
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size);
        ImGui.SetNextWindowFocus();
        if (ImGui.Begin("##report-region-pick",
                ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove
                | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBackground
                | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoScrollbar
                | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav))
        {
            DrawRegionPickerContent(io, viewport);
        }
        ImGui.End();
    }

    private void DrawRegionPickerContent(ImGuiIOPtr io, ImGuiViewportPtr viewport)
    {
        var dl = ImGui.GetForegroundDrawList();
        dl.AddRectFilled(viewport.Pos, viewport.Pos + viewport.Size, 0x66000000);
        var hint = _regionDragging
            ? "Release to capture this area - Esc or right-click cancels"
            : "Drag a rectangle around the area to capture - Esc or right-click cancels";
        var hintW = ImGui.CalcTextSize(hint).X;
        dl.AddText(new Vector2(viewport.Pos.X + (viewport.Size.X - hintW) * 0.5f,
                viewport.Pos.Y + 40f * SpheneUI.Scale), 0xFFFFFFFF, hint);

        if (ImGui.IsKeyPressed(ImGuiKey.Escape)
            || io.MouseClicked[(int)ImGuiMouseButton.Right])
        {
            _regionPicking = false;
            _regionDragging = false;
            _reopenRequested = true;
            return;
        }
        if (io.MouseClicked[(int)ImGuiMouseButton.Left])
        {
            _regionDragStart = io.MousePos;
            _regionDragging = true;
        }
        if (!_regionDragging) return;

        var min = Vector2.Min(_regionDragStart, io.MousePos);
        var max = Vector2.Max(_regionDragStart, io.MousePos);
        min = Vector2.Max(min, viewport.Pos);
        max = Vector2.Min(max, viewport.Pos + viewport.Size);
        dl.AddRectFilled(min, max, 0x14FFFFFF);
        dl.AddRect(min, max, SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.Accent),
            0f, ImDrawFlags.None, 2f);
        if (!io.MouseReleased[(int)ImGuiMouseButton.Left]) return;

        _regionDragging = false;
        if (max.X - min.X < RegionPickMinSize || max.Y - min.Y < RegionPickMinSize) return;
        _regionPicking = false;
        _grabMin = min;
        _grabMax = max;
        // The picker was drawn every frame up to now - give the screen one clean frame
        // before grabbing so the selection chrome never lands in the screenshot.
        _grabDelay = 2;
    }

    /// <summary>The optional region screenshot - the reporter picks and takes it themselves.</summary>
    private void DrawCaptureSection(float availX)
    {
        var thumbH = 88f * SpheneUI.Scale;
        if (_capture != null)
        {
            var wrap = SpheneUI.Media.Texture(
                $"report-capture:{_capture.FileName}:{_capture.Bytes.Length}",
                _capture.Bytes);
            if (wrap != null)
            {
                var thumbW = thumbH * wrap.Width / MathF.Max(1f, wrap.Height);
                SpheneUI.Media.Image(wrap, new Vector2(MathF.Min(thumbW, availX), thumbH));
            }
            else
            {
                SpheneUI.Media.Placeholder(new Vector2(140f * SpheneUI.Scale, thumbH));
            }
            using (ImRaii.Group())
            {
                SpheneUI.Text.Muted($"Region screenshot · {_capture.Width}×{_capture.Height}");
                if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Times, "Remove"))
                {
                    _capture = null;
                }
            }
            return;
        }
        if (_captureError != null)
        {
            SpheneUI.Text.ColoredWrapped(_captureError, SpheneUI.Palette.Warning);
        }
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Crop,
                "Capture a screen region (optional)"))
        {
            _captureError = null;
            _regionPicking = true;
            _regionDragging = false;
            ImGui.CloseCurrentPopup();
        }
    }

    /// <summary>The optional second image - a screenshot the reporter picked manually.</summary>
    private void DrawEvidenceSection(float availX)
    {
        var thumbH = 72f * SpheneUI.Scale;
        if (_evidence != null)
        {
            var wrap = SpheneUI.Media.Texture(
                $"report-evidence:{_evidence.FileName}:{_evidence.Bytes.Length}",
                _evidence.Bytes);
            if (wrap != null)
            {
                var thumbW = thumbH * wrap.Width / MathF.Max(1f, wrap.Height);
                SpheneUI.Media.Image(wrap, new Vector2(MathF.Min(thumbW, availX), thumbH));
            }
            else
            {
                SpheneUI.Media.Placeholder(new Vector2(120f * SpheneUI.Scale, thumbH));
            }
            using (ImRaii.Group())
            {
                SpheneUI.Text.Muted($"Extra screenshot · {_evidence.Width}×{_evidence.Height}");
                if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Times, "Remove"))
                {
                    _evidence = null;
                }
            }
            return;
        }
        if (_picking)
        {
            SpheneUI.Text.Muted("Pick a screenshot file...");
            return;
        }
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Camera,
                "Attach an image file (optional)"))
        {
            _picking = true;
            _fileDialogManager.OpenFileDialog("Attach screenshot",
                ImageUploadProcessor.PickerFilter, (success, path) =>
                {
                    _picking = false;
                    if (!success || string.IsNullOrEmpty(path)) return;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var prepared = await ImageUploadProcessor.PrepareAsync(path)
                                .ConfigureAwait(false);
                            if (prepared != null)
                            {
                                _evidence = prepared;
                            }
                            else
                            {
                                _error = "That image could not be prepared - it may be unsupported or too large.";
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Report evidence image preparation failed");
                            _error = "That image could not be prepared - it may be unsupported or too large.";
                        }
                    });
                });
        }
    }

    private void Submit()
    {
        _busy = true;
        var dto = _template with
        {
            Reason = (ReportReason)_reasonIndex,
            Details = string.IsNullOrWhiteSpace(_details) ? null : _details.Trim(),
            CaptureImageBase64 = _capture?.Base64,
            CaptureContentType = _capture?.ContentType,
            EvidenceImageBase64 = _evidence?.Base64,
            EvidenceContentType = _evidence?.ContentType,
        };
        _ = Task.Run(async () =>
        {
            try
            {
                var ok = await _submit(dto).ConfigureAwait(false);
                if (!ok)
                {
                    _error = "The report did not reach the server - try again.";
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Content report submission failed");
                _error = "The report did not reach the server - try again.";
            }
            finally
            {
                _busy = false;
            }
        });
        ImGui.CloseCurrentPopup();
    }

    private static string KindLabel(ReportTargetKind kind) => kind switch
    {
        ReportTargetKind.Comment => "comment",
        ReportTargetKind.News => "news post",
        ReportTargetKind.Event => "event",
        ReportTargetKind.Blog => "chronicle",
        ReportTargetKind.Profile => "profile",
        ReportTargetKind.ChatMessage => "chat message",
        _ => "content",
    };

    private static string KindHint(ReportTargetKind kind) => kind switch
    {
        ReportTargetKind.ChatMessage =>
            "The chat is end-to-end encrypted - the message snapshot is the only content admins receive; add a screenshot if needed.",
        ReportTargetKind.Profile =>
            "Profile reports go to the platform admin team, not to a community's staff.",
        _ => "Reports go to the admin team together with a snapshot of the reported content.",
    };
}
