using System.IO;
using System.Text;

namespace IdeviceShared;

/// <summary>
/// Shared safe filename character replacement and Windows component sanitization helpers.
/// Callers with distinct length or truncation policies (e.g. Debian download names vs. bounded
/// backup/IPA name components) share the invalid-character core without drifting.
/// </summary>
public static class SafeFileName
{
    private static readonly char[] ExtraInvalidChars = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];
    private static readonly char[] OsInvalidChars = Path.GetInvalidFileNameChars();
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Replaces OS-invalid filename characters (and optionally cross-platform forbidden/control chars)
    /// without truncating or altering length.
    /// </summary>
    public static bool IsInvalidFileNameChar(char ch, bool includeControlAndCrossPlatformChars = true)
        => Array.IndexOf(OsInvalidChars, ch) >= 0 ||
           (includeControlAndCrossPlatformChars &&
            (char.IsControl(ch) || Array.IndexOf(ExtraInvalidChars, ch) >= 0));

    /// <summary>
    /// Replaces OS-invalid filename characters (and optionally cross-platform forbidden/control chars)
    /// without truncating or altering length.
    /// </summary>
    public static string ReplaceInvalidChars(
        string raw,
        char replacement = '_',
        bool includeControlAndCrossPlatformChars = true)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        var buffer = new char[raw.Length];
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            buffer[i] = IsInvalidFileNameChar(ch, includeControlAndCrossPlatformChars) ? replacement : ch;
        }

        return new string(buffer);
    }

    /// <summary>
    /// Sanitizes an IPA/cache filename segment: invalid characters become <c>_</c>, whitespace runs
    /// collapse to a single space, and surrounding spaces/dots are trimmed.
    /// </summary>
    public static string SanitizeUnderscoreCollapsedSegment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        var prevSpace = false;
        foreach (var ch in raw.Trim())
        {
            var replaced = IsInvalidFileNameChar(ch) ? '_' : ch;
            if (char.IsWhiteSpace(replaced))
            {
                if (!prevSpace) sb.Append(' ');
                prevSpace = true;
            }
            else
            {
                sb.Append(replaced);
                prevSpace = false;
            }
        }

        return sb.ToString().Trim(' ', '.');
    }

    /// <summary>
    /// Sanitizes a Debian export filename segment: invalid/control characters and whitespace runs
    /// collapse into a single separator (<c>-</c> for invalid chars, space for whitespace), output is
    /// bounded to <paramref name="maxLength"/>, trailing dots are trimmed, and empty output falls back
    /// to <paramref name="fallback"/>.
    /// </summary>
    public static string SanitizeDashCollapsedSegment(string? raw, int maxLength, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var sb = new StringBuilder(Math.Min(raw.Length, Math.Max(1, maxLength)));
        var lastWasSpaceOrDash = false;
        foreach (var ch in raw.Trim())
        {
            if (sb.Length >= maxLength) break;

            if (IsInvalidFileNameChar(ch))
            {
                if (!lastWasSpaceOrDash)
                {
                    sb.Append('-');
                    lastWasSpaceOrDash = true;
                }
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpaceOrDash)
                {
                    sb.Append(' ');
                    lastWasSpaceOrDash = true;
                }
                continue;
            }

            sb.Append(ch);
            lastWasSpaceOrDash = ch == '-';
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.');
        return cleaned.Length == 0 ? fallback : cleaned;
    }

    /// <summary>
    /// Sanitizes a single Windows file/directory name component: trims whitespace/trailing dots,
    /// replaces invalid/control characters with <c>_</c>, prefixes reserved DOS device names,
    /// and enforces <paramref name="maxLength"/>.
    /// </summary>
    public static string SanitizeComponent(string? raw, string fallback = "item", int maxLength = 80)
    {
        if (maxLength <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxLength));

        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var cleaned = ReplaceInvalidChars(raw.Trim()).Trim(' ', '.');
        if (cleaned.Length == 0)
            return fallback;

        var dotIndex = cleaned.IndexOf('.');
        var stem = dotIndex >= 0 ? cleaned[..dotIndex] : cleaned;
        if (ReservedDeviceNames.Contains(stem))
            cleaned = "_" + cleaned;

        if (cleaned.Length > maxLength)
            cleaned = cleaned[..maxLength].Trim(' ', '.');

        return cleaned.Length == 0 ? fallback : cleaned;
    }
}
