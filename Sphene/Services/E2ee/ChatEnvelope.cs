using Sphene.API.Data.Enum;
using System.Security.Cryptography;
using System.Text;

namespace Sphene.Services.E2ee;

/// <summary>Versioned wire envelope for one device-addressed copy: 0x01 | DHKEM enc (uncompressed P-256) | AES-256-GCM ciphertext.</summary>
internal static class ChatEnvelope
{
    public const byte Version = 0x01;
    private const int HeaderLength = 1 + SpheneHpke.EncLength;
    private static readonly byte[] Info = "SpheneChatE2EE/v1"u8.ToArray();

    public static int MinimumLength => HeaderLength + SpheneHpke.TagLength;

    /// <summary>
    /// Truncates to microseconds - the resolution timestamptz preserves;
    /// sealing with a normalized timestamp makes the persisted value bit-identical.
    /// </summary>
    public static DateTime NormalizeTimestamp(DateTime utc)
        => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMicrosecond,
            DateTimeKind.Utc);

    /// <summary>Seals <paramref name="text"/> into a single device copy blob.</summary>
    public static byte[] Seal(ECDiffieHellman sealerKey, byte[] recipientPublicKey,
        EnvelopeContext context, string text)
    {
        var plaintext = Encoding.UTF8.GetBytes(text);
        var ctTag = SpheneHpke.SealAuth(sealerKey, recipientPublicKey, Info,
            context.ToAad(), plaintext, out var enc);
        CryptographicOperations.ZeroMemory(plaintext);
        var blob = new byte[HeaderLength + ctTag.Length];
        blob[0] = Version;
        Array.Copy(enc, 0, blob, 1, enc.Length);
        Array.Copy(ctTag, 0, blob, HeaderLength, ctTag.Length);
        return blob;
    }

    /// <summary>
    /// Opens a blob addressed to forDeviceKey -
    /// throws CryptographicException on auth failure. legacyTickAad retries the pre-precision-fix timestamp encoding.
    /// </summary>
    public static string Open(byte[] blob, ECDiffieHellman forDeviceKey,
        byte[] sealerPublicKey, EnvelopeContext context, bool legacyTickAad = false)
    {
        if (blob.Length < MinimumLength || blob[0] != Version)
        {
            throw new CryptographicException("Unsupported chat envelope.");
        }
        var enc = blob[1..HeaderLength];
        var ctTag = blob[HeaderLength..];
        var plaintext = SpheneHpke.OpenAuth(forDeviceKey, sealerPublicKey, enc,
            ctTag, Info, legacyTickAad ? context.ToAadRawTicks() : context.ToAad());
        var text = Encoding.UTF8.GetString(plaintext);
        CryptographicOperations.ZeroMemory(plaintext);
        return text;
    }

    /// <summary>
    /// Candidate timestamps for pre-precision-fix rows: AAD bound raw ticks, DB kept microseconds -
    /// bounded window covering every sub-µs delta.
    /// </summary>
    public static IEnumerable<DateTime> LegacySentAtCandidates(DateTime stored)
    {
        for (var d = -9; d <= 9; d++)
        {
            yield return new DateTime(stored.Ticks + d, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// Opens a blob, falling back to the legacy raw-tick AAD across the +/-9-tick window when the canonical us AAD fails -
    /// recovers rows sealed by the pre-precision-fix build.
    /// </summary>
    public static bool TryOpenRecovered(byte[] blob, ECDiffieHellman forDeviceKey,
        byte[] sealerPublicKey, EnvelopeContext context, out string text)
    {
        try
        {
            text = Open(blob, forDeviceKey, sealerPublicKey, context);
            return true;
        }
        catch (CryptographicException)
        {
            // Fall through to the legacy-candidate recovery below.
        }
        foreach (var candidate in LegacySentAtCandidates(context.SentAtUtc))
        {
            var legacy = context with { SentAtUtc = candidate };
            try
            {
                text = Open(blob, forDeviceKey, sealerPublicKey, legacy,
                    legacyTickAad: true);
                return true;
            }
            catch (CryptographicException)
            {
                // Next candidate.
            }
        }
        text = string.Empty;
        return false;
    }

    /// <summary>Identity context bound into every seal/open - all fields must match between sealer and opener or the AEAD tag fails.</summary>
    public sealed record EnvelopeContext(
        Guid MessageId,
        ChatMessageKind Kind,
        string SenderUid,
        string RecipientUid,
        string ForDeviceId,
        string SealerUid,
        string SealerDeviceId,
        DateTime SentAtUtc)
    {
        /// <summary>Canonical binary AAD: version | sealer static key | recipient device id | message id | µs-quantized sentAt ticks.</summary>
        public byte[] ToAad() => BuildAad(microseconds: true);

        /// <summary>
        /// AAD with raw 100ns ticks - the encoding used by the build before the timestamp-precision fix;
        /// only used to keep that build's rows openable, never sealed anew.
        /// </summary>
        public byte[] ToAadRawTicks() => BuildAad(microseconds: false);

        private byte[] BuildAad(bool microseconds)
        {
            using var ms = new MemoryStream(256);
            ms.WriteByte(Version);
            ms.WriteByte((byte)Kind);
            ms.Write(MessageId.ToByteArray());
            WriteField(ms, SenderUid);
            WriteField(ms, RecipientUid);
            WriteField(ms, ForDeviceId);
            WriteField(ms, SealerUid);
            WriteField(ms, SealerDeviceId);
            var ticks = microseconds
                ? SentAtUtc.Ticks / TimeSpan.TicksPerMicrosecond
                : SentAtUtc.Ticks;
            Span<byte> tickBytes = stackalloc byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(tickBytes, ticks);
            ms.Write(tickBytes);
            return ms.ToArray();
        }

        private static void WriteField(Stream stream, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            if (bytes.Length > byte.MaxValue)
            {
                throw new CryptographicException("Envelope field too long.");
            }
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes);
        }
    }
}
