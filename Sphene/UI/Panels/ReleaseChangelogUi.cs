using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Microsoft.Extensions.Logging;
using Sphene.Services;
using Sphene.Services.Mediator;
using Sphene.SpheneConfiguration;
using Sphene.UI.Components;
using System.Numerics;
using System.Linq;
using System.Text;
using Sphene.UI.Design;

namespace Sphene.UI.Panels;

public class ReleaseChangelogUi : WindowMediatorSubscriberBase
{
    private readonly UiSharedService _uiShared;
    private readonly SpheneConfigService _configService;
    private readonly ChangelogService _changelogService;
    private string _version = string.Empty;
    private volatile bool _loading;
    private List<ReleaseChangelogViewEntry> _entries = new();
    /// <summary>Service list the current _entries was built from - lets ApplyEntries no-op on identical payloads.</summary>
    private List<ReleaseChangelogViewEntry>? _appliedListSource;
    private bool _showTestBuildReleases;
    private string _pendingExpandVersion = string.Empty;
    private bool _embeddedInitialized;
    private bool _entriesRequested;
    private DateTime _entriesFetchedUtc;

    public ReleaseChangelogUi(
        ILogger<ReleaseChangelogUi> logger,
        UiSharedService uiShared,
        SpheneConfigService configService,
        SpheneMediator mediator,
        PerformanceCollectorService performanceCollectorService,
        ChangelogService changelogService)
        : base(logger, mediator, "Sphene Release Notes", performanceCollectorService)
    {
        _uiShared = uiShared;
        _configService = configService;
        _changelogService = changelogService;
        RespectCloseHotkey = true;
        ShowCloseButton = true;
        IsOpen = false;

        SizeConstraints = new()
        {
            MinimumSize = new Vector2(700, 720),
            MaximumSize = new Vector2(700, 720),
        };
        Flags |= ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoCollapse;

        Mediator.Subscribe<ShowReleaseChangelogMessage>(this, (msg) =>
        {
            _version = msg.CurrentVersion;
            WindowName = $"Sphene Release Notes - {_version}";
            // The startup popup always opens on the newest release - a selection left over
            // from an embedded hub deep link must not outdate what this popup exists to show.
            _selectedVersion = null;
            _pendingExpandVersion = string.Empty;
            IsOpen = true;

#if IS_TEST_BUILD
            _showTestBuildReleases = true;
#else
            _showTestBuildReleases = _configService.Current.ShowTestBuildChangelogs;
#endif

            StartLoadingEntries();
        });
    }

    /// <summary>Programmatically selects a release (news-card deep links, history restore) - applied to the row list on next draw.</summary>
    public void SelectRelease(string version)
    {
        _selectedVersion = version;
        _pendingExpandVersion = version;
    }

