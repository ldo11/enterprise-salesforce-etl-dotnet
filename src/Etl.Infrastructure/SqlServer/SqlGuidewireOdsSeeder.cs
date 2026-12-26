using System.Diagnostics;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Entities;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Core.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Infrastructure.SqlServer;

/// <summary>
/// Ensures the SQL Server 2022 Guidewire ODS schema exists and bulk-loads simulated
/// Commercial P&amp;C agencies, contacts, and submissions using <see cref="SqlBulkCopy"/>.
/// </summary>
public sealed class SqlGuidewireOdsSeeder : IGuidewireOdsSeeder
{
    private const string EnsureObjectsSql = """
        IF OBJECT_ID(N'dbo.gw_pc_producercode', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.gw_pc_producercode
            (
                ProducerCode       NVARCHAR(40)   NOT NULL PRIMARY KEY CLUSTERED,
                AgencyName         NVARCHAR(255)  NOT NULL,
                AgencyStatus       NVARCHAR(40)   NOT NULL,
                Tier               NVARCHAR(40)   NOT NULL,
                StateCode          NVARCHAR(10)   NOT NULL,
                WrittenPremiumYtd  DECIMAL(18, 2) NOT NULL,
                LastModifiedUtc    DATETIME2(3)   NOT NULL
            );
            CREATE NONCLUSTERED INDEX IX_gw_pc_producercode_Watermark
                ON dbo.gw_pc_producercode (LastModifiedUtc ASC, ProducerCode ASC)
                INCLUDE (AgencyName, AgencyStatus, Tier, StateCode, WrittenPremiumYtd);
        END;

        IF OBJECT_ID(N'dbo.gw_pc_producer_contact', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.gw_pc_producer_contact
            (
                ContactPublicId     NVARCHAR(40)  NOT NULL PRIMARY KEY CLUSTERED,
                ParentProducerCode  NVARCHAR(40)  NOT NULL,
                FirstName           NVARCHAR(80)  NULL,
                LastName            NVARCHAR(80)  NOT NULL,
                Email               NVARCHAR(254) NULL,
                Phone               NVARCHAR(40)  NULL,
                LastModifiedUtc     DATETIME2(3)  NOT NULL
            );
            CREATE NONCLUSTERED INDEX IX_gw_pc_producer_contact_Watermark_Parent
                ON dbo.gw_pc_producer_contact (LastModifiedUtc ASC, ParentProducerCode ASC, ContactPublicId ASC)
                INCLUDE (FirstName, LastName, Email, Phone);
        END;

        IF OBJECT_ID(N'dbo.gw_pc_job_submission', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.gw_pc_job_submission
            (
                JobNumber          NVARCHAR(40)   NOT NULL PRIMARY KEY CLUSTERED,
                ProducerCode       NVARCHAR(40)   NOT NULL,
                InsuredName        NVARCHAR(200)  NOT NULL,
                SubmissionTitle    NVARCHAR(255)  NOT NULL,
                LineOfBusiness     NVARCHAR(80)   NOT NULL,
                JobStatus          NVARCHAR(40)   NOT NULL,
                QuotedPremiumAmt   DECIMAL(18, 2) NOT NULL,
                EffectiveDate      DATE           NOT NULL,
                LastModifiedUtc    DATETIME2(3)   NOT NULL
            );
            CREATE NONCLUSTERED INDEX IX_gw_pc_job_submission_Watermark_Producer
                ON dbo.gw_pc_job_submission (LastModifiedUtc ASC, ProducerCode ASC, JobNumber ASC)
                INCLUDE (InsuredName, SubmissionTitle, LineOfBusiness, JobStatus, QuotedPremiumAmt, EffectiveDate);
        END;

        IF OBJECT_ID(N'dbo.etl_watermarks', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.etl_watermarks
            (
                EntityName        NVARCHAR(64)     NOT NULL PRIMARY KEY CLUSTERED,
                HighWatermarkUtc  DATETIME2(3)     NOT NULL,
                UpdatedAtUtc      DATETIME2(3)     NOT NULL,
                LastJobRunId      UNIQUEIDENTIFIER NOT NULL
            );
        END;

        IF OBJECT_ID(N'dbo.etl_job_run_history', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.etl_job_run_history
            (
                Id                BIGINT IDENTITY(1, 1) NOT NULL PRIMARY KEY CLUSTERED,
                JobRunId          UNIQUEIDENTIFIER      NOT NULL,
                EntityName        NVARCHAR(64)          NOT NULL,
                StartedAtUtc      DATETIME2(3)          NOT NULL,
                CompletedAtUtc    DATETIME2(3)          NOT NULL,
                ExtractedCount    INT                   NOT NULL,
                InsertedCount     INT                   NOT NULL,
                UpdatedCount      INT                   NOT NULL,
                FailedCount       INT                   NOT NULL,
                UnprocessedCount  INT                   NOT NULL,
                ChunkCount        INT                   NOT NULL,
                Status            NVARCHAR(32)          NOT NULL,
                ErrorSummary      NVARCHAR(1024)        NULL
            );
        END;

        IF OBJECT_ID(N'dbo.etl_dead_letter_queue', N'U') IS NULL
        BEGIN
            CREATE TABLE dbo.etl_dead_letter_queue
            (
                Id                  BIGINT IDENTITY(1, 1) NOT NULL PRIMARY KEY CLUSTERED,
                JobRunId            UNIQUEIDENTIFIER      NOT NULL,
                EntityName          NVARCHAR(64)          NOT NULL,
                SalesforceJobId     NVARCHAR(64)          NOT NULL,
                LegacyId            NVARCHAR(64)          NOT NULL,
                ErrorCode           NVARCHAR(128)         NOT NULL,
                ErrorMessage        NVARCHAR(2000)        NOT NULL,
                RedactedPayloadJson NVARCHAR(MAX)         NOT NULL,
                CapturedAtUtc       DATETIME2(3)          NOT NULL
            );
        END;

        TRUNCATE TABLE dbo.gw_pc_producercode;
        TRUNCATE TABLE dbo.gw_pc_producer_contact;
        TRUNCATE TABLE dbo.gw_pc_job_submission;
        TRUNCATE TABLE dbo.etl_watermarks;
        """;

