using System.Data;
using System.Runtime.CompilerServices;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Infrastructure.SqlServer;

/// <summary>
/// Streams incremental Guidewire PolicyCenter ODS rows from SQL Server 2022 with O(1) memory overhead.
/// Child entity queries sort by ParentProducerCode / ProducerCode so child rows sharing a parent Account
/// land together in Bulk API 2.0 batches, preventing Salesforce UNABLE_TO_LOCK_ROW contention.
/// </summary>
public sealed class SqlGuidewireOdsReader : IGuidewireOdsReader
{
    private const string ProducerCodesQuery = """
        SELECT
            ProducerCode,
            AgencyName,
            AgencyStatus,
            Tier,
            StateCode,
            WrittenPremiumYtd,
            LastModifiedUtc
        FROM dbo.gw_pc_producercode
        WHERE LastModifiedUtc > @LastWatermark
        ORDER BY ProducerCode ASC;
        """;

    private const string ProducerContactsQuery = """
        SELECT
            ContactPublicId,
            ParentProducerCode,
            FirstName,
            LastName,
            Email,
            Phone,
            LastModifiedUtc
        FROM dbo.gw_pc_producer_contact
        WHERE LastModifiedUtc > @LastWatermark
        ORDER BY ParentProducerCode ASC, ContactPublicId ASC;
        """;

    private const string JobSubmissionsQuery = """
        SELECT
            JobNumber,
            ProducerCode,
            InsuredName,
            SubmissionTitle,
            LineOfBusiness,
            JobStatus,
            QuotedPremiumAmt,
            EffectiveDate,
            LastModifiedUtc
        FROM dbo.gw_pc_job_submission
        WHERE LastModifiedUtc > @LastWatermark
        ORDER BY ProducerCode ASC, JobNumber ASC;
        """;

    private readonly string _connectionString;
    private readonly EtlJobOptions _options;

    public SqlGuidewireOdsReader(string connectionString, IOptions<EtlJobOptions> options)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("SQL Server connection string is required.", nameof(connectionString));
        }

        _connectionString = connectionString;
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public async IAsyncEnumerable<GwProducerCode> ReadProducerCodesDeltaAsync(
        DateTime lastWatermarkUtc,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = CreateDeltaCommand(connection, ProducerCodesQuery, lastWatermarkUtc);
        await using SqlDataReader reader = await command
            .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
            .ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return new GwProducerCode(
                ProducerCode: reader.GetString(0),
                AgencyName: reader.GetString(1),
                AgencyStatus: reader.GetString(2),
                Tier: reader.GetString(3),
                StateCode: reader.GetString(4),
                WrittenPremiumYtd: reader.GetDecimal(5),
                LastModifiedUtc: DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc));
        }
    }

    public async IAsyncEnumerable<GwProducerContact> ReadProducerContactsDeltaAsync(
        DateTime lastWatermarkUtc,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = CreateDeltaCommand(connection, ProducerContactsQuery, lastWatermarkUtc);
        await using SqlDataReader reader = await command
            .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
            .ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return new GwProducerContact(
                ContactPublicId: reader.GetString(0),
                ParentProducerCode: reader.GetString(1),
                FirstName: await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(2),
                LastName: reader.GetString(3),
                Email: await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(4),
                Phone: await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(5),
                LastModifiedUtc: DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc));
        }
    }

    public async IAsyncEnumerable<GwJobSubmission> ReadJobSubmissionsDeltaAsync(
        DateTime lastWatermarkUtc,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = CreateDeltaCommand(connection, JobSubmissionsQuery, lastWatermarkUtc);
        await using SqlDataReader reader = await command
            .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
            .ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            DateTime effectiveDateTime = reader.GetDateTime(7);

            yield return new GwJobSubmission(
                JobNumber: reader.GetString(0),
                ProducerCode: reader.GetString(1),
                InsuredName: reader.GetString(2),
                SubmissionTitle: reader.GetString(3),
                LineOfBusiness: reader.GetString(4),
                JobStatus: reader.GetString(5),
                QuotedPremiumAmt: reader.GetDecimal(6),
                EffectiveDate: DateOnly.FromDateTime(effectiveDateTime),
                LastModifiedUtc: DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc));
        }
    }

    private SqlCommand CreateDeltaCommand(SqlConnection connection, string sql, DateTime lastWatermarkUtc)
    {
        var command = new SqlCommand(sql, connection)
        {
            CommandType = CommandType.Text,
            CommandTimeout = _options.SqlCommandTimeoutSeconds
        };

        command.Parameters.Add(new SqlParameter("@LastWatermark", SqlDbType.DateTime2)
        {
            Scale = 3,
            Value = lastWatermarkUtc
        });

        return command;
    }
}
