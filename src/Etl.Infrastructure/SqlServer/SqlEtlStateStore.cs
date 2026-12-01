using System.Data;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Infrastructure.SqlServer;

/// <summary>
/// Persists ETL watermarks via atomic T-SQL MERGE and bulk-writes Dead-Letter Queue
/// and Job Run History rows using set-based <see cref="SqlBulkCopy"/>.
/// </summary>
public sealed class SqlEtlStateStore : IEtlStateStore
{
    public static readonly DateTime DefaultInitialWatermarkUtc = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly IReadOnlyList<(string ColumnName, Func<DeadLetterRecord, object?> Accessor)> DeadLetterColumns =
    [
        ("JobRunId", r => r.JobRunId),
        ("EntityName", r => r.EntityName),
        ("SalesforceJobId", r => r.SalesforceJobId),
        ("LegacyId", r => r.LegacyId),
        ("ErrorCode", r => r.ErrorCode),
        ("ErrorMessage", r => r.ErrorMessage),
        ("RedactedPayloadJson", r => r.RedactedPayloadJson),
        ("CapturedAtUtc", r => r.CapturedAtUtc)
    ];

    private static readonly IReadOnlyList<(string ColumnName, Func<EntitySyncMetrics, object?> Accessor)> HistoryColumns =
    [
        ("JobRunId", m => m.JobRunId),
        ("EntityName", m => m.EntityName),
        ("StartedAtUtc", m => m.StartedAtUtc),
        ("CompletedAtUtc", m => m.CompletedAtUtc),
        ("ExtractedCount", m => m.ExtractedCount),
        ("InsertedCount", m => m.InsertedCount),
        ("UpdatedCount", m => m.UpdatedCount),
        ("FailedCount", m => m.FailedCount),
        ("UnprocessedCount", m => m.UnprocessedCount),
        ("ChunkCount", m => m.ChunkCount),
        ("Status", m => m.Status),
        ("ErrorSummary", m => m.ErrorSummary)
    ];

    private readonly string _connectionString;
    private readonly EtlJobOptions _options;

    public SqlEtlStateStore(string connectionString, IOptions<EtlJobOptions> options)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("SQL Server connection string is required.", nameof(connectionString));
        }

        _connectionString = connectionString;
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<DateTime> GetHighWatermarkAsync(string entityName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);

        const string sql = """
            SELECT HighWatermarkUtc
            FROM dbo.etl_watermarks
            WHERE EntityName = @EntityName;
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new SqlCommand(sql, connection)
        {
            CommandTimeout = _options.SqlCommandTimeoutSeconds
        };
        command.Parameters.Add(new SqlParameter("@EntityName", SqlDbType.NVarChar, 64) { Value = entityName });

        object? scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar is DateTime dt
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
            : DefaultInitialWatermarkUtc;
    }

    public async Task AdvanceWatermarkAsync(
        string entityName,
        DateTime highWatermarkUtc,
        Guid jobRunId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);

        const string sql = """
            MERGE dbo.etl_watermarks WITH (HOLDLOCK) AS target
            USING (SELECT @EntityName AS EntityName) AS source
                ON target.EntityName = source.EntityName
            WHEN MATCHED THEN
                UPDATE SET
                    HighWatermarkUtc = @HighWatermarkUtc,
                    UpdatedAtUtc = SYSUTCDATETIME(),
                    LastJobRunId = @LastJobRunId
            WHEN NOT MATCHED THEN
                INSERT (EntityName, HighWatermarkUtc, UpdatedAtUtc, LastJobRunId)
                VALUES (@EntityName, @HighWatermarkUtc, SYSUTCDATETIME(), @LastJobRunId);
            """;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new SqlCommand(sql, connection)
        {
            CommandTimeout = _options.SqlCommandTimeoutSeconds
        };
        command.Parameters.Add(new SqlParameter("@EntityName", SqlDbType.NVarChar, 64) { Value = entityName });
        command.Parameters.Add(new SqlParameter("@HighWatermarkUtc", SqlDbType.DateTime2) { Scale = 3, Value = highWatermarkUtc });
        command.Parameters.Add(new SqlParameter("@LastJobRunId", SqlDbType.UniqueIdentifier) { Value = jobRunId });

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task BulkInsertDeadLettersAsync(
        IReadOnlyList<DeadLetterRecord> records,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return;
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var bulkCopy = new SqlBulkCopy(connection)
        {
            DestinationTableName = "dbo.etl_dead_letter_queue",
            BatchSize = _options.SqlBatchSize,
            BulkCopyTimeout = _options.SqlCommandTimeoutSeconds,
            EnableStreaming = true
        };

        foreach ((string columnName, _) in DeadLetterColumns)
        {
            bulkCopy.ColumnMappings.Add(columnName, columnName);
        }

        await using var reader = new DelegatingDataReader<DeadLetterRecord>(records, DeadLetterColumns);
        await bulkCopy.WriteToServerAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    public async Task BulkInsertJobRunHistoryAsync(
        IReadOnlyList<EntitySyncMetrics> metrics,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        if (metrics.Count == 0)
        {
            return;
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var bulkCopy = new SqlBulkCopy(connection)
        {
            DestinationTableName = "dbo.etl_job_run_history",
            BatchSize = _options.SqlBatchSize,
            BulkCopyTimeout = _options.SqlCommandTimeoutSeconds,
            EnableStreaming = true
        };

        foreach ((string columnName, _) in HistoryColumns)
        {
            bulkCopy.ColumnMappings.Add(columnName, columnName);
        }

        await using var reader = new DelegatingDataReader<EntitySyncMetrics>(metrics, HistoryColumns);
        await bulkCopy.WriteToServerAsync(reader, cancellationToken).ConfigureAwait(false);
    }
}
