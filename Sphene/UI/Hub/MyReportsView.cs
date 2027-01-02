using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using Sphene.API.Data.Enum;
using Sphene.API.Dto.Group;
using Sphene.Services.Mediator;
using Sphene.UI.Design;
using Sphene.WebAPI;
using System.Numerics;
using System.Text.Json;

namespace Sphene.UI.Hub;

/// <summary>
/// The reporter's own "My Reports" inbox - a merged ticket list of content and
/// support reports with status badges and unread markers, plus a detail pane
/// carrying the captured region, the content snapshot, the resolution note and
/// the two-way conversation with the moderation team.
/// </summary>
public sealed class MyReportsView : MediatorSubscriberBase
{
    private static readonly string[] StateFilterItems = ["All", "Open", "Resolved"];
    private const int PageSize = 50;
    private const int ReplyMaxLength = 2000;
    private const float ListColumnWidth = 330f;

    private readonly ApiController _apiController;
    private List<MyReportItemDto> _items = [];
    private int _total;
    private bool _loaded;
    private bool _loading;
    private bool _dirty = true;
    private int _stateFilter;

    private (ReportThreadKind Kind, long Id)? _selected;
    private List<ReportThreadMessageDto> _thread = [];
    private bool _threadLoading;
    private ContentReportEvidenceDto? _evidence;
    private bool _evidenceLoading;
    private long _evidenceFor = -1;

    private string _reply = string.Empty;
    private Helpers.Emoji.EmojiEditQueue _replyEmojiQueue = new();
    private bool _sending;
    private string? _sendError;

    /// <summary>Last thread timestamp the reporter saw per report - drives the unread dot.</summary>
    private readonly Dictionary<(ReportThreadKind, long), DateTime> _seenThreadAt = new();

    public MyReportsView(ILogger<MyReportsView> logger, SpheneMediator mediator,
        ApiController apiController) : base(logger, mediator)
    {
        _apiController = apiController;
        Mediator.Subscribe<ReportMessageAddedMessage>(this, OnReportMessageAdded);
        Mediator.Subscribe<SessionContentWipedMessage>(this, _ => Reset());
    }

    /// <summary>Hub-supplied jump into the support-report page.</summary>
    public Action? OnReportProblem { get; set; }

    /// <summary>True when at least one ticket has an unseen staff reply - the rail
    /// item reads this for its activity dot.</summary>
    public bool HasUnreadStaffReply => _items.Any(IsUnread);

    /// <summary>Re-arm the lazy load - the hub calls this whenever the page activates.</summary>
    public void Activate() => _dirty = true;

    /// <summary>Session-content wipe - drops the loaded ticket list, open thread, evidence and composer so the next activation refetches for the new identity.</summary>
    public void Reset()
    {
        _items = [];
        _total = 0;
        _loaded = false;
        _loading = false;
        _dirty = true;
        _selected = null;
        _thread = [];
        _threadLoading = false;
        _evidence = null;
        _evidenceLoading = false;
        _evidenceFor = -1;
        _reply = string.Empty;
        _replyEmojiQueue = new();
        _sending = false;
        _sendError = null;
        _seenThreadAt.Clear();
        _previewSelect = null;
    }

    /// <summary>Workbench hook - selects the ticket once the list has loaded.</summary>
    internal void PreviewSelect(ReportThreadKind kind, long id) => _previewSelect = (kind, id);

    private (ReportThreadKind Kind, long Id)? _previewSelect;

    public void DrawContent(Vector4 accent)
    {
        EnsureLoaded();
        if (_previewSelect is { } wanted)
        {
            var match = _items.FirstOrDefault(
                r => r.Id == wanted.Id && r.Kind == wanted.Kind);
            if (match != null)
            {
                _previewSelect = null;
                Select(match);
            }
        }
        SpheneUI.Text.PageIntro("Everything you reported - its status, the captured evidence and the conversation with the moderation team.");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);

