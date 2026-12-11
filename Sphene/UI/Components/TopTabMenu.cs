using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility;
using Sphene.API.Data.Enum;
using Sphene.API.Data.Extensions;
using Sphene.PlayerData.Pairs;
using Sphene.Services.Mediator;
using Sphene.WebAPI;
using Sphene.UI.Design;
using System.Numerics;
using Sphene.UI.Panels;
using Sphene.UI.CharaDataHub;
using Sphene.UI.Syncshell;

namespace Sphene.UI.Components;

public class TopTabMenu
{
    private readonly ApiController _apiController;

    private readonly SpheneMediator _spheneMediator;

    private readonly PairManager _pairManager;
    private readonly ICompactUiPresentationSource _presentation;
    private string _filter = string.Empty;
    private int _globalControlCountdown = 0;

    private string _pairToAdd = string.Empty;

    private SelectedTab _selectedTab = SelectedTab.None;
    public TopTabMenu(SpheneMediator spheneMediator, ApiController apiController, PairManager pairManager, ICompactUiPresentationSource presentationSource)
    {
        _spheneMediator = spheneMediator;
        _apiController = apiController;
        _pairManager = pairManager;
        _presentation = presentationSource;
    }

    private enum SelectedTab
    {
        None,
        Individual,
        Syncshell,
        Filter,
        UserConfig
    }

#if SPHENE_DEV_BRIDGE || SPHENE_UI_WORKBENCH
    /// Semantic id of the active top tab for presentation-state transport.
    internal string DevTabSelectionId => _selectedTab switch
    {
        SelectedTab.Individual => "individual",
        SelectedTab.Syncshell => "syncshell",
        SelectedTab.Filter => "filter",
        SelectedTab.UserConfig => "userconfig",
        _ => "none",
    };
#endif

#if SPHENE_UI_WORKBENCH
    private static readonly (string Id, string Title)[] DevPopupTable =
    [
        ("individual-pause", "Individual Pause"),
        ("individual-sounds", "Individual Sounds"),
        ("individual-animations", "Individual Animations"),
        ("individual-vfx", "Individual VFX"),
        ("syncshell-pause", "Syncshell Pause"),
        ("syncshell-sounds", "Syncshell Sounds"),
        ("syncshell-animations", "Syncshell Animations"),
        ("syncshell-vfx", "Syncshell VFX"),
    ];
    private string[]? _devPopupMirror;

    /// Workbench mirror: the streamed top-tab selection is authoritative.
    internal void DevSetTabSelection(string? id)
    {
        TabSelection = id switch
        {
            "individual" => SelectedTab.Individual,
            "syncshell" => SelectedTab.Syncshell,
            "filter" => SelectedTab.Filter,
            "userconfig" => SelectedTab.UserConfig,
            _ => SelectedTab.None,
        };
    }

    /// Workbench mirror: apply the streamed filter text through the same
    /// setter production input uses so the refresh notification matches.
    internal void DevSetFilterText(string? value) => Filter = value ?? string.Empty;

    /// Workbench mirror: only the draft presence travels; a fixed placeholder
    /// keeps the add-pair input in its non-empty state.
    internal void DevSetAddPairDraft(bool hasDraft) => _pairToAdd = hasDraft ? "xxxxxxxx" : string.Empty;

    /// Workbench mirror: popup ids the production renderer currently has open.
    internal void DevSetPopupMirror(string[]? popupIds) => _devPopupMirror = popupIds;

    /// Workbench mirror: only the cooldown presence travels (not the seconds),
    /// so a fixed remainder keeps the global buttons in their disabled state.
    internal void DevSetGlobalControlsCooling(bool cooling) => _globalControlCountdown = cooling ? 5 : 0;
#endif

    public string Filter
    {
        get => _filter;
        private set
        {
            if (!string.Equals(_filter, value, StringComparison.OrdinalIgnoreCase))
            {
                _filter = value;
                _spheneMediator.Publish(new StructuralRefreshUiMessage());
                return;
            }

            _filter = value;
        }
    }
    private SelectedTab TabSelection
    {
        get => _selectedTab; set
        {
            if (_selectedTab == SelectedTab.Filter && value != SelectedTab.Filter)
            {
                Filter = string.Empty;
            }

            _selectedTab = value;
        }
    }
    /// <summary>Horizontal inset so the row breathes inside the edge-to-edge
    /// CompactUI window instead of touching the window border.</summary>
    private const float HorizontalPad = 9f;

    /// <summary>Right margin mirrors <see cref="HorizontalPad"/> so the rail
    /// sits centered between the window edges.</summary>
    private const float RailRightInset = HorizontalPad;

