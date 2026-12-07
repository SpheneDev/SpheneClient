using System.Globalization;
using System.Text;

namespace Sphene.Services;

/// <summary>Local Dalamud crash artifact metadata. The full path is kept only
/// client-side so the explicitly consented report can read the exact file later.</summary>
public sealed record CrashArtifactInfo(
    string Key,
    string FileName,
    string FullPath,
    DateTimeOffset CrashTimeUtc,
    DateTimeOffset FileLastWriteTimeUtc,
    long LengthBytes,
    string? Summary,
    string? ExceptionCode,
    string? ExceptionAddress,
    string? DumpFileName,
    bool OwnedPluginImplicated)
{
    private const int MetadataReadBytes = 64 * 1024;

    public static CrashArtifactInfo FromFile(FileInfo file)
    {
        string? summary = null;
        string? exceptionCode = null;
        string? exceptionAddress = null;
        string? dumpFileName = null;
        DateTimeOffset? systemTimeUtc = null;
        var ownedPluginImplicated = false;

        try
        {
            var text = ReadHead(file.FullName, MetadataReadBytes);
            ownedPluginImplicated = CrashRelevanceAnalyzer.HasEvidenceInCrashingThread(text);
            using var reader = new StringReader(text);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                var trimmed = line.Trim();
                if (summary == null && trimmed.Length != 0)
                {
                    summary = Clamp(trimmed, 240);
                    const string occurredAt = " occurred at ";
                    var occurredIndex = trimmed.IndexOf(occurredAt, StringComparison.OrdinalIgnoreCase);
                    if (occurredIndex >= 0)
                    {
                        exceptionAddress = Clamp(trimmed[(occurredIndex + occurredAt.Length)..], 160);
                    }
                }
                if (exceptionCode == null && trimmed.StartsWith("Code:", StringComparison.OrdinalIgnoreCase))
                {
                    exceptionCode = Clamp(trimmed[5..].Trim(), 64);
                }
                if (systemTimeUtc == null && trimmed.StartsWith("System Time:", StringComparison.OrdinalIgnoreCase))
                {
                    var value = trimmed["System Time:".Length..].Trim();
                    if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                    {
                        systemTimeUtc = parsed.ToUniversalTime();
                    }
                }
                if (dumpFileName == null && trimmed.StartsWith("Dump at:", StringComparison.OrdinalIgnoreCase))
                {
                    var value = trimmed["Dump at:".Length..].Trim();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        dumpFileName = Path.GetFileName(value.Replace('\\', Path.DirectorySeparatorChar));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            summary ??= "Crash log metadata could not be read";
        }

        var crashTime = systemTimeUtc
            ?? (TryParseFileNameTimestamp(file.Name, out var fileTime) ? fileTime : new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero));
        return new CrashArtifactInfo(
            file.Name,
            file.Name,
            file.FullName,
            crashTime.ToUniversalTime(),
            new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero),
            file.Length,
            summary,
            exceptionCode,
            exceptionAddress,
            dumpFileName,
            ownedPluginImplicated);
    }

    public static bool TryParseFileNameTimestamp(string fileName, out DateTimeOffset timestampUtc)
    {
        timestampUtc = default;
        var parts = fileName.Split('_');
        if (parts.Length < 4
            || !string.Equals(parts[0], "dalamud", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(parts[1], "appcrash", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!DateTimeOffset.TryParseExact(parts[2] + parts[3], "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return false;
        }
        timestampUtc = parsed.ToUniversalTime();
        return true;
    }

    private static string ReadHead(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var count = (int)Math.Min(stream.Length, maxBytes);
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = stream.Read(buffer, offset, count - offset);
            if (read == 0) break;
            offset += read;
        }
        return Encoding.UTF8.GetString(buffer, 0, offset);
    }

    private static string Clamp(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];
}
