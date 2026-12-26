using System.Text;
using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Security;
using Npgsql;

namespace GuidewireSalesforceEtl.Infrastructure.Scanning;

/// <summary>
/// Read-only PostgreSQL schema introspector with optional sample-free aggregate profiling.
/// Enforces <c>default_transaction_read_only=on</c> at connection startup and session level,
/// and never executes write statements or selects raw row values.
/// </summary>
public sealed class PostgresSchemaIntrospector : ISchemaIntrospector
{
    private const string ReadOnlySessionSql = "SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY;";

    private const string ColumnsMetadataSql = """
        SELECT
            c.table_schema,
            c.table_name,
            c.column_name,
            UPPER(c.data_type) AS data_type,
            c.character_maximum_length,
            c.numeric_precision,
            c.numeric_scale,
            c.collation_name,
            (c.is_nullable = 'YES') AS is_nullable,
            EXISTS (
                SELECT 1
                FROM information_schema.table_constraints tc
                INNER JOIN information_schema.key_column_usage kcu
                    ON kcu.constraint_name = tc.constraint_name
                   AND kcu.table_schema = tc.table_schema
                   AND kcu.table_name = tc.table_name
                WHERE tc.constraint_type = 'PRIMARY KEY'
                  AND tc.table_schema = c.table_schema
                  AND tc.table_name = c.table_name
                  AND kcu.column_name = c.column_name
            ) AS is_primary_key
        FROM information_schema.columns c
        INNER JOIN information_schema.tables t
            ON t.table_schema = c.table_schema
           AND t.table_name = c.table_name
        WHERE t.table_type = 'BASE TABLE'
          AND c.table_schema NOT IN ('pg_catalog', 'information_schema')
        ORDER BY c.table_schema, c.table_name, c.ordinal_position;
        """;

    private const string ForeignKeysMetadataSql = """
        SELECT
            ns_child.nspname AS child_schema,
            cls_child.relname AS child_table,
            att_child.attname AS child_column,
            ns_parent.nspname AS ref_schema,
            cls_parent.relname AS ref_table,
            att_parent.attname AS ref_column,
            con.conname AS constraint_name
        FROM pg_catalog.pg_constraint con
        INNER JOIN pg_catalog.pg_class cls_child ON cls_child.oid = con.conrelid
        INNER JOIN pg_catalog.pg_namespace ns_child ON ns_child.oid = cls_child.relnamespace
        INNER JOIN pg_catalog.pg_class cls_parent ON cls_parent.oid = con.confrelid
        INNER JOIN pg_catalog.pg_namespace ns_parent ON ns_parent.oid = cls_parent.relnamespace
        INNER JOIN LATERAL unnest(con.conkey, con.confkey) WITH ORDINALITY AS k(child_attnum, parent_attnum, ord) ON TRUE
        INNER JOIN pg_catalog.pg_attribute att_child ON att_child.attrelid = con.conrelid AND att_child.attnum = k.child_attnum
        INNER JOIN pg_catalog.pg_attribute att_parent ON att_parent.attrelid = con.confrelid AND att_parent.attnum = k.parent_attnum
        WHERE con.contype = 'f'
          AND ns_child.nspname NOT IN ('pg_catalog', 'information_schema')
        ORDER BY ns_child.nspname, cls_child.relname, con.conname, k.ord;
        """;

    private const string IndexesMetadataSql = """
        SELECT
            ns.nspname AS schema_name,
            tbl.relname AS table_name,
            idx_cls.relname AS index_name,
            ix.indisunique AS is_unique,
            att.attname AS column_name,
            (k.ord > ix.indnkeyatts) AS is_included
        FROM pg_catalog.pg_index ix
        INNER JOIN pg_catalog.pg_class tbl ON tbl.oid = ix.indrelid
        INNER JOIN pg_catalog.pg_namespace ns ON ns.oid = tbl.relnamespace
        INNER JOIN pg_catalog.pg_class idx_cls ON idx_cls.oid = ix.indexrelid
        INNER JOIN LATERAL unnest(ix.indkey) WITH ORDINALITY AS k(attnum, ord) ON TRUE
        INNER JOIN pg_catalog.pg_attribute att ON att.attrelid = tbl.oid AND att.attnum = k.attnum
        WHERE NOT ix.indisprimary
          AND tbl.relkind = 'r'
          AND ns.nspname NOT IN ('pg_catalog', 'information_schema')
        ORDER BY ns.nspname, tbl.relname, idx_cls.relname, k.ord;
        """;

