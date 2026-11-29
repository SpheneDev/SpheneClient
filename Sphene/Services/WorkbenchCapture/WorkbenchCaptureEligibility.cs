using Sphene.Services.Appearance;

namespace Sphene.Services.WorkbenchCapture;

public sealed record WorkbenchCaptureEligibility(
    WorkbenchCaptureExportState State,
    bool CanExport,
    string StatusText,
    string? BlockingReason)
{
    public static WorkbenchCaptureEligibility Evaluate(CharacterAppearanceSnapshot? snapshot, bool acquisitionInProgress, bool exportRunning, bool serviceAvailable = true, bool featureAvailable = true)
    {
        if (!featureAvailable)
            return new(WorkbenchCaptureExportState.FeatureUnavailable, false, "Feature unavailable", "Workbench Capture export is unavailable in this build.");
        if (!serviceAvailable)
            return new(WorkbenchCaptureExportState.ExportServiceUnavailable, false, "Export service unavailable", "The Workbench Capture service could not be initialized. Restart the plugin and check the local log.");
        if (exportRunning)
            return new(WorkbenchCaptureExportState.ExportAlreadyRunning, false, "Export running", "A Workbench Capture export is already running.");
        if (snapshot == null)
        {
            return acquisitionInProgress
                ? new(WorkbenchCaptureExportState.SnapshotAcquisitionInProgress, false, "Snapshot acquisition in progress", "Wait for the current Inspector acquisition to finish, then export.")
                : new(WorkbenchCaptureExportState.NoSnapshot, false, "No snapshot available", "No Inspector snapshot is available. Use Refresh in Diagnostics or open the Inspector once, then export.");
        }
        if (string.IsNullOrWhiteSpace(snapshot.RefreshState))
            return new(WorkbenchCaptureExportState.MissingRequiredData, false, "Missing required capture data", "The retained snapshot does not contain acquisition state metadata. Refresh the Inspector snapshot before exporting.");
        return new(WorkbenchCaptureExportState.Ready, true,
            acquisitionInProgress ? "Ready - refresh in progress" : "Ready to export", null);
    }
}
