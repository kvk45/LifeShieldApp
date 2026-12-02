using System.Text;
using System.Text.RegularExpressions;

namespace LifeShieldApp.Utilities;

public static partial class MediaFormatters
{
    public static string FormatBytes(long bytes) => bytes switch
    {
        <= 0 => "0 B",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.0} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB"
    };

    public static string FormatTime(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return "00:00";
        }

        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}"
            : $"{duration.Minutes:D2}:{duration.Seconds:D2}";
    }

    public static string SanitizeFileName(string name, string fallback = "media_file")
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char ch in name)
        {
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        }
        string cleaned = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    public static string? ExtractFirstHttpUrl(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return null;
        }

        string trimmed = rawText.Trim();
        if (trimmed.Length > 2048)
        {
            return null;
        }

        if (ContainsDisallowedScheme(trimmed))
        {
            return null;
        }

        var match = HttpUrlRegex().Match(trimmed);
        if (match.Success && TryValidateHttpUri(match.Value.TrimEnd('.', ',', ')', ']'), out var matchedUri))
        {
            return matchedUri.AbsoluteUri;
        }

        if (TryValidateHttpUri(trimmed, out var directUri))
        {
            return directUri.AbsoluteUri;
        }

        return null;
    }

    private static bool ContainsDisallowedScheme(string input) =>
        input.Contains("file://", StringComparison.OrdinalIgnoreCase)
        || input.Contains("content://", StringComparison.OrdinalIgnoreCase)
        || input.Contains("javascript:", StringComparison.OrdinalIgnoreCase)
        || input.Contains("data:", StringComparison.OrdinalIgnoreCase)
        || input.Contains("intent:", StringComparison.OrdinalIgnoreCase);

    private static bool TryValidateHttpUri(string candidate, out Uri validUri)
    {
        if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrWhiteSpace(uri.Host)
            && uri.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            validUri = uri;
            return true;
        }

        validUri = null!;
        return false;
    }

    [GeneratedRegex(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase)]
    private static partial Regex HttpUrlRegex();
}
