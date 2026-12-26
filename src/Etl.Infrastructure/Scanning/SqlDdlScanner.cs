using System.Globalization;
using System.Text;
using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Security;

namespace GuidewireSalesforceEtl.Infrastructure.Scanning;

/// <summary>
/// Deterministic, zero-regex-backtracking SQL DDL scanner supporting SQL Server and PostgreSQL
/// CREATE TABLE, PRIMARY KEY, FOREIGN KEY / REFERENCES, UNIQUE, ALTER TABLE ADD FOREIGN KEY,
/// and CREATE INDEX (with INCLUDE columns) in DDL-file-only mode.
/// All SQL string literals ('...') are scrubbed to empty literals before parsing so seed values,
/// emails, or passwords embedded in mixed SQL scripts can never enter schema artifacts.
/// </summary>
public sealed class SqlDdlScanner
{
    public IReadOnlyList<TableSchema> ScanFiles(
        IEnumerable<string> ddlFilePaths,
        string? defaultSchema = null,
        bool includeInternalEtlTables = false)
    {
        ArgumentNullException.ThrowIfNull(ddlFilePaths);

        var combinedTables = new Dictionary<string, MutableTable>(StringComparer.OrdinalIgnoreCase);

        foreach (string path in ddlFilePaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"DDL file not found: '{path}'.", path);
            }

