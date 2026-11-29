using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using Sphene.Services.Appearance;
using Sphene.UI.Design;
using System.Diagnostics;

namespace Sphene.UI.CharaDataHub;

internal sealed partial class CharaDataHubUi
{
    private int _appearanceSettingsTab;

    internal void DrawAppearanceSettingsContent(bool embeddedHost)
    {
        var previousScope = _embeddedScope;
        _embeddedScope = embeddedHost;
        try { DrawAppearanceSettingsPage(); }
        finally { _embeddedScope = previousScope; }
    }

    private void DrawAppearanceSettingsPage()
    {
        SpheneUI.Layout.HeadedSurface("Appearance Settings", () =>
        {
            SpheneUI.Text.Muted("Presentation and diagnostic settings for the read-only Character Inspector. Changes are saved immediately and do not modify Glamourer or Penumbra.");
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            SpheneUI.Controls.Segmented("appearanceSettingsTabs", ref _appearanceSettingsTab, ["Inspector settings", "Diagnostics"]);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            if (_appearanceSettingsTab == 0) DrawInspectorSettings();
            else DrawAppearanceDiagnostics();
        }, FontAwesomeIcon.Cog, description: "Inspector presentation, diagnostics and troubleshooting");
    }

    private void DrawInspectorSettings()
    {
        var wide = ImGui.GetContentRegionAvail().X >= 860f * SpheneUI.Scale;
        if (wide)
        {
            using var columns = SpheneUI.Layout.BeginWeightedCardColumns("appearanceSettingsGrid", [0.5f, 0.5f]);
            if (!columns) return;
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            DrawGeneralSettingsCard();
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawModPresentationSettingsCard();
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawRestoreDefaultsCard();
            ImGui.TableSetColumnIndex(1);
            DrawEquipmentSettingsCard();
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawAdvancedSettingsCard();
        }
        else
        {
            DrawGeneralSettingsCard();
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawEquipmentSettingsCard();
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawModPresentationSettingsCard();
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawAdvancedSettingsCard();
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawRestoreDefaultsCard();
        }
    }

    private void DrawGeneralSettingsCard()
    {
        var config = _configService.Current;
        SpheneUI.Layout.HeadedSurface("General", () =>
        {
            var automatic = config.AppearanceInspectorAutomaticRefresh;
            if (SpheneUI.Rows.Switch("Automatic refresh", ref automatic)) { config.AppearanceInspectorAutomaticRefresh = automatic; _characterInspectorService.AutoRefresh = automatic; _configService.Save(); }
            var remember = config.AppearanceInspectorRememberSelectedSlot;
            if (SpheneUI.Rows.Switch("Remember selection", ref remember)) { config.AppearanceInspectorRememberSelectedSlot = remember; _configService.Save(); }
        }, FontAwesomeIcon.SlidersH);
    }

    private void DrawEquipmentSettingsCard()
    {
        var config = _configService.Current;
        SpheneUI.Layout.HeadedSurface("Equipment presentation", () =>
        {
            var labels = config.AppearanceInspectorShowSlotLabels;
            if (SpheneUI.Rows.Switch("Equipment slot labels", ref labels)) { config.AppearanceInspectorShowSlotLabels = labels; _configService.Save(); }
            var dyes = config.AppearanceInspectorShowDyeIndicators;
            if (SpheneUI.Rows.Switch("Dye indicators", ref dyes)) { config.AppearanceInspectorShowDyeIndicators = dyes; _configService.Save(); }
            var counts = config.AppearanceInspectorShowModCounts;
            if (SpheneUI.Rows.Switch("Mod contribution count", ref counts)) { config.AppearanceInspectorShowModCounts = counts; _configService.Save(); }
            var empty = config.AppearanceInspectorShowEmptySlots;
            if (SpheneUI.Rows.Switch("Empty equipment slots", ref empty)) { config.AppearanceInspectorShowEmptySlots = empty; _configService.Save(); }
        }, FontAwesomeIcon.Vest);
    }

    private void DrawModPresentationSettingsCard()
    {
        var config = _configService.Current;
        SpheneUI.Layout.HeadedSurface("Mod presentation", () =>
        {
            var candidates = config.AppearanceInspectorShowCandidateMods;
            if (SpheneUI.Rows.Switch("Candidate contributions", ref candidates)) { config.AppearanceInspectorShowCandidateMods = candidates; _configService.Save(); }
            var shared = config.AppearanceInspectorShowSharedMods;
            if (SpheneUI.Rows.Switch("Shared resources", ref shared)) { config.AppearanceInspectorShowSharedMods = shared; _configService.Save(); }
            var options = config.AppearanceInspectorShowConfiguredOptions;
            if (SpheneUI.Rows.Switch("Configured options", ref options)) { config.AppearanceInspectorShowConfiguredOptions = options; _configService.Save(); }
        }, FontAwesomeIcon.Cube);
    }

