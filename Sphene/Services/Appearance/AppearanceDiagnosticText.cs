using System.Text;

namespace Sphene.Services.Appearance;

internal static class AppearanceDiagnosticText
{
    public static string FormatEquipmentIssue(string stage, string substage, AppearanceEquipmentSlot slot, Exception exception, string origin, long generation)
        => FormatEquipmentIssue(stage, substage, slot, exception.GetType().Name, Sanitize(exception.Message), origin, generation);

    public static string FormatEquipmentIssue(string stage, string substage, AppearanceEquipmentSlot slot, string exceptionType, string sanitizedMessage, string origin, long generation)
        => $"Character Inspector equipment resolution incomplete | Stage={stage} | Substage={substage} | Slot={slot} | Exception={exceptionType} | Message={sanitizedMessage} | Origin={origin} | Generation={generation}";

    public static string Sanitize(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return string.Empty;
        var text = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var builder = new StringBuilder(text.Length);
        var index = 0;
        while (index < text.Length)
        {
            var isUnixPath = text[index] == '/';
            var isWindowsPath = index + 2 < text.Length && char.IsLetter(text[index]) && text[index + 1] == ':' && text[index + 2] == '\\';
            if (!isUnixPath && !isWindowsPath)
            {
                builder.Append(text[index]);
                index++;
                continue;
            }

            var end = isWindowsPath ? index + 2 : index;
            while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] != '|' && text[end] != ';') end++;
            builder.Append("<path>");
            index = end;
        }

        var sanitized = string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return sanitized.Length <= 240 ? sanitized : sanitized[..240] + "...";
    }
}
