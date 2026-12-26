namespace GuidewireSalesforceEtl.Core.Models;

public sealed record BulkFailedRecord(
    string LegacyId,
    string ErrorCode,
    string ErrorMessage,
    bool IsUnprocessed = false);

public sealed record BulkSuccessfulRecord(
    string LegacyId,
    string SalesforceId,
    bool Created);

public sealed record BulkUpsertBatchResult(
    string SalesforceJobId,
    int InsertedCount,
    int UpdatedCount,
    IReadOnlyList<BulkFailedRecord> FailedRecords,
    int UnprocessedCount,
    IReadOnlyList<BulkSuccessfulRecord>? SuccessfulRecords = null);

public sealed record DeadLetterRecord(
    Guid JobRunId,
    string EntityName,
    string SalesforceJobId,
    string LegacyId,
    string ErrorCode,
    string ErrorMessage,
    string RedactedPayloadJson,
    DateTime CapturedAtUtc);

public sealed record EntitySyncMetrics(
    Guid JobRunId,
    string EntityName,
    DateTime StartedAtUtc,
    DateTime CompletedAtUtc,
    int ExtractedCount,
    int InsertedCount,
    int UpdatedCount,
    int FailedCount,
    int UnprocessedCount,
    int ChunkCount,
    string Status,
    string? ErrorSummary,
    DateTime? AdvancedWatermarkUtc)
{
    public TimeSpan Duration => CompletedAtUtc - StartedAtUtc;
}

public sealed record EtlRunSummary(
    Guid JobRunId,
    DateTime StartedAtUtc,
    DateTime CompletedAtUtc,
    IReadOnlyList<EntitySyncMetrics> EntityMetrics,
    bool Succeeded)
{
    public TimeSpan TotalDuration => CompletedAtUtc - StartedAtUtc;
}

public sealed record SeedSummary(
    int AgenciesSeeded,
    int ContactsSeeded,
    int SubmissionsSeeded,
    int IntentionalInvalidRows,
    TimeSpan Duration);
