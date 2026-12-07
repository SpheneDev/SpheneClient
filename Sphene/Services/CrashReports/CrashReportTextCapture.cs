using System.Text;

namespace Sphene.Services;

public static class CrashReportTextCapture
{
    public static CrashTextCapture CaptureHeadTail(string path, int maxBytes)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new CrashTextCapture(string.Empty, 0, 0, false, "missing");
            }

            var length = new FileInfo(path).Length;
            if (length <= maxBytes)
            {
                string all;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    all = reader.ReadToEnd();
                }
                return new CrashTextCapture(all, length, Encoding.UTF8.GetByteCount(all), false, null);
            }

            var headBytes = Math.Max(1024, maxBytes * 2 / 3);
            var tailBytes = Math.Max(1024, maxBytes - headBytes);
            var head = ReadRange(path, 0, headBytes);
            var tail = ReadRange(path, Math.Max(0, length - tailBytes), tailBytes);
            var marker = "\n[... middle of the crash log omitted; original size " + length + " bytes ...]\n";
            var text = head + marker + tail;
            return new CrashTextCapture(text, length, Encoding.UTF8.GetByteCount(text), true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return new CrashTextCapture(string.Empty, 0, 0, false, ex.GetType().Name);
        }
    }

    private static string ReadRange(string path, long offset, int count)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[count];
        var readTotal = 0;
        while (readTotal < count)
        {
            var read = stream.Read(buffer, readTotal, count - readTotal);
            if (read == 0) break;
            readTotal += read;
        }
        return Encoding.UTF8.GetString(buffer, 0, readTotal);
    }
}
