using Dalamud.Plugin;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sphene.Services.Mediator;
using System.Text.Json;

namespace Sphene.Services;

/// <summary>Detects Dalamud crash artifacts after a restart and turns the newest
/// unhandled artifact into one explicit, dismissible crash-report prompt.</summary>
public sealed class CrashReportDetectionService : DisposableMediatorSubscriberBase, IHostedService
{
    private const string StateFileName = "crash-report-state.json";
    private static readonly TimeSpan InitialScanDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PeriodicScanDelay = TimeSpan.FromMinutes(1);
    private const int MaxHandledKeys = 256;

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly string _statePath;
    private readonly Lock _stateGate = new();
    private readonly HashSet<string> _announcedThisSession = new(StringComparer.OrdinalIgnoreCase);
    private CrashReportState _state = new();
    private CancellationTokenSource? _scanCts;
    private Task? _scanTask;

    public CrashReportDetectionService(
        ILogger<CrashReportDetectionService> logger,
        SpheneMediator mediator,
        IDalamudPluginInterface pluginInterface)
        : base(logger, mediator)
    {
        _pluginInterface = pluginInterface;
        _statePath = Path.Combine(pluginInterface.ConfigDirectory.FullName, StateFileName);
        LoadState();

        Mediator.Subscribe<CrashReportDismissedMessage>(this, msg => MarkHandled(msg.ArtifactKey));
        Mediator.Subscribe<CrashReportSubmittedMessage>(this, msg => MarkHandled(msg.ArtifactKey));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _scanCts = new CancellationTokenSource();
        _scanTask = Task.Run(() => ScanLoop(_scanCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var cts = _scanCts;
        var task = _scanTask;
        if (cts != null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }
        if (task != null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Logger.LogTrace("Crash artifact scan stopped");
            }
        }
        if (cts != null)
        {
            cts.Dispose();
            if (ReferenceEquals(_scanCts, cts)) _scanCts = null;
        }
    }

    private async Task ScanLoop(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(InitialScanDelay, cancellationToken).ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                ScanOnce(cancellationToken);
                await Task.Delay(PeriodicScanDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            Logger.LogTrace("Crash artifact scan loop cancelled");
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Crash artifact scan loop stopped unexpectedly");
        }
    }

    private void ScanOnce(CancellationToken cancellationToken)
    {
        try
        {
            var artifacts = DiscoverArtifacts(cancellationToken);
            if (artifacts.Count == 0)
            {
                InitializeBaselineIfNeeded([]);
                return;
            }
            var traceFiles = ReadTraceFileObservations();
            CrashArtifactInfo? selected = null;
            var additionalCount = 0;

            lock (_stateGate)
            {
                var handled = new HashSet<string>(_state.HandledKeys, StringComparer.OrdinalIgnoreCase);
                var candidates = CrashArtifactSelection.NewestUnhandledFirst(artifacts, handled);

                // Noise filter: only crashes with Sphene/ShrinkU frames in the crashing thread
                // are prompted. Unrelated artifacts are retired silently so they never
                // nag - the user can still report them manually through the regular
                // support-report flow if they suspect an indirect connection.
                var relevant = new List<CrashArtifactInfo>(candidates.Count);
                var stateChanged = false;
                foreach (var candidate in candidates)
                {
                    if (candidate.OwnedPluginImplicated)
                    {
                        relevant.Add(candidate);
                        continue;
                    }
                    if (AddHandledKeyLocked(candidate.Key))
                    {
                        stateChanged = true;
                        Logger.LogInformation(
                            "Ignoring Dalamud crash artifact {artifact}: no Sphene/ShrinkU frames in the crashing thread",
                            candidate.FileName);
                    }
                }
                candidates = relevant;
                if (stateChanged) SaveStateLocked();

                if (!_state.ScanBaselineInitialized)
                {
                    var scanTime = DateTimeOffset.UtcNow;
                    var actionable = candidates
                        .Where(candidate => CrashArtifactSelection.ShouldPromptOnInitialScan(candidate.CrashTimeUtc, scanTime, traceFiles))
                        .ToList();
                    foreach (var suppressed in candidates.Where(candidate => !actionable.Contains(candidate)))
                    {
                        AddHandledKeyLocked(suppressed.Key);
                    }
                    _state.ScanBaselineInitialized = true;
                    candidates = actionable;
                    SaveStateLocked();
                }

                if (candidates.Count != 0)
                {
                    selected = candidates[0];
                    additionalCount = candidates.Count - 1;
                    if (!_announcedThisSession.Add(selected.Key))
                    {
                        selected = null;
                    }
                }
            }

            if (selected != null)
            {
                Logger.LogInformation("Detected unreported Dalamud crash artifact {artifact}", selected.FileName);
                Mediator.Publish(new CrashReportDetectedMessage(selected, additionalCount));
                Mediator.Publish(new NotificationMessage(
                    "Crash detected",
                    "A Dalamud crash log involving Sphene or ShrinkU was found. Open Sphene notifications if you want to send it as a crash report.",
                    SpheneConfiguration.Models.NotificationType.Warning,
                    TimeSpan.FromSeconds(12),
                    DiagnosticSource: "Crash detection"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException)
        {
            Logger.LogDebug(ex, "Crash artifact scan failed");
        }
    }

    private void InitializeBaselineIfNeeded(IReadOnlyList<CrashArtifactInfo> artifacts)
    {
        lock (_stateGate)
        {
            if (_state.ScanBaselineInitialized) return;
            foreach (var artifact in artifacts)
            {
                AddHandledKeyLocked(artifact.Key);
            }
            _state.ScanBaselineInitialized = true;
            SaveStateLocked();
        }
    }

    private List<CrashArtifactInfo> DiscoverArtifacts(CancellationToken cancellationToken)
    {
        var result = new List<CrashArtifactInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in CrashLogDirectories())
        {
            cancellationToken.ThrowIfCancellationRequested();
            IEnumerable<FileInfo> files;
            try
            {
                files = new DirectoryInfo(directory).EnumerateFiles("dalamud_appcrash_*.log", SearchOption.TopDirectoryOnly).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }
            foreach (var file in files)
            {
                if (!seen.Add(file.FullName)) continue;
                result.Add(CrashArtifactInfo.FromFile(file));
            }
        }
        return result;
    }

    private List<string> CrashLogDirectories()
    {
        var candidates = new List<string>();
        try
        {
            var launcherRoot = _pluginInterface.ConfigDirectory.Parent?.Parent;
            if (launcherRoot != null)
            {
                candidates.Add(launcherRoot.FullName);
                candidates.Add(Path.Combine(launcherRoot.FullName, "logs"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Logger.LogTrace(ex, "Could not derive launcher root from the plugin config path");
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            candidates.Add(Path.Combine(appData, "XIVLauncher"));
            candidates.Add(Path.Combine(appData, "XIVLauncher", "logs"));
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            candidates.Add(Path.Combine(home, ".xlcore"));
            candidates.Add(Path.Combine(home, ".xlcore", "logs"));
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate) && seen.Add(candidate))
                {
                    result.Add(candidate);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Logger.LogTrace(ex, "Skipping unreadable crash-log directory candidate");
            }
        }
        return result;
    }

    private IReadOnlyList<CrashTraceFileObservation> ReadTraceFileObservations()
    {
        try
        {
            var directory = Path.Combine(_pluginInterface.ConfigDirectory.FullName, "tracelog");
            if (!Directory.Exists(directory)) return [];
            return new DirectoryInfo(directory).EnumerateFiles("sphene-trace-*.log")
                .Select(file => new CrashTraceFileObservation(new DateTimeOffset(file.CreationTimeUtc, TimeSpan.Zero)))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return [];
        }
    }

    private void MarkHandled(string artifactKey)
    {
        if (string.IsNullOrWhiteSpace(artifactKey)) return;
        var changed = false;
        lock (_stateGate)
        {
            changed = AddHandledKeyLocked(artifactKey);
            if (changed) SaveStateLocked();
        }
        if (changed)
        {
            Mediator.Publish(new CrashReportHandledMessage(artifactKey));
        }
    }

    private bool AddHandledKeyLocked(string artifactKey)
    {
        if (_state.HandledKeys.Contains(artifactKey, StringComparer.OrdinalIgnoreCase)) return false;
        _state.HandledKeys.Add(artifactKey);
        if (_state.HandledKeys.Count > MaxHandledKeys)
        {
            _state.HandledKeys.RemoveRange(0, _state.HandledKeys.Count - MaxHandledKeys);
        }
        return true;
    }

    private void LoadState()
    {
        try
        {
            if (!File.Exists(_statePath)) return;
            var state = JsonSerializer.Deserialize<CrashReportState>(File.ReadAllText(_statePath));
            if (state != null)
            {
                state.HandledKeys = state.HandledKeys
                    .Where(key => !string.IsNullOrWhiteSpace(key))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .TakeLast(MaxHandledKeys)
                    .ToList();
                _state = state;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.LogDebug(ex, "Could not load crash-report state");
        }
    }

    private void SaveStateLocked()
    {
        try
        {
            var directory = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var json = JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true });
            var tempPath = _statePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _statePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.LogDebug(ex, "Could not save crash-report state");
        }
    }

    protected override void Dispose(bool disposing)
    {
        var cts = _scanCts;
        if (cts != null)
        {
            cts.Cancel();
            cts.Dispose();
            _scanCts = null;
        }
        base.Dispose(disposing);
    }

    private sealed class CrashReportState
    {
        public int Version { get; set; } = 1;
        public bool ScanBaselineInitialized { get; set; }
        public List<string> HandledKeys { get; set; } = [];
    }
}
