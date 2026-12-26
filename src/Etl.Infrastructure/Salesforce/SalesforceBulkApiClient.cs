using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Csv;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Infrastructure.Salesforce;

/// <summary>
/// Salesforce Bulk API 2.0 Ingest client implementing the full 5-step upsert lifecycle with:
///   - Reactive HTTP 401 token invalidation &amp; single-retry refresh (R-05)
///   - <c>Sforce-Limit-Info</c> daily API quota logging (R-05)
///   - Streaming <c>O(1)</c>-payload <c>successfulResults</c> parsing + manifest capture (R-14)
///   - Sanitized HTTP/CSV error messages via <see cref="PiiRedactor"/> (R-02)
/// </summary>
public sealed class SalesforceBulkApiClient : ISalesforceBulkClient
{
    private readonly HttpClient _httpClient;
    private readonly ISalesforceAuthClient _authClient;
    private readonly SalesforceOptions _options;
    private readonly ILogger<SalesforceBulkApiClient> _logger;

    public SalesforceBulkApiClient(
        HttpClient httpClient,
        ISalesforceAuthClient authClient,
        IOptions<SalesforceOptions> options,
        ILogger<SalesforceBulkApiClient> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _authClient = authClient ?? throw new ArgumentNullException(nameof(authClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<BulkUpsertBatchResult> UpsertCsvStreamAsync(
        string objectName,
        string externalIdFieldName,
        Stream csvStream,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(externalIdFieldName);
        ArgumentNullException.ThrowIfNull(csvStream);

        SalesforceAccessToken auth = await _authClient.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        string baseIngestUrl = $"{auth.InstanceUrl}/services/data/{_options.ApiVersion}/jobs/ingest";

        // Step 1: Create Bulk API 2.0 Upsert Job
        (string jobId, auth) = await CreateUpsertJobAsync(baseIngestUrl, auth, objectName, externalIdFieldName, cancellationToken)
            .ConfigureAwait(false);

        string jobUrl = $"{auth.InstanceUrl}/services/data/{_options.ApiVersion}/jobs/ingest/{jobId}";

        // Step 2: Upload UTF-8 LF CSV stream
        auth = await UploadCsvBatchAsync($"{jobUrl}/batches", auth, csvStream, cancellationToken)
            .ConfigureAwait(false);

        // Step 3: Transition job state to UploadComplete
        auth = await CloseJobAsync(jobUrl, auth, cancellationToken).ConfigureAwait(false);

        // Step 4: Poll asynchronously until terminal state
        auth = await PollUntilCompleteAsync(jobUrl, auth, jobId, objectName, cancellationToken)
            .ConfigureAwait(false);

        // Step 5: Stream successfulResults, failedResults, and unprocessedRecords
        (int inserted, int updated, List<BulkSuccessfulRecord> successfulRecords, auth) =
            await ParseSuccessfulResultsAsync($"{jobUrl}/successfulResults", auth, externalIdFieldName, cancellationToken)
                .ConfigureAwait(false);

        (List<BulkFailedRecord> failedRecords, auth) = await ParseFailedResultsAsync(
            $"{jobUrl}/failedResults",
            auth,
            externalIdFieldName,
            cancellationToken).ConfigureAwait(false);

        List<BulkFailedRecord> unprocessed = await ParseUnprocessedRecordsAsync(
            $"{jobUrl}/unprocessedRecords",
            auth,
            externalIdFieldName,
            cancellationToken).ConfigureAwait(false);

        if (unprocessed.Count > 0)
        {
            failedRecords.AddRange(unprocessed);
        }

        return new BulkUpsertBatchResult(
            SalesforceJobId: jobId,
            InsertedCount: inserted,
            UpdatedCount: updated,
            FailedRecords: failedRecords,
            UnprocessedCount: unprocessed.Count,
            SuccessfulRecords: successfulRecords);
    }

    private async Task<(string JobId, SalesforceAccessToken Auth)> CreateUpsertJobAsync(
        string baseIngestUrl,
        SalesforceAccessToken auth,
        string objectName,
        string externalIdFieldName,
        CancellationToken cancellationToken)
    {
        var createPayload = new CreateIngestJobRequest(
            Object: objectName,
            ExternalIdFieldName: externalIdFieldName,
            ContentType: "CSV",
            Operation: "upsert",
            LineEnding: "LF");

        (HttpResponseMessage response, SalesforceAccessToken activeAuth) = await SendWithReactive401RefreshAsync(
            auth,
            token =>
            {
                HttpRequestMessage req = CreateAuthorizedRequest(HttpMethod.Post, baseIngestUrl, token.AccessToken);
                req.Content = JsonContent.Create(createPayload);
                return req;
            },
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            await EnsureSuccessAsync(response, "Create Bulk API 2.0 job", cancellationToken).ConfigureAwait(false);

            IngestJobStatusResponse? job = await response.Content
                .ReadFromJsonAsync<IngestJobStatusResponse>(cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (job is null || string.IsNullOrWhiteSpace(job.Id))
            {
                throw new InvalidOperationException("Salesforce Bulk API 2.0 Create Job response did not include a job Id.");
            }

            _logger.LogInformation(
                "Opened Salesforce Bulk API 2.0 Upsert JobId={SalesforceJobId} for Object={ObjectName}.",
                StrictIdentifierValidator.SanitizeSingleLine(job.Id, 48),
                StrictIdentifierValidator.SanitizeSingleLine(objectName, 64));

            return (job.Id, activeAuth);
        }
    }

    private async Task<SalesforceAccessToken> UploadCsvBatchAsync(
        string batchesUrl,
        SalesforceAccessToken auth,
        Stream csvStream,
        CancellationToken cancellationToken)
    {
        long initialPos = csvStream.CanSeek ? csvStream.Position : 0;

        (HttpResponseMessage response, SalesforceAccessToken activeAuth) = await SendWithReactive401RefreshAsync(
            auth,
            token =>
            {
                if (csvStream.CanSeek)
                {
                    csvStream.Position = initialPos;
                }

                HttpRequestMessage req = CreateAuthorizedRequest(HttpMethod.Put, batchesUrl, token.AccessToken);
                req.Content = new RewindableStreamContent(csvStream, "text/csv; charset=UTF-8");
                return req;
            },
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            await EnsureSuccessAsync(response, "Upload CSV batch", cancellationToken).ConfigureAwait(false);
            return activeAuth;
        }
    }

    private async Task<SalesforceAccessToken> CloseJobAsync(
        string jobUrl,
        SalesforceAccessToken auth,
        CancellationToken cancellationToken)
    {
        (HttpResponseMessage response, SalesforceAccessToken activeAuth) = await SendWithReactive401RefreshAsync(
            auth,
            token =>
            {
                HttpRequestMessage req = CreateAuthorizedRequest(HttpMethod.Patch, jobUrl, token.AccessToken);
                req.Content = JsonContent.Create(new UpdateJobStateRequest("UploadComplete"));
                return req;
            },
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            await EnsureSuccessAsync(response, "Mark Bulk API 2.0 job UploadComplete", cancellationToken).ConfigureAwait(false);
            return activeAuth;
        }
    }

    private async Task<SalesforceAccessToken> PollUntilCompleteAsync(
        string jobUrl,
        SalesforceAccessToken auth,
        string jobId,
        string objectName,
        CancellationToken cancellationToken)
    {
        int maxAttempts = Math.Max(1, _options.MaxPollAttempts);
        TimeSpan delay = TimeSpan.FromMilliseconds(Math.Max(1, _options.PollIntervalMilliseconds));
        SalesforceAccessToken activeAuth = auth;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            (HttpResponseMessage response, SalesforceAccessToken refreshedAuth) = await SendWithReactive401RefreshAsync(
                activeAuth,
                token => CreateAuthorizedRequest(HttpMethod.Get, jobUrl, token.AccessToken),
                cancellationToken).ConfigureAwait(false);

            activeAuth = refreshedAuth;

            using (response)
            {
                await EnsureSuccessAsync(response, $"Poll Bulk API 2.0 job {jobId}", cancellationToken).ConfigureAwait(false);

                IngestJobStatusResponse? status = await response.Content
                    .ReadFromJsonAsync<IngestJobStatusResponse>(cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                string state = status?.State ?? string.Empty;
                if (state.Equals("JobComplete", StringComparison.OrdinalIgnoreCase))
                {
                    return activeAuth;
                }

                if (state.Equals("Failed", StringComparison.OrdinalIgnoreCase) ||
                    state.Equals("Aborted", StringComparison.OrdinalIgnoreCase))
                {
                    string safeErr = PiiRedactor.SanitizeErrorMessage(status?.ErrorMessage, 256);
                    throw new InvalidOperationException(
                        $"Salesforce Bulk API 2.0 JobId={jobId} ({objectName}) terminated with state '{state}': {safeErr}");
                }
            }

            if (attempt < maxAttempts)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new TimeoutException(
            $"Salesforce Bulk API 2.0 JobId={jobId} ({objectName}) did not complete within {maxAttempts} polling attempts.");
    }

    private async Task<(int InsertedCount, int UpdatedCount, List<BulkSuccessfulRecord> Records, SalesforceAccessToken Auth)> ParseSuccessfulResultsAsync(
        string url,
        SalesforceAccessToken auth,
        string externalIdFieldName,
        CancellationToken cancellationToken)
    {
        (HttpResponseMessage response, SalesforceAccessToken activeAuth) = await SendWithReactive401RefreshAsync(
            auth,
            token => CreateCsvGetRequest(url, token.AccessToken),
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            await EnsureSuccessAsync(response, "Fetch successfulResults", cancellationToken).ConfigureAwait(false);

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Rfc4180CsvStreamWriter.Utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 16 * 1024, leaveOpen: true);

            IReadOnlyList<string>? headers = null;
            int sfIdIdx = -1;
            int createdIdx = -1;
            int legacyIdx = -1;
            int inserted = 0;
            int updated = 0;
            var manifest = new List<BulkSuccessfulRecord>();

            foreach (string[] row in Rfc4180CsvReader.ReadRecords(reader))
            {
                if (headers is null)
                {
                    headers = row;
                    sfIdIdx = FindColumnIndex(headers, "sf__Id");
                    createdIdx = FindColumnIndex(headers, "sf__Created");
                    legacyIdx = FindColumnIndex(headers, externalIdFieldName);
                    continue;
                }

                bool isCreated = createdIdx >= 0 &&
                    createdIdx < row.Length &&
                    row[createdIdx].Equals("true", StringComparison.OrdinalIgnoreCase);

                if (isCreated)
                {
                    inserted++;
                }
                else
                {
                    updated++;
                }

                string sfId = sfIdIdx >= 0 && sfIdIdx < row.Length ? row[sfIdIdx] : string.Empty;
                string legacyId = legacyIdx >= 0 && legacyIdx < row.Length ? row[legacyIdx] : string.Empty;
                if (!string.IsNullOrEmpty(sfId) || !string.IsNullOrEmpty(legacyId))
                {
                    manifest.Add(new BulkSuccessfulRecord(legacyId, sfId, isCreated));
                }
            }

            return (inserted, updated, manifest, activeAuth);
        }
    }

    private async Task<(List<BulkFailedRecord> Failures, SalesforceAccessToken Auth)> ParseFailedResultsAsync(
        string url,
        SalesforceAccessToken auth,
        string externalIdFieldName,
        CancellationToken cancellationToken)
    {
        (HttpResponseMessage response, SalesforceAccessToken activeAuth) = await SendWithReactive401RefreshAsync(
            auth,
            token => CreateCsvGetRequest(url, token.AccessToken),
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            await EnsureSuccessAsync(response, "Fetch failedResults", cancellationToken).ConfigureAwait(false);

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Rfc4180CsvStreamWriter.Utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 16 * 1024, leaveOpen: true);

            IReadOnlyList<string>? headers = null;
            int errorIdx = -1;
            int legacyIdx = -1;
            var failures = new List<BulkFailedRecord>();

            foreach (string[] row in Rfc4180CsvReader.ReadRecords(reader))
            {
                if (headers is null)
                {
                    headers = row;
                    errorIdx = FindColumnIndex(headers, "sf__Error");
                    legacyIdx = FindColumnIndex(headers, externalIdFieldName);
                    continue;
                }

                string legacyId = legacyIdx >= 0 && legacyIdx < row.Length ? row[legacyIdx] : string.Empty;
                string rawError = errorIdx >= 0 && errorIdx < row.Length ? row[errorIdx] : "UNKNOWN_SALESFORCE_ERROR";
                (string errorCode, string errorMessage) = SplitSalesforceError(rawError);

                failures.Add(new BulkFailedRecord(
                    legacyId,
                    errorCode,
                    PiiRedactor.SanitizeErrorMessage(errorMessage, 512),
                    IsUnprocessed: false));
            }

            return (failures, activeAuth);
        }
    }

    private async Task<List<BulkFailedRecord>> ParseUnprocessedRecordsAsync(
        string url,
        SalesforceAccessToken auth,
        string externalIdFieldName,
        CancellationToken cancellationToken)
    {
        (HttpResponseMessage response, _) = await SendWithReactive401RefreshAsync(
            auth,
            token => CreateCsvGetRequest(url, token.AccessToken),
            cancellationToken).ConfigureAwait(false);

        using (response)
        {
            await EnsureSuccessAsync(response, "Fetch unprocessedRecords", cancellationToken).ConfigureAwait(false);

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Rfc4180CsvStreamWriter.Utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 16 * 1024, leaveOpen: true);

            IReadOnlyList<string>? headers = null;
            int legacyIdx = -1;
            var unprocessed = new List<BulkFailedRecord>();

            foreach (string[] row in Rfc4180CsvReader.ReadRecords(reader))
            {
                if (headers is null)
                {
                    headers = row;
                    legacyIdx = FindColumnIndex(headers, externalIdFieldName);
                    continue;
                }

                string legacyId = legacyIdx >= 0 && legacyIdx < row.Length ? row[legacyIdx] : string.Empty;
                unprocessed.Add(new BulkFailedRecord(
                    LegacyId: legacyId,
                    ErrorCode: "UNPROCESSED_RECORD",
                    ErrorMessage: "Record was returned in Bulk API 2.0 unprocessedRecords.",
                    IsUnprocessed: true));
            }

            return unprocessed;
        }
    }

    private async Task<(HttpResponseMessage Response, SalesforceAccessToken ActiveAuth)> SendWithReactive401RefreshAsync(
        SalesforceAccessToken currentAuth,
        Func<SalesforceAccessToken, HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage firstRequest = requestFactory(currentAuth);
        HttpResponseMessage firstResponse = await _httpClient
            .SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        LogLimitHeaderIfPresent(firstResponse);

        if (firstResponse.StatusCode != HttpStatusCode.Unauthorized)
        {
            return (firstResponse, currentAuth);
        }

        firstResponse.Dispose();
        _logger.LogWarning("Received HTTP 401 Unauthorized from Salesforce; invalidating cached OAuth token and retrying once.");
        _authClient.InvalidateCachedToken();

        SalesforceAccessToken refreshedAuth = await _authClient.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        using HttpRequestMessage retryRequest = requestFactory(refreshedAuth);
        HttpResponseMessage retryResponse = await _httpClient
            .SendAsync(retryRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        LogLimitHeaderIfPresent(retryResponse);
        return (retryResponse, refreshedAuth);
    }

    private void LogLimitHeaderIfPresent(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Sforce-Limit-Info", out IEnumerable<string>? values))
        {
            string joined = StrictIdentifierValidator.SanitizeSingleLine(string.Join("; ", values), 160);
            if (!string.IsNullOrEmpty(joined))
            {
                _logger.LogInformation("Salesforce API quota telemetry: Sforce-Limit-Info={LimitInfo}", joined);
            }
        }
    }

    private static HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string url, string accessToken)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private static HttpRequestMessage CreateCsvGetRequest(string url, string accessToken)
    {
        HttpRequestMessage request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/csv"));
        return request;
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        string operationDescription,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string rawDetail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        string safeDetail = PiiRedactor.SanitizeErrorMessage(rawDetail, 500);

        throw new HttpRequestException(
            $"{operationDescription} failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {safeDetail}",
            inner: null,
            statusCode: response.StatusCode);
    }

    private static int FindColumnIndex(IReadOnlyList<string> headers, string columnName)
    {
        for (int i = 0; i < headers.Count; i++)
        {
            if (headers[i].Equals(columnName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static (string ErrorCode, string ErrorMessage) SplitSalesforceError(string rawError)
    {
        if (string.IsNullOrWhiteSpace(rawError))
        {
            return ("UNKNOWN_ERROR", "Unspecified Salesforce Bulk API error.");
        }

        int colonIdx = rawError.IndexOf(':');
        if (colonIdx <= 0)
        {
            return ("SALESFORCE_BULK_ERROR", rawError.Trim());
        }

        return (rawError[..colonIdx].Trim(), rawError[(colonIdx + 1)..].Trim());
    }

    /// <summary>
    /// Rewinds seekable streams prior to serialization so Polly HTTP retries on PUT /batches
    /// re-transmit the complete CSV payload from byte offset 0.
    /// </summary>
    private sealed class RewindableStreamContent : HttpContent
    {
        private readonly Stream _stream;
        private readonly long _initialPosition;

        public RewindableStreamContent(Stream stream, string mediaType)
        {
            _stream = stream;
            _initialPosition = stream.CanSeek ? stream.Position : 0;
            Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            if (_stream.CanSeek)
            {
                _stream.Position = _initialPosition;
            }

            await _stream.CopyToAsync(stream).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            if (_stream.CanSeek)
            {
                length = _stream.Length - _initialPosition;
                return true;
            }

            length = 0;
            return false;
        }
    }

    private sealed record CreateIngestJobRequest(
        [property: JsonPropertyName("object")] string Object,
        [property: JsonPropertyName("externalIdFieldName")] string ExternalIdFieldName,
        [property: JsonPropertyName("contentType")] string ContentType,
        [property: JsonPropertyName("operation")] string Operation,
        [property: JsonPropertyName("lineEnding")] string LineEnding);

    private sealed record UpdateJobStateRequest(
        [property: JsonPropertyName("state")] string State);

    private sealed class IngestJobStatusResponse
    {
        [JsonPropertyName("id")]
        public string? Id { get; init; }

        [JsonPropertyName("state")]
        public string? State { get; init; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; init; }
    }
}
