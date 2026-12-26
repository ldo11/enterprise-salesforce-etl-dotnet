using System.Text;
using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Security;
using Microsoft.Data.SqlClient;

namespace GuidewireSalesforceEtl.Infrastructure.Scanning;

/// <summary>
/// Read-only SQL Server schema introspector with optional sample-free aggregate profiling.
/// Enforces <c>ApplicationIntent=ReadOnly</c> and never executes write statements or selects raw row values.
/// </summary>
public sealed class SqlServerSchemaIntrospector : ISchemaIntrospector
{
    private const string ColumnsMetadataSql = """
        SELECT
            s.name AS SchemaName,
            t.name AS TableName,
            c.name AS ColumnName,
            UPPER(ty.name) AS DataType,
            CASE
                WHEN ty.name IN (N'nvarchar', N'nchar') AND c.max_length > 0 THEN CAST(c.max_length / 2 AS INT)
                WHEN ty.name IN (N'nvarchar', N'varchar', N'varbinary') AND c.max_length = -1 THEN -1
                WHEN ty.name IN (N'varchar', N'char', N'varbinary', N'binary') THEN CAST(c.max_length AS INT)
                ELSE NULL
            END AS MaxLength,
            CASE WHEN ty.name IN (N'decimal', N'numeric') THEN CAST(c.precision AS INT) ELSE NULL END AS NumericPrecision,
            CASE WHEN ty.name IN (N'decimal', N'numeric') THEN CAST(c.scale AS INT) ELSE NULL END AS NumericScale,
            c.collation_name AS CollationName,
            c.is_nullable AS IsNullable,
            CAST(CASE WHEN EXISTS (
                SELECT 1
                FROM sys.indexes ix
                INNER JOIN sys.index_columns ic ON ic.object_id = ix.object_id AND ic.index_id = ix.index_id
                WHERE ix.object_id = t.object_id
                  AND ix.is_primary_key = 1
                  AND ic.column_id = c.column_id
                  AND ic.is_included_column = 0
            ) THEN 1 ELSE 0 END AS BIT) AS IsPrimaryKey
        FROM sys.tables t
        INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
        INNER JOIN sys.columns c ON c.object_id = t.object_id
        INNER JOIN sys.types ty ON ty.user_type_id = c.user_type_id
        WHERE t.is_ms_shipped = 0
        ORDER BY s.name, t.name, c.column_id;
        """;

    private const string ForeignKeysMetadataSql = """
        SELECT
            s_parent.name AS SchemaName,
            t_parent.name AS TableName,
            c_parent.name AS ColumnName,
            s_ref.name AS RefSchemaName,
            t_ref.name AS RefTableName,
            c_ref.name AS RefColumnName,
            fk.name AS ConstraintName
        FROM sys.foreign_keys fk
        INNER JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
        INNER JOIN sys.tables t_parent ON t_parent.object_id = fk.parent_object_id
        INNER JOIN sys.schemas s_parent ON s_parent.schema_id = t_parent.schema_id
        INNER JOIN sys.columns c_parent ON c_parent.object_id = t_parent.object_id AND c_parent.column_id = fkc.parent_column_id
        INNER JOIN sys.tables t_ref ON t_ref.object_id = fk.referenced_object_id
        INNER JOIN sys.schemas s_ref ON s_ref.schema_id = t_ref.schema_id
        INNER JOIN sys.columns c_ref ON c_ref.object_id = t_ref.object_id AND c_ref.column_id = fkc.referenced_column_id
        ORDER BY s_parent.name, t_parent.name, fk.name, fkc.constraint_column_id;
        """;

    private const string IndexesMetadataSql = """
        SELECT
            s.name AS SchemaName,
            t.name AS TableName,
            ix.name AS IndexName,
            ix.is_unique AS IsUnique,
            c.name AS ColumnName,
            ic.is_included_column AS IsIncluded,
            ic.key_ordinal AS KeyOrdinal,
            ic.index_column_id AS IndexColumnId
        FROM sys.indexes ix
        INNER JOIN sys.tables t ON t.object_id = ix.object_id
        INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
        INNER JOIN sys.index_columns ic ON ic.object_id = ix.object_id AND ic.index_id = ix.index_id
        INNER JOIN sys.columns c ON c.object_id = t.object_id AND c.column_id = ic.column_id
        WHERE t.is_ms_shipped = 0
          AND ix.is_primary_key = 0
          AND ix.name IS NOT NULL
        ORDER BY s.name, t.name, ix.name, ic.is_included_column, ic.key_ordinal, ic.index_column_id;
        """;

    public string ProviderName => "sqlserver";

    public static string BuildReadOnlyConnectionString(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("SQL Server connection string is required.", nameof(connectionString));
        }

