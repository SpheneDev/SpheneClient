namespace Sphene.Services.WorkbenchCapture;

public enum WorkbenchCaptureExportState
{
    Ready,
    NoSnapshot,
    SnapshotAcquisitionInProgress,
    MissingRequiredData,
    ExportAlreadyRunning,
    ExportServiceUnavailable,
    FeatureUnavailable,
}