    /// <summary>Bounds + interaction state of one rail cell, captured while the
    /// button widget runs so the chrome channel can paint beneath it.</summary>
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Sequential)]
    private readonly record struct TabCell(Vector2 Min, Vector2 Max, bool Hovered, bool Selected);

    private const int TabCellCount = 5;

    public void Draw(bool drawSeparator = true)
    {
        Draw(0, drawSeparator);
    }

    public void Draw(int pendingModSharingCount, bool drawSeparator = true)
    {
#if SPHENE_UI_WORKBENCH
        if (_devPopupMirror != null)
        {
            foreach (var (id, title) in DevPopupTable)
                if (Array.IndexOf(_devPopupMirror, id) >= 0) ImGui.OpenPopup(title);
        }
#endif
        var pendingPairRequestCount = _presentation.UnseenInboundIndividualPairRequestCount;
        var availableWidth = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X
            - HorizontalPad - RailRightInset;
        using var indent = ImRaii.PushIndent(HorizontalPad);
        var spacing = ImGui.GetStyle().ItemSpacing;
        var pillGap = 5f * SpheneUI.Scale;
        var buttonX = (availableWidth - (pillGap * 4)) / 5f;
        var buttonY = SpheneUI.Icons.ButtonSize(FontAwesomeIcon.Pause).Y + 3f * SpheneUI.Scale;
        var buttonSize = new Vector2(buttonX, buttonY);
        var drawList = ImGui.GetWindowDrawList();
        // The rail owns the visuals · keep every button state transparent.
        var btncolor = ImRaii.PushColor(ImGuiCol.Button, 0u)
            .Push(ImGuiCol.ButtonHovered, 0u)
            .Push(ImGuiCol.ButtonActive, 0u);

        ImGuiHelpers.ScaledDummy(spacing.Y / 2f);

        drawList.ChannelsSplit(2);
        drawList.ChannelsSetCurrent(1);

        var cells = new TabCell[TabCellCount];
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(pillGap, spacing.Y)))
        {
            using (ImRaii.PushFont(UiBuilder.IconFont))
                cells[0] = DrawIndividualTabButton(buttonSize, drawList, pendingPairRequestCount);
            SpheneUI.AttachTooltip("Individual Pair Menu");

            cells[1] = DrawTabButton(FontAwesomeIcon.Users, SelectedTab.Syncshell, ButtonStyleKeys.TopTab_Users, buttonSize);
            SpheneUI.AttachTooltip("Syncshell Menu");

            ImGui.SameLine();
            cells[2] = DrawModSharingButton(buttonSize, pendingModSharingCount, drawList);
            SpheneUI.AttachTooltip("Open Mod Sharing");

            ImGui.SameLine();
            cells[3] = DrawTabButton(FontAwesomeIcon.Filter, SelectedTab.Filter, ButtonStyleKeys.TopTab_Filter, buttonSize);
            SpheneUI.AttachTooltip("Filter");

            ImGui.SameLine();
            cells[4] = DrawTabButton(FontAwesomeIcon.UserCog, SelectedTab.UserConfig, ButtonStyleKeys.TopTab_Settings, buttonSize);
            SpheneUI.AttachTooltip("Your User Menu");

            ImGui.NewLine();
        }
        btncolor.Dispose();

        var panelOpen = TabSelection != SelectedTab.None;
        drawList.ChannelsSetCurrent(0);
        DrawTabRail(drawList, cells, panelOpen);
        drawList.ChannelsMerge();

        if (!panelOpen)
        {
            if (drawSeparator) SpheneUI.Layout.Separator();
#if SPHENE_DEV_BRIDGE
            DevReportInteraction();
#endif
            return;
        }

        // Expanded panel — a container grown out of the selected pill, like
        // the collapse containers below the group headers. The panel floats
        // below the rail with a small air gap; the selected pill loses its
        // rounded corners and dissolves into the panel through a vertical
        // gradient fade. Content on channel 1, chrome on 0.
        var theme = SpheneTheme.Current;
        var scale = SpheneUI.Scale;
        var padX = 8f * scale;
        var padY = 6f * scale;
        var railGap = 5f * scale;
        var panelLeft = cells[0].Min.X;
        var panelRight = cells[TabCellCount - 1].Max.X;
        TabCell selectedCell = default;
        foreach (var cell in cells)
        {
            if (cell.Selected) selectedCell = cell;
        }

        // deterministic panel top — newline/item-spacing contributions vary
        // with density, so the visual gap is pinned to railGap directly
        var panelTop = selectedCell.Max.Y + railGap;
        ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, panelTop));
        ImGuiHelpers.ScaledDummy(padY);

        drawList.ChannelsSplit(2);
        drawList.ChannelsSetCurrent(1);

        var contentWidth = availableWidth - padX * 2f;
        using (ImRaii.PushIndent(padX))
        using (SpheneUI.Metrics.PushControlRounding(4f * scale))
        {
            if (TabSelection == SelectedTab.Individual)
            {
                DrawAddPair(contentWidth, spacing.X);
                DrawPairRequestsButton(contentWidth, drawList);
                DrawGlobalIndividualButtons(contentWidth, spacing.X);
            }
            else if (TabSelection == SelectedTab.Syncshell)
            {
                DrawSyncshellMenu(contentWidth, spacing.X);
                DrawGlobalSyncshellButtons(contentWidth, spacing.X);
            }
            else if (TabSelection == SelectedTab.Filter)
            {
                DrawFilter(contentWidth, spacing.X);
            }
            else if (TabSelection == SelectedTab.UserConfig)
            {
                DrawUserConfig(contentWidth, spacing.X);
            }
        }
        ImGuiHelpers.ScaledDummy(padY);
        var panelBottom = ImGui.GetCursorScreenPos().Y;

        drawList.ChannelsSetCurrent(0);
        var panelMin = new Vector2(panelLeft, panelTop);
        var panelMax = new Vector2(panelRight, panelBottom);
        var panelFill = SpheneUI.ColorUtils.WithAlpha(theme.CompactFrameBg, 0.30f);
        var panelRounding = MathF.Min(MathF.Min(theme.CompactChildRounding, 6f * scale),
            (panelMax.Y - panelMin.Y) * 0.5f);

        var capMin = selectedCell.Min;
        var capMax = selectedCell.Max;
        var capFill = SpheneUI.ColorUtils.WithAlpha(theme.CompactAccent, 0.22f);
        var capRounding = MathF.Min(6f * scale, (capMax.Y - capMin.Y) * 0.5f);
        var accentBorderCol = SpheneUI.ColorUtils.ToU32(
            SpheneUI.ColorUtils.WithAlpha(theme.CompactAccent, 0.45f));
        var panelBorderCol = SpheneUI.ColorUtils.ToU32(
            SpheneUI.ColorUtils.WithAlpha(theme.CompactBorder, 0.20f));

        // connector geometry — edge cells (cap edge == panel edge) weld into
        // a continuous straight vertical with a square panel corner; inner
        // sides get a vertical leg that turns through a rounded flare arc
        // into the panel's horizontal top border
        var turn = MathF.Min(4f * scale, panelTop - capMax.Y);
        var edgeL = capMin.X - panelMin.X < 1f;
        var edgeR = panelMax.X - capMax.X < 1f;
        var reachL = edgeL ? 0f : MathF.Max(0f, MathF.Min(turn, capMin.X - panelMin.X - panelRounding));
        var reachR = edgeR ? 0f : MathF.Max(0f, MathF.Min(turn, panelMax.X - capMax.X - panelRounding));
        var tlR = edgeL ? 0f : panelRounding;
        var trR = edgeR ? 0f : panelRounding;

        // panel fill — convex path so edge-consumed corners can be square
        drawList.PathClear();
        drawList.PathLineTo(new Vector2(panelMin.X + tlR, panelTop));
        drawList.PathLineTo(new Vector2(panelMax.X - trR, panelTop));
        if (trR > 0.5f) PathArcSegs(drawList, new Vector2(panelMax.X - trR, panelTop + trR), trR, -MathF.PI / 2f, 0f);
        drawList.PathLineTo(new Vector2(panelMax.X, panelMax.Y - panelRounding));
        PathArcSegs(drawList, new Vector2(panelMax.X - panelRounding, panelMax.Y - panelRounding), panelRounding, 0f, MathF.PI / 2f);
        drawList.PathLineTo(new Vector2(panelMin.X + panelRounding, panelMax.Y));
        PathArcSegs(drawList, new Vector2(panelMin.X + panelRounding, panelMax.Y - panelRounding), panelRounding, MathF.PI / 2f, MathF.PI);
        drawList.PathLineTo(new Vector2(panelMin.X, panelTop + tlR));
        if (tlR > 0.5f) PathArcSegs(drawList, new Vector2(panelMin.X + tlR, panelTop + tlR), tlR, MathF.PI, MathF.PI * 1.5f);
        drawList.PathFillConvex(SpheneUI.ColorUtils.ToU32(panelFill));
        // arcane glass depth — the panel's upper rows continue the weld with
        // the EXACT same opaque color the connector fade ends in, so no
        // horizontal seam can exist at the panel's top edge; the luminance
        // then dissolves downward into the deep body tone
        var panelCapAccent = SpheneUI.CompactGlass.VioletShift(theme.CompactAccent, 0.45f);
        var weldEndVec = SpheneUI.ColorUtils.LerpColor(
            SpheneUI.ColorUtils.LerpColor(theme.CompactWindowBg, theme.CompactFrameBg, 0.30f),
            panelCapAccent, 0.08f);
        SpheneUI.CompactGlass.FillRoundedVerticalGradient(drawList, panelMin, panelMax, panelRounding,
            SpheneUI.ColorUtils.WithAlpha(weldEndVec, 1f),
            SpheneUI.ColorUtils.WithAlpha(SpheneUI.CompactGlass.Deepen(theme.CompactWindowBg, 0.3f), 0.22f),
            topLeftRounding: tlR, topRightRounding: trR);

        // cap fill — top rounding intact, bottom square; arcane glass
        // enrichment: luminous violet gradient + soft glow so the open tab
        // reads as the illuminated control the panel grows out of
        drawList.AddRectFilled(capMin, capMax, SpheneUI.ColorUtils.ToU32(capFill),
            capRounding, ImDrawFlags.RoundCornersTop);
        var capAccent = SpheneUI.CompactGlass.VioletShift(theme.CompactAccent, 0.45f);
        SpheneUI.CompactGlass.FillRoundedVerticalGradient(drawList, capMin, capMax, capRounding,
            SpheneUI.ColorUtils.WithAlpha(SpheneUI.CompactGlass.Brighten(capAccent, 0.15f), 0.45f),
            SpheneUI.ColorUtils.WithAlpha(capAccent, 0.32f),
            bottomLeftRounding: 0f, bottomRightRounding: 0f);

        SpheneUI.CompactGlass.InnerTopHighlight(drawList, capMin, capMax, capRounding,
            SpheneUI.CompactGlass.Brighten(capAccent, 0.5f), 0.6f);

        // connector fill — per-pixel-row opaque gradient that widens into the
        // flare arcs following the exact circle geometry, so the transition
        // zone is fully filled with no hollow wedges and no seam. The weld is
        // luminous: the rows continue the cap's violet energy and only ease
        // into the panel tone at the bottom — never a dead dark band
        var capBottomComposite = SpheneUI.ColorUtils.LerpColor(
            SpheneUI.ColorUtils.LerpColor(theme.CompactWindowBg, theme.CompactAccent, 0.22f),
            capAccent, 0.32f);
        var fadeTopVec = SpheneUI.ColorUtils.WithAlpha(capBottomComposite, 1f);
        var fadeBottomVec = SpheneUI.ColorUtils.WithAlpha(weldEndVec, 1f);
        var fadeY0 = capMax.Y - 2f;
        var fadeY1 = panelTop + 1f;
        for (var ry = fadeY0; ry < fadeY1; ry += 1f)
        {
            var rowMid = ry + 0.5f;
            var t = Math.Clamp((rowMid - fadeY0) / MathF.Max(1f, panelTop - fadeY0), 0f, 1f);
            var rowCol = SpheneUI.ColorUtils.ToU32(SpheneUI.ColorUtils.LerpColor(fadeTopVec, fadeBottomVec, t));
            var extL = 0f;
            var extR = 0f;
            if (reachL > 0.5f && rowMid > panelTop - reachL)
            {
                var dy = Math.Clamp(rowMid - (panelTop - reachL), 0f, reachL);
                extL = reachL - MathF.Sqrt(reachL * reachL - dy * dy);
            }
            if (reachR > 0.5f && rowMid > panelTop - reachR)
            {
                var dy = Math.Clamp(rowMid - (panelTop - reachR), 0f, reachR);
                extR = reachR - MathF.Sqrt(reachR * reachR - dy * dy);
            }
            drawList.AddRectFilled(
                new Vector2(capMin.X - extL, ry),
                new Vector2(capMax.X + extR, ry + 1f), rowCol);
        }

        // unified border — one continuous stroke for cap outline, legs, flare
        // arcs and horizontal top segments, so no overlapping strokes create
        // doubled thickness; panel sides/bottom keep the subtle panel tone
        var halfPi = MathF.PI / 2f;
        drawList.PathClear();
        drawList.PathLineTo(new Vector2(capMin.X + capRounding, capMin.Y));
        drawList.PathLineTo(new Vector2(capMax.X - capRounding, capMin.Y));
        PathArcSegs(drawList, new Vector2(capMax.X - capRounding, capMin.Y + capRounding), capRounding, -halfPi, 0f);
        if (edgeR)
        {
            drawList.PathLineTo(new Vector2(panelMax.X, panelTop));
        }
        else
        {
            drawList.PathLineTo(new Vector2(capMax.X, panelTop - reachR));
            if (reachR > 0.5f) PathArcSegs(drawList, new Vector2(capMax.X + reachR, panelTop - reachR), reachR, MathF.PI, halfPi);
            drawList.PathLineTo(new Vector2(panelMax.X - trR, panelTop));
        }
        drawList.PathStroke(accentBorderCol, ImDrawFlags.None, 1f);

        drawList.PathClear();
        drawList.PathLineTo(new Vector2(capMin.X + capRounding, capMin.Y));
        PathArcSegs(drawList, new Vector2(capMin.X + capRounding, capMin.Y + capRounding), capRounding, MathF.PI * 1.5f, MathF.PI);
        if (edgeL)
        {
            drawList.PathLineTo(new Vector2(panelMin.X, panelTop));
        }
        else
        {
            drawList.PathLineTo(new Vector2(capMin.X, panelTop - reachL));
            if (reachL > 0.5f) PathArcSegs(drawList, new Vector2(capMin.X - reachL, panelTop - reachL), reachL, 0f, halfPi);
            drawList.PathLineTo(new Vector2(panelMin.X + tlR, panelTop));
        }
        drawList.PathStroke(accentBorderCol, ImDrawFlags.None, 1f);

        // panel shell border — subtle tone, continuous with the accent ends
        drawList.PathClear();
        drawList.PathLineTo(new Vector2(panelMax.X - trR, panelTop));
        if (trR > 0.5f) PathArcSegs(drawList, new Vector2(panelMax.X - trR, panelTop + trR), trR, -halfPi, 0f);
        drawList.PathLineTo(new Vector2(panelMax.X, panelMax.Y - panelRounding));
        PathArcSegs(drawList, new Vector2(panelMax.X - panelRounding, panelMax.Y - panelRounding), panelRounding, 0f, halfPi);
        drawList.PathLineTo(new Vector2(panelMin.X + panelRounding, panelMax.Y));
        PathArcSegs(drawList, new Vector2(panelMin.X + panelRounding, panelMax.Y - panelRounding), panelRounding, halfPi, MathF.PI);
        drawList.PathLineTo(new Vector2(panelMin.X, panelTop + tlR));
        if (tlR > 0.5f) PathArcSegs(drawList, new Vector2(panelMin.X + tlR, panelTop + tlR), tlR, MathF.PI, MathF.PI * 1.5f);
        drawList.PathLineTo(new Vector2(panelMin.X + tlR, panelTop));
        drawList.PathStroke(panelBorderCol, ImDrawFlags.None, 1f);

        drawList.ChannelsMerge();

        SpheneUI.Layout.Space(SpheneUI.Spacing.X4);
        if (drawSeparator) SpheneUI.Layout.Separator();
