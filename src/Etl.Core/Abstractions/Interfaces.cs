using GuidewireSalesforceEtl.Core.Entities;
using GuidewireSalesforceEtl.Core.Models;

namespace GuidewireSalesforceEtl.Core.Abstractions;

public interface IGuidewireOdsReader
{
    IAsyncEnumerable<GwProducerCode> ReadProducerCodesDeltaAsync(
        DateTime lastWatermarkUtc,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<GwProducerContact> ReadProducerContactsDeltaAsync(
        DateTime lastWatermarkUtc,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<GwJobSubmission> ReadJobSubmissionsDeltaAsync(
        DateTime lastWatermarkUtc,
        CancellationToken cancellationToken = default);
}

public interface IEtlStateStore
{
    Task<DateTime> GetHighWatermarkAsync(
        string entityName,
        CancellationToken cancellationToken = default);

    Task AdvanceWatermarkAsync(
        string entityName,
        DateTime highWatermarkUtc,
        Guid jobRunId,
        CancellationToken cancellationToken = default);

    Task BulkInsertDeadLettersAsync(
        IReadOnlyList<DeadLetterRecord> records,
        CancellationToken cancellationToken = default);

    Task BulkInsertJobRunHistoryAsync(
        IReadOnlyList<EntitySyncMetrics> metrics,
        CancellationToken cancellationToken = default);
}

public interface ISalesforceBulkClient
{
    Task<BulkUpsertBatchResult> UpsertCsvStreamAsync(
        string objectName,
        string externalIdFieldName,
        Stream csvStream,
        CancellationToken cancellationToken = default);
}

public interface IGuidewireOdsSeeder
{
    Task<SeedSummary> SeedAsync(CancellationToken cancellationToken = default);
}