    private static readonly IReadOnlyList<(string ColumnName, Func<GwProducerCode, object?> Accessor)> AgencyColumns =
    [
        ("ProducerCode", a => a.ProducerCode),
        ("AgencyName", a => a.AgencyName),
        ("AgencyStatus", a => a.AgencyStatus),
        ("Tier", a => a.Tier),
        ("StateCode", a => a.StateCode),
        ("WrittenPremiumYtd", a => a.WrittenPremiumYtd),
        ("LastModifiedUtc", a => a.LastModifiedUtc)
    ];

    private static readonly IReadOnlyList<(string ColumnName, Func<GwProducerContact, object?> Accessor)> ContactColumns =
    [
        ("ContactPublicId", c => c.ContactPublicId),
        ("ParentProducerCode", c => c.ParentProducerCode),
        ("FirstName", c => c.FirstName),
        ("LastName", c => c.LastName),
        ("Email", c => c.Email),
        ("Phone", c => c.Phone),
        ("LastModifiedUtc", c => c.LastModifiedUtc)
    ];

    private static readonly IReadOnlyList<(string ColumnName, Func<GwJobSubmission, object?> Accessor)> SubmissionColumns =
    [
        ("JobNumber", s => s.JobNumber),
        ("ProducerCode", s => s.ProducerCode),
        ("InsuredName", s => s.InsuredName),
        ("SubmissionTitle", s => s.SubmissionTitle),
        ("LineOfBusiness", s => s.LineOfBusiness),
        ("JobStatus", s => s.JobStatus),
        ("QuotedPremiumAmt", s => s.QuotedPremiumAmt),
        ("EffectiveDate", s => s.EffectiveDate.ToDateTime(TimeOnly.MinValue)),
        ("LastModifiedUtc", s => s.LastModifiedUtc)
    ];