#if SPHENE_DEV_BRIDGE
        DevReportInteraction();
#endif
    }

#if SPHENE_DEV_BRIDGE
    /// Reports renderer-local tab/filter/popup state to the interaction sink;
    /// these fields live only inside this component and emit no mediator
    /// messages, so draw-state observation is the authoritative source.
    internal void DevReportInteraction()
        => Development.DevBridge.Presentation.DevBridgeCompactUiInteraction.ReportTabState(
            DevTabSelectionId, _filter, _pairToAdd.Length > 0,
            _globalControlCountdown > 0, DevOpenPopupIds());

    private string[] DevOpenPopupIds()
    {
        string[]? ids = null;
        void Add(string title, string id)
        {
            if (!ImGui.IsPopupOpen(title)) return;
            ids ??= [];
            ids = [.. ids, id];
        }
        Add("Individual Pause", "individual-pause");
        Add("Individual Sounds", "individual-sounds");
        Add("Individual Animations", "individual-animations");
        Add("Individual VFX", "individual-vfx");
        Add("Syncshell Pause", "syncshell-pause");
        Add("Syncshell Sounds", "syncshell-sounds");
        Add("Syncshell Animations", "syncshell-animations");
        Add("Syncshell VFX", "syncshell-vfx");
        return ids ?? [];
    }
