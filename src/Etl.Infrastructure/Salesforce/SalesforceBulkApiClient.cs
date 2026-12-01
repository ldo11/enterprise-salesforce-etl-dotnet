using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Csv;
using GuidewireSalesforceEtl.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Infrastructure.Salesforce;

/// <summary>
/// Production Salesforce Bulk API 2.0 Ingest client implementing the full 5-step upsert lifecycle:
///   1. POST /jobs/ingest (Open upsert job with lineEnding = LF)
///   2. PUT  /jobs/ingest/{id}/batches (Stream UTF-8 CSV payload)
///   3. PATCH /jobs/ingest/{id} (State -> UploadComplete)
///   4. GET  /jobs/ingest/{id} (Async status polling until JobComplete)
///   5. GET  successfulResults, failedResults, and unprocessedRecords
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
        string jobId = await CreateUpsertJobAsync(baseIngestUrl, auth.AccessToken, objectName, externalIdFieldName, cancellationToken)
            .ConfigureAwait(false);

        string jobUrl = $"{baseIngestUrl}/{jobId}";

        // Step 2: Upload UTF-8 LF CSV stream
        await UploadCsvBatchAsync($"{jobUrl}/batches", auth.AccessToken, csvStream, cancellationToken)
            .ConfigureAwait(false);

        // Step 3: Transition job state to UploadComplete
        await CloseJobAsync(jobUrl, auth.AccessToken, cancellationToken).ConfigureAwait(false);

        // Step 4: Poll asynchronously until terminal state
        await PollUntilCompleteAsync(jobUrl, auth.AccessToken, jobId, objectName, cancellationToken)
            .ConfigureAwait(false);

        // Step 5: Parse successfulResults, failedResults, and unprocessedRecords
        (int inserted, int updated) = await ParseSuccessfulResultsAsync($"{jobUrl}/successfulResults", auth.AccessToken, cancellationToken)
            .ConfigureAwait(false);

        List<BulkFailedRecord> failedRecords = await ParseFailedResultsAsync(
            $"{jobUrl}/failedResults",
            auth.AccessToken,
            externalIdFieldName,
            cancellationToken).ConfigureAwait(false);

        List<BulkFailedRecord> unprocessed = await ParseUnprocessedRecordsAsync(
            $"{jobUrl}/unprocessedRecords",
            auth.AccessToken,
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
            UnprocessedCount: unprocessed.Count);
    }

    private async Task<string> CreateUpsertJobAsync(
        string baseIngestUrl,
        string accessToken,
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

        using var request = CreateAuthorizedRequest(HttpMethod.Post, baseIngestUrl, accessToken);
        request.Content = JsonContent.Create(createPayload);

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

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
            job.Id,
            objectName);

        return job.Id;
    }

    private async Task UploadCsvBatchAsync(
        string batchesUrl,
        string accessToken,
        Stream csvStream,
        CancellationToken cancellationToken)
    {
        using var request = CreateAuthorizedRequest(HttpMethod.Put, batchesUrl, accessToken);
        request.Content = new RewindableStreamContent(csvStream, "text/csv; charset=UTF-8");

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, "Upload CSV batch", cancellationToken).ConfigureAwait(false);
    }

    private async Task CloseJobAsync(
        string jobUrl,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = CreateAuthorizedRequest(HttpMethod.Patch, jobUrl, accessToken);
        request.Content = JsonContent.Create(new UpdateJobStateRequest("UploadComplete"));

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, "Mark Bulk API 2.0 job UploadComplete", cancellationToken).ConfigureAwait(false);
    }

    private async Task PollUntilCompleteAsync(
        string jobUrl,
        string accessToken,
        string jobId,
        string objectName,
        CancellationToken cancellationToken)
    {
        int maxAttempts = Math.Max(1, _options.MaxPollAttempts);
        TimeSpan delay = TimeSpan.FromMilliseconds(Math.Max(1, _options.PollIntervalMilliseconds));

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var request = CreateAuthorizedRequest(HttpMethod.Get, jobUrl, accessToken);
            using HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            await EnsureSuccessAsync(response, $"Poll Bulk API 2.0 job {jobId}", cancellationToken).ConfigureAwait(false);

            IngestJobStatusResponse? status = await response.Content
                .ReadFromJsonAsync<IngestJobStatusResponse>(cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            string state = status?.State ?? string.Empty;
            if (state.Equals("JobComplete", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (state.Equals("Failed", StringComparison.OrdinalIgnoreCase) ||
                state.Equals("Aborted", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Salesforce Bulk API 2.0 JobId={jobId} ({objectName}) terminated with state '{state}': {status?.ErrorMessage}");
            }

            if (attempt < maxAttempts)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new TimeoutException(
            $"Salesforce Bulk API 2.0 JobId={jobId} ({objectName}) did not complete within {maxAttempts} polling attempts.");
    }

    private async Task<(int InsertedCount, int UpdatedCount)> ParseSuccessfulResultsAsync(
        string url,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/csv"));

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, "Fetch successfulResults", cancellationToken).ConfigureAwait(false);

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        (IReadOnlyList<string> headers, List<string[]> rows) = Rfc4180CsvReader.ParseAll(stream);

        int createdIdx = FindColumnIndex(headers, "sf__Created");
        int inserted = 0;
        int updated = 0;

        foreach (string[] row in rows)
        {
            bool isCreated = createdIdx >= 0
                && createdIdx < row.Length
                && row[createdIdx].Equals("true", StringComparison.OrdinalIgnoreCase);

            if (isCreated)
            {
                inserted++;
            }
            else
            {
                updated++;
            }
        }

        return (inserted, updated);
    }

    private async Task<List<BulkFailedRecord>> ParseFailedResultsAsync(
        string url,
        string accessToken,
        string externalIdFieldName,
        CancellationToken cancellationToken)
    {
        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/csv"));

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, "Fetch failedResults", cancellationToken).ConfigureAwait(false);

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        (IReadOnlyList<string> headers, List<string[]> rows) = Rfc4180CsvReader.ParseAll(stream);

        int errorIdx = FindColumnIndex(headers, "sf__Error");
        int legacyIdx = FindColumnIndex(headers, externalIdFieldName);

        var failures = new List<BulkFailedRecord>(rows.Count);
        foreach (string[] row in rows)
        {
            string legacyId = legacyIdx >= 0 && legacyIdx < row.Length ? row[legacyIdx] : string.Empty;
            string rawError = errorIdx >= 0 && errorIdx < row.Length ? row[errorIdx] : "UNKNOWN_SALESFORCE_ERROR";
            (string errorCode, string errorMessage) = SplitSalesforceError(rawError);

            failures.Add(new BulkFailedRecord(legacyId, errorCode, errorMessage, IsUnprocessed: false));
        }

        return failures;
    }

    private async Task<List<BulkFailedRecord>> ParseUnprocessedRecordsAsync(
        string url,
        string accessToken,
        string externalIdFieldName,
        CancellationToken cancellationToken)
    {
        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/csv"));

        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        await EnsureSuccessAsync(response, "Fetch unprocessedRecords", cancellationToken).ConfigureAwait(false);

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        (IReadOnlyList<string> headers, List<string[]> rows) = Rfc4180CsvReader.ParseAll(stream);

        int legacyIdx = FindColumnIndex(headers, externalIdFieldName);
        var unprocessed = new List<BulkFailedRecord>(rows.Count);

        foreach (string[] row in rows)
        {
            string legacyId = legacyIdx >= 0 && legacyIdx < row.Length ? row[legacyIdx] : string.Empty;
            unprocessed.Add(new BulkFailedRecord(
                LegacyId: legacyId,
                ErrorCode: "UNPROCESSED_RECORD",
                ErrorMessage: "Record was returned in Bulk API 2.0 unprocessedRecords.",
                IsUnprocessed: true));
        }

        return unprocessed;
    }

    private static HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string url, string accessToken)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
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

        string detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (detail.Length > 500)
        {
            detail = detail[..500];
        }

        throw new HttpRequestException(
            $"{operationDescription} failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {detail}",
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