    private void StartLoadingEntries()
    {
        _entriesRequested = true;
        _pendingExpandVersion = string.Empty;
        if (_changelogService.TryGetCachedEntries(out var cached))
        {
            ApplyEntries(cached);
            _loading = false;
        }
        else
        {
            _loading = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var list = await _changelogService.GetChangelogEntriesAsync().ConfigureAwait(false);
                _entriesFetchedUtc = DateTime.UtcNow;
                ApplyEntries(list);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load release changelog entries");
            }
            finally
            {
                _loading = false;
            }
        });
    }

    /// <summary>
    /// Swaps the rendered list only when the service produced a new instance -
    /// identical payloads keep the current rows (and their scroll/expansion state) untouched.
    /// </summary>
    private void ApplyEntries(List<ReleaseChangelogViewEntry> list)
    {
        if (ReferenceEquals(list, _appliedListSource))
        {
            return;
        }
        var wasEmpty = _entries.Count == 0;
        _appliedListSource = list;
        _entries = list
            .OrderByDescending(e => ParseVersionSafe(e.Version))
            .ToList();
        if (wasEmpty || !string.IsNullOrEmpty(_selectedVersion))
        {
            _pendingExpandVersion = !string.IsNullOrEmpty(_selectedVersion)
                ? _selectedVersion
                : _entries.FirstOrDefault()?.Version ?? string.Empty;
        }
    }

    public override void OnClose()
    {
        if (!string.IsNullOrEmpty(_version))
        {
            _configService.Current.LastSeenVersionChangelog = _version;
            _configService.Save();
        }
        Mediator.Publish(new ReleaseChangelogClosedMessage());
    }

    /// <summary>The page's "?" help lives in the chrome title bar next to the close
    /// button - the window title already names the page, so no in-content header row
    /// carries the affordance.</summary>
    protected override IReadOnlyList<SpheneUI.Chrome.TitleBarButton>? ChromeRightButtons
    {
        get
        {
            var buttons = new List<SpheneUI.Chrome.TitleBarButton>
            {
                new(FontAwesomeIcon.Question, "About this page",
                    () => SpheneUI.Popups.ToggleFlyout("pagehelp:changelog"))
            };
            if (ShowCloseButton)
            {
                buttons.Add(new SpheneUI.Chrome.TitleBarButton(FontAwesomeIcon.Times, "Close", () => IsOpen = false));
            }

            return buttons;
        }
    }

    protected override void DrawInternal()
    {
        if (_uiShared.IsInGpose)
            return;

        if (SpheneUI.Popups.BeginFlyout("pagehelp:changelog"))
        {
            SpheneUI.Text.MutedWrapped("What changed in this release - fixes, features and things worth knowing.", ImGui.GetCursorPosX() + 320f * SpheneUI.Scale);
            SpheneUI.Popups.EndFlyout();
        }

        DrawControls();

        DrawReleaseList(includeFutureReleases: false, standalone: true);

        SpheneUI.Layout.Separator();
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.Row);
        var closeW = SpheneUI.Controls.SegAutoWidth("Okay close!",
            FontAwesomeIcon.Check, ImGui.GetFrameHeight());
        ImGui.SetCursorPosX(ImGui.GetCursorPosX()
            + MathF.Max(0f, ImGui.GetContentRegionAvail().X - closeW));
        if (SpheneUI.Controls.PrimaryButton("Okay close!", FontAwesomeIcon.Check))
        {
            IsOpen = false;
        }
    }

    internal void DrawEmbedded()
    {
        EnsureEmbeddedDefaults();
        if (!_entriesRequested
            || DateTime.UtcNow - _entriesFetchedUtc > TimeSpan.FromMinutes(5))
        {
            StartLoadingEntries();
        }

        DrawControls();
        var paneH = SpheneUI.Layout.FillToViewBottomHeight(4f);
        if (SpheneUI.Layout.BeginScrollArea("changelog_embedded_pane",
                new Vector2(-1, paneH), border: false,
                windowFlags: ImGuiWindowFlags.NoNav
                    | ImGuiWindowFlags.NoScrollbar
                    | ImGuiWindowFlags.NoScrollWithMouse))
        {
            DrawReleaseList(includeFutureReleases: true, standalone: false);
            SpheneUI.Layout.EndScrollArea();
        }
    }

    private void EnsureEmbeddedDefaults()
    {
        if (_embeddedInitialized)
            return;
        _embeddedInitialized = true;

        if (!string.IsNullOrEmpty(_version))
            return;

#if SPHENE_UI_WORKBENCH
        if (Plugin.WorkbenchVersionOverride is { } wbVersion)
        {
            _version = wbVersion;
        }
        else
#endif
        {
            var assemblyVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            _version = assemblyVersion != null
                ? (assemblyVersion.Revision > 0
                    ? $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}.{assemblyVersion.Revision}"
                    : $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{assemblyVersion.Build}")
                : string.Empty;
        }
#if IS_TEST_BUILD
        _showTestBuildReleases = true;
#else
        _showTestBuildReleases = _configService.Current.ShowTestBuildChangelogs;
#endif

        if (!string.IsNullOrEmpty(_version)
            && !string.Equals(_configService.Current.LastSeenVersionChangelog, _version, StringComparison.Ordinal))
        {
            _configService.Current.LastSeenVersionChangelog = _version;
            _configService.Save();
        }
    }


    private void DrawControls()
    {
#if !IS_TEST_BUILD
        var showTest = _showTestBuildReleases;
        if (SpheneUI.Controls.Toggle("Testbuilds##rel_testbuild", ref showTest))
        {
            _showTestBuildReleases = showTest;
            _configService.Current.ShowTestBuildChangelogs = showTest;
            _configService.Save();
            StartLoadingEntries();
        }
        SpheneUI.AttachTooltip("Toggle whether prerelease/testbuild releases are visible.");
        SpheneUI.Layout.VerticalSpace();
#endif
    }

    private string? _selectedVersion;
    private float _colScrollH;
    private float _colScrollWinH;
    private readonly HashSet<string> _expandedGroups = new(StringComparer.Ordinal);

    private void DrawReleaseList(bool includeFutureReleases, bool standalone)
    {
        if (_loading)
        {
            SpheneUI.Loading.Inline(SpheneLoadingTheme.Release, "Loading release notes");
            return;
        }

        var currentVersion = ParseVersionSafe(_version);
        var list = new List<ReleaseChangelogViewEntry>(_entries.Count);
        foreach (var entry in _entries)
        {
            if (!_showTestBuildReleases && entry.IsPrerelease)
            {
                continue;
            }
            if (!includeFutureReleases && ParseVersionSafe(entry.Version) > currentVersion)
            {
                continue;
            }
            list.Add(entry);
        }

        ApplyPendingExpansion(list);
        if (list.Count == 0)
        {
            SpheneUI.Layout.EmptyState(FontAwesomeIcon.Newspaper, "No release notes",
                "Changelog entries appear here once a release ships.");
            return;
        }

        var sel = list.FirstOrDefault(e =>
            string.Equals(e.Version, _selectedVersion, StringComparison.Ordinal));
        sel ??= list[0];
        _selectedVersion = sel.Version;

        var isLatest = ReferenceEquals(list[0], sel);
        if (standalone)
        {
            DrawStandaloneChangelog(list, sel, isLatest);
            return;
        }

        // No outer scroll, no table - two sibling scroll areas positioned per column (DESIGN.md column rule:
        // SetCursorScreenPos + ContentBounds, never nested scroll children inside scroll cells).
        var scale2 = ImGuiHelpers.GlobalScale;
        var origin = ImGui.GetCursorScreenPos();
        var availW = ImGui.GetContentRegionAvail().X;
        var gap = SpheneUI.Spacing.CardGap.Scaled;
        var colW0 = availW * 0.36f - gap * 0.5f;
        var colW1 = availW * 0.64f - gap * 0.5f;

        // Fixed scroll height from the stable window size - never from per-frame avail (that shifts while scrolling, flicker).
        var winH = ImGui.GetWindowSize().Y;
        if (_colScrollH <= 0f || MathF.Abs(_colScrollWinH - winH) > 1f)
        {
            _colScrollWinH = winH;
            _colScrollH = MathF.Max(80f * scale2,
                winH - (origin.Y - ImGui.GetWindowPos().Y) - 8f * scale2);
        }

        var c0min = origin.X;
        SpheneUI.ContentBounds.Push(new Vector2(c0min, c0min + colW0));
        SpheneUI.Text.Colored("Release Notes", SpheneUI.Colors.TextPrimary);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X2);
        SpheneUI.Text.MutedWrapped("All versions and changelogs in one place.",
            c0min + colW0);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        var verH = MathF.Max(60f * scale2,
            _colScrollH - (ImGui.GetCursorScreenPos().Y - origin.Y));
        if (SpheneUI.Layout.BeginScrollArea("rel-ver-scroll",
                new Vector2(colW0, verH)))
        {
            for (var i = 0; i < list.Count; i++)
            {
                DrawReleaseRowItem(list[i],
                    ReferenceEquals(list[i], sel), i == 0);
            }
            SpheneUI.Layout.EndScrollArea();
        }
        SpheneUI.ContentBounds.Pop();

        var c1min = c0min + colW0 + gap;
        ImGui.SetCursorScreenPos(new Vector2(c1min, origin.Y));
        SpheneUI.ContentBounds.Push(new Vector2(c1min, c1min + colW1));
        if (SpheneUI.Layout.BeginScrollArea("rel-det-scroll",
                new Vector2(colW1, _colScrollH)))
        {
            DrawReleaseDetail(sel, isLatest: isLatest);
            SpheneUI.Layout.EndScrollArea();
        }
        SpheneUI.ContentBounds.Pop();

        ImGui.SetCursorScreenPos(new Vector2(origin.X,
            origin.Y + _colScrollH));
    }

    /// <summary>
    /// Standalone popup layout: the version sidebar becomes a full-width dropdown above the
    /// detail pane - the newest visible release is selected by default, older versions stay
    /// reachable through the dropdown without costing permanent horizontal space.
    /// </summary>
    private void DrawStandaloneChangelog(List<ReleaseChangelogViewEntry> list,
        ReleaseChangelogViewEntry sel, bool isLatest)
    {
        // Fixed header zone: hero + description card stay pinned while highlights and
        // changelog scroll underneath. The column rides the window's true content
        // column (probed via a zero-size Dummy - the entry cursor sits indented) so
        // both sides keep the same slim inset the footer button has. The scroll child
        // is positioned at the column edge directly - a Dummy in between would snap
        // the cursor back to the column start and misalign it.
        var scale = ImGuiHelpers.GlobalScale;
        var footerHeight = ImGui.GetFrameHeightWithSpacing() + (ImGui.GetStyle().ItemSpacing.Y * 2f) + (scale * 6f);
        var posBefore = ImGui.GetCursorScreenPos();
        ImGui.Dummy(Vector2.Zero);
        var colX = ImGui.GetCursorScreenPos().X;
        ImGui.SetCursorScreenPos(new Vector2(colX, posBefore.Y));
        var contentR = ImGui.GetWindowPos().X + ImGui.GetWindowSize().X
            - (colX - ImGui.GetWindowPos().X);
        var colW = MathF.Max(60f * scale, contentR - colX);
        SpheneUI.ContentBounds.Push(new Vector2(colX, contentR));
        DrawReleaseHero(sel, list, colW, isLatest);
        SpheneUI.ContentBounds.Pop();
        ImGui.SetCursorScreenPos(new Vector2(colX,
            ImGui.GetCursorScreenPos().Y + SpheneUI.Spacing.X4.Scaled));
        var detailH = SpheneUI.Layout.FillToViewBottomHeight(footerHeight);
        if (SpheneUI.Layout.BeginScrollArea("rel-det-scroll-standalone",
                new Vector2(colW, detailH), border: false))
        {
            DrawReleaseSections(sel);
            SpheneUI.Layout.EndScrollArea();
        }
    }

    /// <summary>
    /// Version dropdown docked to a top-right anchor - over the banner hero when one
    /// exists, otherwise right-aligned in a slim flow row so bannerless releases keep
    /// the picker at the same spot. The width hugs the selected entry's label.
    /// </summary>
    private void DrawVersionPicker(List<ReleaseChangelogViewEntry> list,
        ReleaseChangelogViewEntry sel, float rightX, float topY, float maxWidth)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var preview = FormatVersionOption(sel, ReferenceEquals(sel, list[0]));
        var framePad = ImGui.GetStyle().FramePadding.X;
        var textW = ImGui.CalcTextSize(preview).X;
        var width = MathF.Min(maxWidth, textW + framePad * 2f + 30f * scale);
        width = MathF.Max(width, 120f * scale);
        if (textW + framePad * 2f + 30f * scale > maxWidth)
        {
            preview = SpheneUI.Text.Ellipsize(preview, maxWidth - framePad * 2f - 30f * scale);
        }

        var resume = ImGui.GetCursorScreenPos();
        ImGui.SetCursorScreenPos(new Vector2(rightX - width, topY));
        if (SpheneUI.Controls.BeginComboBox("##rel-ver-picker", preview, width))
        {
            for (var i = 0; i < list.Count; i++)
            {
                var entry = list[i];
                var label = $"{FormatVersionOption(entry, i == 0)}##relvp_{entry.Version}";
                if (SpheneUI.Controls.Selectable(label,
                        string.Equals(entry.Version, sel.Version, StringComparison.Ordinal)))
                {
                    _selectedVersion = entry.Version;
                }
            }
            SpheneUI.Controls.EndComboBox();
        }
        SpheneUI.AttachTooltip("Pick which release notes to read - the newest release is selected by default.");
        var itemMax = ImGui.GetItemRectMax();
        ImGui.SetCursorScreenPos(resume);
        if (topY >= resume.Y)
        {
            // Flow row (no banner): reserve the row height in the normal layout.
            ImGui.SetCursorScreenPos(new Vector2(resume.X, itemMax.Y));
        }
    }

    private static string FormatVersionOption(ReleaseChangelogViewEntry entry, bool isLatest)
    {
        var label = $"v{entry.Version}";
        if (isLatest)
        {
            label += "  ·  Latest";
        }
        if (entry.IsPrerelease)
        {
            label += "  ·  Testbuild";
        }
        if (!string.IsNullOrWhiteSpace(entry.Date))
        {
            label += $"  ·  {FormatReleaseDate(entry.Date)}";
        }
        return label;
    }

    private void DrawReleaseRowItem(ReleaseChangelogViewEntry e,
        bool selected, bool isLatest)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var accent = SpheneUI.Theme.Current.AccentCyan;
        var pad = 8f * scale;
        var w = ImGui.GetContentRegionAvail().X;
        var lineH = ImGui.GetTextLineHeight();
        var h = lineH * 2.3f + pad * 2f;
        var clicked = ImGui.InvisibleButton($"##relv_{e.Version}",
            new Vector2(w, h));
        var hovered = ImGui.IsItemHovered();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var dl = ImGui.GetWindowDrawList();

        if (selected)
        {
            dl.AddRectFilled(min, max, SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(accent, 0.16f)), 8f * scale);
            dl.AddRect(min, max, SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(accent, 0.5f)), 8f * scale);
        }
        else
        {
            dl.AddRectFilled(min, max, SpheneUI.ColorUtils.ToU32(
                hovered ? SpheneUI.Layout.NavRailBandColor()
                        : SpheneUI.Colors.Surface), 8f * scale);
            dl.AddRect(min, max, SpheneUI.ColorUtils.ToU32(
                SpheneUI.ColorUtils.WithAlpha(SpheneUI.Colors.Border, 0.3f)),
                8f * scale);
        }

        var tx = min.X + pad;
        var ty = min.Y + pad;
        dl.AddText(new Vector2(tx, ty), SpheneUI.ColorUtils.ToU32(
            e.IsPrerelease ? SpheneUI.Colors.Warning
                           : SpheneUI.Colors.TextPrimary),
            $"v{e.Version}");
        tx += ImGui.CalcTextSize($"v{e.Version}").X + 8f * scale;
        if (isLatest)
        {
            var badge = "Latest";
            var bw = ImGui.CalcTextSize(badge).X + 12f * scale;
            var bh = lineH * 1.15f;
            dl.AddRectFilled(new Vector2(tx, ty - 1f * scale),
                new Vector2(tx + bw, ty - 1f * scale + bh),
                SpheneUI.ColorUtils.ToU32(
                    SpheneUI.ColorUtils.WithAlpha(accent, 0.28f)), bh * 0.5f);
            dl.AddText(new Vector2(tx + 6f * scale, ty),
                SpheneUI.ColorUtils.ToU32(accent), badge);
        }
        var chev = FontAwesomeIcon.ChevronRight.ToIconString();
        float chevW;
        using (SpheneUI.Icons.PushFont())
        {
            chevW = ImGui.CalcTextSize(chev).X;
        }
        if (!string.IsNullOrWhiteSpace(e.Date))
        {
            var dateText = FormatReleaseDate(e.Date);
            var dw = ImGui.CalcTextSize(dateText).X;
            dl.AddText(new Vector2(max.X - pad - chevW - 10f * scale - dw, ty),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted), dateText);
        }

        var sub = !string.IsNullOrWhiteSpace(e.Title) ? e.Title
            : !string.IsNullOrWhiteSpace(e.Description) ? e.Description
            : string.Empty;
        if (sub.Length > 0)
        {
            dl.PushClipRect(new Vector2(min.X + pad, ty + lineH * 1.25f),
                new Vector2(max.X - pad - chevW - 8f * scale, max.Y), true);
            dl.AddText(new Vector2(min.X + pad, ty + lineH * 1.25f),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted),
                SpheneUI.Text.Ellipsize(sub,
                    max.X - min.X - pad * 2 - chevW - 8f * scale));
            dl.PopClipRect();
        }

        using (SpheneUI.Icons.PushFont())
        {
            dl.AddText(new Vector2(max.X - pad - chevW,
                    min.Y + (h - lineH) * 0.5f),
                SpheneUI.ColorUtils.ToU32(
                    selected ? accent : SpheneUI.Colors.TextMuted), chev);
        }
        if (clicked)
        {
            _selectedVersion = e.Version;
        }
        ImGui.SetCursorScreenPos(new Vector2(min.X, max.Y));
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
    }

    private void DrawReleaseDetail(ReleaseChangelogViewEntry e,
        List<ReleaseChangelogViewEntry>? pickerList = null, bool isLatest = false)
    {
        DrawReleaseHero(e, pickerList, isLatest: isLatest);
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        DrawReleaseSections(e);
    }

    /// <summary>
    /// Banner hero with the release info overlay plus the description card. With a
    /// banner the two share one outline: the side strokes continue straight down past
    /// the hero's (still fully rounded) bottom edge into the card - the banner keeps
    /// its own rounded bottom edge as an inner "tab" line. The card surface extends
    /// up behind the hero so the corner scoops read as one grown surface.
    /// </summary>
    private void DrawReleaseHero(ReleaseChangelogViewEntry e,
        List<ReleaseChangelogViewEntry>? pickerList = null, float contentW = -1f,
        bool isLatest = false)
    {
        var accent = SpheneUI.Theme.Current.AccentCyan;
        var scale = ImGuiHelpers.GlobalScale;
        var dl = ImGui.GetWindowDrawList();
        // Card 1 - edge-to-edge banner hero with the release info overlaid (mockup) -
        // falls back to a plain text card when no banner exists.
        var bannerBytes = _changelogService.GetCachedImage(e.Banner);
        var wrap = bannerBytes != null
            ? SpheneUI.Media.Texture($"clb:{e.Banner}", () => bannerBytes)
            : null;
        var heroText = !string.IsNullOrWhiteSpace(e.Description)
            ? e.Description
            : !string.IsNullOrWhiteSpace(e.Title) ? e.Title : string.Empty;
        var hasDesc = !string.IsNullOrWhiteSpace(heroText);
        var lineH = ImGui.GetTextLineHeight();
        var nd = hasDesc ? NormalizeDescription(heroText) : string.Empty;
        var important = hasDesc
            && nd.Contains("!!IMPORTANT!!", StringComparison.Ordinal);
        var fuseDesc = wrap != null && hasDesc && !important;
        var heroRnd = 10f * scale;
        var leftX = ImGui.GetCursorScreenPos().X;
        var bw = contentW > 0f ? contentW : ImGui.GetContentRegionAvail().X;
        var cardPad = 12f * scale;

        // Measure the fused card early - its surface is laid down before the hero so
        // the artwork's rounded bottom corners reveal card, not window background.
        List<string>? fusedLines = null;
        var fusedCardH = 0f;
        if (fuseDesc)
        {
            fusedLines = WrapDescriptionLines(nd, bw - cardPad * 2f);
            fusedCardH = cardPad * 2f + fusedLines.Count * lineH;
        }

        if (wrap != null)
        {
            var bh = MathF.Min(bw * 0.24f, 148f * scale);
            var heroTop = ImGui.GetCursorScreenPos().Y;
            if (fuseDesc)
            {
                dl.AddRectFilled(new Vector2(leftX, heroTop + bh - heroRnd),
                    new Vector2(leftX + bw, heroTop + bh + fusedCardH),
                    SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.Surface),
                    heroRnd, ImDrawFlags.RoundCornersBottom);
            }
            ImGui.Dummy(new Vector2(bw, bh));
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            var heroMaxY = max.Y;
            var rnd = heroRnd;
            SpheneUI.Media.ImageInRect(dl, wrap, min, max, ImageFit.Cover,
                rounding: rnd);

            // Flat tint plus a bottom scrim - the artwork stays visible while the
            // overlaid text keeps its contrast even over the bright parts.
            var darkB = new Vector4(0f, 0f, 0f, 0.85f);
            var clear = new Vector4(0f, 0f, 0f, 0f);
            var flatTint = new Vector4(0f, 0f, 0f, 0.34f);
            SpheneUI.Media.FillRoundedGradient(dl, min, max,
                flatTint, flatTint, flatTint, flatTint, rnd);
            SpheneUI.Media.FillRoundedGradient(dl,
                new Vector2(min.X, min.Y + bh * 0.15f), max,
                clear, clear, darkB, darkB, rnd, ImDrawFlags.RoundCornersBottom);
            if (!fuseDesc)
            {
                dl.AddRect(min, max, SpheneUI.ColorUtils.ToU32(
                    SpheneUI.ColorUtils.WithAlpha(accent, 0.35f)), rnd);
            }

            var pad2 = 14f * scale;
            var white = SpheneUI.ColorUtils.ToU32(Vector4.One);
            var subWhite = SpheneUI.ColorUtils.ToU32(
                new Vector4(1f, 1f, 1f, 0.82f));
            var font = ImGui.GetFont();
            var verSize = lineH * 1.7f;
            var hasTitle = !string.IsNullOrWhiteSpace(e.Title);
            var blockH = verSize + lineH * 0.45f
                + (hasTitle ? lineH * 1.15f : 0f) + lineH;
            var ty = max.Y - pad2 * 0.75f - blockH;
            var tx = min.X + pad2;
            var verText = $"v{e.Version}";
            var verW = ImGui.CalcTextSize(verText).X * (verSize / lineH);

            dl.AddText(font, verSize, new Vector2(tx, ty), white, verText);

            // The badge names what the entry actually is: the newest visible
            // release gets "Latest Release", older testbuilds get "Testbuild",
            // older regular releases show no badge.
            var badge = isLatest ? "Latest Release"
                : e.IsPrerelease ? "Testbuild" : null;
            if (badge != null)
            {
                var badgeColor = isLatest ? accent : SpheneUI.Colors.Warning;
                var bw2 = ImGui.CalcTextSize(badge).X + 16f * scale;
                var bh2 = lineH * 1.35f;
                var badgeX = tx + verW + 10f * scale;
                var badgeY = ty + (verSize - bh2) * 0.55f;
                dl.AddRectFilled(new Vector2(badgeX, badgeY),
                    new Vector2(badgeX + bw2, badgeY + bh2),
                    SpheneUI.ColorUtils.ToU32(
                        SpheneUI.ColorUtils.WithAlpha(badgeColor, 0.85f)),
                    bh2 * 0.5f);
                dl.AddText(new Vector2(badgeX + 8f * scale,
                        badgeY + (bh2 - lineH) * 0.5f),
                    SpheneUI.ColorUtils.ToU32(new Vector4(1f, 1f, 1f, 1f)), badge);
            }

            var lineY = ty + verSize + lineH * 0.4f;
            if (hasTitle)
            {
                dl.PushClipRect(new Vector2(tx, lineY),
                    new Vector2(max.X - pad2, lineY + lineH * 1.2f), true);
                dl.AddText(new Vector2(tx, lineY), white, e.Title);
                dl.PopClipRect();
                lineY += lineH * 1.15f;
            }
            if (!string.IsNullOrWhiteSpace(e.Date))
            {
                dl.AddText(new Vector2(tx, lineY), subWhite,
                    FormatReleaseDate(e.Date));
            }
            if (pickerList != null)
            {
                DrawVersionPicker(pickerList, e, max.X - 10f * scale,
                    min.Y + 10f * scale, bw * 0.55f);
            }
            if (fuseDesc && fusedLines != null)
            {
                // Flush attachment: rewind past the inter-item spacing so the card
                // shares the hero's bottom edge exactly, then drop the text into the
                // surface that was already laid down behind the artwork.
                ImGui.SetCursorScreenPos(new Vector2(min.X, heroMaxY));
                ImGui.Dummy(new Vector2(bw, fusedCardH));
                var cardMin = ImGui.GetItemRectMin();
                var cardMax = ImGui.GetItemRectMax();
                DrawDescriptionLines(fusedLines, cardMin, cardPad, lineH);

                var outline = SpheneUI.ColorUtils.ToU32(
                    SpheneUI.ColorUtils.WithAlpha(accent, 0.35f));
                dl.AddRect(min, cardMax, outline, heroRnd);
                dl.AddLine(new Vector2(min.X + heroRnd, heroMaxY),
                    new Vector2(max.X - heroRnd, heroMaxY), outline);
                dl.PathArcTo(new Vector2(min.X + heroRnd, heroMaxY - heroRnd),
                    heroRnd, MathF.PI * 0.5f, MathF.PI);
                dl.PathStroke(outline, ImDrawFlags.None, 1f);
                dl.PathArcTo(new Vector2(max.X - heroRnd, heroMaxY - heroRnd),
                    heroRnd, 0f, MathF.PI * 0.5f);
                dl.PathStroke(outline, ImDrawFlags.None, 1f);
            }
            else
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
            }
        }

        // Bannerless releases keep the picker at the same top-right spot in a slim row.
        if (pickerList != null && wrap == null)
        {
            var rowY = ImGui.GetCursorScreenPos();
            DrawVersionPicker(pickerList, e,
                leftX + bw, rowY.Y, bw * 0.55f);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
        }

        // The description sits in a plain surface card - no title, no icon.
        if (hasDesc)
        {
            ImGui.SetCursorScreenPos(new Vector2(leftX,
                ImGui.GetCursorScreenPos().Y));
            if (important)
            {
                DrawImportantCallout(nd);
            }
            else if (!fuseDesc)
            {
                DrawDescriptionCard(nd, heroRnd, bw);
            }
        }
    }

    private void DrawReleaseSections(ReleaseChangelogViewEntry e)
    {
        var accent = SpheneUI.Theme.Current.AccentCyan;
        var scale = ImGuiHelpers.GlobalScale;

        if (e.Highlights.Count > 0)
        {
            SpheneUI.Layout.SectionCard(() =>
            {
                SpheneUI.Layout.CardGrid(e.Highlights, 290f * scale,
                    (hl, i) => DrawHighlightCard(hl, accent));
            }, title: "Highlights", icon: FontAwesomeIcon.Star);
        }

        SpheneUI.Layout.SectionCard(() =>
        {
            if (e.Changes.Count == 0)
            {
                SpheneUI.Text.Muted(
                    "No changelog entries available for this version.");
                return;
            }
            var first = true;
            foreach (var change in e.Changes)
            {
                if (change == null)
                {
                    continue;
                }
                var main = TrimBulletPrefix(
                    (change.Text ?? string.Empty).Trim());
                var items = FlattenChangeItems(change);
                if (items.Count == 0)
                {
                    continue;
                }
                if (!first)
                {
                    SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                }
                first = false;
                var color = ChangeCategoryColor(main);
                DrawChangelogGroup(e, main, items, color);
            }
        }, title: "Changelog", icon: FontAwesomeIcon.Scroll);
    }

    /// <summary>Flattens a change group into display rows - sub-category headings stay as their own accent-tinted rows so grouped sections keep their titles.</summary>
    private static List<ChangeItemRow> FlattenChangeItems(ReleaseChangeView change)
    {
        var items = new List<ChangeItemRow>();
        var main = TrimBulletPrefix((change.Text ?? string.Empty).Trim());
        if (change.Sub is { Count: > 0 })
        {
            foreach (var s in GroupSubItems(change.Sub))
            {
                if (s.Heading.Length > 0)
                {
                    items.Add(new ChangeItemRow(true, s.Heading));
                }
                foreach (var it in s.Items)
                {
                    var v = TrimBulletPrefix((it ?? string.Empty).Trim());
                    if (v.Length > 0)
                    {
                        items.Add(new ChangeItemRow(false, v));
                    }
                }
            }
        }
        else if (main.Length > 0)
        {
            items.Add(new ChangeItemRow(false, main));
        }
        return items;
    }

    private void DrawChangelogGroup(ReleaseChangelogViewEntry e,
        string category, List<ChangeItemRow> items, Vector4 color)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var gid = $"clgrp_{e.Version}_{category}_{items.Count}";
        var open = SpheneUI.Layout.IsExpanderOpen(gid);
        var dl = ImGui.GetWindowDrawList();
        var pad = 10f * scale;
        var w = ImGui.GetContentRegionAvail().X;
        var lineH = ImGui.GetTextLineHeight();
        var headerH = lineH + pad * 1.6f;
        var full = _expandedGroups.Contains(gid);
        var shown = open ? (full ? items.Count : Math.Min(5, items.Count)) : 0;
        var showMore = open && !full && items.Count > 5;
        var rowPad = pad * 0.9f;
        var textIndent = pad + 18f * scale;

        float bodyH = 0;
        var itemHeights = open ? new float[shown] : null;
        if (open)
        {
            var textW = w - textIndent - pad;
            for (var i = 0; i < shown; i++)
            {
                itemHeights![i] = ImGui.CalcTextSize(items[i].Text, false, textW).Y
                    + rowPad;
                bodyH += itemHeights[i];
            }
            if (showMore)
            {
                bodyH += lineH + rowPad;
            }
            bodyH += pad * 0.4f;
        }

        var totalH = headerH + bodyH;
        var clicked = ImGui.InvisibleButton($"##{gid}", new Vector2(w, headerH));
        var hovered = ImGui.IsItemHovered();
        var min = ImGui.GetItemRectMin();
        var max = new Vector2(min.X + w, min.Y + totalH);

        dl.AddRectFilled(min, max, SpheneUI.ColorUtils.ToU32(
            SpheneUI.ColorUtils.WithAlpha(Vector4.One,
                hovered ? 0.05f : 0.025f)), 8f * scale);
        dl.AddRect(min, max, SpheneUI.ColorUtils.ToU32(
            SpheneUI.ColorUtils.WithAlpha(color,
                hovered ? 0.35f : 0.18f)), 8f * scale);

        var icon = ChangeCategoryIcon(category);
        var iconX = min.X + pad;
        using (SpheneUI.Icons.PushFont())
        {
            var isz = ImGui.CalcTextSize(icon.ToIconString());
            dl.AddText(new Vector2(iconX, min.Y + (headerH - isz.Y) * 0.5f),
                SpheneUI.ColorUtils.ToU32(color), icon.ToIconString());
            iconX += isz.X + 8f * scale;
        }
        var itemCount = 0;
        foreach (var r in items)
        {
            if (!r.IsHeading) itemCount++;
        }
        var label = $"{category} ({itemCount})";
        dl.AddText(new Vector2(iconX, min.Y + (headerH - lineH) * 0.5f),
            SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextPrimary), label);
        using (SpheneUI.Icons.PushFont())
        {
            var chev = (open ? FontAwesomeIcon.ChevronDown
                : FontAwesomeIcon.ChevronRight).ToIconString();
            var cw = ImGui.CalcTextSize(chev).X;
            dl.AddText(new Vector2(max.X - pad - cw,
                    min.Y + (headerH - lineH) * 0.5f),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted), chev);
        }
        if (clicked)
        {
            SpheneUI.Layout.ToggleExpander(gid);
        }

        if (open)
        {
            var iy = min.Y + headerH;
            var wrapLocal = min.X + w - pad - ImGui.GetWindowPos().X;
            for (var i = 0; i < shown; i++)
            {
                var row = items[i];
                if (row.IsHeading)
                {
                    ImGui.SetCursorScreenPos(new Vector2(min.X + pad,
                        iy + rowPad * 0.3f));
                    dl.PushClipRect(new Vector2(min.X + pad, iy),
                        new Vector2(max.X - pad, iy + itemHeights![i]), true);
                    ImGui.PushStyleColor(ImGuiCol.Text, color);
                    SpheneUI.Text.Wrapped(row.Text, wrapLocal);
                    ImGui.PopStyleColor();
                    dl.PopClipRect();
                    iy += itemHeights[i];
                    continue;
                }
                dl.AddText(new Vector2(min.X + pad, iy + rowPad * 0.3f),
                    SpheneUI.ColorUtils.ToU32(color), "+");
                ImGui.SetCursorScreenPos(new Vector2(min.X + textIndent,
                    iy + rowPad * 0.3f));
                dl.PushClipRect(new Vector2(min.X + textIndent, iy),
                    new Vector2(max.X - pad, iy + itemHeights![i]), true);
                SpheneUI.Text.Wrapped(row.Text, wrapLocal);
                dl.PopClipRect();
                iy += itemHeights[i];
            }
            if (showMore)
            {
                var moreY = iy + rowPad * 0.3f;
                dl.AddText(new Vector2(min.X + textIndent, moreY),
                    SpheneUI.ColorUtils.ToU32(color),
                    $"Show {items.Count - 5} more...");
                var moreRect = new Vector2(min.X + textIndent, moreY);
                var moreSz = ImGui.CalcTextSize(
                    $"Show {items.Count - 5} more...");
                if (ImGui.IsMouseHoveringRect(moreRect, moreRect + moreSz)
                    && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                {
                    _expandedGroups.Add(gid);
                }
            }
        }
        ImGui.SetCursorScreenPos(new Vector2(min.X, max.Y));
        SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
    }

    private static string FormatReleaseDate(string date)
        => SpheneUI.Text.FormatDate(date);

    private static FontAwesomeIcon ChangeCategoryIcon(string category)
    {
        var lower = category.Trim().ToLowerInvariant();
        if (lower.Contains("add") || lower.Contains("new")
            || lower.Contains("feature"))
        {
            return FontAwesomeIcon.Plus;
        }
        if (lower.Contains("fix") || lower.Contains("bug"))
        {
            return FontAwesomeIcon.Wrench;
        }
        if (lower.Contains("remov"))
        {
            return FontAwesomeIcon.Minus;
        }
        return FontAwesomeIcon.Sync;
    }

    /// <summary>Wraps the normalized description - explicit newlines are paragraph
    /// breaks, each paragraph wraps without a line cap so nothing truncates.</summary>
    private static List<string> WrapDescriptionLines(string nd, float textW)
    {
        var lines = new List<string>();
        foreach (var para in nd.Split('\n'))
        {
            var trimmed = para.Trim();
            if (trimmed.Length == 0)
            {
                lines.Add(string.Empty);
                continue;
            }
            lines.AddRange(SpheneUI.Text.WrapLines(trimmed, textW, int.MaxValue));
        }
        return lines;
    }

    private static void DrawDescriptionLines(List<string> lines, Vector2 min,
        float pad, float lineH)
    {
        var dl = ImGui.GetWindowDrawList();
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Length == 0)
            {
                continue;
            }
            dl.AddText(new Vector2(min.X + pad, min.Y + pad + i * lineH),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted), lines[i]);
        }
    }

    /// <summary>Standalone (bannerless) plain surface card for the description -
    /// full-width flowing text, measured height, no title or icon.</summary>
    private static void DrawDescriptionCard(string nd, float rnd, float width = -1f)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var pad = 12f * scale;
        var lineH = ImGui.GetTextLineHeight();
        var dl = ImGui.GetWindowDrawList();
        var w = width > 0f ? width : ImGui.GetContentRegionAvail().X;
        var lines = WrapDescriptionLines(nd, w - pad * 2f);
        var h = pad * 2f + lines.Count * lineH;

        ImGui.Dummy(new Vector2(w, h));
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        dl.AddRectFilled(min, max, SpheneUI.ColorUtils.ToU32(
            SpheneUI.Colors.Surface), rnd);
        dl.AddRect(min, max, SpheneUI.ColorUtils.ToU32(
            SpheneUI.ColorUtils.WithAlpha(SpheneUI.Colors.Border, 0.5f)), rnd);
        DrawDescriptionLines(lines, min, pad, lineH);
        ImGui.SetCursorScreenPos(new Vector2(min.X, max.Y));
    }

    private static void DrawHighlightCard(ReleaseHighlightView hl,
        Vector4 accent)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var pad = 10f * scale;
        var lineH = ImGui.GetTextLineHeight();
        var chip = 24f * scale;
        var dl = ImGui.GetWindowDrawList();
        var cellW = ImGui.GetContentRegionAvail().X;

        // Height is measured from the actually wrapped text - fixed-height cards
        // either ellipsized real texts or wasted empty space on short ones.
        var textW = cellW - pad * 2f;
        var lines = !string.IsNullOrWhiteSpace(hl.Text)
            ? WrapText(hl.Text, textW, 4)
            : new List<string>();
        var textBlockH = lines.Count > 0
            ? 6f * scale + lines.Count * lineH
            : 0f;
        var h = pad * 2f + chip + textBlockH;

        ImGui.Dummy(new Vector2(cellW, h));
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();

        dl.AddRectFilled(min, max, SpheneUI.ColorUtils.ToU32(
            SpheneUI.Colors.Surface), 8f * scale);
        dl.AddRect(min, max, SpheneUI.ColorUtils.ToU32(
            SpheneUI.ColorUtils.WithAlpha(SpheneUI.Colors.Border, 0.5f)),
            8f * scale);

        var chipMin = min + new Vector2(pad, pad);
        var icon = HighlightIcon(hl.Icon);
        SpheneUI.Layout.SlotIcon(dl, chipMin, chip, icon, accent);
        var titleX = chipMin.X + chip + 8f * scale;
        dl.AddText(new Vector2(titleX,
                chipMin.Y + (chip - lineH) * 0.5f),
            SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextPrimary),
            SpheneUI.Text.Ellipsize(hl.Title, max.X - titleX - pad));

        for (var i = 0; i < lines.Count; i++)
        {
            dl.AddText(new Vector2(min.X + pad,
                    chipMin.Y + chip + 6f * scale + i * lineH),
                SpheneUI.ColorUtils.ToU32(SpheneUI.Colors.TextMuted),
                lines[i]);
        }
        ImGui.SetCursorScreenPos(new Vector2(min.X, max.Y));
    }

    private static List<string> WrapText(string text, float maxW, int maxLines)
        => SpheneUI.Text.WrapLines(text, maxW, maxLines);

    private static FontAwesomeIcon HighlightIcon(string icon)
        => icon switch
        {
            "users" => FontAwesomeIcon.Users,
            "comment" => FontAwesomeIcon.Comment,
            "shield" => FontAwesomeIcon.ShieldAlt,
            "wand-magic-sparkles" => FontAwesomeIcon.Magic,
            "image" or "images" => FontAwesomeIcon.Images,
            "star" => FontAwesomeIcon.Star,
            _ => FontAwesomeIcon.Gem,
        };

    private void ApplyPendingExpansion(List<ReleaseChangelogViewEntry> visibleEntries)
    {
        if (string.IsNullOrEmpty(_pendingExpandVersion))
        {
            return;
        }
        var version = _pendingExpandVersion;
        if (!visibleEntries.Any(e => string.Equals(e.Version, version, StringComparison.Ordinal))
            && visibleEntries.Count > 0)
        {
            version = visibleEntries[0].Version;
        }
        SpheneUI.Layout.SetExpanderOpen($"changelog_rel_{version}", true);
        _pendingExpandVersion = string.Empty;
    }

    private static Vector4 ChangeCategoryColor(string label)
    {
        var lower = label.Trim().ToLowerInvariant();
        if (lower.Contains("add") || lower.Contains("new") || lower.Contains("feature"))
        {
            return SpheneUI.Colors.Success;
        }
        if (lower.Contains("fix") || lower.Contains("improv") || lower.Contains("bug"))
        {
            return ImGuiColors.ParsedBlue;
        }
        if (lower.Contains("remov") || lower.Contains("delet") || lower.Contains("drop"))
        {
            return SpheneUI.Colors.Danger;
        }
        if (lower.Contains("secur") || lower.Contains("patch"))
        {
            return ImGuiColors.DalamudViolet;
        }
        if (lower.Contains("chang") || lower.Contains("updat")
            || lower.Contains("refactor") || lower.Contains("tweak"))
        {
            return SpheneUI.Colors.Warning;
        }
        return SpheneUI.Colors.Accent;
    }

    private static void DrawImportantCallout(string description)
    {
        const string token = "!!IMPORTANT!!";
        var text = description.Replace(token, string.Empty, StringComparison.Ordinal).Trim();
        SpheneUI.Layout.Callout(text, FontAwesomeIcon.ExclamationTriangle,
            SpheneUI.Colors.Warning, "Important");
    }

    private static Version ParseVersionSafe(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return new Version(0,0,0,0);
        try
        {
            var core = v.Trim();
            var dashIndex = core.IndexOf('-', StringComparison.Ordinal);
            if (dashIndex >= 0)
            {
                core = core[..dashIndex];
            }
            core = core.Trim();
            if (core.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                core = core[1..].Trim();
            }
            var parsed = Version.Parse(core);
            var major = parsed.Major < 0 ? 0 : parsed.Major;
            var minor = parsed.Minor < 0 ? 0 : parsed.Minor;
            var build = parsed.Build < 0 ? 0 : parsed.Build;
            var revision = parsed.Revision < 0 ? 0 : parsed.Revision;
            return new Version(major, minor, build, revision);
        }
        catch
        {
            var parts = v!.Split('.', StringSplitOptions.RemoveEmptyEntries);
            int[] nums = parts.Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
            while (nums.Length < 4)
            {
                nums = nums.Concat(new[] { 0 }).ToArray();
            }
            return new Version(nums[0], nums[1], nums[2], nums[3]);
        }
    }

    private static string NormalizeDescription(string description)
    {
        var normalized = description.Replace("\r\n", "\n").Trim();
        if (normalized.Length == 0)
            return string.Empty;

        var sb = new StringBuilder(normalized.Length);
        var newlineRun = 0;
        foreach (var ch in normalized)
        {
            if (ch == '\n')
            {
                newlineRun++;
                if (newlineRun <= 2)
                    sb.Append('\n');
                continue;
            }

            newlineRun = 0;
            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static string TrimBulletPrefix(string value)
    {
        if (value.StartsWith("- ", StringComparison.Ordinal))
            return value[2..];
        if (value.StartsWith("* ", StringComparison.Ordinal))
            return value[2..];
        if (value.StartsWith("• ", StringComparison.Ordinal))
            return value[2..];
        return value;
    }

    private static List<SubItemSection> GroupSubItems(List<string> subItems)
    {
        var sections = new List<SubItemSection>();
        SubItemSection? activeSection = null;

        foreach (var rawSub in subItems)
        {
            if (string.IsNullOrWhiteSpace(rawSub))
                continue;

            var normalized = TrimBulletPrefix(rawSub.Trim());
            if (string.IsNullOrWhiteSpace(normalized))
                continue;

            if (TryExtractSectionHeader(normalized, out var heading, out var content))
            {
                activeSection = new SubItemSection(heading);
                sections.Add(activeSection);

                if (!string.IsNullOrWhiteSpace(content))
                    activeSection.Items.Add(content);

                continue;
            }

            if (activeSection == null)
            {
                activeSection = new SubItemSection(string.Empty);
                sections.Add(activeSection);
            }

            activeSection.Items.Add(normalized);
        }

        return sections;
    }

    private static bool TryExtractSectionHeader(string value, out string heading, out string content)
    {
        heading = string.Empty;
        content = string.Empty;

        var trimmed = value.TrimEnd();
        if (trimmed.Length > 0 && trimmed[^1] == ':')
        {
            var parsed = trimmed[..^1].Trim();
            if (parsed.Length == 0 || parsed.Contains("://", StringComparison.Ordinal))
                return false;
            heading = parsed;
            return true;
        }

        // "Heading: content" - only when the colon is followed by whitespace
        // (rules out emoticons like ":3") and the prefix looks like a title.
        var separatorIndex = value.IndexOf(':', StringComparison.Ordinal);
        if (separatorIndex <= 0 || separatorIndex + 1 >= value.Length
            || !char.IsWhiteSpace(value[separatorIndex + 1]))
            return false;

        var parsedHeading = value[..separatorIndex].Trim();
        if (string.IsNullOrWhiteSpace(parsedHeading) || parsedHeading.Length > 60)
            return false;
        if (parsedHeading.IndexOfAny(SentencePunctuation) >= 0
            || parsedHeading.Contains("://", StringComparison.Ordinal)
            || !char.IsLetterOrDigit(parsedHeading[0]))
            return false;

        heading = parsedHeading;
        content = value[(separatorIndex + 1)..].Trim();
        return true;
    }

    private static readonly char[] SentencePunctuation = ['.', '!', '?', ';'];

    private readonly record struct ChangeItemRow(bool IsHeading, string Text);

    private sealed class SubItemSection
    {
        public SubItemSection(string heading)
        {
            Heading = heading;
        }

        public string Heading { get; }
        public List<string> Items { get; } = new();
    }
}