#endif

    private TabCell DrawIndividualTabButton(Vector2 buttonSize, ImDrawListPtr drawList, int pendingPairRequestCount)
    {
        var buttonStart = ImGui.GetCursorScreenPos();
        if (SpheneUI.Icons.Button(FontAwesomeIcon.User, buttonSize.Y, null, null, buttonSize.X, ButtonStyleKeys.TopTab_User))
        {
            TabSelection = TabSelection == SelectedTab.Individual ? SelectedTab.None : SelectedTab.Individual;
        }
        var cell = new TabCell(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(),
            ImGui.IsItemHovered(), TabSelection == SelectedTab.Individual);
        ImGui.SameLine();

        if (pendingPairRequestCount > 0)
        {
            DrawBadge(drawList, buttonStart, buttonSize, pendingPairRequestCount);
        }
        return cell;
    }

    private void DrawPairRequestsButton(float availableWidth, ImDrawListPtr drawList)
    {
        var incoming = _presentation.GetInboundIndividualPairRequestsSnapshot();
        var outgoing = _presentation.GetOutboundIndividualPairRequestsSnapshot();
        var totalRequests = incoming.Count + outgoing.Count;
        var unseen = _presentation.UnseenInboundIndividualPairRequestCount;

        SpheneUI.Layout.Space(SpheneUI.Spacing.X4);

        var buttonStart = ImGui.GetCursorScreenPos();
        var buttonHeight = ImGui.GetFrameHeight();
        var buttonSize = new Vector2(availableWidth, buttonHeight);
        var label = "Pair Requests";

        using (ImRaii.Disabled(totalRequests == 0))
        {
            if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Inbox, label, width: availableWidth))
            {
                _spheneMediator.Publish(new OpenPairRequestsUiMessage());
            }
        }

        SpheneUI.AttachTooltip(totalRequests == 0
            ? "No pending pair requests"
            : "Open Pair Requests");

        if (unseen > 0)
        {
            DrawBadge(drawList, buttonStart, buttonSize, unseen);
        }
    }

    private TabCell DrawTabButton(FontAwesomeIcon icon, SelectedTab tab, string styleKey, Vector2 buttonSize)
    {
        if (SpheneUI.Icons.Button(icon, buttonSize.Y, null, null, buttonSize.X, styleKey))
        {
            TabSelection = TabSelection == tab ? SelectedTab.None : tab;
        }
        var cell = new TabCell(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(),
            ImGui.IsItemHovered(), TabSelection == tab);
#if SPHENE_DEV_BRIDGE || SPHENE_UI_WORKBENCH
        if (tab == SelectedTab.Filter) CompactUiProbes.ReportFilterTabProbe(cell.Min, cell.Max);
#endif
        ImGui.SameLine();
        return cell;
    }

    private TabCell DrawModSharingButton(Vector2 buttonSize, int pendingModSharingCount, ImDrawListPtr drawList)
    {
        var buttonStart = ImGui.GetCursorScreenPos();
        if (SpheneUI.Icons.Button(FontAwesomeIcon.Share, buttonSize.Y, null, null, buttonSize.X, ButtonStyleKeys.TopTab_ModSharing))
        {
            var tab = pendingModSharingCount > 0 ? ModSharingTab.Receive : ModSharingTab.Send;
            _spheneMediator.Publish(new OpenModSharingWindow(tab));
        }
        var cell = new TabCell(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(),
            ImGui.IsItemHovered(), false);
        ImGui.SameLine();

        if (pendingModSharingCount > 0)
        {
            DrawBadge(drawList, buttonStart, buttonSize, pendingModSharingCount);
        }
        return cell;
    }

    /// <summary>
    /// Chrome painted beneath the tab row: five separate rounded pills — no
    /// common enclosing rail. Each cell carries its own subtle surface; the
    /// active tab reads as a filled, accent-outlined pill. When the expanded
    /// panel follows (<paramref name="panelWillOpen"/>), the selected pill is
    /// skipped here — the panel pass repaints it as an open-bottomed tab cap.
    /// </summary>
    private static void DrawTabRail(ImDrawListPtr drawList, TabCell[] cells, bool panelWillOpen)
    {
        var theme = SpheneTheme.Current;
        foreach (var cell in cells)
        {
            var pillMin = cell.Min;
            var pillMax = cell.Max;
            if (pillMax.X <= pillMin.X || pillMax.Y <= pillMin.Y) continue;
            if (panelWillOpen && cell.Selected) continue;
            var pillRounding = MathF.Min(6f * SpheneUI.Scale, (pillMax.Y - pillMin.Y) * 0.5f);
            if (cell.Selected)
            {
                // illuminated glass control — rich accent body, luminous
                // border, visible outer glow
                var accent = SpheneUI.CompactGlass.VioletShift(theme.CompactAccent, 0.45f);
                SpheneUI.CompactGlass.GlassSurface(drawList, pillMin, pillMax, pillRounding,
                    SpheneUI.CompactGlass.Deepen(theme.CompactAccent, 0.45f), accent,
                    glowStrength: 0.35f, borderAlpha: 0.75f);
            }
            else
            {
                // tactile dark glass — visible depth at rest, brighter when
                // hovered
                var lift = cell.Hovered ? 0.10f : 0f;
                var inactiveAccent = SpheneUI.CompactGlass.VioletShift(theme.CompactAccent, 0.30f);
                var baseTone = SpheneUI.CompactGlass.Brighten(
                    SpheneUI.CompactGlass.BlueShift(theme.CompactFrameBg, 0.25f), 0.08f + lift);
                SpheneUI.CompactGlass.GlassSurface(drawList, pillMin, pillMax, pillRounding,
                    baseTone, inactiveAccent,
                    glowStrength: cell.Hovered ? 0.22f : 0.04f,
                    borderAlpha: cell.Hovered ? 0.65f : 0.45f);
            }
        }
    }

    // Appends a circular arc as line segments in either sweep direction —
    // ImGui's PathArcTo only sweeps one way, but connector flares turn both
    // left and right. Angles in radians, 0 = +x, positive = visually
    // clockwise (y-down screen space).
    private static void PathArcSegs(ImDrawListPtr drawList, Vector2 center, float radius, float a0, float a1)
    {
        var sweep = a1 - a0;
        var segs = Math.Clamp((int)MathF.Ceiling(MathF.Abs(sweep) / (MathF.PI / 10f)), 2, 16);
        for (var i = 1; i <= segs; i++)
        {
            var a = a0 + sweep * i / segs;
            drawList.PathLineTo(new Vector2(
                center.X + radius * MathF.Cos(a),
                center.Y + radius * MathF.Sin(a)));
        }
    }

    private static void DrawBadge(ImDrawListPtr drawList, Vector2 buttonStart, Vector2 buttonSize, int count)
    {
        var scale = ImGuiHelpers.GlobalScale * 0.82f;
        var badgeText = count > 99 ? "99+" : count.ToString();
        var padX = 4f * scale;
        var padY = 1f * scale;
        Vector2 textSize;
        using (ImRaii.PushFont(UiBuilder.DefaultFont))
        {
            textSize = ImGui.CalcTextSize(badgeText);
        }
        var height = textSize.Y + padY * 2f;
        var width = MathF.Max(height, textSize.X + padX * 2f);
        var rounding = height / 2f;

        var margin = 2f * scale;
        var min = new Vector2(buttonStart.X + buttonSize.X - width - margin, buttonStart.Y + margin);
        var max = new Vector2(min.X + width, min.Y + height);

        var background = ImGui.ColorConvertFloat4ToU32(ImGuiColors.DalamudRed);
        var foreground = ImGui.ColorConvertFloat4ToU32(ImGuiColors.DalamudWhite);

        drawList.AddRectFilled(min, max, background, rounding);
        var textPos = new Vector2(
            min.X + (width - textSize.X) / 2f,
            min.Y + (height - textSize.Y) / 2f
        );
        using (ImRaii.PushFont(UiBuilder.DefaultFont))
        {
            drawList.AddText(textPos, foreground, badgeText);
        }
    }

    private void DrawAddPair(float availableXWidth, float spacingX)
    {
        var buttonSize = SpheneUI.Icons.TextButtonWidth(FontAwesomeIcon.UserPlus, "Add");
        ImGui.SetNextItemWidth(availableXWidth - buttonSize - spacingX);
        SpheneUI.Controls.InputTextWithHint("##otheruid", "@handle", ref _pairToAdd, 20);
        ImGui.SameLine();
        var pairInput = _pairToAdd.Trim().TrimStart('@');
        var alreadyExisting = _presentation.DirectPairs.Exists(p => string.Equals(p.UserData.UID, pairInput, StringComparison.Ordinal) || string.Equals(p.UserData.Alias, pairInput, StringComparison.OrdinalIgnoreCase));
        using (ImRaii.Disabled(alreadyExisting || string.IsNullOrEmpty(pairInput)))
        {
            if (SpheneUI.Icons.TextButton(FontAwesomeIcon.UserPlus, "Add"))
            {
                _ = _apiController.UserAddPair(new(new(pairInput)));
                _pairToAdd = string.Empty;
            }
        }
        SpheneUI.AttachTooltip("Pair with " + (_pairToAdd.IsNullOrEmpty() ? "other user" : _pairToAdd));
    }

    private void DrawFilter(float availableWidth, float spacingX)
    {
        var buttonSize = SpheneUI.Icons.TextButtonWidth(FontAwesomeIcon.Ban, "Clear");
        ImGui.SetNextItemWidth(availableWidth - buttonSize - spacingX);
        string filter = Filter;
        if (SpheneUI.Controls.InputTextWithHint("##filter", "Filter for handle/notes", ref filter, 255))
        {
            Filter = filter;
        }
#if SPHENE_DEV_BRIDGE || SPHENE_UI_WORKBENCH
        var filterInputMin = ImGui.GetItemRectMin();
        var filterInputMax = ImGui.GetItemRectMax();
#endif
        ImGui.SameLine();
        using var disabled = ImRaii.Disabled(string.IsNullOrEmpty(Filter));
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Ban, "Clear"))
        {
            Filter = string.Empty;
        }
