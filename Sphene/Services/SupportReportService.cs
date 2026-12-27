using Dalamud.Plugin;
using Microsoft.Extensions.Logging;
using Sphene.API.Dto.Support;
using Sphene.PlayerData.Pairs;
using Sphene.SpheneConfiguration;
using Sphene.UI.Panels;
using Sphene.WebAPI;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Sphene.Services;

/// <summary>
/// Builds and submits the user-initiated support diagnostics package. Capture
/// is always explicit, bounded, gzip-compressed and privacy-redacted before it
/// leaves the client; the server stores the resulting package opaque.
/// </summary>
public sealed partial class SupportReportService : ISupportReportSubmitter
{
    public const int FormatVersion = 1;
    private const int MaxDebugEvents = 1000;
    private const int MaxDebugJsonBytes = 512 * 1024;
    private const int MaxTraceTailBytesPerFile = 96 * 1024;
    private static readonly TimeSpan ManualTraceLookback = TimeSpan.FromMinutes(60);
    private const int MaxCrashLogBytes = 512 * 1024;
    private const int MaxCrashTraceFiles = 2;
    private const int MaxCrashTraceBytesPerFile = 192 * 1024;
    private static readonly TimeSpan CrashTraceLookback = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CrashTraceLookahead = TimeSpan.FromMinutes(2);
    private const int MaxUncompressedBytes = 2 * 1024 * 1024;
    private const int MaxCompressedBytes = 768 * 1024;
    private const int MaxUserNoteLength = 1000;
    private const int MaxExactIdentityReplacements = 350;
    private const int DiagnosticsByteBudgetManual = 768 * 1024;
    private const int DiagnosticsByteBudgetCrash = 256 * 1024;

    private readonly ILogger<SupportReportService> _logger;
    private readonly ApiController _apiController;
    private readonly PairManager _pairManager;
    private readonly SpheneConfigService _configService;
    private readonly ServerConfigService _serverConfigService;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly StatusDebugUi _statusDebugUi;
    private readonly SupportDiagnosticsRing _diagnosticsRing;

    public SupportReportService(
        ILogger<SupportReportService> logger,
        ApiController apiController,
        PairManager pairManager,
        SpheneConfigService configService,
        ServerConfigService serverConfigService,
        IDalamudPluginInterface pluginInterface,
        StatusDebugUi statusDebugUi,
        SupportDiagnosticsRing diagnosticsRing)
    {
        _logger = logger;
        _apiController = apiController;
        _pairManager = pairManager;
        _configService = configService;
        _serverConfigService = serverConfigService;
        _pluginInterface = pluginInterface;
        _statusDebugUi = statusDebugUi;
        _diagnosticsRing = diagnosticsRing;
    }

    public async Task<SupportReportSubmitResultDto> SubmitAsync(string? userNote, CrashArtifactInfo? crashArtifact = null, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!_apiController.IsConnected)
            {
                return new(false, "not-connected", null, null);
            }
            if (!_apiController.ServerInfo.SupportReportsEnabled)
            {
                return new(false, "support-reports-unavailable-on-this-server", null, null);
            }

            var package = await Task.Run(() => BuildPackage(userNote, crashArtifact, cancellationToken), cancellationToken).ConfigureAwait(false);
            var uncompressed = Encoding.UTF8.GetBytes(package);
            if (uncompressed.Length > MaxUncompressedBytes)
            {
                return new(false, "report-too-large", null, null);
            }

            var compressed = Compress(uncompressed);
            if (compressed.Length > MaxCompressedBytes)
            {
                return new(false, "compressed-report-too-large", null, null);
            }

