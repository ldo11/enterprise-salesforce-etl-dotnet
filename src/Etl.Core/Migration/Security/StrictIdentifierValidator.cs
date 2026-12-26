using System.Text.RegularExpressions;

namespace GuidewireSalesforceEtl.Core.Migration.Security;

/// <summary>
/// Validates SQL identifiers against a strict alphanumeric/underscore allowlist and checks
/// serialized migration artifacts for accidental secret or credential patterns.
/// </summary>
public static class StrictIdentifierValidator
{
    private const string AllowedIdentifierCharacters =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_";

    private static readonly Regex IdentifierRegex = new(
        "^[A-Za-z_][A-Za-z0-9_]{0,127}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex SecretPatternRegex = new(
        "(ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|sk-[A-Za-z0-9_-]{20,}|" +
        "xox[baprs]-[0-9A-Za-z-]{10,}|AIza[0-9A-Za-z_-]{35}|-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----|" +
        "(?:Password|Pwd|ClientSecret|ApiKey|AccessToken)\\s*=\\s*[^;\\s\"']{3,}|Bearer\\s+[A-Za-z0-9._\\-]{16,})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(250));

    public static bool IsInternalEtlOperationalTable(string? tableName) =>
        !string.IsNullOrWhiteSpace(tableName) &&
        tableName.Trim().StartsWith("etl_", StringComparison.OrdinalIgnoreCase);

    public static bool IsValid(string? identifier) =>
        !string.IsNullOrWhiteSpace(identifier) && IdentifierRegex.IsMatch(identifier);

    /// <summary>
    /// Validates an identifier and reconstructs it strictly from constant allowlist characters
    /// so untrusted input can never flow into quoted SQL identifiers.
    /// </summary>
    public static string Validate(string? identifier, string parameterName = "identifier")
    {
        if (string.IsNullOrWhiteSpace(identifier) || !IdentifierRegex.IsMatch(identifier))
        {
            throw new ArgumentException(
                $"Identifier '{SanitizeForError(identifier)}' is invalid. Expected ^[A-Za-z_][A-Za-z0-9_]{{0,127}}$.",
                parameterName);
        }

        Span<char> buffer = stackalloc char[identifier.Length];
        for (int i = 0; i < identifier.Length; i++)
        {
            int idx = AllowedIdentifierCharacters.IndexOf(identifier[i]);
            if (idx < 0)
            {
                throw new ArgumentException(
                    $"Identifier contains disallowed character at position {i}.",
                    parameterName);
            }

            buffer[i] = AllowedIdentifierCharacters[idx];
        }

        return new string(buffer);
    }

    public static string QuoteSqlServer(string identifier)
    {
        string clean = Validate(identifier);
        return $"[{clean}]";
    }

    public static string QuotePostgres(string identifier)
    {
        string clean = Validate(identifier);
        return $"\"{clean}\"";
    }

    public static bool ContainsSecretValuePattern(string? text) =>
        !string.IsNullOrEmpty(text) && SecretPatternRegex.IsMatch(text);

    public static string SanitizeSingleLine(string? value, int maxLength = 120)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        string cleaned = value
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ')
            .Trim();

        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }

    private static string SanitizeForError(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return "<empty>";
        }

        string singleLine = SanitizeSingleLine(raw, 48);
        return ContainsSecretValuePattern(singleLine) ? "<redacted>" : singleLine;
    }
}