#if SPHENE_DEV_BRIDGE || SPHENE_UI_WORKBENCH
        CompactUiProbes.ReportFilterProbe(filterInputMin, filterInputMax, ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
#endif
    }

    private void DrawGlobalIndividualButtons(float availableXWidth, float spacingX)
    {
        var buttonX = (availableXWidth - (spacingX * 3)) / 4f;
        var buttonY = SpheneUI.Icons.ButtonSize(FontAwesomeIcon.Pause).Y;
        var buttonSize = new Vector2(buttonX, buttonY);

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (SpheneUI.Icons.Button(FontAwesomeIcon.Pause, buttonSize.Y, null, null, buttonSize.X, ButtonStyleKeys.TopTab_IndividualPause))
            {
                ImGui.OpenPopup("Individual Pause");
            }
        }
        SpheneUI.AttachTooltip("Globally resume or pause all individual pairs." + SpheneUI.TooltipSeparator
            + (_globalControlCountdown > 0 ? SpheneUI.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds." : string.Empty));

        ImGui.SameLine();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (SpheneUI.Icons.Button(FontAwesomeIcon.VolumeUp, buttonSize.Y, null, null, buttonSize.X, ButtonStyleKeys.TopTab_IndividualSound))
            {
                ImGui.OpenPopup("Individual Sounds");
            }
        }
        SpheneUI.AttachTooltip("Globally enable or disable sound sync with all individual pairs."
            + (_globalControlCountdown > 0 ? SpheneUI.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds." : string.Empty));

        ImGui.SameLine();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (SpheneUI.Icons.Button(FontAwesomeIcon.Running, buttonSize.Y, null, null, buttonSize.X, ButtonStyleKeys.TopTab_IndividualAnimations))
            {
                ImGui.OpenPopup("Individual Animations");
            }
        }
        SpheneUI.AttachTooltip("Globally enable or disable animation sync with all individual pairs." + SpheneUI.TooltipSeparator
            + (_globalControlCountdown > 0 ? SpheneUI.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds." : string.Empty));

        ImGui.SameLine();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (SpheneUI.Icons.Button(FontAwesomeIcon.Sun, buttonSize.Y, null, null, buttonSize.X, ButtonStyleKeys.TopTab_IndividualVFX))
            {
                ImGui.OpenPopup("Individual VFX");
            }
        }
        SpheneUI.AttachTooltip("Globally enable or disable VFX sync with all individual pairs." + SpheneUI.TooltipSeparator
            + (_globalControlCountdown > 0 ? SpheneUI.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds." : string.Empty));


        PopupIndividualSetting("Individual Pause", "Unpause all individuals", "Pause all individuals",
            FontAwesomeIcon.Play, FontAwesomeIcon.Pause,
            (perm) =>
            {
                perm.SetPaused(false);
                return perm;
            },
            (perm) =>
            {
                perm.SetPaused(true);
                return perm;
            });
        PopupIndividualSetting("Individual Sounds", "Enable sounds for all individuals", "Disable sounds for all individuals",
            FontAwesomeIcon.VolumeUp, FontAwesomeIcon.VolumeMute,
            (perm) =>
            {
                perm.SetDisableSounds(false);
                return perm;
            },
            (perm) =>
            {
                perm.SetDisableSounds(true);
                return perm;
            });
        PopupIndividualSetting("Individual Animations", "Enable animations for all individuals", "Disable animations for all individuals",
            FontAwesomeIcon.Running, FontAwesomeIcon.Stop,
            (perm) =>
            {
                perm.SetDisableAnimations(false);
                return perm;
            },
            (perm) =>
            {
                perm.SetDisableAnimations(true);
                return perm;
            });
        PopupIndividualSetting("Individual VFX", "Enable VFX for all individuals", "Disable VFX for all individuals",
            FontAwesomeIcon.Sun, FontAwesomeIcon.Circle,
            (perm) =>
            {
                perm.SetDisableVFX(false);
                return perm;
            },
            (perm) =>
            {
                perm.SetDisableVFX(true);
                return perm;
            });
    }

    private void DrawGlobalSyncshellButtons(float availableXWidth, float spacingX)
    {
        var buttonX = (availableXWidth - (spacingX * 4)) / 5f;
        var buttonY = SpheneUI.Icons.ButtonSize(FontAwesomeIcon.Pause).Y;
        var buttonSize = new Vector2(buttonX, buttonY);

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (SpheneUI.Icons.Button(FontAwesomeIcon.Pause, buttonSize.Y, null, null, buttonSize.X, ButtonStyleKeys.TopTab_SyncshellPause))
            {
                ImGui.OpenPopup("Syncshell Pause");
            }
        }
        SpheneUI.AttachTooltip("Globally resume or pause all syncshells." + SpheneUI.TooltipSeparator
                        + "Note: This will not affect users with preferred permissions in syncshells."
            + (_globalControlCountdown > 0 ? SpheneUI.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds." : string.Empty));

        ImGui.SameLine();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (SpheneUI.Icons.Button(FontAwesomeIcon.VolumeUp, buttonSize.Y, null, null, buttonSize.X, ButtonStyleKeys.TopTab_SyncshellSound))
            {
                ImGui.OpenPopup("Syncshell Sounds");
            }
        }
        SpheneUI.AttachTooltip("Globally enable or disable sound sync with all syncshells." + SpheneUI.TooltipSeparator
                        + "Note: This will not affect users with preferred permissions in syncshells."
                        + (_globalControlCountdown > 0 ? SpheneUI.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds." : string.Empty));

        ImGui.SameLine();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (SpheneUI.Icons.Button(FontAwesomeIcon.Running, buttonSize.Y, null, null, buttonSize.X, ButtonStyleKeys.TopTab_SyncshellAnimations))
            {
                ImGui.OpenPopup("Syncshell Animations");
            }
        }
        SpheneUI.AttachTooltip("Globally enable or disable animation sync with all syncshells." + SpheneUI.TooltipSeparator
                        + "Note: This will not affect users with preferred permissions in syncshells."
            + (_globalControlCountdown > 0 ? SpheneUI.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds." : string.Empty));

        ImGui.SameLine();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0);

            if (SpheneUI.Icons.Button(FontAwesomeIcon.Sun, buttonSize.Y, null, null, buttonSize.X, ButtonStyleKeys.TopTab_SyncshellVFX))
            {
                ImGui.OpenPopup("Syncshell VFX");
            }
        }
        SpheneUI.AttachTooltip("Globally enable or disable VFX sync with all syncshells." + SpheneUI.TooltipSeparator
                        + "Note: This will not affect users with preferred permissions in syncshells."
            + (_globalControlCountdown > 0 ? SpheneUI.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds." : string.Empty));


        PopupSyncshellSetting("Syncshell Pause", "Unpause all syncshells", "Pause all syncshells",
            FontAwesomeIcon.Play, FontAwesomeIcon.Pause,
            (perm) =>
            {
                perm.SetPaused(false);
                return perm;
            },
            (perm) =>
            {
                perm.SetPaused(true);
                return perm;
            });
        PopupSyncshellSetting("Syncshell Sounds", "Enable sounds for all syncshells", "Disable sounds for all syncshells",
            FontAwesomeIcon.VolumeUp, FontAwesomeIcon.VolumeMute,
            (perm) =>
            {
                perm.SetDisableSounds(false);
                return perm;
            },
            (perm) =>
            {
                perm.SetDisableSounds(true);
                return perm;
            });
        PopupSyncshellSetting("Syncshell Animations", "Enable animations for all syncshells", "Disable animations for all syncshells",
            FontAwesomeIcon.Running, FontAwesomeIcon.Stop,
            (perm) =>
            {
                perm.SetDisableAnimations(false);
                return perm;
            },
            (perm) =>
            {
                perm.SetDisableAnimations(true);
                return perm;
            });
        PopupSyncshellSetting("Syncshell VFX", "Enable VFX for all syncshells", "Disable VFX for all syncshells",
            FontAwesomeIcon.Sun, FontAwesomeIcon.Circle,
            (perm) =>
            {
                perm.SetDisableVFX(false);
                return perm;
            },
            (perm) =>
            {
                perm.SetDisableVFX(true);
                return perm;
            });

        ImGui.SameLine();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            using var disabled = ImRaii.Disabled(_globalControlCountdown > 0 || !UiSharedService.CtrlPressed());

            if (SpheneUI.Icons.Button(FontAwesomeIcon.Check, buttonSize.Y, null, null, buttonSize.X, ButtonStyleKeys.TopTab_SyncshellAlign))
            {
                _ = GlobalControlCountdown(10);
                var bulkSyncshells = _pairManager.GroupPairs.Keys.OrderBy(g => g.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Group.GID, g =>
                    {
                        var perm = g.GroupUserPermissions;
                        perm.SetDisableSounds(g.GroupPermissions.IsPreferDisableSounds());
                        perm.SetDisableAnimations(g.GroupPermissions.IsPreferDisableAnimations());
                        perm.SetDisableVFX(g.GroupPermissions.IsPreferDisableVFX());
                        return perm;
                    }, StringComparer.Ordinal);

                _ = _apiController.SetBulkPermissions(new(new(StringComparer.Ordinal), bulkSyncshells)).ConfigureAwait(false);
            }
        }
        SpheneUI.AttachTooltip("Globally align syncshell permissions to suggested syncshell permissions." + SpheneUI.TooltipSeparator
            + "Note: This will not affect users with preferred permissions in syncshells." + Environment.NewLine
            + "Note: If multiple users share one syncshell the permissions to that user will be set to " + Environment.NewLine
            + "the ones of the last applied syncshell in alphabetical order." + SpheneUI.TooltipSeparator
            + "Hold CTRL to enable this button"
            + (_globalControlCountdown > 0 ? SpheneUI.TooltipSeparator + "Available again in " + _globalControlCountdown + " seconds." : string.Empty));
    }

    private void DrawSyncshellMenu(float availableWidth, float spacingX)
    {
        var buttonX = (availableWidth - (spacingX)) / 2f;

        using (ImRaii.Disabled(_pairManager.GroupPairs.Select(k => k.Key).Distinct()
            .Count(g => string.Equals(g.OwnerUID, _apiController.UID, StringComparison.Ordinal)) >= _apiController.ServerInfo.MaxGroupsCreatedByUser))
        {
            if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Plus, "Create new Syncshell", buttonX))
            {
                _spheneMediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.Syncshells,
                    SyncshellSub: SyncshellHubSubPage.Create));
            }
            ImGui.SameLine();
        }

        using (ImRaii.Disabled(_pairManager.GroupPairs.Select(k => k.Key).Distinct().Count() >= _apiController.ServerInfo.MaxGroupsJoinedByUser))
        {
            if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Users, "Join existing Syncshell", buttonX))
            {
                _spheneMediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.Syncshells,
                    SyncshellSub: SyncshellHubSubPage.Join));
            }
        }
    }

    private void DrawUserConfig(float availableWidth, float spacingX)
    {
        var buttonX = (availableWidth - spacingX) / 2f;
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.UserCircle, "Edit Sphene Profile", buttonX))
            {
                _spheneMediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.Profile, EditProfile: true));
            }
            SpheneUI.AttachTooltip("Edit your Sphene Profile");
        ImGui.SameLine();
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.PersonCircleQuestion, "Chara Data Analysis", buttonX))
        {
            _spheneMediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.DataAnalysis));
        }
        SpheneUI.AttachTooltip("View and analyze your generated character data");
        if (SpheneUI.Icons.TextButton(FontAwesomeIcon.Running, "Character Data Hub", availableWidth))
        {
            _spheneMediator.Publish(new OpenSpheneHubMessage(SpheneHubPage.CharacterData));
        }
    }

    private async Task GlobalControlCountdown(int countdown)
    {
        if (System.Diagnostics.Debugger.IsAttached)
            return;

        _globalControlCountdown = countdown;
        while (_globalControlCountdown > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            _globalControlCountdown--;
        }
    }

    private void PopupIndividualSetting(string popupTitle, string enableText, string disableText,
                    FontAwesomeIcon enableIcon, FontAwesomeIcon disableIcon,
        Func<UserPermissions, UserPermissions> actEnable, Func<UserPermissions, UserPermissions> actDisable)
    {
        if (SpheneUI.Popups.BeginStyled(popupTitle))
        {
            using (SpheneUI.Theme.ContextMenuScope())
            {
                if (SpheneUI.Icons.TextButton(enableIcon, enableText, null, true))
                {
                    _ = GlobalControlCountdown(10);
                    var bulkIndividualPairs = _pairManager.PairsWithGroups.Keys
                        .Where(g => g.IndividualPairStatus == IndividualPairStatus.Bidirectional)
                        .ToDictionary(g => g.UserPair.User.UID, g =>
                        {
                            return actEnable(g.UserPair.OwnPermissions);
                        }, StringComparer.Ordinal);

                    _ = _apiController.SetBulkPermissions(new(bulkIndividualPairs, new(StringComparer.Ordinal))).ConfigureAwait(false);
                    ImGui.CloseCurrentPopup();
                }

                if (SpheneUI.Icons.TextButton(disableIcon, disableText, null, true))
                {
                    _ = GlobalControlCountdown(10);
                    var bulkIndividualPairs = _pairManager.PairsWithGroups.Keys
                        .Where(g => g.IndividualPairStatus == IndividualPairStatus.Bidirectional)
                        .ToDictionary(g => g.UserPair.User.UID, g =>
                        {
                            return actDisable(g.UserPair.OwnPermissions);
                        }, StringComparer.Ordinal);

                    _ = _apiController.SetBulkPermissions(new(bulkIndividualPairs, new(StringComparer.Ordinal))).ConfigureAwait(false);
                    ImGui.CloseCurrentPopup();
                }
            }
            SpheneUI.Popups.EndStyled();
        }
    }
    private void PopupSyncshellSetting(string popupTitle, string enableText, string disableText,
        FontAwesomeIcon enableIcon, FontAwesomeIcon disableIcon,
        Func<GroupUserPreferredPermissions, GroupUserPreferredPermissions> actEnable,
        Func<GroupUserPreferredPermissions, GroupUserPreferredPermissions> actDisable)
    {
        if (SpheneUI.Popups.BeginStyled(popupTitle))
        {
            using (SpheneUI.Theme.ContextMenuScope())
            {
                if (SpheneUI.Icons.TextButton(enableIcon, enableText, null, true))
                {
                    _ = GlobalControlCountdown(10);
                    var bulkSyncshells = _pairManager.GroupPairs.Keys
                        .OrderBy(u => u.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Group.GID, g =>
                        {
                            return actEnable(g.GroupUserPermissions);
                        }, StringComparer.Ordinal);

                    _ = _apiController.SetBulkPermissions(new(new(StringComparer.Ordinal), bulkSyncshells)).ConfigureAwait(false);
                    ImGui.CloseCurrentPopup();
                }

                if (SpheneUI.Icons.TextButton(disableIcon, disableText, null, true))
                {
                    _ = GlobalControlCountdown(10);
                    var bulkSyncshells = _pairManager.GroupPairs.Keys
                        .OrderBy(u => u.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Group.GID, g =>
                        {
                            return actDisable(g.GroupUserPermissions);
                        }, StringComparer.Ordinal);

                    _ = _apiController.SetBulkPermissions(new(new(StringComparer.Ordinal), bulkSyncshells)).ConfigureAwait(false);
                    ImGui.CloseCurrentPopup();
                }
            }
            SpheneUI.Popups.EndStyled();
        }
    }
}