            var note = string.IsNullOrWhiteSpace(userNote) ? null : userNote.Trim();
            if (note?.Length > MaxUserNoteLength) note = note[..MaxUserNoteLength];
            var dto = new SupportReportSubmitDto(
                FormatVersion,
                "gzip",
                compressed,
                Convert.ToHexString(SHA256.HashData(compressed)),
                uncompressed.Length,
                DateTime.UtcNow,
                ClientVersion(),
                note);
            return await _apiController.UserSubmitSupportReport(dto).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new(false, "cancelled", null, null);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Support report submission failed");
            return new(false, ex.GetType().Name, null, null);
        }
    }

    private string BuildPackage(string? userNote, CrashArtifactInfo? crashArtifact, CancellationToken cancellationToken)
    {
        var sanitizer = CreateSanitizer();
        var generatedAt = DateTimeOffset.UtcNow;
        var debugJson = _statusDebugUi.BuildSupportDebugReportJson(MaxDebugEvents, MaxDebugJsonBytes);
        JsonNode? debugEvents;
        try
        {
            debugEvents = JsonNode.Parse(debugJson);
            SanitizeJsonStrings(debugEvents, sanitizer);
        }
        catch (Exception ex) when (ex is JsonException || ex is InvalidOperationException)
        {
            _logger.LogDebug(ex, "Support report debug-event capture was not valid JSON");
            debugEvents = new JsonObject
            {
                ["captureError"] = "debug-events-unparseable",
                ["errorType"] = ex.GetType().Name,
            };
        }
        var traceFiles = crashArtifact == null
            ? ReadSessionTraceWindow(generatedAt, sanitizer, cancellationToken)
            : [];
        var crashPayload = crashArtifact == null
            ? null
            : BuildCrashPayload(crashArtifact, sanitizer, cancellationToken);
        var note = string.IsNullOrWhiteSpace(userNote) ? null : sanitizer(userNote.Trim());
        if (note?.Length > MaxUserNoteLength) note = note[..MaxUserNoteLength];
        var diagnosticLog = BuildDiagnosticLogPayload(crashArtifact != null, sanitizer);

        var payload = new
        {
            FormatVersion,
            ReportKind = crashArtifact == null ? "general" : "crash",
            GeneratedAtUtc = generatedAt,
            Client = new
            {
                Version = ClientVersion(),
                PluginInternalName = _pluginInterface.InternalName,
                Server = _apiController.ServerInfo.ShardName,
                Connected = _apiController.IsConnected,
                Os = Environment.OSVersion.VersionString,
                Is64BitProcess = Environment.Is64BitProcess,
            },
            Capture = new
            {
                DebugEventsIncluded = true,
                DebugMinimumLevel = "Debug",
                ApplyDetailsIncluded = true,
                IndependentOfInteractiveLogFilters = true,
                DiagnosticsRingIncluded = true,
                DiagnosticsRingRetentionMinutes = 60,
                DiagnosticsRingIndependentOfUserLogLevel = true,
                TraceTailFiles = traceFiles.Count,
                MaxTraceTailBytesPerFile,
                ManualTraceWindowMinutes = crashArtifact == null ? (int)ManualTraceLookback.TotalMinutes : 0,
                ManualTraceSessionOnly = crashArtifact == null,
                CrashLogMaxBytes = crashArtifact == null ? 0 : MaxCrashLogBytes,
                CrashTraceLookbackMinutes = crashArtifact == null ? 0 : (int)CrashTraceLookback.TotalMinutes,
                CrashTraceFiles = crashArtifact == null ? 0 : MaxCrashTraceFiles,
                Privacy = "Known account, pair, character, credential, token and local-user-path identifiers were pseudonymized or redacted client-side before upload.",
            },
            Configuration = new
            {
                LogLevel = _configService.Current.LogLevel.ToString(),
                LogPerformance = _configService.Current.LogPerformance,
                ParallelDownloads = _configService.Current.ParallelDownloads,
                DownloadSpeedLimitInBytes = _configService.Current.DownloadSpeedLimitInBytes,
                UseAlternativeFileUpload = _configService.Current.UseAlternativeFileUpload,
                UseCompactor = _configService.Current.UseCompactor,
                FileScanPaused = _configService.Current.FileScanPaused,
                UseSpheneCdnDirectDownloads = _configService.Current.UseSpheneCdnDirectDownloads,
            },
            UserNote = note,
            Crash = crashPayload,
            DebugEvents = debugEvents,
            DiagnosticLog = diagnosticLog,
            TraceLogTails = traceFiles,
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Curated diagnostics stream from the support ring: time-bounded, noise-filtered,
    /// rate-limited and independent of the user log level. Entries are trimmed oldest-first
    /// against a byte budget so crash reports keep room for their own artifacts; the trimming
    /// is transparent in the metadata.</summary>
    private object BuildDiagnosticLogPayload(bool isCrashReport, Func<string, string> sanitizer)
    {
        try
        {
            var entries = _diagnosticsRing.Snapshot();
            var stats = _diagnosticsRing.Stats();
            var byteBudget = isCrashReport ? DiagnosticsByteBudgetCrash : DiagnosticsByteBudgetManual;

            var included = SupportDiagnosticsBudgetTrim.TrimToBudget(entries, byteBudget);

            var rows = included.Select(e => new
            {
                ts = e.TimestampUtc,
                lv = e.Level,
                cat = e.Category,
                sig = e.Signature,
                msg = sanitizer(e.Message),
                exc = e.Exception == null ? null : sanitizer(e.Exception),
            }).ToList();

            return new
            {
                CoverageStartUtc = included.Count > 0 ? included[0].TimestampUtc : stats.OldestUtc,
                CoverageEndUtc = included.Count > 0 ? included[^1].TimestampUtc : stats.NewestUtc,
                EntriesIncluded = included.Count,
                EntriesInRing = entries.Count,
                EntriesTrimmedForBudget = entries.Count - included.Count,
                ByteBudget = byteBudget,
                TotalReceived = _diagnosticsRing.TotalReceived,
                DroppedNoise = _diagnosticsRing.TotalDroppedNoise,
                DroppedRateLimit = _diagnosticsRing.TotalDroppedRateLimit,
                DroppedTrace = _diagnosticsRing.TotalDroppedTrace,
                AdmittedFirstOccurrence = _diagnosticsRing.TotalFirstPassAdmitted,
                RetentionMinutes = 60,
                Entries = rows,
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Support report diagnostics-ring capture failed");
            return new
            {
                captureError = "diagnostics-ring-unavailable",
                errorType = ex.GetType().Name,
                Entries = Array.Empty<object>(),
            };
        }
    }


    private static void SanitizeJsonStrings(JsonNode? node, Func<string, string> sanitizer)
    {
        switch (node)
        {
            case JsonObject jsonObject:
                foreach (var property in jsonObject.ToList())
                {
                    if (TrySanitizeStringValue(property.Value, sanitizer, out var sanitizedValue))
                    {
                        jsonObject[property.Key] = sanitizedValue;
                    }
                    else
                    {
                        SanitizeJsonStrings(property.Value, sanitizer);
                    }
                }
                break;
            case JsonArray jsonArray:
                for (var i = 0; i < jsonArray.Count; i++)
                {
                    if (TrySanitizeStringValue(jsonArray[i], sanitizer, out var sanitizedValue))
                    {
                        jsonArray[i] = sanitizedValue;
                    }
                    else
                    {
                        SanitizeJsonStrings(jsonArray[i], sanitizer);
                    }
                }
                break;
        }
    }

    private static bool TrySanitizeStringValue(JsonNode? node, Func<string, string> sanitizer, out string? sanitized)
    {
        sanitized = null;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text)) return false;
        sanitized = sanitizer(text);
        return true;
    }

    private object BuildCrashPayload(CrashArtifactInfo artifact, Func<string, string> sanitizer, CancellationToken cancellationToken)
    {
        var windowEnd = artifact.CrashTimeUtc.Add(CrashTraceLookahead);
        var windowStart = artifact.CrashTimeUtc.Subtract(CrashTraceLookback);
        var crashLog = CrashReportTextCapture.CaptureHeadTail(artifact.FullPath, MaxCrashLogBytes);
        var traceFiles = ReadCrashTraceWindow(windowStart, windowEnd, sanitizer, cancellationToken);

        return new
        {
            artifact.FileName,
            artifact.CrashTimeUtc,
            artifact.FileLastWriteTimeUtc,
            artifact.LengthBytes,
            Summary = artifact.Summary == null ? null : sanitizer(artifact.Summary),
            artifact.ExceptionCode,
            artifact.ExceptionAddress,
            artifact.DumpFileName,
            MemoryDumpIncluded = false,
            Log = new
            {
                artifact.FileName,
                crashLog.SourceLengthBytes,
                crashLog.CapturedBytes,
                crashLog.Truncated,
                crashLog.Error,
                Text = sanitizer(crashLog.Text),
            },
            TraceWindow = new
            {
                StartUtc = windowStart,
                EndUtc = windowEnd,
                MaxCrashTraceBytesPerFile,
                Files = traceFiles,
                NoEntriesFound = traceFiles.Count == 0,
            },
        };
    }

    private List<object> ReadCrashTraceWindow(DateTimeOffset windowStartUtc, DateTimeOffset windowEndUtc,
        Func<string, string> sanitizer, CancellationToken cancellationToken)
    {
        var result = new List<object>();
        try
        {
            var directory = Path.Combine(_pluginInterface.ConfigDirectory.FullName, "tracelog");
            if (!Directory.Exists(directory)) return result;
            var files = new DirectoryInfo(directory).EnumerateFiles("sphene-trace-*.log")
                .Where(file => file.LastWriteTimeUtc >= windowStartUtc.UtcDateTime.AddMinutes(-1)
                    && file.CreationTimeUtc <= windowEndUtc.UtcDateTime)
                .OrderBy(file => file.CreationTimeUtc)
                .TakeLast(MaxCrashTraceFiles);
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var capture = TraceLogWindowExtractor.Extract(
                        ReadLines(file.FullName, cancellationToken), windowStartUtc, windowEndUtc, MaxCrashTraceBytesPerFile);
                    if (capture.MatchedRecords == 0) continue;
                    result.Add(new
                    {
                        file.Name,
                        file.Length,
                        file.LastWriteTimeUtc,
                        capture.MatchedRecords,
                        capture.CapturedBytes,
                        capture.Truncated,
                        Text = sanitizer(capture.Text),
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    result.Add(new
                    {
                        file.Name,
                        file.Length,
                        file.LastWriteTimeUtc,
                        MatchedRecords = 0,
                        CapturedBytes = 0,
                        Truncated = false,
                        Text = "[trace capture failed: " + ex.GetType().Name + "]",
                    });
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _logger.LogDebug(ex, "Crash report trace-window capture failed");
        }
        return result;
    }

    private static IEnumerable<string> ReadLines(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return line;
        }
    }

    /// <summary>Manual-report trace capture: current session only, at most
    /// ManualTraceLookback back from report generation. Older sessions never
    /// leak into manual reports; crash reports keep their own crash-relative
    /// window because the crash terminates the session being investigated.</summary>
    private List<object> ReadSessionTraceWindow(DateTimeOffset generatedAtUtc, Func<string, string> sanitizer, CancellationToken cancellationToken)
    {
        var result = new List<object>();
        try
        {
            var directory = Path.Combine(_pluginInterface.ConfigDirectory.FullName, "tracelog");
            var capture = SessionTraceWindowCapture.CaptureCurrentSession(
                directory, generatedAtUtc, ManualTraceLookback, MaxTraceTailBytesPerFile, cancellationToken);
            if (capture is { MatchedRecords: > 0 })
            {
                result.Add(new
                {
                    capture.Name,
                    capture.Length,
                    capture.LastWriteTimeUtc,
                    TailBytes = capture.CapturedBytes,
                    capture.MatchedRecords,
                    capture.Truncated,
                    capture.WindowStartUtc,
                    capture.WindowEndUtc,
                    SourceKind = "SessionTraceWindow",
                    Text = sanitizer(capture.Text),
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Support report trace-log capture failed");
            result.Add(new { Name = "trace-capture-error", Length = 0L, LastWriteTimeUtc = DateTimeOffset.MinValue, TailBytes = 0, Text = ex.GetType().Name });
        }
        return result;
    }

    private Func<string, string> CreateSanitizer()
    {
        var replacements = new List<(string Value, string Replacement)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var salt = RandomNumberGenerator.GetBytes(8);

        void Add(string? value, string kind)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var trimmed = value.Trim();
            var minimum = string.Equals(kind, "uid", StringComparison.Ordinal) ? 6 : 4;
            if (trimmed.Length < minimum || !seen.Add(trimmed)) return;
            var pseudonym = kind + "-" + Convert.ToHexString(SHA256.HashData([..salt, ..Encoding.UTF8.GetBytes(trimmed)]), 0, 5).ToLowerInvariant();
            replacements.Add((trimmed, "[" + pseudonym + "]"));
        }

        Add(_apiController.UID, "uid");
        Add(_apiController.OwnAlias, "alias");
        Add(_apiController.OwnDisplayName, "name");
        foreach (var pair in _pairManager.DirectPairs.Take(MaxExactIdentityReplacements / 2))
        {
            Add(pair.UserData.UID, "uid");
            Add(pair.UserData.Alias, "alias");
            Add(pair.UserData.DisplayName, "name");
            Add(pair.PlayerName, "character");
        }

        foreach (var server in _serverConfigService.Current.ServerStorage)
        {
            foreach (var auth in server.Authentications)
            {
                Add(auth.UID, "uid");
                Add(auth.CharacterName, "character");
            }
            foreach (var key in server.SecretKeys.Values)
            {
                Add(key.Key, "secret");
            }
            Add(server.OAuthToken, "token");
        }

        var ordered = replacements
            .OrderByDescending(r => r.Value.Length)
            .Take(MaxExactIdentityReplacements)
            .ToArray();
        return input =>
        {
            if (string.IsNullOrEmpty(input)) return input;
            var text = input;
            foreach (var (value, replacement) in ordered)
            {
                text = Regex.Replace(text, Regex.Escape(value), replacement, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
            }
            text = JwtTokenRegex().Replace(text, "[redacted-jwt]");
            text = BearerTokenRegex().Replace(text, "Bearer [redacted]");
            text = SecretAssignmentRegex().Replace(text, m => m.Groups["key"].Value + m.Groups["sep"].Value + "[redacted]");
            text = WindowsUserPathRegex().Replace(text, @"C:\Users\[user]");
            text = PosixUserPathRegex().Replace(text, m => m.Value.StartsWith("/home/", StringComparison.Ordinal) ? "/home/[user]" : "/Users/[user]");
            return text;
        };
    }

    private static byte[] Compress(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(bytes, 0, bytes.Length);
        }
        return output.ToArray();
    }

    private static string ClientVersion()
        => typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "unknown";

    [GeneratedRegex(@"[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 100)]
    private static partial Regex JwtTokenRegex();
    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9._~+/=-]{12,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 100)]
    private static partial Regex BearerTokenRegex();
    [GeneratedRegex(@"(?i)\b(?<key>secret|token|password|jwt|apikey|api[-_ ]?key|session|pairing)(?<sep>\s*[:=]\s*)([^\s,;&\\]+)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 100)]
    private static partial Regex SecretAssignmentRegex();
    [GeneratedRegex(@"[A-Za-z]:\\Users\\[^\\\s]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 100)]
    private static partial Regex WindowsUserPathRegex();
    [GeneratedRegex(@"/(?:home|Users)/[^/\s:]+", RegexOptions.CultureInvariant, 100)]
    private static partial Regex PosixUserPathRegex();
}
