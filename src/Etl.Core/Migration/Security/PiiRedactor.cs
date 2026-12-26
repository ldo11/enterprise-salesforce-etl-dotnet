using System.Text.RegularExpressions;

namespace GuidewireSalesforceEtl.Core.Migration.Security;

/// <summary>
/// Scrubs PII (email addresses, phone numbers, SSNs) and credential tokens from error messages,
/// HTTP failure bodies, and Dead-Letter Queue diagnostics before persistence or logging (R-02).
/// </summary>
public static class PiiRedactor
{
    private static readonly Regex BearerTokenRegex = new(
        @"Bearer\s+[A-Za-z0-9._\-]{8,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(150));

    private static readonly Regex KeyValueSecretRegex = new(
        @"(?<key>Password|Pwd|ClientSecret|ApiKey|AccessToken|client_secret|access_token)\s*(?<sep>[=:])\s*[^;\s""',&]{2,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(150));

    private static readonly Regex TokenPrefixRegex = new(
        @"\b(?:ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|sk-[A-Za-z0-9_-]{20,}|xox[baprs]-[0-9A-Za-z-]{10,}|AIza[0-9A-Za-z_-]{35})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(150));

    private static readonly Regex EmailRegex = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,24}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(150));

    private static readonly Regex SsnRegex = new(
        @"\b\d{3}-\d{2}-\d{4}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(150));

    private static readonly Regex PhoneRegex = new(
        @"(?:\+\d{1,3}[-.\s])?(?:\(\d{3}\)[-.\s]?|\b\d{3}[-.\s])\d{3}[-.\s]\d{4}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(150));

    public static string SanitizeErrorMessage(string? message, int maxLength = 512)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        string cleaned = message
            .Replace('\0', ' ')
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

        cleaned = BearerTokenRegex.Replace(cleaned, "Bearer [REDACTED_TOKEN]");
        cleaned = KeyValueSecretRegex.Replace(cleaned, "${key}${sep}[REDACTED_SECRET]");
        cleaned = TokenPrefixRegex.Replace(cleaned, "[REDACTED_SECRET]");
        cleaned = EmailRegex.Replace(cleaned, "[REDACTED_EMAIL]");
        cleaned = SsnRegex.Replace(cleaned, "[REDACTED_SSN]");
        cleaned = PhoneRegex.Replace(cleaned, "[REDACTED_PHONE]");

        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }
}