    public string ProviderName => "postgres";

    public static string BuildReadOnlyConnectionString(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("PostgreSQL connection string is required.", nameof(connectionString));
        }

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        const string readOnlyOption = "-c default_transaction_read_only=on";
        if (string.IsNullOrWhiteSpace(builder.Options))
        {
            builder.Options = readOnlyOption;
        }
        else if (!builder.Options.Contains("default_transaction_read_only=on", StringComparison.OrdinalIgnoreCase))
        {
            builder.Options = $"{builder.Options} {readOnlyOption}";
        }

        return builder.ConnectionString;
    }

    public static string BuildAggregateProfileQuery(TableSchema table)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table.Columns.Count == 0)
        {
            throw new ArgumentException("Table must contain at least one column.", nameof(table));
        }

        string quotedSchema = StrictIdentifierValidator.QuotePostgres(table.Schema);
        string quotedTable = StrictIdentifierValidator.QuotePostgres(table.Name);

        var sb = new StringBuilder(512);
        sb.Append("SELECT COUNT(*)::BIGINT AS \"__row_count\"");

        for (int i = 0; i < table.Columns.Count; i++)
        {
            ColumnSchema col = table.Columns[i];
            string quotedCol = StrictIdentifierValidator.QuotePostgres(col.Name);
            bool isText = IsTextType(col.DataType);

            sb.Append($", COUNT({quotedCol})::BIGINT AS \"__nn_{i}\"");
            sb.Append($", COUNT(DISTINCT {quotedCol})::BIGINT AS \"__dist_{i}\"");

            if (isText)
            {
                sb.Append($", MIN(CHAR_LENGTH({quotedCol}))::INT AS \"__minlen_{i}\"");
                sb.Append($", MAX(CHAR_LENGTH({quotedCol}))::INT AS \"__maxlen_{i}\"");
            }
            else
            {
                sb.Append($", NULL::INT AS \"__minlen_{i}\"");
                sb.Append($", NULL::INT AS \"__maxlen_{i}\"");
            }
        }

        sb.Append($" FROM {quotedSchema}.{quotedTable};");
        return sb.ToString();
    }

    public static string BuildFkMaxFrequencyQuery(string schema, string table, string fkColumn)
    {
        string qSchema = StrictIdentifierValidator.QuotePostgres(schema);
        string qTable = StrictIdentifierValidator.QuotePostgres(table);
        string qCol = StrictIdentifierValidator.QuotePostgres(fkColumn);

        return $"SELECT COALESCE(MAX(\"__cnt\"), 0)::BIGINT FROM (SELECT COUNT(*)::BIGINT AS \"__cnt\" FROM {qSchema}.{qTable} WHERE {qCol} IS NOT NULL GROUP BY {qCol}) AS \"__g\";";
    }

    public async Task<IReadOnlyList<TableSchema>> IntrospectAsync(
        string connectionString,
        bool includeAggregateProfile,
        bool includeInternalEtlTables = false,
        CancellationToken cancellationToken = default)
    {
        string readOnlyConnStr = BuildReadOnlyConnectionString(connectionString);

        await using var connection = new NpgsqlConnection(readOnlyConnStr);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using (var roCmd = new NpgsqlCommand(ReadOnlySessionSql, connection))
        {
            await roCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var tables = new Dictionary<string, TableAccumulator>(StringComparer.OrdinalIgnoreCase);

        await using (var colCmd = new NpgsqlCommand(ColumnsMetadataSql, connection))
        await using (NpgsqlDataReader reader = await colCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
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

        await using (var fkCmd = new NpgsqlCommand(ForeignKeysMetadataSql, connection))
        await using (NpgsqlDataReader reader = await fkCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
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

        await using (var ixCmd = new NpgsqlCommand(IndexesMetadataSql, connection))
        await using (NpgsqlDataReader reader = await ixCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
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
        NpgsqlConnection connection,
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

        await using (var cmd = new NpgsqlCommand(sql, connection))
        await using (NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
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
                await using var freqCmd = new NpgsqlCommand(freqSql, connection);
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