            string sql = File.ReadAllText(path, Encoding.UTF8);
            IReadOnlyList<TableSchema> parsed = ScanDdlText(sql, defaultSchema, includeInternalEtlTables);
            foreach (TableSchema table in parsed)
            {
                string key = $"{table.Schema}.{table.Name}";
                combinedTables[key] = MutableTable.FromSchema(table);
            }
        }

        return combinedTables.Values
            .OrderBy(t => t.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(t => t.ToSchema())
            .ToList();
    }

    public IReadOnlyList<TableSchema> ScanDdlText(
        string ddlText,
        string? defaultSchema = null,
        bool includeInternalEtlTables = false)
    {
        if (string.IsNullOrWhiteSpace(ddlText))
        {
            return [];
        }

        string sanitizedSql = StripCommentsAndStringLiterals(ddlText);
        string resolvedDefaultSchema = string.IsNullOrWhiteSpace(defaultSchema)
            ? DetectDefaultSchema(sanitizedSql)
            : StrictIdentifierValidator.Validate(defaultSchema, nameof(defaultSchema));

        List<SqlToken> tokens = Tokenize(sanitizedSql);
        var tables = new Dictionary<string, MutableTable>(StringComparer.OrdinalIgnoreCase);

        ParseCreateTables(tokens, sanitizedSql, resolvedDefaultSchema, tables);
        ParseAlterTableForeignKeys(tokens, resolvedDefaultSchema, tables);
        ParseCreateIndexes(tokens, resolvedDefaultSchema, tables);

        return tables.Values
            .Where(t => includeInternalEtlTables || !StrictIdentifierValidator.IsInternalEtlOperationalTable(t.Name))
            .OrderBy(t => t.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(t => t.ToSchema())
            .ToList();
    }

    private static string DetectDefaultSchema(string sanitizedSql)
    {
        if (sanitizedSql.Contains("NVARCHAR", StringComparison.OrdinalIgnoreCase) ||
            sanitizedSql.Contains("DATETIME2", StringComparison.OrdinalIgnoreCase) ||
            sanitizedSql.Contains("NONCLUSTERED", StringComparison.OrdinalIgnoreCase) ||
            sanitizedSql.Contains("OBJECT_ID", StringComparison.OrdinalIgnoreCase))
        {
            return "dbo";
        }

        return "public";
    }

    /// <summary>
    /// Removes -- line comments, /* */ block comments, and scrubs '...' literal contents
    /// so raw data values inside SQL scripts are never retained in memory tokens.
    /// </summary>
    public static string StripCommentsAndStringLiterals(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        int i = 0;
        int n = sql.Length;

        while (i < n)
        {
            char c = sql[i];

            // Line comment: -- ...
            if (c == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                i += 2;
                while (i < n && sql[i] != '\n')
                {
                    i++;
                }

                sb.Append(' ');
                continue;
            }

            // Block comment: /* ... */
            if (c == '/' && i + 1 < n && sql[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < n && !(sql[i] == '*' && sql[i + 1] == '/'))
                {
                    if (sql[i] == '\n')
                    {
                        sb.Append('\n');
                    }

                    i++;
                }

                i = Math.Min(n, i + 2);
                sb.Append(' ');
                continue;
            }

            // Single-quoted SQL string literal (including N'...') -> scrub interior to ''
            if ((c == 'N' || c == 'n') && i + 1 < n && sql[i + 1] == '\'')
            {
                sb.Append("''");
                i += 2;
                while (i < n)
                {
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < n && sql[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            if (c == '\'')
            {
                sb.Append("''");
                i++;
                while (i < n)
                {
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < n && sql[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static void ParseCreateTables(
        List<SqlToken> tokens,
        string sanitizedSql,
        string defaultSchema,
        Dictionary<string, MutableTable> tables)
    {
        for (int i = 0; i < tokens.Count - 3; i++)
        {
            if (!tokens[i].IsWord("CREATE"))
            {
                continue;
            }

            int cursor = i + 1;
            if (cursor < tokens.Count && (tokens[cursor].IsWord("TEMP") || tokens[cursor].IsWord("TEMPORARY")))
            {
                continue;
            }

            if (cursor >= tokens.Count || !tokens[cursor].IsWord("TABLE"))
            {
                continue;
            }

            cursor++;
            if (cursor + 2 < tokens.Count &&
                tokens[cursor].IsWord("IF") &&
                tokens[cursor + 1].IsWord("NOT") &&
                tokens[cursor + 2].IsWord("EXISTS"))
            {
                cursor += 3;
            }

            if (!TryReadQualifiedIdentifier(tokens, ref cursor, defaultSchema, out string schema, out string tableName))
            {
                continue;
            }

            if (cursor >= tokens.Count || tokens[cursor].Text != "(")
            {
                continue;
            }

            int openParenTokenIdx = cursor;
            int closeParenTokenIdx = FindMatchingCloseParenToken(tokens, openParenTokenIdx);
            if (closeParenTokenIdx < 0)
            {
                continue;
            }

            int bodyStartChar = tokens[openParenTokenIdx].StartIndex + 1;
            int bodyEndChar = tokens[closeParenTokenIdx].StartIndex;
            string bodyText = sanitizedSql[bodyStartChar..bodyEndChar];

            var table = new MutableTable(schema, tableName, "ddl");
            ParseCreateTableBody(bodyText, defaultSchema, table);
            tables[$"{schema}.{tableName}"] = table;

            i = closeParenTokenIdx;
        }
    }

    private static void ParseCreateTableBody(string bodyText, string defaultSchema, MutableTable table)
    {
        List<string> clauses = SplitTopLevelCommas(bodyText);
        foreach (string rawClause in clauses)
        {
            string clause = rawClause.Trim();
            if (clause.Length == 0)
            {
                continue;
            }

            List<SqlToken> tokens = Tokenize(clause);
            if (tokens.Count == 0)
            {
                continue;
            }

            int cursor = 0;
            string? constraintName = null;

            if (tokens[cursor].IsWord("CONSTRAINT") && cursor + 1 < tokens.Count)
            {
                string rawConstraint = tokens[cursor + 1].Value;
                if (StrictIdentifierValidator.IsValid(rawConstraint))
                {
                    constraintName = rawConstraint;
                }

                cursor += 2;
            }

            if (cursor >= tokens.Count)
            {
                continue;
            }

            if (tokens[cursor].IsWord("PRIMARY") && cursor + 1 < tokens.Count && tokens[cursor + 1].IsWord("KEY"))
            {
                cursor += 2;
                SkipClusterKeywords(tokens, ref cursor);
                List<string> pkCols = ReadParenthesizedColumnList(tokens, ref cursor);
                foreach (string pkCol in pkCols)
                {
                    table.MarkPrimaryKey(pkCol);
                }

                continue;
            }

            if (tokens[cursor].IsWord("FOREIGN") && cursor + 1 < tokens.Count && tokens[cursor + 1].IsWord("KEY"))
            {
                cursor += 2;
                List<string> localCols = ReadParenthesizedColumnList(tokens, ref cursor);
                if (cursor < tokens.Count && tokens[cursor].IsWord("REFERENCES"))
                {
                    cursor++;
                    if (TryReadQualifiedIdentifier(tokens, ref cursor, defaultSchema, out string refSchema, out string refTable))
                    {
                        List<string> refCols = ReadParenthesizedColumnList(tokens, ref cursor);
                        if (localCols.Count > 0)
                        {
                            string refCol = refCols.Count > 0 ? refCols[0] : localCols[0];
                            table.AddForeignKey(new ForeignKeySchema(
                                Column: localCols[0],
                                RefSchema: refSchema,
                                RefTable: refTable,
                                RefColumn: refCol,
                                ConstraintName: constraintName,
                                Source: ForeignKeySchema.SourceDbConstraint,
                                Confidence: 1.0));
                        }
                    }
                }

                continue;
            }

            if (tokens[cursor].IsWord("UNIQUE"))
            {
                cursor++;
                SkipClusterKeywords(tokens, ref cursor);
                List<string> uqCols = ReadParenthesizedColumnList(tokens, ref cursor);
                if (uqCols.Count > 0)
                {
                    string ixName = constraintName ?? $"UQ_{table.Name}_{string.Join('_', uqCols)}";
                    table.AddIndex(new IndexSchema(ixName, IsUnique: true, KeyColumns: uqCols, IncludedColumns: []));
                }

                continue;
            }

            if (tokens[cursor].IsWord("CHECK") || tokens[cursor].IsWord("PERIOD") || tokens[cursor].IsWord("INDEX"))
            {
                continue;
            }

            // Otherwise: Column definition (always starts at token 0 when not a table constraint)
            ParseColumnClause(tokens, defaultSchema, table);
        }
    }

    private static void ParseColumnClause(List<SqlToken> tokens, string defaultSchema, MutableTable table)
    {
        if (tokens.Count < 2)
        {
            return;
        }

        string colName = tokens[0].Value;
        if (!StrictIdentifierValidator.IsValid(colName))
        {
            return;
        }

        int cursor = 1;
        string dataType = ReadDataTypeName(tokens, ref cursor);
        if (string.IsNullOrEmpty(dataType))
        {
            return;
        }

        int? maxLength = null;
        int? numericPrecision = null;
        int? numericScale = null;

        if (cursor < tokens.Count && tokens[cursor].Text == "(")
        {
            int closeIdx = FindMatchingCloseParenToken(tokens, cursor);
            if (closeIdx > cursor)
            {
                List<SqlToken> inner = tokens.GetRange(cursor + 1, closeIdx - cursor - 1);
                ApplyTypeParameters(dataType, inner, ref maxLength, ref numericPrecision, ref numericScale);
                cursor = closeIdx + 1;
            }
        }

        bool nullable = true;
        bool isPk = false;
        string? collation = null;
        string? inlineConstraintName = null;

        while (cursor < tokens.Count)
        {
            SqlToken tok = tokens[cursor];

            if (tok.Text == "(")
            {
                int closeIdx = FindMatchingCloseParenToken(tokens, cursor);
                cursor = closeIdx > cursor ? closeIdx + 1 : cursor + 1;
                continue;
            }

            if (tok.IsWord("CONSTRAINT") && cursor + 1 < tokens.Count)
            {
                string rawName = tokens[cursor + 1].Value;
                if (StrictIdentifierValidator.IsValid(rawName))
                {
                    inlineConstraintName = rawName;
                }

                cursor += 2;
                continue;
            }

            if (tok.IsWord("NOT") && cursor + 1 < tokens.Count && tokens[cursor + 1].IsWord("NULL"))
            {
                nullable = false;
                cursor += 2;
                continue;
            }

            if (tok.IsWord("PRIMARY") && cursor + 1 < tokens.Count && tokens[cursor + 1].IsWord("KEY"))
            {
                isPk = true;
                nullable = false;
                cursor += 2;
                SkipClusterKeywords(tokens, ref cursor);
                continue;
            }

            if (tok.IsWord("UNIQUE"))
            {
                string ixName = inlineConstraintName ?? $"UQ_{table.Name}_{colName}";
                table.AddIndex(new IndexSchema(ixName, IsUnique: true, KeyColumns: [colName], IncludedColumns: []));
                cursor++;
                continue;
            }

            if (tok.IsWord("COLLATE") && cursor + 1 < tokens.Count)
            {
                collation = tokens[cursor + 1].Value;
                cursor += 2;
                continue;
            }

            if (tok.IsWord("REFERENCES"))
            {
                cursor++;
                if (TryReadQualifiedIdentifier(tokens, ref cursor, defaultSchema, out string refSchema, out string refTable))
                {
                    List<string> refCols = ReadParenthesizedColumnList(tokens, ref cursor);
                    string refCol = refCols.Count > 0 ? refCols[0] : colName;
                    table.AddForeignKey(new ForeignKeySchema(
                        Column: colName,
                        RefSchema: refSchema,
                        RefTable: refTable,
                        RefColumn: refCol,
                        ConstraintName: inlineConstraintName,
                        Source: ForeignKeySchema.SourceDbConstraint,
                        Confidence: 1.0));
                }

                continue;
            }

            cursor++;
        }

        table.AddOrUpdateColumn(new ColumnSchema(
            Name: colName,
            DataType: dataType,
            MaxLength: maxLength,
            NumericPrecision: numericPrecision,
            NumericScale: numericScale,
            Collation: collation,
            Nullable: nullable,
            IsPrimaryKey: isPk));
    }

    private static void ParseAlterTableForeignKeys(
        List<SqlToken> tokens,
        string defaultSchema,
        Dictionary<string, MutableTable> tables)
    {
        for (int i = 0; i < tokens.Count - 6; i++)
        {
            if (!tokens[i].IsWord("ALTER") || !tokens[i + 1].IsWord("TABLE"))
            {
                continue;
            }

            int cursor = i + 2;
            if (cursor < tokens.Count && tokens[cursor].IsWord("ONLY"))
            {
                cursor++;
            }

            if (!TryReadQualifiedIdentifier(tokens, ref cursor, defaultSchema, out string schema, out string tableName))
            {
                continue;
            }

            if (!tables.TryGetValue($"{schema}.{tableName}", out MutableTable? table))
            {
                continue;
            }

            if (cursor >= tokens.Count || !tokens[cursor].IsWord("ADD"))
            {
                continue;
            }

            cursor++;
            string? constraintName = null;
            if (cursor + 1 < tokens.Count && tokens[cursor].IsWord("CONSTRAINT"))
            {
                string rawName = tokens[cursor + 1].Value;
                if (StrictIdentifierValidator.IsValid(rawName))
                {
                    constraintName = rawName;
                }

                cursor += 2;
            }

            if (cursor + 1 >= tokens.Count || !tokens[cursor].IsWord("FOREIGN") || !tokens[cursor + 1].IsWord("KEY"))
            {
                continue;
            }

            cursor += 2;
            List<string> localCols = ReadParenthesizedColumnList(tokens, ref cursor);
            if (cursor < tokens.Count && tokens[cursor].IsWord("REFERENCES"))
            {
                cursor++;
                if (TryReadQualifiedIdentifier(tokens, ref cursor, defaultSchema, out string refSchema, out string refTable))
                {
                    List<string> refCols = ReadParenthesizedColumnList(tokens, ref cursor);
                    if (localCols.Count > 0)
                    {
                        string refCol = refCols.Count > 0 ? refCols[0] : localCols[0];
                        table.AddForeignKey(new ForeignKeySchema(
                            Column: localCols[0],
                            RefSchema: refSchema,
                            RefTable: refTable,
                            RefColumn: refCol,
                            ConstraintName: constraintName,
                            Source: ForeignKeySchema.SourceDbConstraint,
                            Confidence: 1.0));
                    }
                }
            }

            i = cursor - 1;
        }
    }

    private static void ParseCreateIndexes(
        List<SqlToken> tokens,
        string defaultSchema,
        Dictionary<string, MutableTable> tables)
    {
        for (int i = 0; i < tokens.Count - 5; i++)
        {
            if (!tokens[i].IsWord("CREATE"))
            {
                continue;
            }

            int cursor = i + 1;
            bool isUnique = false;
            if (cursor < tokens.Count && tokens[cursor].IsWord("UNIQUE"))
            {
                isUnique = true;
                cursor++;
            }

            SkipClusterKeywords(tokens, ref cursor);

            if (cursor >= tokens.Count || !tokens[cursor].IsWord("INDEX"))
            {
                continue;
            }

            cursor++;
            if (cursor < tokens.Count && tokens[cursor].IsWord("CONCURRENTLY"))
            {
                cursor++;
            }

            if (cursor + 2 < tokens.Count &&
                tokens[cursor].IsWord("IF") &&
                tokens[cursor + 1].IsWord("NOT") &&
                tokens[cursor + 2].IsWord("EXISTS"))
            {
                cursor += 3;
            }

            if (cursor >= tokens.Count || !StrictIdentifierValidator.IsValid(tokens[cursor].Value))
            {
                continue;
            }

            string indexName = tokens[cursor].Value;
            cursor++;

            if (cursor >= tokens.Count || !tokens[cursor].IsWord("ON"))
            {
                continue;
            }

            cursor++;
            if (cursor < tokens.Count && tokens[cursor].IsWord("ONLY"))
            {
                cursor++;
            }

            if (!TryReadQualifiedIdentifier(tokens, ref cursor, defaultSchema, out string schema, out string tableName))
            {
                continue;
            }

            if (cursor + 1 < tokens.Count && tokens[cursor].IsWord("USING"))
            {
                cursor += 2;
            }

            List<string> keyCols = ReadParenthesizedColumnList(tokens, ref cursor);
            var includedCols = new List<string>();

            if (cursor < tokens.Count && tokens[cursor].IsWord("INCLUDE"))
            {
                cursor++;
                includedCols = ReadParenthesizedColumnList(tokens, ref cursor);
            }

            if (keyCols.Count > 0 && tables.TryGetValue($"{schema}.{tableName}", out MutableTable? table))
            {
                table.AddIndex(new IndexSchema(indexName, isUnique, keyCols, includedCols));
            }

            i = Math.Max(i, cursor - 1);
        }
    }

    private static string ReadDataTypeName(List<SqlToken> tokens, ref int cursor)
    {
        if (cursor >= tokens.Count || tokens[cursor].IsPunctuation)
        {
            return string.Empty;
        }

        string first = tokens[cursor].Value.ToUpperInvariant();
        cursor++;

        if (first == "CHARACTER" && cursor < tokens.Count && tokens[cursor].IsWord("VARYING"))
        {
            cursor++;
            return "VARCHAR";
        }

        if (first == "DOUBLE" && cursor < tokens.Count && tokens[cursor].IsWord("PRECISION"))
        {
            cursor++;
            return "DOUBLE PRECISION";
        }

        if ((first == "TIMESTAMP" || first == "TIME") &&
            cursor + 2 < tokens.Count &&
            (tokens[cursor].IsWord("WITH") || tokens[cursor].IsWord("WITHOUT")) &&
            tokens[cursor + 1].IsWord("TIME") &&
            tokens[cursor + 2].IsWord("ZONE"))
        {
            bool withTz = tokens[cursor].IsWord("WITH");
            cursor += 3;
            return first == "TIMESTAMP"
                ? (withTz ? "TIMESTAMPTZ" : "TIMESTAMP")
                : (withTz ? "TIMETZ" : "TIME");
        }

        return first;
    }

    private static void ApplyTypeParameters(
        string dataType,
        List<SqlToken> innerTokens,
        ref int? maxLength,
        ref int? numericPrecision,
        ref int? numericScale)
    {
        List<string> parts = innerTokens
            .Where(t => t.Text != ",")
            .Select(t => t.Value)
            .ToList();

        if (parts.Count == 1)
        {
            if (parts[0].Equals("MAX", StringComparison.OrdinalIgnoreCase))
            {
                maxLength = -1;
                return;
            }

            if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int singleVal))
            {
                if (dataType.Contains("CHAR", StringComparison.OrdinalIgnoreCase) ||
                    dataType.Contains("TEXT", StringComparison.OrdinalIgnoreCase) ||
                    dataType.Contains("BINARY", StringComparison.OrdinalIgnoreCase))
                {
                    maxLength = singleVal;
                }
                else if (dataType is "DECIMAL" or "NUMERIC")
                {
                    numericPrecision = singleVal;
                    numericScale = 0;
                }
            }
        }
        else if (parts.Count >= 2 &&
                 int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) &&
                 int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int s))
        {
            numericPrecision = p;
            numericScale = s;
        }
    }

    private static void SkipClusterKeywords(List<SqlToken> tokens, ref int cursor)
    {
        while (cursor < tokens.Count &&
               (tokens[cursor].IsWord("CLUSTERED") || tokens[cursor].IsWord("NONCLUSTERED")))
        {
            cursor++;
        }
    }

    private static bool TryReadQualifiedIdentifier(
        List<SqlToken> tokens,
        ref int cursor,
        string defaultSchema,
        out string schema,
        out string name)
    {
        schema = defaultSchema;
        name = string.Empty;

        if (cursor >= tokens.Count || tokens[cursor].IsPunctuation)
        {
            return false;
        }

        string first = tokens[cursor].Value;
        if (!StrictIdentifierValidator.IsValid(first))
        {
            return false;
        }

        cursor++;
        if (cursor + 1 < tokens.Count && tokens[cursor].Text == "." && !tokens[cursor + 1].IsPunctuation)
        {
            string second = tokens[cursor + 1].Value;
            if (!StrictIdentifierValidator.IsValid(second))
            {
                return false;
            }

            schema = first;
            name = second;
            cursor += 2;
            return true;
        }

        name = first;
        return true;
    }

    private static List<string> ReadParenthesizedColumnList(List<SqlToken> tokens, ref int cursor)
    {
        var cols = new List<string>();
        if (cursor >= tokens.Count || tokens[cursor].Text != "(")
        {
            return cols;
        }

        int closeIdx = FindMatchingCloseParenToken(tokens, cursor);
        if (closeIdx < 0)
        {
            return cols;
        }

        bool expectColumn = true;
        for (int i = cursor + 1; i < closeIdx; i++)
        {
            SqlToken tok = tokens[i];
            if (tok.Text == ",")
            {
                expectColumn = true;
                continue;
            }

            if (expectColumn && !tok.IsPunctuation && StrictIdentifierValidator.IsValid(tok.Value))
            {
                cols.Add(tok.Value);
                expectColumn = false;
            }
        }

        cursor = closeIdx + 1;
        return cols;
    }

    private static int FindMatchingCloseParenToken(List<SqlToken> tokens, int openIdx)
    {
        int depth = 0;
        for (int i = openIdx; i < tokens.Count; i++)
        {
            if (tokens[i].Text == "(")
            {
                depth++;
            }
            else if (tokens[i].Text == ")")
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static List<string> SplitTopLevelCommas(string text)
    {
        var parts = new List<string>();
        int depth = 0;
        int start = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (c == ',' && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }

        if (start < text.Length)
        {
            parts.Add(text[start..]);
        }

        return parts;
    }

    private static List<SqlToken> Tokenize(string sql)
    {
        var tokens = new List<SqlToken>(256);
        int i = 0;
        int n = sql.Length;

        while (i < n)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Bracket-quoted identifier: [Identifier]
            if (c == '[')
            {
                int start = i;
                i++;
                var sb = new StringBuilder();
                while (i < n && sql[i] != ']')
                {
                    sb.Append(sql[i]);
                    i++;
                }

                if (i < n && sql[i] == ']')
                {
                    i++;
                }

                tokens.Add(new SqlToken(sql[start..i], sb.ToString(), start, IsPunctuation: false));
                continue;
            }

            // Double-quoted identifier: "identifier"
            if (c == '"')
            {
                int start = i;
                i++;
                var sb = new StringBuilder();
                while (i < n && sql[i] != '"')
                {
                    sb.Append(sql[i]);
                    i++;
                }

                if (i < n && sql[i] == '"')
                {
                    i++;
                }

                tokens.Add(new SqlToken(sql[start..i], sb.ToString(), start, IsPunctuation: false));
                continue;
            }

            // Single-character punctuation
            if (c is '(' or ')' or ',' or ';' or '.')
            {
                string punct = c.ToString();
                tokens.Add(new SqlToken(punct, punct, i, IsPunctuation: true));
                i++;
                continue;
            }

            // Word / number / operator token
            int wordStart = i;
            while (i < n && !char.IsWhiteSpace(sql[i]) && sql[i] is not ('(' or ')' or ',' or ';' or '.' or '[' or '"'))
            {
                i++;
            }

            string word = sql[wordStart..i];
            tokens.Add(new SqlToken(word, word, wordStart, IsPunctuation: false));
        }

        return tokens;
    }

    private readonly record struct SqlToken(string Text, string Value, int StartIndex, bool IsPunctuation)
    {
        public bool IsWord(string expected) =>
            !IsPunctuation && Value.Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class MutableTable(string schema, string name, string origin)
    {
        private readonly List<ColumnSchema> _columns = [];
        private readonly List<ForeignKeySchema> _foreignKeys = [];
        private readonly List<IndexSchema> _indexes = [];
        private readonly List<string> _warnings = [];

        public string Schema { get; } = schema;

        public string Name { get; } = name;

        public string Origin { get; } = origin;

        public static MutableTable FromSchema(TableSchema schema)
        {
            var mutable = new MutableTable(schema.Schema, schema.Name, schema.Origin);
            mutable._columns.AddRange(schema.Columns);
            mutable._foreignKeys.AddRange(schema.ForeignKeys);
            mutable._indexes.AddRange(schema.Indexes);
            mutable._warnings.AddRange(schema.Warnings);
            return mutable;
        }

        public void AddOrUpdateColumn(ColumnSchema column)
        {
            int idx = _columns.FindIndex(c => c.Name.Equals(column.Name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _columns[idx] = column;
            }
            else
            {
                _columns.Add(column);
            }
        }

        public void MarkPrimaryKey(string columnName)
        {
            int idx = _columns.FindIndex(c => c.Name.Equals(columnName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _columns[idx] = _columns[idx] with { IsPrimaryKey = true, Nullable = false };
            }
        }

        public void AddForeignKey(ForeignKeySchema fk)
        {
            bool exists = _foreignKeys.Any(existing =>
                existing.Column.Equals(fk.Column, StringComparison.OrdinalIgnoreCase) &&
                existing.RefSchema.Equals(fk.RefSchema, StringComparison.OrdinalIgnoreCase) &&
                existing.RefTable.Equals(fk.RefTable, StringComparison.OrdinalIgnoreCase));

            if (!exists)
            {
                _foreignKeys.Add(fk);
            }
        }

        public void AddIndex(IndexSchema index)
        {
            int idx = _indexes.FindIndex(existing => existing.Name.Equals(index.Name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _indexes[idx] = index;
            }
            else
            {
                _indexes.Add(index);
            }
        }

        public TableSchema ToSchema()
        {
            var initial = new TableSchema(Schema, Name, Origin, _columns, _foreignKeys, _indexes, _warnings);
            List<string> evaluatedWarnings = FkHeuristicInferrer.EvaluateTableWarnings(initial);
            return initial with { Warnings = evaluatedWarnings };
        }
    }
}
