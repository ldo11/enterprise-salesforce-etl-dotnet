namespace GuidewireSalesforceEtl.Core.Migration.Inventory;

/// <summary>
/// Infers likely foreign-key relationships from column names, primary keys, and covering indexes
/// when legacy schemas omit explicit SQL FOREIGN KEY constraints (tagged `source = "heuristic"`, `confidence &lt; 0.8`).
/// </summary>
public static class FkHeuristicInferrer
{
    public const int ParentSkewWarningThreshold = 10_000;

    private static readonly string[] TablePrefixes = ["gw_pc_", "crm_", "tbl_", "dim_", "fact_", "app_"];

    public static IReadOnlyList<TableSchema> InferMissingForeignKeys(IReadOnlyList<TableSchema> tables)
    {
        ArgumentNullException.ThrowIfNull(tables);

        if (tables.Count == 0)
        {
            return tables;
        }

        List<PkCandidate> pkCandidates = BuildPrimaryKeyCandidates(tables);
        var updatedTables = new List<TableSchema>(tables.Count);

        foreach (TableSchema table in tables)
        {
            var existingFkColumns = new HashSet<string>(
                table.ForeignKeys.Select(fk => fk.Column),
                StringComparer.OrdinalIgnoreCase);

            var indexedColumns = new HashSet<string>(
                table.Indexes.SelectMany(ix => ix.KeyColumns),
                StringComparer.OrdinalIgnoreCase);

            var singleTablePk = table.Columns.Count(c => c.IsPrimaryKey) == 1
                ? table.Columns.First(c => c.IsPrimaryKey).Name
                : null;

            var inferred = new List<ForeignKeySchema>(table.ForeignKeys);

            foreach (ColumnSchema column in table.Columns)
            {
                if (existingFkColumns.Contains(column.Name))
                {
                    continue;
                }

                if (singleTablePk is not null &&
                    string.Equals(column.Name, singleTablePk, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool isIndexed = indexedColumns.Contains(column.Name);
                ForeignKeySchema? match = TryMatchColumn(table, column, pkCandidates, isIndexed);
                if (match is not null)
                {
                    inferred.Add(match);
                    existingFkColumns.Add(column.Name);
                }
            }

            List<string> warnings = EvaluateTableWarnings(table, inferred);
            updatedTables.Add(table with
            {
                ForeignKeys = inferred,
                Warnings = warnings
            });
        }

        return updatedTables;
    }

    public static List<string> EvaluateTableWarnings(
        TableSchema table,
        IReadOnlyList<ForeignKeySchema>? foreignKeys = null)
    {
        ArgumentNullException.ThrowIfNull(table);

        var warnings = new List<string>(table.Warnings);
        IReadOnlyList<ForeignKeySchema> effectiveFks = foreignKeys ?? table.ForeignKeys;
        var fkColumnSet = new HashSet<string>(effectiveFks.Select(f => f.Column), StringComparer.OrdinalIgnoreCase);

        foreach (ColumnSchema col in table.Columns)
        {
            if (!string.IsNullOrWhiteSpace(col.Collation) &&
                IsNonUtf8LegacyCollation(col.Collation))
            {
                AddDistinctWarning(
                    warnings,
                    $"Column '{table.Schema}.{table.Name}.{col.Name}' uses non-UTF8 collation '{col.Collation}' (R-10 diacritic/encoding loss risk).");
            }

            if (col.Profile is not null &&
                fkColumnSet.Contains(col.Name) &&
                (col.Profile.RowCount > ParentSkewWarningThreshold ||
                 (col.Profile.MaxFrequency ?? 0) > ParentSkewWarningThreshold))
            {
                long nonNullRows = Math.Max(0, col.Profile.RowCount - col.Profile.NullCount);
                long distinctParents = Math.Max(1, col.Profile.DistinctCount);
                double avgChildrenPerParent = (double)nonNullRows / distinctParents;
                long maxChildren = col.Profile.MaxFrequency ?? (long)Math.Round(avgChildrenPerParent);
                if (maxChildren > ParentSkewWarningThreshold || avgChildrenPerParent > ParentSkewWarningThreshold)
                {
                    AddDistinctWarning(
                        warnings,
                        $"Parent-skew warning on FK '{table.Schema}.{table.Name}.{col.Name}': max/avg {maxChildren:N0} child rows/parent exceeds {ParentSkewWarningThreshold:N0} (R-06 Salesforce UNABLE_TO_LOCK_ROW risk; sort by parent key or use serial mode).");
                }
            }
        }

        return warnings;
    }

    private static ForeignKeySchema? TryMatchColumn(
        TableSchema sourceTable,
        ColumnSchema column,
        List<PkCandidate> pkCandidates,
        bool isIndexed)
    {
        string colName = column.Name;
        TypeFamily colFamily = ClassifyTypeFamily(column.DataType);
        if (colFamily == TypeFamily.Other)
        {
            return null;
        }

        // Rule 1: Exact PK column name match on a different table (e.g., ProducerCode -> gw_pc_producercode.ProducerCode),
        // provided the PK name is domain-specific (not generic "Id").
        if (!IsGenericIdName(colName))
        {
            List<PkCandidate> exactOtherMatches = pkCandidates
                .Where(pk =>
                    !IsSameTable(sourceTable, pk) &&
                    pk.Family == colFamily &&
                    string.Equals(pk.PkColumn.Name, colName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (exactOtherMatches.Count == 1)
            {
                PkCandidate target = exactOtherMatches[0];
                double confidence = isIndexed ? 0.78 : 0.75;
                return CreateHeuristicFk(colName, target, confidence);
            }
        }

        // Rule 2: Parent-prefixed column (e.g., ParentProducerCode -> ProducerCode, parent_org_id -> org_id).
        string? strippedParent = StripParentPrefix(colName);
        if (!string.IsNullOrEmpty(strippedParent) && !IsGenericIdName(strippedParent))
        {
            List<PkCandidate> parentOtherMatches = pkCandidates
                .Where(pk =>
                    !IsSameTable(sourceTable, pk) &&
                    pk.Family == colFamily &&
                    string.Equals(pk.PkColumn.Name, strippedParent, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (parentOtherMatches.Count == 1)
            {
                return CreateHeuristicFk(colName, parentOtherMatches[0], isIndexed ? 0.76 : 0.73);
            }

            List<PkCandidate> selfMatches = pkCandidates
                .Where(pk =>
                    IsSameTable(sourceTable, pk) &&
                    pk.Family == colFamily &&
                    string.Equals(pk.PkColumn.Name, strippedParent, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (selfMatches.Count == 1)
            {
                return CreateHeuristicFk(colName, selfMatches[0], isIndexed ? 0.74 : 0.71);
            }
        }

        // Rule 3: Entity stem + Id/Code match (e.g., organization_id / org_id -> crm_organizations.id or org_id,
        // parent_id -> self.id).
        if (string.Equals(colName, "parent_id", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(colName, "ParentId", StringComparison.OrdinalIgnoreCase))
        {
            PkCandidate? selfPk = pkCandidates.FirstOrDefault(pk =>
                IsSameTable(sourceTable, pk) &&
                pk.Family == colFamily &&
                IsGenericIdName(pk.PkColumn.Name));
            if (selfPk is not null)
            {
                return CreateHeuristicFk(colName, selfPk, isIndexed ? 0.73 : 0.70);
            }
        }

        string normalizedCol = NormalizeToken(strippedParent ?? colName);
        List<PkCandidate> stemMatches = pkCandidates
            .Where(pk =>
                (!IsSameTable(sourceTable, pk) || strippedParent is not null) &&
                pk.Family == colFamily &&
                pk.ExpectedFkTokens.Contains(normalizedCol))
            .ToList();

        if (stemMatches.Count == 1)
        {
            return CreateHeuristicFk(colName, stemMatches[0], isIndexed ? 0.74 : 0.70);
        }

        return null;
    }

    private static ForeignKeySchema CreateHeuristicFk(string columnName, PkCandidate target, double confidence) =>
        new(
            Column: columnName,
            RefSchema: target.Schema,
            RefTable: target.Table,
            RefColumn: target.PkColumn.Name,
            ConstraintName: null,
            Source: ForeignKeySchema.SourceHeuristic,
            Confidence: Math.Min(0.79, Math.Round(confidence, 2)));

    private static List<PkCandidate> BuildPrimaryKeyCandidates(IReadOnlyList<TableSchema> tables)
    {
        var result = new List<PkCandidate>();
        foreach (TableSchema table in tables)
        {
            List<ColumnSchema> pks = table.Columns.Where(c => c.IsPrimaryKey).ToList();
            if (pks.Count != 1)
            {
                continue;
            }

            ColumnSchema pk = pks[0];
            TypeFamily family = ClassifyTypeFamily(pk.DataType);
            if (family == TypeFamily.Other)
            {
                continue;
            }

            HashSet<string> tokens = BuildExpectedFkTokens(table.Name, pk.Name);
            result.Add(new PkCandidate(table.Schema, table.Name, pk, family, tokens));
        }

        return result;
    }

    private static HashSet<string> BuildExpectedFkTokens(string tableName, string pkName)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string stem = tableName;
        foreach (string prefix in TablePrefixes)
        {
            if (stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && stem.Length > prefix.Length)
            {
                stem = stem[prefix.Length..];
                break;
            }
        }

        string singular = Singularize(stem);
        string normSingular = NormalizeToken(singular);
        string normPk = NormalizeToken(pkName);

        if (!string.IsNullOrEmpty(normSingular))
        {
            tokens.Add(normSingular + "id");
            if (normPk.EndsWith("code", StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add(normSingular + "code");
            }
        }

        if (!IsGenericIdName(pkName))
        {
            tokens.Add(normPk);
        }

        if (normSingular.Equals("organization", StringComparison.OrdinalIgnoreCase))
        {
            tokens.Add("orgid");
        }

        return tokens;
    }

    private static string Singularize(string name)
    {
        if (name.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && name.Length > 3)
        {
            return name[..^3] + "y";
        }

        if (name.EndsWith("ses", StringComparison.OrdinalIgnoreCase) && name.Length > 3)
        {
            return name[..^2];
        }

        if (name.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith("ss", StringComparison.OrdinalIgnoreCase) &&
            name.Length > 1)
        {
            return name[..^1];
        }

        return name;
    }

    private static string? StripParentPrefix(string columnName)
    {
        if (columnName.StartsWith("parent_", StringComparison.OrdinalIgnoreCase) && columnName.Length > 7)
        {
            return columnName[7..];
        }

        if (columnName.StartsWith("Parent", StringComparison.Ordinal) &&
            columnName.Length > 6 &&
            char.IsUpper(columnName[6]))
        {
            return columnName[6..];
        }

        return null;
    }

    private static bool IsGenericIdName(string name) =>
        string.Equals(name, "id", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeToken(string value) =>
        new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static bool IsSameTable(TableSchema table, PkCandidate candidate) =>
        string.Equals(table.Schema, candidate.Schema, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(table.Name, candidate.Table, StringComparison.OrdinalIgnoreCase);

    private static TypeFamily ClassifyTypeFamily(string dataType)
    {
        if (string.IsNullOrWhiteSpace(dataType))
        {
            return TypeFamily.Other;
        }

        string upper = dataType.Trim().ToUpperInvariant();
        if (upper.Contains("CHAR", StringComparison.Ordinal) ||
            upper.Contains("TEXT", StringComparison.Ordinal) ||
            upper == "STRING")
        {
            return TypeFamily.Text;
        }

        if (upper is "INT" or "INTEGER" or "BIGINT" or "SMALLINT" or "TINYINT" or "SERIAL" or "BIGSERIAL" or "INT32" or "INT64")
        {
            return TypeFamily.Integer;
        }

        if (upper is "UUID" or "UNIQUEIDENTIFIER" or "GUID")
        {
            return TypeFamily.Uuid;
        }

        return TypeFamily.Other;
    }

    private static bool IsNonUtf8LegacyCollation(string collation) =>
        (collation.Contains("Latin1_General", StringComparison.OrdinalIgnoreCase) ||
         collation.Contains("SQL_Latin1_General", StringComparison.OrdinalIgnoreCase)) &&
        !collation.Contains("UTF8", StringComparison.OrdinalIgnoreCase);

    private static void AddDistinctWarning(List<string> warnings, string message)
    {
        if (!warnings.Contains(message, StringComparer.Ordinal))
        {
            warnings.Add(message);
        }
    }

    private enum TypeFamily
    {
        Other = 0,
        Text = 1,
        Integer = 2,
        Uuid = 3
    }

    private sealed record PkCandidate(
        string Schema,
        string Table,
        ColumnSchema PkColumn,
        TypeFamily Family,
        HashSet<string> ExpectedFkTokens);
}
