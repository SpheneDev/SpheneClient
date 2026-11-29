using System.Security.Cryptography;
using System.Text;
using Sphene.Services.WorkbenchCapture;

namespace Sphene.Development.DevBridge.Presentation;

/// <summary>
/// Sanitization helpers for the development presentation contract. User
/// identifiers become stable one-way pseudonyms; display text is redacted
/// length-preserving so layout development keeps realistic measurements
/// without exposing personal information.
/// </summary>
internal static class PresentationSanitizer
{
    private static string? _sessionScope;

    public static bool SetSessionScope(string? scope)
    {
        var normalized = string.IsNullOrWhiteSpace(scope) ? null : scope.Trim();
        if (string.Equals(_sessionScope, normalized, StringComparison.Ordinal)) return false;
        _sessionScope = normalized;
        return true;
    }

    public static string Pseudonym(string? uid)
        => string.IsNullOrWhiteSpace(uid) ? "u-unknown" : ScopedId("u", uid);

    public static string GroupPseudonym(string? gid)
        => string.IsNullOrWhiteSpace(gid) ? "g-unknown" : ScopedId("g", gid);

    private static string ScopedId(string prefix, string value)
    {
        var scope = _sessionScope;
        if (scope == null) return WorkbenchCaptureRedactor.StableId(prefix, value);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(scope));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(prefix + ":" + value));
        return prefix + "-" + Convert.ToHexString(hash, 0, 10).ToLowerInvariant();
    }

    public static string Redact(string? value)
        => value == null ? string.Empty : WorkbenchCaptureRedactor.RedactDisplayText(value);

    public static string? RedactOrNull(string? value)
        => value == null ? null : WorkbenchCaptureRedactor.RedactDisplayText(value);

    public static string? MediaHashFromBase64(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;
        try
        {
            return Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(base64)), 0, 20);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