        var filter = _stateFilter;
        if (SpheneUI.Controls.Segmented("myreports-filter", ref filter, StateFilterItems))
        {
            _stateFilter = filter;
        }
        ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
        if (SpheneUI.Controls.PrimaryButton("Report a problem##myreports-new",
                FontAwesomeIcon.LifeRing))
        {
            OnReportProblem?.Invoke();
        }
        SpheneUI.AttachTooltip("Open the support report form - crash and bug reports live here too.");
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);

        var listW = ListColumnWidth * SpheneUI.Scale;
        var height = SpheneUI.Layout.FillToViewBottomHeight(SpheneUI.Spacing.X2.Scaled);
        if (SpheneUI.Layout.BeginScrollArea("##myreports-list",
                new Vector2(listW, height), border: true,
                contentPadding: new Vector2(4f, 4f) * SpheneUI.Scale))
        {
            DrawTicketList(accent);
        }
        SpheneUI.Layout.EndScrollArea();

        ImGui.SameLine(0f, SpheneUI.Spacing.CardGap.Scaled);
        var detailW = ImGui.GetContentRegionAvail().X;
        if (SpheneUI.Layout.BeginScrollArea("##myreports-detail",
                new Vector2(detailW, height), border: true,
                contentPadding: new Vector2(10f, 10f) * SpheneUI.Scale))
        {
            DrawDetail(accent);
        }
        SpheneUI.Layout.EndScrollArea();
    }

    private void EnsureLoaded()
    {
        if (!_dirty) return;
        _dirty = false;
        Reload(reset: true);
    }

    private void Reload(bool reset)
    {
        if (_loading) return;
        _loading = true;
        var skip = reset ? 0 : _items.Count;
        _ = Task.Run(async () =>
        {
            try
            {
                var page = await _apiController.UserGetMyReports(skip, PageSize)
                    .ConfigureAwait(false);
                if (reset)
                {
                    _items = page.Items;
                }
                else
                {
                    _items.AddRange(page.Items);
                }
                _total = page.Total;
                _loaded = true;
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "My Reports load failed");
            }
            finally
            {
                _loading = false;
            }
        });
    }

    private void DrawTicketList(Vector4 accent)
    {
        if (_loading && _items.Count == 0)
        {
            SpheneUI.Fx.SkeletonLine(0.92f);
            SpheneUI.Fx.SkeletonLine(0.78f);
            SpheneUI.Fx.SkeletonLine(0.84f);
            return;
        }
        if (_loaded && _items.Count == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Flag,
                "No reports yet",
                "Content, chat, crash and bug reports you file land here - with their status and the team's replies.");
            return;
        }

        var visible = 0;
        foreach (var item in _items)
        {
            if (!MatchesFilter(item)) continue;
            visible++;
            if (DrawTicketRow(item, accent))
            {
                Select(item);
            }
        }
        if (visible == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Inbox,
                "Nothing in this view", "Switch the filter to see the rest of your tickets.");
            return;
        }
        if (_items.Count < _total)
        {
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            if (SpheneUI.Icons.TextButton(FontAwesomeIcon.AngleDown, "Load more"))
            {
                Reload(reset: false);
            }
        }
    }

    private bool MatchesFilter(MyReportItemDto item) => _stateFilter switch
    {
        1 => IsOpen(item),
        2 => !IsOpen(item),
        _ => true,
    };

    private static bool IsOpen(MyReportItemDto item)
        => item.Kind == ReportThreadKind.Content
            ? item.State == (int)ReportState.Open
            : item.State == (int)API.Dto.Support.SupportReportStatus.New;

    private bool IsUnread(MyReportItemDto item)
        => item.LastMessageIsStaff && item.LastMessageAt is { } last
            && (!_seenThreadAt.TryGetValue((item.Kind, item.Id), out var seen) || last > seen);

    private bool DrawTicketRow(MyReportItemDto item, Vector4 accent)
    {
        var scale = SpheneUI.Scale;
        var width = ImGui.GetContentRegionAvail().X;
        var lineH = ImGui.GetTextLineHeight();
        var rowH = lineH * 2f + 12f * scale;
        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(width, rowH);
        var selected = _selected is { } sel && sel.Kind == item.Kind && sel.Id == item.Id;

        var clicked = ImGui.InvisibleButton(
            $"##myreport-row-{(int)item.Kind}-{item.Id}", new Vector2(width, rowH));
        var hovered = ImGui.IsItemHovered();
        var dl = ImGui.GetWindowDrawList();

        var tint = StateAccent(item);
        var radius = 6f * scale;
        if (selected || hovered)
        {
            dl.AddRectFilled(min, max, SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(selected ? accent : SpheneUI.Colors.TextPrimary,
                    selected ? 0.14f : 0.05f)), radius);
        }
        if (selected)
        {
            dl.AddRectFilled(min, min + new Vector2(2.5f * scale, rowH),
                SpheneUI.ColorUtils.ToU32(tint), radius, ImDrawFlags.RoundCornersLeft);
        }

        var padX = 9f * scale;
        var right = max.X - padX;
        var icon = KindIcon(item);
        var unread = IsUnread(item);
        var state = StateLabel(item);
        var iconSize = lineH * 1.5f;
        var iconY = min.Y + (rowH - iconSize) * 0.5f;
        using (SpheneUI.Icons.PushFont())
        {
            var glyph = icon.ToIconString();
            var gs = ImGui.CalcTextSize(glyph);
            dl.AddText(new Vector2(min.X + padX, iconY + (iconSize - gs.Y) * 0.5f),
                SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
                    tint, selected ? 1f : 0.85f)), glyph);
        }
        var textX = min.X + padX + iconSize + 8f * scale;
        var stateW = ImGui.CalcTextSize(state).X;
        var title = SpheneUI.Text.Ellipsize(item.Title,
            right - textX - stateW - (unread ? 18f : 8f) * scale);
        dl.PushClipRect(new Vector2(textX, min.Y),
            new Vector2(right - stateW - 8f * scale, min.Y + lineH + 6f * scale), true);
        dl.AddText(new Vector2(textX, min.Y + 5f * scale),
            SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextPrimary), title);
        dl.PopClipRect();
        dl.AddText(new Vector2(right - stateW, min.Y + 5f * scale),
            SpheneUI.ColorUtils.ToU32(tint), state);
        if (unread)
        {
            var dotR = 3f * scale;
            var dot = new Vector2(right - stateW - 12f * scale, min.Y + 5f * scale + lineH * 0.5f);
            dl.AddCircleFilled(dot, dotR, SpheneUI.ColorUtils.ToU32(accent));
        }

        var age = FormatAge(item.CreatedAt);
        var meta = item.Kind == ReportThreadKind.Support
            ? $"support · {age}"
            : $"{(item.TargetKind?.ToString() ?? "report").ToLowerInvariant()} · {age}";
        if (item.MessageCount > 0)
        {
            meta += $" · {item.MessageCount} message{(item.MessageCount == 1 ? "" : "s")}";
        }
        meta = SpheneUI.Text.Ellipsize(meta, right - textX - 6f * scale);
        dl.AddText(new Vector2(textX, min.Y + lineH + 7f * scale),
            SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.WithAlpha(
                SpheneUI.Colors.TextMuted, 0.85f)), meta);
        if (hovered)
        {
            SpheneUI.AttachTooltip((item.Snippet ?? item.Title)
                + "\n" + state + " · filed " + SpheneUI.Text.FormatDateTime(item.CreatedAt.ToLocalTime()));
        }
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X2);
        return clicked;
    }

    private void Select(MyReportItemDto item)
    {
        if (_selected is { } sel && sel.Kind == item.Kind && sel.Id == item.Id) return;
        _selected = (item.Kind, item.Id);
        _thread = [];
        _threadLoading = true;
        _sendError = null;
        _reply = string.Empty;
        _ = Task.Run(async () =>
        {
            try
            {
                var msgs = await _apiController.UserGetReportThread(item.Kind, item.Id)
                    .ConfigureAwait(false);
                _thread = msgs;
                if (msgs.Count > 0)
                {
                    _seenThreadAt[(item.Kind, item.Id)] = msgs[^1].CreatedAtUtc;
                }
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Report thread load failed");
            }
            finally
            {
                _threadLoading = false;
            }
        });

        _evidence = null;
        _evidenceFor = -1;
        if (item.Kind == ReportThreadKind.Content
            && (item.HasCapture || item.HasEvidence || item.HasSnapshot))
        {
            _evidenceLoading = true;
            _evidenceFor = item.Id;
            _ = Task.Run(async () =>
            {
                try
                {
                    _evidence = await _apiController.UserGetMyReportEvidence(item.Id)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "Report evidence load failed");
                }
                finally
                {
                    _evidenceLoading = false;
                }
            });
        }
    }

    private void DrawDetail(Vector4 accent)
    {
        var item = _selected is { } sel
            ? _items.FirstOrDefault(i => i.Kind == sel.Kind && i.Id == sel.Id)
            : null;
        if (item == null)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Flag, "No report selected",
                "Pick a ticket on the left to see its evidence, resolution and the conversation with the team.");
            return;
        }

        // Header: title + state badge + filing meta.
        var stateColor = StateAccent(item);
        SpheneUI.Layout.ActionBar(
            SpheneUI.Layout.BadgeWidth(StateLabel(item)) + 6f * SpheneUI.Scale,
            drawRight: () => SpheneUI.Layout.Badge(StateLabel(item), stateColor, solid: true),
            drawLeft: _ => SpheneUI.Text.Plain(item.Title));
        SpheneUI.Text.Muted(
            $"filed {SpheneUI.Text.FormatDateTime(item.CreatedAt.ToLocalTime())}"
            + (item.ReferenceCode != null ? $" · {item.ReferenceCode}" : string.Empty)
            + (item.ClosedAt != null
                ? $" · closed {SpheneUI.Text.FormatDateTime(item.ClosedAt.Value.ToLocalTime())}"
                : string.Empty));
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);

        // Evidence block - the captured area, the content snapshot, the manual upload.
        if (item.Kind == ReportThreadKind.Content)
        {
            DrawEvidence(item);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
        }

        DrawThread(item, accent);
    }

    private void DrawEvidence(MyReportItemDto item)
    {
        if (_evidenceLoading || _evidenceFor != item.Id)
        {
            SpheneUI.Fx.SkeletonLine(0.6f);
            return;
        }
        var evidence = _evidence;
        var hasImage = evidence?.CaptureBase64 != null || evidence?.ImageBase64 != null;
        var hasSnapshot = !string.IsNullOrWhiteSpace(evidence?.ContentSnapshotJson);
        if (!hasImage && !hasSnapshot)
        {
            return;
        }

        SpheneUI.Layout.SectionCard(() =>
        {
            var thumbH = 110f * SpheneUI.Scale;
            if (evidence?.CaptureBase64 != null)
            {
                var wrap = SpheneUI.Media.Texture(
                    $"myreport-capture:{item.Id}:{evidence.CaptureBase64.Length}",
                    Convert.FromBase64String(evidence.CaptureBase64));
                SpheneUI.Text.Muted("Region screenshot");
                if (wrap != null)
                {
                    var thumbW = thumbH * wrap.Width / MathF.Max(1f, wrap.Height);
                    SpheneUI.Media.Image(wrap,
                        new Vector2(MathF.Min(thumbW, SpheneUI.Controls.BoundedAvailX()), thumbH));
                }
                else
                {
                    SpheneUI.Media.Placeholder(new Vector2(160f * SpheneUI.Scale, thumbH));
                }
            }
            if (hasSnapshot)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                DrawSnapshot(evidence!.ContentSnapshotJson!);
            }
            if (evidence?.ImageBase64 != null)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                var wrap = SpheneUI.Media.Texture(
                    $"myreport-evidence:{item.Id}:{evidence.ImageBase64.Length}",
                    Convert.FromBase64String(evidence.ImageBase64));
                SpheneUI.Text.Muted("Attached screenshot");
                if (wrap != null)
                {
                    var thumbW = thumbH * wrap.Width / MathF.Max(1f, wrap.Height);
                    SpheneUI.Media.Image(wrap,
                        new Vector2(MathF.Min(thumbW, SpheneUI.Controls.BoundedAvailX()), thumbH));
                }
                else
                {
                    SpheneUI.Media.Placeholder(new Vector2(160f * SpheneUI.Scale, thumbH));
                }
            }
        }, title: "Evidence", icon: FontAwesomeIcon.Camera);
    }

    /// <summary>Renders the JSON content snapshot - the in-content source of truth -
    /// as a quoted callout plus the identifying meta line.</summary>
    private static void DrawSnapshot(string json)
    {
        static string? Prop(JsonElement root, params string[] names)
        {
            foreach (var name in names)
            {
                if (root.TryGetProperty(name, out var el)
                    && el.ValueKind == JsonValueKind.String)
                {
                    return el.GetString();
                }
            }
            return null;
        }
        string? kind = null, title = null, body = null, author = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            kind = Prop(root, "kind");
            title = Prop(root, "title");
            author = Prop(root, "authorUid", "senderUid", "uid");
            body = Prop(root, "body", "decryptedBody", "snippet", "description");
        }
        catch (JsonException)
        {
            body = json;
        }
        var text = !string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(body)
            ? title + "\n" + body
            : title ?? body;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }
        SpheneUI.Layout.Callout(text, FontAwesomeIcon.QuoteLeft,
            SpheneUI.Colors.TextMuted, title: "Reported content", emoji: true);
        var parts = new List<string>(2);
        if (kind != null) parts.Add(kind);
        if (author != null) parts.Add("by " + author);
        if (parts.Count > 0)
        {
            SpheneUI.Text.Muted(string.Join(" · ", parts));
        }
    }

    private void DrawThread(MyReportItemDto item, Vector4 accent)
    {
        SpheneUI.Layout.SectionCard(() =>
        {
            if (_threadLoading && _thread.Count == 0)
            {
                SpheneUI.Fx.SkeletonLine(0.9f);
                SpheneUI.Fx.SkeletonLine(0.7f);
            }
            else if (_thread.Count == 0)
            {
                SpheneUI.Text.MutedWrapped(
                    "No replies yet - the moderation team answers here when they pick up your report.");
            }
            else
            {
                for (var i = 0; i < _thread.Count; i++)
                {
                    if (i > 0) SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                    DrawThreadEntry(_thread[i], accent);
                }
            }

            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
            SpheneUI.Text.Muted(IsOpen(item)
                ? "Reply to the moderation team"
                : "Reply - this reopens the report");
            var availX = SpheneUI.Controls.BoundedAvailX();
            SpheneUI.Controls.InputTextMultiline("##myreport-reply", ref _reply,
                ReplyMaxLength, new Vector2(availX, 56f * SpheneUI.Scale),
                ImGuiInputTextFlags.CallbackAlways,
                Helpers.Emoji.EmojiEditQueue.OnCallback, ref _replyEmojiQueue);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            using (ImRaii.Group())
            {
                if (SpheneUI.Controls.PrimaryButton(
                        _sending ? "Sending..." : "Send reply##myreport-send",
                        FontAwesomeIcon.PaperPlane,
                        enabled: !_sending && !string.IsNullOrWhiteSpace(_reply)))
                {
                    SendReply(item);
                }
                if (!IsOpen(item))
                {
                    ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
                    SpheneUI.Text.Muted("reopens the report");
                }
            }
            if (_sendError != null)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                SpheneUI.Text.ColoredWrapped(_sendError, SpheneUI.Palette.Warning);
            }
        }, title: "Conversation", icon: FontAwesomeIcon.Comments);
    }

    private static void DrawThreadEntry(ReportThreadMessageDto msg, Vector4 accent)
    {
        var staff = msg.IsStaff;
        var label = staff ? "Sphene Support" : "You";
        Vector4? fill = staff
            ? SpheneUI.ColorUtils.LerpColor(
                SpheneUI.ColorUtils.LerpColor(SpheneUI.Layout.NavRailBandColor(), Vector4.One, 0.05f),
                accent, 0.14f)
            : null;
        SpheneUI.Layout.InnerCard(() =>
        {
            using (ImRaii.Group())
            {
                if (staff)
                {
                    SpheneUI.Icons.Icon(FontAwesomeIcon.ShieldAlt, color: accent);
                    ImGui.SameLine(0f, SpheneUI.Spacing.X4.Scaled);
                }
                SpheneUI.Text.Colored(label,
                    staff ? accent : SpheneUI.Colors.TextMuted);
                ImGui.SameLine(0f, SpheneUI.Spacing.X8.Scaled);
                SpheneUI.Text.Muted(SpheneUI.Text.FormatDateTime(msg.CreatedAtUtc.ToLocalTime()));
            }
            SpheneUI.Emoji.Wrapped(msg.Body, SpheneUI.Controls.BoundedAvailX());
        }, $"msg-{msg.Id}", accentColor: staff ? accent : null,
            padding: SpheneUI.Spacing.X8, fill: fill, borderAlpha: 0.25f);
    }

    private void SendReply(MyReportItemDto item)
    {
        var body = _reply.Trim();
        if (body.Length == 0) return;
        _sending = true;
        _sendError = null;
        _ = Task.Run(async () =>
        {
            try
            {
                var ok = await _apiController.UserPostReportMessage(
                    new ReportMessagePostDto(item.Kind, item.Id, body)).ConfigureAwait(false);
                if (!ok)
                {
                    _sendError = "The reply did not reach the server - try again.";
                }
                else
                {
                    _reply = string.Empty;
                    var msgs = await _apiController.UserGetReportThread(item.Kind, item.Id)
                        .ConfigureAwait(false);
                    _thread = msgs;
                    if (msgs.Count > 0)
                    {
                        _seenThreadAt[(item.Kind, item.Id)] = msgs[^1].CreatedAtUtc;
                    }
                    // A reply can reopen the ticket - the list row's state may have changed.
                    var page = await _apiController.UserGetMyReports(0, PageSize)
                        .ConfigureAwait(false);
                    _items = page.Items;
                    _total = page.Total;
                }
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Report reply failed");
                _sendError = "The reply did not reach the server - try again.";
            }
            finally
            {
                _sending = false;
            }
        });
    }

    private void OnReportMessageAdded(ReportMessageAddedMessage msg)
    {
        var m = msg.Message;
        if (_selected is { } sel && sel.Kind == m.Kind && sel.Id == m.ReportId)
        {
            _thread.RemoveAll(x => x.Id == m.Id);
            _thread.Add(m);
            _thread.Sort(static (a, b) => a.CreatedAtUtc.CompareTo(b.CreatedAtUtc));
            _seenThreadAt[(m.Kind, m.ReportId)] = m.CreatedAtUtc;
        }
        _dirty = true;
    }

    private static FontAwesomeIcon KindIcon(MyReportItemDto item)
    {
        if (item.Kind == ReportThreadKind.Support) return FontAwesomeIcon.LifeRing;
        return item.TargetKind switch
        {
            ReportTargetKind.Comment => FontAwesomeIcon.Comment,
            ReportTargetKind.News => FontAwesomeIcon.Newspaper,
            ReportTargetKind.Event => FontAwesomeIcon.CalendarAlt,
            ReportTargetKind.Blog => FontAwesomeIcon.BookOpen,
            ReportTargetKind.Profile => FontAwesomeIcon.UserCircle,
            ReportTargetKind.ChatMessage => FontAwesomeIcon.Envelope,
            _ => FontAwesomeIcon.Flag,
        };
    }

    private static string StateLabel(MyReportItemDto item)
    {
        if (item.Kind == ReportThreadKind.Support)
        {
            return ((API.Dto.Support.SupportReportStatus)item.State) switch
            {
                API.Dto.Support.SupportReportStatus.New => "NEW",
                API.Dto.Support.SupportReportStatus.Reviewed => "REVIEWED",
                _ => "ARCHIVED",
            };
        }
        return ((ReportState)item.State).ToString().ToUpperInvariant();
    }

    private static Vector4 StateAccent(MyReportItemDto item)
        => IsOpen(item) ? SpheneUI.Palette.CrystalBlue
            : item.Kind == ReportThreadKind.Content && item.State == (int)ReportState.Resolved
                ? SpheneUI.Colors.Success
            : item.Kind == ReportThreadKind.Support
                && item.State == (int)API.Dto.Support.SupportReportStatus.Reviewed
                ? SpheneUI.Colors.Success
            : SpheneUI.Colors.TextMuted;

    private static string FormatAge(DateTime createdUtc)
    {
        var age = DateTime.UtcNow - createdUtc.ToUniversalTime();
        if (age.TotalMinutes < 1) return "now";
        if (age.TotalHours < 1) return Math.Max(1, (int)age.TotalMinutes) + "m ago";
        if (age.TotalDays < 1) return Math.Max(1, (int)age.TotalHours) + "h ago";
        if (age.TotalDays < 7) return Math.Max(1, (int)age.TotalDays) + "d ago";
        return SpheneUI.Text.FormatShortDate(createdUtc.ToLocalTime());
    }
}
