using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sphene.Services.WorkbenchCapture;

public static class WorkbenchCaptureArchive
{
    public const string CaptureEntryName = "capture.json";
    public const string AssetManifestEntryName = "asset-manifest.json";
    public const string EnvironmentEntryName = "environment.json";
    public const string LayoutMetricsEntryName = "layout-metrics.json";
    private const long MaxArchiveBytes = 24 * 1024 * 1024;
    private const long MaxEntryBytes = 12 * 1024 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(), new WorkbenchCaptureIntPtrJsonConverter() },
    };

    public static void Write(string path, CharacterInspectorWorkbenchCapture capture)
    {
        Validate(capture).ThrowIfInvalid();
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        WriteJson(archive, CaptureEntryName, capture);
        WriteJson(archive, AssetManifestEntryName, capture.RequiredAssets);
        WriteJson(archive, EnvironmentEntryName, capture.Environment);
        WriteJson(archive, LayoutMetricsEntryName, capture.LayoutMetrics);
    }

    public static CharacterInspectorWorkbenchCapture Read(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new InvalidDataException("Workbench capture archive does not exist.");
        if (file.Length <= 0 || file.Length > MaxArchiveBytes) throw new InvalidDataException("Workbench capture archive has an unsupported size.");
        using var stream = file.OpenRead();
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        if (archive.Entries.Count > 16) throw new InvalidDataException("Workbench capture archive contains unexpected entries.");
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(entry.FullName) || entry.FullName.Contains('\\'))
                throw new InvalidDataException("Workbench capture archive contains an unsafe entry path.");
        }
        var capture = ReadJson<CharacterInspectorWorkbenchCapture>(archive, CaptureEntryName)
            ?? throw new InvalidDataException("capture.json is empty or invalid.");
        Validate(capture).ThrowIfInvalid();
        return capture;
    }

    public static WorkbenchCaptureValidationResult Validate(CharacterInspectorWorkbenchCapture? capture)
    {
        var errors = new List<string>();
        if (capture == null) errors.Add("Capture is missing.");
        else
        {
            if (!string.Equals(capture.Format, CharacterInspectorWorkbenchCapture.ExpectedFormat, StringComparison.Ordinal))
                errors.Add("Unsupported capture format.");
            if (capture.SchemaVersion != CharacterInspectorWorkbenchCapture.CurrentSchemaVersion)
                errors.Add($"Unsupported capture schema version {capture.SchemaVersion}; expected {CharacterInspectorWorkbenchCapture.CurrentSchemaVersion}.");
            if (!string.Equals(capture.CaptureType, CharacterInspectorWorkbenchCapture.ExpectedCaptureType, StringComparison.Ordinal))
                errors.Add("Unsupported capture type.");
            if (string.IsNullOrWhiteSpace(capture.CaptureId)) errors.Add("Capture identifier is missing.");
            if (capture.Snapshot == null) errors.Add("Appearance snapshot is missing.");
            if (capture.ViewState == null) errors.Add("Inspector view state is missing.");
            if (capture.PresentationSettings == null) errors.Add("Presentation settings are missing.");
            if (capture.Environment == null) errors.Add("Environment metadata is missing.");
            if (capture.LayoutMetrics == null) errors.Add("Layout metrics are missing.");
            if (capture.Redaction is not { PrivacyRedactionApplied: true }) errors.Add("Privacy redaction was not applied.");
            foreach (var asset in capture.RequiredAssets)
                if (!IsValidGamePath(asset.GamePath)) errors.Add("Invalid game asset path in manifest: " + asset.GamePath);
        }
        return new WorkbenchCaptureValidationResult(errors.Count == 0, errors);
    }

    public static bool IsValidGamePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 260 || path.Contains("..", StringComparison.Ordinal) || path.Contains('\\') || path.StartsWith('/'))
            return false;
        return IsSafeGamePathCharacters(path);
    }


    private static bool IsSafeGamePathCharacters(string path)
    {
        var dot = path.LastIndexOf('.');
        if (dot < 0) return false;
        var extension = path[(dot + 1)..];
        if (!extension.Equals("tex", StringComparison.OrdinalIgnoreCase) && !extension.Equals("uld", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var ch in path)
        {
            var valid = ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '/' or '(' or ')' or '.' or '-'
                || ch is >= 'A' and <= 'Z';
            if (!valid) return false;
        }
        return true;
    }

    private static void WriteJson<T>(ZipArchive archive, string name, T value)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        JsonSerializer.Serialize(stream, value, JsonOptions);
    }

    private static T? ReadJson<T>(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name) ?? throw new InvalidDataException("Workbench capture archive is missing " + name + ".");
        if (entry.Length <= 0 || entry.Length > MaxEntryBytes) throw new InvalidDataException(name + " has an unsupported size.");
        using var stream = entry.Open();
        return JsonSerializer.Deserialize<T>(stream, JsonOptions);
    }
}

