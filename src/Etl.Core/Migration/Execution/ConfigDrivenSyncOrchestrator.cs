using System.Runtime.CompilerServices;
using System.Text.Json;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Csv;
using GuidewireSalesforceEtl.Core.Migration.Mapping;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Core.Migration.Execution;

/// <summary>
/// Generic config-driven Salesforce Bulk API 2.0 orchestrator:
///   1. Enforces cryptographic SHA-256 human-approval gate (<see cref="MappingApprovalGate"/>).
///   2. Executes Kahn topologically sorted entities (including 2-pass self-references).
///   3. Reuses <see cref="CsvChunkingProcessor"/> (&lt;150 MB chunks, UTF-8 no-BOM, LF, #N/A).
///   4. Sanitizes all DLQ error messages and HTTP summaries via <see cref="PiiRedactor"/>.
///   5. Records zero-PII <c>sf__Id</c> manifests and advances watermarks atomically only on full pipeline success.
/// </summary>
public sealed class ConfigDrivenSyncOrchestrator
{
    public static readonly DateTime DefaultInitialWatermarkUtc = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly IGenericSourceReader _sourceReader;
    private readonly IEtlStateStore _stateStore;
    private readonly ISalesforceBulkClient _bulkClient;
    private readonly SalesforceOptions _salesforceOptions;
    private readonly ILogger<ConfigDrivenSyncOrchestrator> _logger;

