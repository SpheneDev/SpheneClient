using System.Globalization;
using System.Text;

namespace Sphene.Services;

public static class TraceLogWindowExtractor
{
    public static TraceWindowCapture Extract(
        IEnumerable<string> lines,
        DateTimeOffset windowStartUtc,
        DateTimeOffset windowEndUtc,
        int maxBytes)
    {
        var buffer = new BoundedBlockBuffer(maxBytes);
        var currentRecord = new List<string>();
        var currentInWindow = false;
        var matchedRecords = 0;
        var sawTimestampedEntries = false;

        void FlushCurrentRecord()
        {
            if (currentRecord.Count == 0) return;
            if (currentInWindow)
            {
                matchedRecords++;
                buffer.AddBlock(string.Join('\n', currentRecord) + '\n');
            }
            currentRecord.Clear();
            currentInWindow = false;
        }

        foreach (var line in lines)
        {
            if (TryParseTimestampPrefix(line, out var timestampUtc))
            {
                sawTimestampedEntries = true;
                FlushCurrentRecord();
                currentInWindow = timestampUtc >= windowStartUtc && timestampUtc <= windowEndUtc;
                currentRecord.Add(line);
            }
            else if (currentRecord.Count != 0)
            {
                currentRecord.Add(line);
            }
        }
        FlushCurrentRecord();

        return new TraceWindowCapture(
            buffer.Text,
            buffer.TotalBytes,
            matchedRecords,
            buffer.Truncated,
            sawTimestampedEntries);
    }

    public static bool TryParseTimestampPrefix(string line, out DateTimeOffset timestampUtc)
    {
        timestampUtc = default;
        var tab = line.IndexOf('\t');
        if (tab < 20) return false;
        if (!DateTimeOffset.TryParse(line.AsSpan(0, tab), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed))
        {
            return false;
        }
        timestampUtc = parsed.ToUniversalTime();
        return true;
    }

    private sealed class BoundedBlockBuffer
    {
        private readonly int _maxBytes;
        private readonly List<string> _blocks = [];

        public BoundedBlockBuffer(int maxBytes)
        {
            _maxBytes = Math.Max(1024, maxBytes);
        }

        public int TotalBytes { get; private set; }
        public bool Truncated { get; private set; }
        public string Text => string.Concat(_blocks);

        public void AddBlock(string block)
        {
            var bytes = Encoding.UTF8.GetByteCount(block);
            if (bytes > _maxBytes)
            {
                block = TakeUtf8Tail(block, _maxBytes);
                bytes = Encoding.UTF8.GetByteCount(block);
                _blocks.Clear();
                TotalBytes = 0;
                Truncated = true;
            }

            _blocks.Add(block);
            TotalBytes += bytes;
            while (TotalBytes > _maxBytes && _blocks.Count > 0)
            {
                TotalBytes -= Encoding.UTF8.GetByteCount(_blocks[0]);
                _blocks.RemoveAt(0);
                Truncated = true;
            }
        }

        private static string TakeUtf8Tail(string text, int maxBytes)
        {
            var total = 0;
            var index = text.Length;
            while (index > 0)
            {
                var length = 1;
                if (char.IsLowSurrogate(text[index - 1]) && index > 1 && char.IsHighSurrogate(text[index - 2]))
                {
                    length = 2;
                }
                var bytes = Encoding.UTF8.GetByteCount(text.AsSpan(index - length, length));
                if (total + bytes > maxBytes) break;
                total += bytes;
                index -= length;
            }
            return text[index..];
        }
    }
}