    private void DrawAdvancedSettingsCard()
    {
        var config = _configService.Current;
        SpheneUI.Layout.HeadedSurface("Advanced information", () =>
        {
            var advanced = config.AppearanceInspectorAdvancedDetails;
            if (SpheneUI.Rows.Switch("Expand technical details by default", ref advanced)) { config.AppearanceInspectorAdvancedDetails = advanced; _configService.Save(); }
            var extended = config.AppearanceInspectorExtendedDiagnostics;
            if (SpheneUI.Rows.Switch("Extended diagnostic logging", ref extended)) { config.AppearanceInspectorExtendedDiagnostics = extended; _configService.Save(); }
        }, FontAwesomeIcon.FileAlt);
    }

    private void DrawRestoreDefaultsCard()
    {
        SpheneUI.Layout.HeadedSurface("Restore appearance defaults", () =>
        {
            SpheneUI.Text.Muted("Restores only Character Inspector appearance settings. Other Character Data Hub settings are unchanged.");
            if (SpheneUI.Controls.Button("Restore appearance defaults", danger: true))
            {
                _configService.Current.ResetAppearanceInspectorSettings();
                _configService.Save();
            }
        }, FontAwesomeIcon.Undo);
    }

    private void DrawAppearanceDiagnostics()
    {
        var snapshot = _characterInspectorService.Snapshot;
        var wide = ImGui.GetContentRegionAvail().X >= 860f * SpheneUI.Scale;
        if (wide)
        {
            using var columns = SpheneUI.Layout.BeginWeightedCardColumns("appearanceDiagnosticsGrid", [0.5f, 0.5f]);
            if (!columns) return;
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            DrawAcquisitionDiagnosticsCard(snapshot);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawSnapshotDiagnosticsCard(snapshot);
            ImGui.TableSetColumnIndex(1);
            DrawIntegrationDiagnosticsCard(snapshot);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawTroubleshootingDiagnosticsCard(snapshot);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawWorkbenchCaptureDiagnosticsCard(snapshot);
        }
        else
        {
            DrawAcquisitionDiagnosticsCard(snapshot);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawIntegrationDiagnosticsCard(snapshot);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawSnapshotDiagnosticsCard(snapshot);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawTroubleshootingDiagnosticsCard(snapshot);
            SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X8);
            DrawWorkbenchCaptureDiagnosticsCard(snapshot);
        }
    }

    private void DrawAcquisitionDiagnosticsCard(CharacterAppearanceSnapshot? snapshot)
    {
        SpheneUI.Layout.HeadedSurface("Acquisition status", () =>
        {
            var state = _characterInspectorService.IsRefreshing ? "Running" : snapshot == null ? "Not available" : "Completed";
            DrawDiagnosticsRow("Latest acquisition", state);
            DrawDiagnosticsRow("Snapshot state", snapshot == null ? "No retained snapshot" : snapshot.RefreshState + (snapshot.IsPartial ? " · partial" : string.Empty));
            DrawDiagnosticsRow("Stale", snapshot?.IsStale == true ? "Yes" : "No");
            if (snapshot?.SectionErrorsOrEmpty.Count > 0)
                DrawDiagnosticsRow("Section errors", snapshot.SectionErrorsOrEmpty.Count.ToString());
        }, FontAwesomeIcon.Heart);
    }

    private static void DrawIntegrationDiagnosticsCard(CharacterAppearanceSnapshot? snapshot)
    {
        SpheneUI.Layout.HeadedSurface("Integrations", () =>
        {
            if (snapshot == null)
            {
                SpheneUI.Text.Muted("Integration state is available after acquisition.");
                return;
            }
            foreach (var dep in snapshot.Dependencies.Values)
                DrawDiagnosticsRow(dep.Name, dep.State + (string.IsNullOrWhiteSpace(dep.Detail) ? string.Empty : " · " + dep.Detail));
        }, FontAwesomeIcon.Cube);
    }

    private static void DrawSnapshotDiagnosticsCard(CharacterAppearanceSnapshot? snapshot)
    {
        SpheneUI.Layout.HeadedSurface("Snapshot & coverage", () =>
        {
            if (snapshot == null)
            {
                SpheneUI.Text.Muted("No retained snapshot is available. Use Refresh to perform an explicit local read-only acquisition.");
                return;
            }
            DrawDiagnosticsRow("Character", snapshot.CharacterName);
            DrawDiagnosticsRow("Equipment", snapshot.Equipment.Count(slot => !slot.IsEmpty) + "/" + snapshot.Equipment.Count);
            DrawDiagnosticsRow("Resources", snapshot.ObservedResourceCount + " observed · " + AppearancePresentationProjector.AllResources(snapshot).Count + " associated");
            DrawDiagnosticsRow("Mods", snapshot.ModContributions.Count.ToString());
            DrawDiagnosticsRow("Scroll owner", "inspectorContentScroll");
            DrawDiagnosticsRow("Attribution", "Equipment / Appearance / Shared / Unassigned");
            foreach (var line in snapshot.DiagnosticLinesOrEmpty.Take(8))
                SpheneUI.Text.Muted(line);
        }, FontAwesomeIcon.LayerGroup);
    }

    private void DrawTroubleshootingDiagnosticsCard(CharacterAppearanceSnapshot? snapshot)
    {
        SpheneUI.Layout.HeadedSurface("Troubleshooting", () =>
        {
            SpheneUI.Text.Muted("Local diagnostic summary. No automatic upload.");
            if (SpheneUI.Controls.SmallButton("Copy diagnostic summary##appearanceCopyDiagnostics") && snapshot != null)
                ImGui.SetClipboardText(BuildInspectorDiagnosticSummary(snapshot));
            ImGui.SameLine();
            if (SpheneUI.Controls.SmallButton("Refresh##appearanceDiagnosticsRefresh"))
                _characterInspectorService.RefreshOnce();
            if (snapshot?.SectionErrorsOrEmpty.Count > 0)
            {
                SpheneUI.Layout.VerticalSpace(SpheneUI.Spacing.X4);
                foreach (var error in snapshot.SectionErrorsOrEmpty.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
                    SpheneUI.Text.Muted(error.Key + ": " + error.Value);
            }
        }, FontAwesomeIcon.Wrench);
    }


    private void DrawWorkbenchCaptureDiagnosticsCard(CharacterAppearanceSnapshot? snapshot)
    {
        SpheneUI.Layout.HeadedSurface("Workbench Capture", () =>
        {
            SpheneUI.Text.Muted("Privacy-safe local development export. No upload or transmission.");
            DrawDiagnosticsRow("Snapshot", snapshot == null ? "Unavailable" : snapshot.RefreshState + (snapshot.IsPartial ? " · partial" : string.Empty));
            DrawDiagnosticsRow("Content", "redacted presentation data, settings, view state, asset manifest");
            var eligibility = Services.WorkbenchCapture.WorkbenchCaptureService.EvaluateExport(_characterInspectorService, _workbenchCaptureExportRunning);
            DrawDiagnosticsRow("Export", eligibility.StatusText);
            if (!string.IsNullOrWhiteSpace(_workbenchCaptureResult)) DrawDiagnosticsRow("Exported", _workbenchCaptureResult);
            if (!string.IsNullOrWhiteSpace(_workbenchCaptureError)) DrawDiagnosticsRow("Error", _workbenchCaptureError);
            using (ImRaii.Disabled(!eligibility.CanExport))
            {
                if (SpheneUI.Controls.SmallButton("Export Workbench Capture##appearanceWorkbenchCapture"))
                {
                    try
                    {
                        _workbenchCaptureExportRunning = true;
                        _workbenchCaptureError = null;
                        var exportSnapshot = _characterInspectorService.Snapshot;
                        var exportEligibility = Services.WorkbenchCapture.WorkbenchCaptureService.EvaluateExport(_characterInspectorService, exportRunning: false);
                        if (!exportEligibility.CanExport || exportSnapshot == null)
                            throw new InvalidOperationException(exportEligibility.BlockingReason ?? "Workbench Capture export is not currently available.");
                        var capture = _workbenchCaptureService.BuildCapture(exportSnapshot, InspectorRenderer.CaptureViewState(), _appearanceIconService, _configService.Current);
                        _workbenchCaptureResult = _workbenchCaptureService.WriteCapture(capture);
                    }
                    catch (Exception ex)
                    {
                        _workbenchCaptureResult = null;
                        _workbenchCaptureError = ex.Message;
                    }
                    finally
                    {
                        _workbenchCaptureExportRunning = false;
                    }
                }
            }
            if (!eligibility.CanExport && !string.IsNullOrWhiteSpace(eligibility.BlockingReason))
            {
                SpheneUI.AttachTooltip(eligibility.BlockingReason);
                SpheneUI.Text.Muted("Unavailable: " + eligibility.BlockingReason);
            }
            ImGui.SameLine();
            if (SpheneUI.Controls.SmallButton("Open capture folder##appearanceWorkbenchCaptureFolder"))
                OpenCaptureFolder(_workbenchCaptureService.CaptureDirectory);
            if (snapshot == null)
                SpheneUI.Text.Muted("Use Refresh above to acquire a local read-only Inspector snapshot.");
        }, FontAwesomeIcon.FileArchive);
    }

    private static void OpenCaptureFolder(string directory)
    {
        Directory.CreateDirectory(directory);
        if (OperatingSystem.IsWindows()) Process.Start("explorer.exe", directory);
        else if (OperatingSystem.IsMacOS()) Process.Start("open", directory);
        else Process.Start("xdg-open", directory);
    }

    private static void DrawDiagnosticsRow(string label, string value)
    {
        SpheneUI.Text.Muted(label);
        ImGui.SameLine(190f * SpheneUI.Scale);
        SpheneUI.Text.Plain(value);
    }

}
