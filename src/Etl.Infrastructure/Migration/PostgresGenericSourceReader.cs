using System.Data;
using System.Runtime.CompilerServices;
using System.Text;
using GuidewireSalesforceEtl.Core.Migration.Execution;
using GuidewireSalesforceEtl.Core.Migration.Mapping;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Infrastructure.Scanning;
using Npgsql;

namespace GuidewireSalesforceEtl.Infrastructure.Migration;

/// <summary>
/// Read-only, parameterized PostgreSQL row streamer driven by <see cref="EntityMappingSpec"/>.
/// Enforces <c>default_transaction_read_only=on</c>, quotes every identifier via
/// <see cref="StrictIdentifierValidator.QuotePostgres"/>, binds filter/watermark values via
/// <see cref="NpgsqlParameter"/>, and sorts child rows by <c>ParentSortKey</c> to prevent <c>UNABLE_TO_LOCK_ROW</c>.
/// </summary>
public sealed class PostgresGenericSourceReader : IGenericSourceReader
{
    private const string ReadOnlySessionSql = "SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY;";

    private readonly string _readOnlyConnectionString;
    private readonly int _commandTimeoutSeconds;

    public PostgresGenericSourceReader(string connectionString, int commandTimeoutSeconds = 120)
    {
        _readOnlyConnectionString = PostgresSchemaIntrospector.BuildReadOnlyConnectionString(connectionString);
        _commandTimeoutSeconds = Math.Max(5, commandTimeoutSeconds);
    }

    public string ConnectionString => _readOnlyConnectionString;

    public static string BuildSelectQuery(
        EntityMappingSpec entity,
        bool hasWatermarkCutoff,
        int? maxRows = null)
    {
        ArgumentNullException.ThrowIfNull(entity);

        string qSchema = StrictIdentifierValidator.QuotePostgres(entity.SourceSchema);
        string qTable = StrictIdentifierValidator.QuotePostgres(entity.SourceTable);
        string qKey = StrictIdentifierValidator.QuotePostgres(entity.SourceKeyColumn);

        IReadOnlyList<string> requiredCols = SqlServerGenericSourceReader.CollectRequiredSourceColumns(entity);
        string selectList = string.Join(", ", requiredCols.Select(StrictIdentifierValidator.QuotePostgres));

        var sb = new StringBuilder(256);
        sb.Append($"SELECT {selectList} FROM {qSchema}.{qTable}");

        var predicates = new List<string>(2);
        if (hasWatermarkCutoff && !string.IsNullOrWhiteSpace(entity.WatermarkColumn))
        {
            string qWatermark = StrictIdentifierValidator.QuotePostgres(entity.WatermarkColumn);
            predicates.Add($"{qWatermark} > @watermark_utc");
        }

        if (entity.Filter is not null)
        {
            string qFilterCol = StrictIdentifierValidator.QuotePostgres(entity.Filter.Column);
            string op = entity.Filter.Op.Trim().ToLowerInvariant();
            predicates.Add(op switch
            {
                "eq" => $"{qFilterCol}::text = @filter_value",
                "neq" => $"{qFilterCol}::text <> @filter_value",
                "is_null" => $"{qFilterCol} IS NULL",
                "is_not_null" => $"{qFilterCol} IS NOT NULL",
                _ => throw new ArgumentException($"Unsupported filter operator '{entity.Filter.Op}'.")
            });
        }

        if (predicates.Count > 0)
        {
            sb.Append(" WHERE ");
            sb.Append(string.Join(" AND ", predicates));
        }

        sb.Append(" ORDER BY ");
        if (!string.IsNullOrWhiteSpace(entity.ParentSortKey) &&
            !entity.ParentSortKey.Trim().Equals(entity.SourceKeyColumn.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            string qParent = StrictIdentifierValidator.QuotePostgres(entity.ParentSortKey);
            sb.Append($"{qParent} ASC, {qKey} ASC");
        }
        else
        {
            sb.Append($"{qKey} ASC");
        }

        if (maxRows is > 0)
        {
            sb.Append(" LIMIT @max_rows");
        }

        sb.Append(';');
        return sb.ToString();
    }

    public async IAsyncEnumerable<SourceRow> ReadRowsAsync(
        EntityMappingSpec entity,
        DateTime? watermarkCutoffUtc,
        int? maxRows = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);

        bool hasWatermark = watermarkCutoffUtc.HasValue && !string.IsNullOrWhiteSpace(entity.WatermarkColumn);
        string sql = BuildSelectQuery(entity, hasWatermark, maxRows);
        IReadOnlyList<string> cols = SqlServerGenericSourceReader.CollectRequiredSourceColumns(entity);

        await using var connection = new NpgsqlConnection(_readOnlyConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using (var roCmd = new NpgsqlCommand(ReadOnlySessionSql, connection))
        {
            await roCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var command = new NpgsqlCommand(sql, connection)
        {
            CommandType = CommandType.Text,
            CommandTimeout = _commandTimeoutSeconds
        };

        if (hasWatermark)
        {
            command.Parameters.Add(new NpgsqlParameter("watermark_utc", DateTime.SpecifyKind(watermarkCutoffUtc!.Value, DateTimeKind.Utc)));
        }

        if (entity.Filter is not null)
        {
            string op = entity.Filter.Op.Trim().ToLowerInvariant();
            if (op is "eq" or "neq")
            {
                command.Parameters.Add(new NpgsqlParameter("filter_value", (object?)entity.Filter.Value ?? DBNull.Value));
            }
        }

        if (maxRows is > 0)
        {
            command.Parameters.Add(new NpgsqlParameter("max_rows", maxRows.Value));
        }

        await using NpgsqlDataReader reader = await command
            .ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
            .ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var dict = new Dictionary<string, object?>(cols.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < cols.Count; i++)
            {
                dict[cols[i]] = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
                    ? null
                    : reader.GetValue(i);
            }

            yield return new SourceRow(dict);
        }
    }
}
