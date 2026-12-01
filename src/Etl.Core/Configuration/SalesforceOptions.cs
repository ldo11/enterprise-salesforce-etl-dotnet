namespace GuidewireSalesforceEtl.Core.Configuration;

public sealed class SalesforceOptions
{
    public const string SectionName = "Salesforce";

    public string DomainUrl { get; set; } = "https://orgfarm-723f4284e3-dev-ed.develop.my.salesforce.com";

    public string ApiVersion { get; set; } = "v60.0";

    public string ClientId { get; set; } = string.Empty;

    public string ClientSecret { get; set; } = string.Empty;

    public bool UseMock { get; set; } = true;

    /// <summary>
    /// Maximum CSV payload size per Bulk API 2.0 ingest job in bytes.
    /// Defaults to 100 MiB, safely under Salesforce's 150 MB Bulk API 2.0 limit.
    /// </summary>
    public int MaxChunkBytes { get; set; } = 100 * 1024 * 1024;

    public int PollIntervalMilliseconds { get; set; } = 1000;

    public int MaxPollAttempts { get; set; } = 300;

    public int HttpRetryCount { get; set; } = 3;

    public int HttpBaseDelayMilliseconds { get; set; } = 200;
}