    private readonly string _connectionString;
    private readonly EtlJobOptions _options;
    private readonly ILogger<SqlGuidewireOdsSeeder> _logger;

    public SqlGuidewireOdsSeeder(
        string connectionString,
        IOptions<EtlJobOptions> options,
        ILogger<SqlGuidewireOdsSeeder> logger)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("SQL Server connection string is required.", nameof(connectionString));
        }

        _connectionString = connectionString;
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<SeedSummary> SeedAsync(CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        await EnsureDatabaseExistsAsync(cancellationToken).ConfigureAwait(false);

        GeneratedGuidewireDataset dataset = GuidewireSampleDataGenerator.Generate(
            _options.SeedAgencyCount,
            _options.SeedContactCount,
            _options.SeedSubmissionCount);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using (var initCmd = new SqlCommand(EnsureObjectsSql, connection)
        {
            CommandTimeout = _options.SqlCommandTimeoutSeconds
        })
        {
            await initCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await BulkWriteAsync(connection, "dbo.gw_pc_producercode", dataset.Agencies, AgencyColumns, cancellationToken)
            .ConfigureAwait(false);
        await BulkWriteAsync(connection, "dbo.gw_pc_producer_contact", dataset.Contacts, ContactColumns, cancellationToken)
            .ConfigureAwait(false);
        await BulkWriteAsync(connection, "dbo.gw_pc_job_submission", dataset.Submissions, SubmissionColumns, cancellationToken)
            .ConfigureAwait(false);

        stopwatch.Stop();

        _logger.LogInformation(
            "Seeded SQL Server Guidewire ODS: Agencies={Agencies}, Contacts={Contacts}, Submissions={Submissions} (IntentionalInvalid={InvalidRows}) in {DurationMs:F0} ms.",
            dataset.Agencies.Count,
            dataset.Contacts.Count,
            dataset.Submissions.Count,
            dataset.IntentionalInvalidRows,
            stopwatch.Elapsed.TotalMilliseconds);

        return new SeedSummary(
            AgenciesSeeded: dataset.Agencies.Count,
            ContactsSeeded: dataset.Contacts.Count,
            SubmissionsSeeded: dataset.Submissions.Count,
            IntentionalInvalidRows: dataset.IntentionalInvalidRows,
            Duration: stopwatch.Elapsed);
    }

    private async Task EnsureDatabaseExistsAsync(CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(_connectionString);
        string targetDatabase = builder.InitialCatalog;
        if (string.IsNullOrWhiteSpace(targetDatabase) ||
            targetDatabase.Equals("master", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string quotedDb = StrictIdentifierValidator.QuoteSqlServer(targetDatabase);
        builder.InitialCatalog = "master";
        builder.Encrypt = SqlConnectionEncryptOption.Mandatory;

        await using var masterConnection = new SqlConnection(builder.ConnectionString);
        await masterConnection.OpenAsync(cancellationToken).ConfigureAwait(false);

        string sql = $"IF DB_ID(@DbName) IS NULL EXEC(N'CREATE DATABASE {quotedDb}');";

        await using var cmd = new SqlCommand(sql, masterConnection)
        {
            CommandTimeout = _options.SqlCommandTimeoutSeconds
        };
        cmd.Parameters.AddWithValue("@DbName", targetDatabase);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task BulkWriteAsync<T>(
        SqlConnection connection,
        string destinationTable,
        IReadOnlyList<T> items,
        IReadOnlyList<(string ColumnName, Func<T, object?> Accessor)> columns,
        CancellationToken cancellationToken)
    {
        using var bulkCopy = new SqlBulkCopy(connection)
        {
            DestinationTableName = destinationTable,
            BatchSize = _options.SqlBatchSize,
            BulkCopyTimeout = _options.SqlCommandTimeoutSeconds,
            EnableStreaming = true
        };

        foreach ((string columnName, _) in columns)
        {
            bulkCopy.ColumnMappings.Add(columnName, columnName);
        }

        await using var reader = new DelegatingDataReader<T>(items, columns);
        await bulkCopy.WriteToServerAsync(reader, cancellationToken).ConfigureAwait(false);
    }
}
