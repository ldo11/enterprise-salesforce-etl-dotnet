namespace GuidewireSalesforceEtl.Core.Migration.Security;

/// <summary>
/// Hard production-Salesforce host blocker (R-03 / Non-Negotiable Condition #3).
/// Live mode strictly requires <c>--confirm-sandbox</c>, <c>https://</c>, and a non-production
/// Salesforce My Domain suffix (<c>*.sandbox.my.salesforce.com</c>, <c>*.develop.my.salesforce.com</c>,
/// or <c>*.scratch.my.salesforce.com</c>). Production Salesforce domains are unconditionally rejected.
/// </summary>
public static class SalesforceHostGuard
{
    private static readonly string[] AllowedNonProductionSuffixes =
    [
        ".sandbox.my.salesforce.com",
        ".develop.my.salesforce.com",
        ".scratch.my.salesforce.com"
    ];

    public static Uri ValidateLiveSalesforceUrl(
        string? rawUrl,
        bool confirmSandbox,
        string parameterLabel = "Salesforce:DomainUrl",
        bool allowLoopbackForTests = false)
    {
        if (!confirmSandbox)
        {
            throw new InvalidOperationException(
                "Live Salesforce execution is blocked until explicit sandbox confirmation is supplied ('--confirm-sandbox' or 'Salesforce:ConfirmSandbox=true').");
        }

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            throw new InvalidOperationException($"{parameterLabel} must be configured for Live sandbox mode.");
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri))
        {
            throw new InvalidOperationException($"{parameterLabel} is not a valid absolute URI.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException($"{parameterLabel} must not embed user credentials in the URL.");
        }

        bool isLoopback = uri.IsLoopback;
        if (isLoopback && allowLoopbackForTests)
        {
            return uri;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Hard security guard rejected {parameterLabel} ('{uri.Scheme}://'): HTTPS is mandatory for all Salesforce API traffic.");
        }

        string host = uri.Host;
        bool isAllowedNonProd = AllowedNonProductionSuffixes.Any(suffix =>
            host.Length > suffix.Length &&
            host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

        if (!isAllowedNonProd)
        {
            throw new InvalidOperationException(
                $"Hard production-Salesforce blocker rejected host '{host}' in {parameterLabel}. " +
                "Only '*.sandbox.my.salesforce.com', '*.develop.my.salesforce.com', and '*.scratch.my.salesforce.com' orgs are permitted.");
        }

        return uri;
    }

    public static bool IsDeveloperEditionHost(string? rawUrl) =>
        !string.IsNullOrWhiteSpace(rawUrl) &&
        Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri) &&
        uri.Host.EndsWith(".develop.my.salesforce.com", StringComparison.OrdinalIgnoreCase);
}
