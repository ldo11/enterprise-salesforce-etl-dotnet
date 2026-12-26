using System.Text.Json;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Csv;
using GuidewireSalesforceEtl.Core.Entities;
using GuidewireSalesforceEtl.Core.Mapping;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Core.Orchestration;

/// <summary>
/// Coordinates ordered parent-to-child ETL synchronization (Account -> Contact -> Opportunity),
/// isolates row-level Bulk API failures into the Dead-Letter Queue, records run telemetry,
/// and advances high-watermarks strictly after the full orchestration pipeline succeeds.
/// </summary>
public sealed class EtlSyncOrchestrator
{
    private readonly IGuidewireOdsReader _odsReader;
    private readonly IEtlStateStore _stateStore;
    private readonly ISalesforceBulkClient _bulkClient;
    private readonly SalesforceOptions _salesforceOptions;
    private readonly ILogger<EtlSyncOrchestrator> _logger;

    public EtlSyncOrchestrator(
        IGuidewireOdsReader odsReader,
        IEtlStateStore stateStore,
        ISalesforceBulkClient bulkClient,
        IOptions<SalesforceOptions> salesforceOptions,
        ILogger<EtlSyncOrchestrator> logger)
    {
        _odsReader = odsReader ?? throw new ArgumentNullException(nameof(odsReader));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _bulkClient = bulkClient ?? throw new ArgumentNullException(nameof(bulkClient));
        _salesforceOptions = salesforceOptions?.Value ?? throw new ArgumentNullException(nameof(salesforceOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<EtlRunSummary> ExecuteSyncAsync(CancellationToken cancellationToken = default)
    {
        Guid jobRunId = Guid.NewGuid();
        DateTime runStartedUtc = DateTime.UtcNow;
        var entityResults = new List<EntitySyncMetrics>(3);
        var pendingWatermarks = new List<(string EntityName, DateTime NewWatermarkUtc)>(3);

        _logger.LogInformation(
            "Starting Guidewire->Salesforce ETL JobRunId={JobRunId} (Mode={ExecutionMode}, MaxChunkBytes={MaxChunkBytes}).",
            jobRunId,
            _salesforceOptions.UseMock ? "Mock" : "Live",
            _salesforceOptions.MaxChunkBytes);

        try
        {
            EntitySyncMetrics accountMetrics = await SyncEntityAsync<GwProducerCode, SalesforceAccountRecord>(
                jobRunId,
                SalesforceEntityNames.Account,
                SalesforceAccountRecord.Headers,
                _odsReader.ReadProducerCodesDeltaAsync,
                row => (GuidewireToSalesforceMapper.MapAccount(row), row.LastModifiedUtc),
                pendingWatermarks,
                cancellationToken).ConfigureAwait(false);
            entityResults.Add(accountMetrics);

            EntitySyncMetrics contactMetrics = await SyncEntityAsync<GwProducerContact, SalesforceContactRecord>(
                jobRunId,
                SalesforceEntityNames.Contact,
                SalesforceContactRecord.Headers,
                _odsReader.ReadProducerContactsDeltaAsync,
                row => (GuidewireToSalesforceMapper.MapContact(row), row.LastModifiedUtc),
                pendingWatermarks,
                cancellationToken).ConfigureAwait(false);
            entityResults.Add(contactMetrics);

            EntitySyncMetrics opportunityMetrics = await SyncEntityAsync<GwJobSubmission, SalesforceOpportunityRecord>(
                jobRunId,
                SalesforceEntityNames.Opportunity,
                SalesforceOpportunityRecord.Headers,
                _odsReader.ReadJobSubmissionsDeltaAsync,
                row => (GuidewireToSalesforceMapper.MapOpportunity(row), row.LastModifiedUtc),
                pendingWatermarks,
                cancellationToken).ConfigureAwait(false);
            entityResults.Add(opportunityMetrics);

            // Advance high-watermarks ONLY after the complete parent->child pipeline succeeds.
            foreach ((string entityName, DateTime newWatermarkUtc) in pendingWatermarks)
            {
                await _stateStore.AdvanceWatermarkAsync(entityName, newWatermarkUtc, jobRunId, cancellationToken)
                    .ConfigureAwait(false);

                _logger.LogInformation(
                    "Advanced watermark for Entity={EntityName} to {HighWatermarkUtc:O} (JobRunId={JobRunId}).",
                    entityName,
                    newWatermarkUtc,
                    jobRunId);
            }

            await _stateStore.BulkInsertJobRunHistoryAsync(entityResults, cancellationToken)
                .ConfigureAwait(false);

            DateTime runCompletedUtc = DateTime.UtcNow;
            _logger.LogInformation(
                "Completed ETL JobRunId={JobRunId} successfully in {DurationMs:F0} ms.",
                jobRunId,
                (runCompletedUtc - runStartedUtc).TotalMilliseconds);

            return new EtlRunSummary(
                JobRunId: jobRunId,
                StartedAtUtc: runStartedUtc,
                CompletedAtUtc: runCompletedUtc,
                EntityMetrics: entityResults,
                Succeeded: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(
                ex,
                "ETL JobRunId={JobRunId} aborted due to fatal orchestration error. Watermarks were NOT advanced.",
                jobRunId);

            if (entityResults.Count > 0)
            {
                await _stateStore.BulkInsertJobRunHistoryAsync(entityResults, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            throw;
        }
    }

    private async Task<EntitySyncMetrics> SyncEntityAsync<TSource, TRecord>(
        Guid jobRunId,
        string entityName,
        IReadOnlyList<string> headers,
        Func<DateTime, CancellationToken, IAsyncEnumerable<TSource>> readerFactory,
        Func<TSource, (TRecord Record, DateTime LastModifiedUtc)> mapper,
        List<(string EntityName, DateTime NewWatermarkUtc)> pendingWatermarks,
        CancellationToken cancellationToken)
        where TRecord : ISalesforceCsvRecord
    {
        DateTime entityStartUtc = DateTime.UtcNow;
        DateTime lastWatermarkUtc = await _stateStore.GetHighWatermarkAsync(entityName, cancellationToken)
            .ConfigureAwait(false);

        _logger.LogInformation(
            "Extracting Entity={EntityName} with LastModifiedUtc > {LastWatermarkUtc:O} (JobRunId={JobRunId}).",
            entityName,
            lastWatermarkUtc,
            jobRunId);

        int extractedCount = 0;
        int insertedCount = 0;
        int updatedCount = 0;
        int failedCount = 0;
        int unprocessedCount = 0;
        int chunkCount = 0;
        DateTime maxWatermarkSeen = lastWatermarkUtc;

        try
        {
            IAsyncEnumerable<TSource> deltaStream = readerFactory(lastWatermarkUtc, cancellationToken);

            await foreach (CsvPayloadChunk chunk in CsvChunkingProcessor.CreateChunksAsync(
                deltaStream,
                headers,
                mapper,
                _salesforceOptions.MaxChunkBytes,
                cancellationToken).ConfigureAwait(false))
            {
                using (chunk)
                {
                    chunkCount++;
                    extractedCount += chunk.RowCount;

                    if (chunk.MaxLastModifiedUtc > maxWatermarkSeen)
                    {
                        maxWatermarkSeen = chunk.MaxLastModifiedUtc;
                    }

                    BulkUpsertBatchResult batchResult = await _bulkClient.UpsertCsvStreamAsync(
                        entityName,
                        SalesforceEntityNames.ExternalIdField,
                        chunk.CsvStream,
                        cancellationToken).ConfigureAwait(false);

                    insertedCount += batchResult.InsertedCount;
                    UpdatedOrZero(ref updatedCount, batchResult.UpdatedCount);
                    unprocessedCount += batchResult.UnprocessedCount;
                    failedCount += batchResult.FailedRecords.Count;

                    if (batchResult.FailedRecords.Count > 0)
                    {
                        DateTime capturedUtc = DateTime.UtcNow;
                        var dlqRecords = new List<DeadLetterRecord>(batchResult.FailedRecords.Count);

                        foreach (BulkFailedRecord failure in batchResult.FailedRecords)
                        {
                            string redactedPayload = !string.IsNullOrWhiteSpace(failure.LegacyId)
                                && chunk.RedactedDiagnosticsByLegacyId.TryGetValue(failure.LegacyId, out string? diagnosticJson)
                                ? diagnosticJson
                                : JsonSerializer.Serialize(new
                                {
                                    entity = entityName,
                                    legacyId = PiiRedactor.SanitizeErrorMessage(failure.LegacyId, 64),
                                    redacted = true
                                });

                            dlqRecords.Add(new DeadLetterRecord(
                                JobRunId: jobRunId,
                                EntityName: entityName,
                                SalesforceJobId: batchResult.SalesforceJobId,
                                LegacyId: string.IsNullOrWhiteSpace(failure.LegacyId)
                                    ? "<MISSING_LEGACY_ID>"
                                    : PiiRedactor.SanitizeErrorMessage(failure.LegacyId, 64),
                                ErrorCode: failure.ErrorCode,
                                ErrorMessage: PiiRedactor.SanitizeErrorMessage(failure.ErrorMessage, 1000),
                                RedactedPayloadJson: redactedPayload,
                                CapturedAtUtc: capturedUtc));
                        }

                        await _stateStore.BulkInsertDeadLettersAsync(dlqRecords, cancellationToken)
                            .ConfigureAwait(false);

                        _logger.LogWarning(
                            "Entity={EntityName} SalesforceJobId={SalesforceJobId} isolated {FailedCount} failed/unprocessed rows into Dead-Letter Queue (JobRunId={JobRunId}).",
                            entityName,
                            batchResult.SalesforceJobId,
                            dlqRecords.Count,
                            jobRunId);
                    }
                }
            }

            DateTime? nextWatermark = extractedCount > 0 && maxWatermarkSeen > lastWatermarkUtc
                ? maxWatermarkSeen
                : null;

            if (nextWatermark.HasValue)
            {
                pendingWatermarks.Add((entityName, nextWatermark.Value));
            }

            string status = failedCount > 0 ? "CompletedWithPartialFailures" : "Succeeded";
            DateTime entityCompletedUtc = DateTime.UtcNow;

            _logger.LogInformation(
                "Entity={EntityName} finished: Extracted={Extracted}, Inserted={Inserted}, Updated={Updated}, FailedToDlq={Failed}, Chunks={Chunks}, Status={Status}.",
                entityName,
                extractedCount,
                insertedCount,
                updatedCount,
                failedCount,
                chunkCount,
                status);

            return new EntitySyncMetrics(
                JobRunId: jobRunId,
                EntityName: entityName,
                StartedAtUtc: entityStartUtc,
                CompletedAtUtc: entityCompletedUtc,
                ExtractedCount: extractedCount,
                InsertedCount: insertedCount,
                UpdatedCount: updatedCount,
                FailedCount: failedCount,
                UnprocessedCount: unprocessedCount,
                ChunkCount: chunkCount,
                Status: status,
                ErrorSummary: failedCount > 0 ? $"{failedCount} record(s) isolated in etl_dead_letter_queue." : null,
                AdvancedWatermarkUtc: nextWatermark);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DateTime failedAtUtc = DateTime.UtcNow;
            var failedMetrics = new EntitySyncMetrics(
                JobRunId: jobRunId,
                EntityName: entityName,
                StartedAtUtc: entityStartUtc,
                CompletedAtUtc: failedAtUtc,
                ExtractedCount: extractedCount,
                InsertedCount: insertedCount,
                UpdatedCount: updatedCount,
                FailedCount: failedCount,
                UnprocessedCount: unprocessedCount,
                ChunkCount: chunkCount,
                Status: "Failed",
                ErrorSummary: PiiRedactor.SanitizeErrorMessage(ex.Message, 512),
                AdvancedWatermarkUtc: null);

            await _stateStore.BulkInsertJobRunHistoryAsync([failedMetrics], CancellationToken.None)
                .ConfigureAwait(false);

            throw;
        }
    }

    private static void UpdatedOrZero(ref int target, int delta)
    {
        if (delta > 0)
        {
            target += delta;
        }
    }
}