    public ConfigDrivenSyncOrchestrator(
        IGenericSourceReader sourceReader,
        IEtlStateStore stateStore,
        ISalesforceBulkClient bulkClient,
        IOptions<SalesforceOptions> salesforceOptions,
        ILogger<ConfigDrivenSyncOrchestrator> logger)
    {
        _sourceReader = sourceReader ?? throw new ArgumentNullException(nameof(sourceReader));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _bulkClient = bulkClient ?? throw new ArgumentNullException(nameof(bulkClient));
        _salesforceOptions = salesforceOptions?.Value ?? throw new ArgumentNullException(nameof(salesforceOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<EtlRunSummary> ExecuteAsync(
        MigrationMappingSpec spec,
        int? rowLimit = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        MappingYamlSerializer.NormalizeNullCollections(spec);

        // Non-negotiable Condition #2: refuse execution unless human-approved with valid SHA-256
        MappingApprovalGate.VerifyApprovalOrThrow(spec);

        if (!string.Equals(spec.Target.Operation?.Trim(), "upsert", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Destructive or unsupported operation '{spec.Target.Operation}' blocked. Only 'upsert' is permitted.");
        }

        if (!_salesforceOptions.UseMock)
        {
            SalesforceHostGuard.ValidateLiveSalesforceUrl(
                _salesforceOptions.DomainUrl,
                _salesforceOptions.ConfirmSandbox);
        }

        if (_bulkClient is ISchemaConfigurableBulkClient schemaMock)
        {
            schemaMock.ConfigureFromMappingSpec(spec);
        }

        TimeZoneInfo sourceTz = ConfigDrivenRecordMapper.ResolveTimeZone(spec.Source.Timezone);
        IReadOnlyList<LoadExecutionStep> executionPlan = DependencyGraphSorter.BuildExecutionPlan(spec);
        var entityById = spec.Entities.ToDictionary(e => e.Id.Trim(), e => e, StringComparer.OrdinalIgnoreCase);

        Guid jobRunId = Guid.NewGuid();
        DateTime runStartedUtc = DateTime.UtcNow;
        var entityResults = new List<EntitySyncMetrics>(executionPlan.Count);
        var pendingWatermarks = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var pass1FailedKeysByEntityId = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        _logger.LogInformation(
            "Starting config-driven migration '{MigrationId}' JobRunId={JobRunId} (Steps={StepCount}, Mode={Mode}).",
            StrictIdentifierValidator.SanitizeSingleLine(spec.MigrationId, 64),
            jobRunId,
            executionPlan.Count,
            _salesforceOptions.UseMock ? "Mock" : "LiveSandbox");

        try
        {
            foreach (LoadExecutionStep step in executionPlan)
            {
                EntityMappingSpec entity = entityById[step.EntityId];
                HashSet<string>? skipFailedFromPass1 = step.IsSelfReferenceFollowUpPass &&
                    pass1FailedKeysByEntityId.TryGetValue(entity.Id, out HashSet<string>? p1Failed)
                        ? p1Failed
                        : null;

                (EntitySyncMetrics stepMetrics, HashSet<string> failedKeysInStep) = await ExecuteStepAsync(
                    jobRunId,
                    spec,
                    entity,
                    step,
                    sourceTz,
                    rowLimit,
                    skipFailedFromPass1,
                    pendingWatermarks,
                    cancellationToken).ConfigureAwait(false);

                entityResults.Add(stepMetrics);

                if (!step.IsSelfReferenceFollowUpPass)
                {
                    pass1FailedKeysByEntityId[entity.Id] = failedKeysInStep;
                }
            }

            foreach ((string watermarkKey, DateTime nextWatermarkUtc) in pendingWatermarks)
            {
                await _stateStore.AdvanceWatermarkAsync(watermarkKey, nextWatermarkUtc, jobRunId, cancellationToken)
                    .ConfigureAwait(false);
            }

            await _stateStore.BulkInsertJobRunHistoryAsync(entityResults, cancellationToken)
                .ConfigureAwait(false);

            DateTime runCompletedUtc = DateTime.UtcNow;
            var summary = new EtlRunSummary(
                JobRunId: jobRunId,
                StartedAtUtc: runStartedUtc,
                CompletedAtUtc: runCompletedUtc,
                EntityMetrics: entityResults,
                Succeeded: true);

            if (_stateStore is IMigrationStateStore migrationStore)
            {
                await migrationStore.SaveRunSummaryAsync(
                    summary,
                    spec.MigrationId,
                    _salesforceOptions.UseMock,
                    cancellationToken).ConfigureAwait(false);
            }

            return summary;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(
                "Config-driven migration JobRunId={JobRunId} aborted due to fatal error ({ErrorType}). Watermarks were NOT advanced.",
                jobRunId,
                ex.GetType().Name);

            if (entityResults.Count > 0)
            {
                await _stateStore.BulkInsertJobRunHistoryAsync(entityResults, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            throw;
        }
    }

    private async Task<(EntitySyncMetrics Metrics, HashSet<string> FailedKeys)> ExecuteStepAsync(
        Guid jobRunId,
        MigrationMappingSpec spec,
        EntityMappingSpec entity,
        LoadExecutionStep step,
        TimeZoneInfo sourceTz,
        int? rowLimit,
        HashSet<string>? skipKeysFromFailedPass1,
        Dictionary<string, DateTime> pendingWatermarks,
        CancellationToken cancellationToken)
    {
        DateTime stepStartedUtc = DateTime.UtcNow;
        string watermarkEntityKey = entity.TargetObject.Trim();
        string metricsEntityName = step.IsSelfReferenceFollowUpPass
            ? $"{entity.TargetObject.Trim()}:Pass2"
            : entity.TargetObject.Trim();

        bool isIncremental = entity.LoadMode.Trim().Equals("incremental", StringComparison.OrdinalIgnoreCase);
        DateTime lastWatermarkUtc = isIncremental
            ? await _stateStore.GetHighWatermarkAsync(watermarkEntityKey, cancellationToken).ConfigureAwait(false)
            : DefaultInitialWatermarkUtc;

        DateTime? effectiveCutoffUtc = null;
        if (isIncremental)
        {
            effectiveCutoffUtc = lastWatermarkUtc <= DefaultInitialWatermarkUtc || entity.WatermarkOverlapSeconds <= 0
                ? lastWatermarkUtc
                : lastWatermarkUtc.AddSeconds(-entity.WatermarkOverlapSeconds);
        }

        int extractedCount = 0;
        int insertedCount = 0;
        int updatedCount = 0;
        int failedCount = 0;
        int unprocessedCount = 0;
        int chunkCount = 0;
        DateTime maxWatermarkSeen = lastWatermarkUtc;

        var preUploadDlq = new List<DeadLetterRecord>();
        var failedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenExternalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool failOnDuplicateKey = spec.Target.DuplicateExternalIdPolicy.Trim().Equals("fail", StringComparison.OrdinalIgnoreCase);
        string externalIdHeader = entity.EffectiveExternalIdField(spec.Target);

        try
        {
            IAsyncEnumerable<(DynamicSalesforceCsvRecord Record, DateTime WatermarkUtc)> mappedStream =
                StreamMappedRecordsAsync(
                    jobRunId,
                    spec,
                    entity,
                    step,
                    sourceTz,
                    effectiveCutoffUtc,
                    rowLimit,
                    skipKeysFromFailedPass1,
                    seenExternalIds,
                    failOnDuplicateKey,
                    preUploadDlq,
                    failedKeys,
                    () => extractedCount++,
                    cancellationToken);

            await foreach (CsvPayloadChunk chunk in CsvChunkingProcessor.CreateChunksAsync(
                mappedStream,
                step.ActiveTargetHeaders,
                item => (item.Record, item.WatermarkUtc),
                _salesforceOptions.MaxChunkBytes,
                cancellationToken).ConfigureAwait(false))
            {
                using (chunk)
                {
                    chunkCount++;
                    if (chunk.MaxLastModifiedUtc > maxWatermarkSeen)
                    {
                        maxWatermarkSeen = chunk.MaxLastModifiedUtc;
                    }

                    BulkUpsertBatchResult batchResult = await _bulkClient.UpsertCsvStreamAsync(
                        entity.TargetObject.Trim(),
                        externalIdHeader,
                        chunk.CsvStream,
                        cancellationToken).ConfigureAwait(false);

                    insertedCount += batchResult.InsertedCount;
                    if (batchResult.UpdatedCount > 0)
                    {
                        updatedCount += batchResult.UpdatedCount;
                    }

                    unprocessedCount += batchResult.UnprocessedCount;
                    failedCount += batchResult.FailedRecords.Count;

                    if (batchResult.SuccessfulRecords is { Count: > 0 } &&
                        _stateStore is IMigrationStateStore manifestStore)
                    {
                        await manifestStore.RecordSuccessfulManifestAsync(
                            jobRunId,
                            metricsEntityName,
                            batchResult.SalesforceJobId,
                            batchResult.SuccessfulRecords,
                            cancellationToken).ConfigureAwait(false);
                    }

                    if (batchResult.FailedRecords.Count > 0)
                    {
                        DateTime capturedUtc = DateTime.UtcNow;
                        var dlqBatch = new List<DeadLetterRecord>(batchResult.FailedRecords.Count);

                        foreach (BulkFailedRecord failure in batchResult.FailedRecords)
                        {
                            if (!string.IsNullOrWhiteSpace(failure.LegacyId))
                            {
                                failedKeys.Add(failure.LegacyId);
                            }

                            string safeLegacyId = string.IsNullOrWhiteSpace(failure.LegacyId)
                                ? "<MISSING_LEGACY_ID>"
                                : PiiRedactor.SanitizeErrorMessage(failure.LegacyId, 64);

                            string redactedPayload = !string.IsNullOrWhiteSpace(failure.LegacyId) &&
                                chunk.RedactedDiagnosticsByLegacyId.TryGetValue(failure.LegacyId, out string? diagJson)
                                    ? diagJson
                                    : JsonSerializer.Serialize(new
                                    {
                                        entity = metricsEntityName,
                                        legacyId = safeLegacyId,
                                        redacted = true
                                    });

                            dlqBatch.Add(new DeadLetterRecord(
                                JobRunId: jobRunId,
                                EntityName: metricsEntityName,
                                SalesforceJobId: batchResult.SalesforceJobId,
                                LegacyId: safeLegacyId,
                                ErrorCode: StrictIdentifierValidator.SanitizeSingleLine(failure.ErrorCode, 128),
                                ErrorMessage: PiiRedactor.SanitizeErrorMessage(failure.ErrorMessage, 1000),
                                RedactedPayloadJson: redactedPayload,
                                CapturedAtUtc: capturedUtc));
                        }

                        await _stateStore.BulkInsertDeadLettersAsync(dlqBatch, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            if (preUploadDlq.Count > 0)
            {
                failedCount += preUploadDlq.Count;
                await _stateStore.BulkInsertDeadLettersAsync(preUploadDlq, cancellationToken).ConfigureAwait(false);
            }

            DateTime? nextWatermark = null;
            if (isIncremental && extractedCount > 0 && maxWatermarkSeen > lastWatermarkUtc)
            {
                nextWatermark = maxWatermarkSeen;
                if (!pendingWatermarks.TryGetValue(watermarkEntityKey, out DateTime prevPending) ||
                    nextWatermark.Value > prevPending)
                {
                    pendingWatermarks[watermarkEntityKey] = nextWatermark.Value;
                }
            }

            string status = failedCount > 0 ? "CompletedWithPartialFailures" : "Succeeded";
            DateTime stepCompletedUtc = DateTime.UtcNow;

            var metrics = new EntitySyncMetrics(
                JobRunId: jobRunId,
                EntityName: metricsEntityName,
                StartedAtUtc: stepStartedUtc,
                CompletedAtUtc: stepCompletedUtc,
                ExtractedCount: extractedCount,
                InsertedCount: insertedCount,
                UpdatedCount: updatedCount,
                FailedCount: failedCount,
                UnprocessedCount: unprocessedCount,
                ChunkCount: chunkCount,
                Status: status,
                ErrorSummary: failedCount > 0 ? $"{failedCount} record(s) isolated in dead-letter queue." : null,
                AdvancedWatermarkUtc: nextWatermark);

            return (metrics, failedKeys);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var failedMetrics = new EntitySyncMetrics(
                JobRunId: jobRunId,
                EntityName: metricsEntityName,
                StartedAtUtc: stepStartedUtc,
                CompletedAtUtc: DateTime.UtcNow,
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

    private async IAsyncEnumerable<(DynamicSalesforceCsvRecord Record, DateTime WatermarkUtc)> StreamMappedRecordsAsync(
        Guid jobRunId,
        MigrationMappingSpec spec,
        EntityMappingSpec entity,
        LoadExecutionStep step,
        TimeZoneInfo sourceTz,
        DateTime? effectiveCutoffUtc,
        int? rowLimit,
        HashSet<string>? skipKeysFromFailedPass1,
        HashSet<string> seenExternalIds,
        bool failOnDuplicateKey,
        List<DeadLetterRecord> preUploadDlq,
        HashSet<string> failedKeys,
        Action onRowExtracted,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string metricsEntityName = step.IsSelfReferenceFollowUpPass
            ? $"{entity.TargetObject.Trim()}:Pass2"
            : entity.TargetObject.Trim();

        await foreach (SourceRow row in _sourceReader
                           .ReadRowsAsync(entity, effectiveCutoffUtc, rowLimit, cancellationToken)
                           .ConfigureAwait(false))
        {
            string rawKey = row.GetRawString(entity.SourceKeyColumn)?.Trim() ?? string.Empty;
            if (skipKeysFromFailedPass1 is not null &&
                !string.IsNullOrEmpty(rawKey) &&
                skipKeysFromFailedPass1.Contains(rawKey))
            {
                continue;
            }

            onRowExtracted();

            DateTime rowWatermarkUtc = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(entity.WatermarkColumn) &&
                row.TryGetWatermarkUtc(entity.WatermarkColumn, sourceTz, out DateTime parsedWm))
            {
                rowWatermarkUtc = parsedWm;
            }

            // Duplicate External ID detection (exact or case-insensitive per R-08)
            if (!string.IsNullOrEmpty(rawKey) && !seenExternalIds.Add(rawKey))
            {
                if (failOnDuplicateKey)
                {
                    throw new InvalidOperationException(
                        $"Duplicate case-insensitive External ID detected on '{entity.TargetObject}' (policy=fail).");
                }

                // Note: do NOT add rawKey to failedKeys here because the first occurrence of rawKey
                // succeeded in Pass 1 and still requires its Pass 2 self-reference update.
                string safeId = PiiRedactor.SanitizeErrorMessage(rawKey, 64);
                preUploadDlq.Add(new DeadLetterRecord(
                    JobRunId: jobRunId,
                    EntityName: metricsEntityName,
                    SalesforceJobId: "PRELOAD_QUARANTINE",
                    LegacyId: safeId,
                    ErrorCode: "DUPLICATE_EXTERNAL_ID",
                    ErrorMessage: "Quarantined duplicate case-insensitive External ID prior to Bulk API upload.",
                    RedactedPayloadJson: JsonSerializer.Serialize(new { entity = metricsEntityName, legacyId = safeId, redacted = true }),
                    CapturedAtUtc: DateTime.UtcNow));
                continue;
            }

            DynamicSalesforceCsvRecord mapped;
            try
            {
                mapped = ConfigDrivenRecordMapper.MapRow(
                    row,
                    entity,
                    spec.Target,
                    step.ActiveTargetHeaders,
                    sourceTz);
            }
            catch (RecordQuarantineException qex)
            {
                string safeId = string.IsNullOrWhiteSpace(rawKey)
                    ? "<MISSING_LEGACY_ID>"
                    : PiiRedactor.SanitizeErrorMessage(rawKey, 64);
                if (!string.IsNullOrEmpty(rawKey))
                {
                    failedKeys.Add(rawKey);
                }

                preUploadDlq.Add(new DeadLetterRecord(
                    JobRunId: jobRunId,
                    EntityName: metricsEntityName,
                    SalesforceJobId: "PRELOAD_QUARANTINE",
                    LegacyId: safeId,
                    ErrorCode: qex.ErrorCode,
                    ErrorMessage: PiiRedactor.SanitizeErrorMessage(qex.Message, 512),
                    RedactedPayloadJson: JsonSerializer.Serialize(new { entity = metricsEntityName, legacyId = safeId, redacted = true }),
                    CapturedAtUtc: DateTime.UtcNow));
                continue;
            }

            yield return (mapped, rowWatermarkUtc);
        }
    }
}