        var builder = new SqlConnectionStringBuilder(connectionString)
        {
            ApplicationIntent = ApplicationIntent.ReadOnly,
            Encrypt = SqlConnectionEncryptOption.Mandatory
        };

        return builder.ConnectionString;
    }

    public static string BuildAggregateProfileQuery(TableSchema table)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table.Columns.Count == 0)
        {
            throw new ArgumentException("Table must contain at least one column.", nameof(table));
        }

        string quotedSchema = StrictIdentifierValidator.QuoteSqlServer(table.Schema);
        string quotedTable = StrictIdentifierValidator.QuoteSqlServer(table.Name);

        var sb = new StringBuilder(512);
        sb.Append("SELECT CAST(COUNT_BIG(*) AS BIGINT) AS [__row_count]");

        for (int i = 0; i < table.Columns.Count; i++)
        {
            ColumnSchema col = table.Columns[i];
            string quotedCol = StrictIdentifierValidator.QuoteSqlServer(col.Name);
            bool isText = IsTextType(col.DataType);

            sb.Append($", CAST(COUNT_BIG({quotedCol}) AS BIGINT) AS [__nn_{i}]");
            sb.Append($", CAST(COUNT_BIG(DISTINCT {quotedCol}) AS BIGINT) AS [__dist_{i}]");

            if (isText)
            {
                sb.Append($", CAST(MIN(LEN({quotedCol})) AS INT) AS [__minlen_{i}]");
                sb.Append($", CAST(MAX(LEN({quotedCol})) AS INT) AS [__maxlen_{i}]");
            }
            else
            {
                sb.Append($", CAST(NULL AS INT) AS [__minlen_{i}]");
                sb.Append($", CAST(NULL AS INT) AS [__maxlen_{i}]");
            }
        }

        sb.Append($" FROM {quotedSchema}.{quotedTable};");
        return sb.ToString();
    }

    public static string BuildFkMaxFrequencyQuery(string schema, string table, string fkColumn)
    {
        string qSchema = StrictIdentifierValidator.QuoteSqlServer(schema);
        string qTable = StrictIdentifierValidator.QuoteSqlServer(table);
        string qCol = StrictIdentifierValidator.QuoteSqlServer(fkColumn);

        return $"SELECT CAST(COALESCE(MAX([__cnt]), 0) AS BIGINT) FROM (SELECT COUNT_BIG(*) AS [__cnt] FROM {qSchema}.{qTable} WHERE {qCol} IS NOT NULL GROUP BY {qCol}) AS [__g];";
    }

    public async Task<IReadOnlyList<TableSchema>> IntrospectAsync(
        string connectionString,
        bool includeAggregateProfile,
        bool includeInternalEtlTables = false,
        CancellationToken cancellationToken = default)
    {
        string readOnlyConnStr = BuildReadOnlyConnectionString(connectionString);

        await using var connection = new SqlConnection(readOnlyConnStr);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var tables = new Dictionary<string, TableAccumulator>(StringComparer.OrdinalIgnoreCase);

        await using (var colCmd = new SqlCommand(ColumnsMetadataSql, connection))
        await using (SqlDataReader reader = await colCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string schema = reader.GetString(0);
                string table = reader.GetString(1);
                if (!includeInternalEtlTables && StrictIdentifierValidator.IsInternalEtlOperationalTable(table))
                {
                    continue;
                }

                string key = $"{schema}.{table}";
                if (!tables.TryGetValue(key, out TableAccumulator? acc))
                {
                    acc = new TableAccumulator(schema, table);
                    tables[key] = acc;
                }

                acc.Columns.Add(new ColumnSchema(
                    Name: reader.GetString(2),
                    DataType: reader.GetString(3),
                    MaxLength: reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    NumericPrecision: reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    NumericScale: reader.IsDBNull(6) ? null : reader.GetInt32(6),
                    Collation: reader.IsDBNull(7) ? null : reader.GetString(7),
                    Nullable: reader.GetBoolean(8),
                    IsPrimaryKey: reader.GetBoolean(9)));
            }
        }

        await using (var fkCmd = new SqlCommand(ForeignKeysMetadataSql, connection))
        await using (SqlDataReader reader = await fkCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string key = $"{reader.GetString(0)}.{reader.GetString(1)}";
                if (!tables.TryGetValue(key, out TableAccumulator? acc))
                {
                    continue;
                }

                acc.ForeignKeys.Add(new ForeignKeySchema(
                    Column: reader.GetString(2),
                    RefSchema: reader.GetString(3),
                    RefTable: reader.GetString(4),
                    RefColumn: reader.GetString(5),
                    ConstraintName: reader.GetString(6),
                    Source: ForeignKeySchema.SourceDbConstraint,
                    Confidence: 1.0));
            }
        }

        await using (var ixCmd = new SqlCommand(IndexesMetadataSql, connection))
        await using (SqlDataReader reader = await ixCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string key = $"{reader.GetString(0)}.{reader.GetString(1)}";
                if (!tables.TryGetValue(key, out TableAccumulator? acc))
                {
                    continue;
                }

                acc.AddIndexColumn(
                    indexName: reader.GetString(2),
                    isUnique: reader.GetBoolean(3),
                    columnName: reader.GetString(4),
                    isIncluded: reader.GetBoolean(5));
            }
        }

        List<TableSchema> built = tables.Values
            .OrderBy(t => t.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(t => t.Build())
            .ToList();

        if (!includeAggregateProfile || built.Count == 0)
        {
            return built;
        }

        IReadOnlyList<TableSchema> withInferredFks = FkHeuristicInferrer.InferMissingForeignKeys(built);
        var profiled = new List<TableSchema>(withInferredFks.Count);
        foreach (TableSchema table in withInferredFks)
        {
            profiled.Add(await PopulateProfileAsync(connection, table, cancellationToken).ConfigureAwait(false));
        }

        return profiled;
    }

    private static async Task<TableSchema> PopulateProfileAsync(
        SqlConnection connection,
        TableSchema table,
        CancellationToken cancellationToken)
    {
        if (table.Columns.Count == 0)
        {
            return table;
        }

        string sql = BuildAggregateProfileQuery(table);
        var updatedCols = new List<ColumnSchema>(table.Columns.Count);
        var fkColSet = new HashSet<string>(table.ForeignKeys.Select(f => f.Column), StringComparer.OrdinalIgnoreCase);

        await using (var cmd = new SqlCommand(sql, connection))
        await using (SqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return table;
            }

            long rowCount = reader.GetInt64(0);
            for (int i = 0; i < table.Columns.Count; i++)
            {
                int offset = 1 + (i * 4);
                long nonNullCount = reader.GetInt64(offset);
                long distinctCount = reader.GetInt64(offset + 1);
                int? minLen = reader.IsDBNull(offset + 2) ? null : reader.GetInt32(offset + 2);
                int? maxLen = reader.IsDBNull(offset + 3) ? null : reader.GetInt32(offset + 3);
                long nullCount = Math.Max(0, rowCount - nonNullCount);
                double nullRate = rowCount > 0 ? Math.Round((double)nullCount / rowCount, 4) : 0.0;

                updatedCols.Add(table.Columns[i] with
                {
                    Profile = new ColumnProfile(rowCount, nullCount, nullRate, distinctCount, minLen, maxLen)
                });
            }
        }

        for (int i = 0; i < updatedCols.Count; i++)
        {
            ColumnSchema col = updatedCols[i];
            if (col.Profile is not null && col.Profile.RowCount > 0 && fkColSet.Contains(col.Name))
            {
                string freqSql = BuildFkMaxFrequencyQuery(table.Schema, table.Name, col.Name);
                await using var freqCmd = new SqlCommand(freqSql, connection);
                object? scalar = await freqCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (scalar is long maxFreq)
                {
                    updatedCols[i] = col with { Profile = col.Profile with { MaxFrequency = maxFreq } };
                }
            }
        }

        TableSchema updatedTable = table with { Columns = updatedCols };
        return updatedTable with { Warnings = FkHeuristicInferrer.EvaluateTableWarnings(updatedTable) };
    }

    private static bool IsTextType(string dataType) =>
        dataType.Contains("CHAR", StringComparison.OrdinalIgnoreCase) ||
        dataType.Contains("TEXT", StringComparison.OrdinalIgnoreCase);

    private sealed class TableAccumulator(string schema, string name)
    {
        private readonly Dictionary<string, (bool IsUnique, List<string> Keys, List<string> Included)> _indexes =
            new(StringComparer.OrdinalIgnoreCase);

        public string Schema { get; } = schema;

        public string Name { get; } = name;

        public List<ColumnSchema> Columns { get; } = [];

        public List<ForeignKeySchema> ForeignKeys { get; } = [];

        public void AddIndexColumn(string indexName, bool isUnique, string columnName, bool isIncluded)
        {
            if (!_indexes.TryGetValue(indexName, out var entry))
            {
                entry = (isUnique, [], []);
                _indexes[indexName] = entry;
            }

            if (isIncluded)
            {
                entry.Included.Add(columnName);
            }
            else
            {
                entry.Keys.Add(columnName);
            }
        }

        public TableSchema Build()
        {
            List<IndexSchema> builtIndexes = _indexes
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new IndexSchema(kv.Key, kv.Value.IsUnique, kv.Value.Keys, kv.Value.Included))
                .ToList();

            var initial = new TableSchema(Schema, Name, "db", Columns, ForeignKeys, builtIndexes, []);
            return initial with { Warnings = FkHeuristicInferrer.EvaluateTableWarnings(initial) };
        }
    }
}
