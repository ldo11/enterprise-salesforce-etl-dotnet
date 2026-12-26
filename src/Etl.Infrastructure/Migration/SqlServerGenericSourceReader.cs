using System.Data;
using System.Runtime.CompilerServices;
using System.Text;
using GuidewireSalesforceEtl.Core.Migration.Execution;
using GuidewireSalesforceEtl.Core.Migration.Mapping;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Infrastructure.Scanning;
using Microsoft.Data.SqlClient;

namespace GuidewireSalesforceEtl.Infrastructure.Migration;

/// <summary>
/// Read-only, parameterized SQL Server row streamer driven by <see cref="EntityMappingSpec"/>.
/// Enforces <c>ApplicationIntent=ReadOnly</c> + <c>Encrypt=Mandatory</c>, quotes every identifier via
/// <see cref="StrictIdentifierValidator.QuoteSqlServer"/>, binds filter/watermark values via typed
/// <see cref="SqlParameter"/>, and sorts child rows by <c>ParentSortKey</c> to prevent <c>UNABLE_TO_LOCK_ROW</c>.
/// </summary>
public sealed class SqlServerGenericSourceReader : IGenericSourceReader
{
    private readonly string _readOnlyConnectionString;
    private readonly int _commandTimeoutSeconds;

    public SqlServerGenericSourceReader(string connectionString, int commandTimeoutSeconds = 120)
    {
        _readOnlyConnectionString = SqlServerSchemaIntrospector.BuildReadOnlyConnectionString(connectionString);
        _commandTimeoutSeconds = Math.Max(5, commandTimeoutSeconds);
    }

    public string ConnectionString => _readOnlyConnectionString;

    public static IReadOnlyList<string> CollectRequiredSourceColumns(EntityMappingSpec entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var cols = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCol(string? col)
        {
            if (!string.IsNullOrWhiteSpace(col))
            {
                string clean = StrictIdentifierValidator.Validate(col.Trim());
                if (seen.Add(clean))
                {
                    cols.Add(clean);
                }
            }
        }

        AddCol(entity.SourceKeyColumn);
        AddCol(entity.WatermarkColumn);
        AddCol(entity.ParentSortKey);
        AddCol(entity.Filter?.Column);

        foreach (FieldMappingSpec field in entity.Fields)
        {
            AddCol(field.Source);
            foreach (string src in field.Sources)
            {
                AddCol(src);
            }
        }

        return cols;
    }

    public static string BuildSelectQuery(
        EntityMappingSpec entity,
        bool hasWatermarkCutoff,
        int? maxRows = null)
    {
        ArgumentNullException.ThrowIfNull(entity);

        string qSchema = StrictIdentifierValidator.QuoteSqlServer(entity.SourceSchema);
        string qTable = StrictIdentifierValidator.QuoteSqlServer(entity.SourceTable);
        string qKey = StrictIdentifierValidator.QuoteSqlServer(entity.SourceKeyColumn);

        IReadOnlyList<string> requiredCols = CollectRequiredSourceColumns(entity);
        string selectList = string.Join(", ", requiredCols.Select(StrictIdentifierValidator.QuoteSqlServer));

        var sb = new StringBuilder(256);
        sb.Append("SELECT ");
        if (maxRows is > 0)
        {
            sb.Append("TOP (@MaxRows) ");
        }

        sb.Append(selectList);
        sb.Append($" FROM {qSchema}.{qTable}");

        var predicates = new List<string>(2);
        if (hasWatermarkCutoff && !string.IsNullOrWhiteSpace(entity.WatermarkColumn))
        {
            string qWatermark = StrictIdentifierValidator.QuoteSqlServer(entity.WatermarkColumn);
            predicates.Add($"{qWatermark} > @WatermarkUtc");
        }

        if (entity.Filter is not null)
        {
            string qFilterCol = StrictIdentifierValidator.QuoteSqlServer(entity.Filter.Column);
            string op = entity.Filter.Op.Trim().ToLowerInvariant();
            predicates.Add(op switch
            {
                "eq" => $"{qFilterCol} = @FilterValue",
                "neq" => $"{qFilterCol} <> @FilterValue",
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
            string qParent = StrictIdentifierValidator.QuoteSqlServer(entity.ParentSortKey);
            sb.Append($"{qParent} ASC, {qKey} ASC;");
        }
        else
        {
            sb.Append($"{qKey} ASC;");
        }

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
        IReadOnlyList<string> cols = CollectRequiredSourceColumns(entity);

        await using var connection = new SqlConnection(_readOnlyConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = new SqlCommand(sql, connection)
        {
            CommandType = CommandType.Text,
            CommandTimeout = _commandTimeoutSeconds
        };

        if (maxRows is > 0)
        {
            command.Parameters.Add(new SqlParameter("@MaxRows", SqlDbType.Int) { Value = maxRows.Value });
        }

        if (hasWatermark)
        {
            command.Parameters.Add(new SqlParameter("@WatermarkUtc", SqlDbType.DateTime2)
            {
                Scale = 3,
                Value = watermarkCutoffUtc!.Value
            });
        }

        if (entity.Filter is not null)
        {
            string op = entity.Filter.Op.Trim().ToLowerInvariant();
            if (op is "eq" or "neq")
            {
                command.Parameters.Add(new SqlParameter("@FilterValue", SqlDbType.NVarChar, 512)
                {
                    Value = (object?)entity.Filter.Value ?? DBNull.Value
                });
            }
        }

        await using SqlDataReader reader = await command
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
