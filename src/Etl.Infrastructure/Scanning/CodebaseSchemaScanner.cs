using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Security;

namespace GuidewireSalesforceEtl.Infrastructure.Scanning;

public sealed record CodebaseScanResult(
    IReadOnlyList<TableSchema> Tables,
    IReadOnlyList<string> DiscoveredConfigKeys);

/// <summary>
/// Scans C# entity/ORM models and configuration files inside a source directory.
/// Privacy &amp; security guarantees:
///   - Never opens .env*, *secret*, *.pem, *.pfx, or *.key files.
///   - Extracts JSON property key names ONLY from appsettings*.json (never reads scalar values).
///   - Discovers EF Core [Table], [Key], [ForeignKey], [MaxLength], DbSet&lt;T&gt;, and XML-documented ODS records.
/// </summary>
public sealed class CodebaseSchemaScanner
{
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".github",
        ".agents",
        ".vs",
        ".vscode",
        ".migration-state",
        "migration-work",
        "bin",
        "obj",
        "node_modules",
        "quality",
        "tests",
        "TestResults"
    };

    private static readonly Regex DbSetPropertyRegex = new(
        @"DbSet<\s*(?<entity>[A-Za-z_][A-Za-z0-9_]*)\s*>\s+(?<tableProp>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex TableAttributeRegex = new(
        @"\[Table\(\s*""(?<table>[A-Za-z_][A-Za-z0-9_]*)""(?:\s*,\s*Schema\s*=\s*""(?<schema>[A-Za-z_][A-Za-z0-9_]*)"")?\s*\)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex SummaryTableRefRegex = new(
        @"///[^\n]*?\bfrom\s+(?<schema>[A-Za-z_][A-Za-z0-9_]*)\.(?<table>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex TypeDeclarationRegex = new(
        @"public\s+(?:sealed\s+|partial\s+)*(?<kind>record|class)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex AutoPropertyRegex = new(
        @"public\s+(?:required\s+|virtual\s+)*(?<type>[A-Za-z_][A-Za-z0-9_<>?]*)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\{\s*get;",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex MaxLengthAttrRegex = new(
        @"\[(?:MaxLength|StringLength)\(\s*(?<len>\d+)\s*\)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex ColumnAttrRegex = new(
        @"\[Column\(\s*""(?<col>[A-Za-z_][A-Za-z0-9_]*)""\s*\)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex ForeignKeyAttrRegex = new(
        @"\[ForeignKey\(\s*(?:nameof\(\s*(?<target>[A-Za-z_][A-Za-z0-9_]*)\s*\)|""(?<target>[A-Za-z_][A-Za-z0-9_]*)"")\s*\)\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    public CodebaseScanResult ScanDirectory(
        string sourceDirectory,
        bool includeInternalEtlTables = false)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory))
        {
            throw new ArgumentException("Source directory cannot be empty.", nameof(sourceDirectory));
        }

        if (!Directory.Exists(sourceDirectory))
        {
            throw new DirectoryNotFoundException($"Source directory not found: '{sourceDirectory}'.");
        }

        var csFiles = new List<string>();
        var configFiles = new List<string>();
        CollectCandidateFiles(sourceDirectory, csFiles, configFiles);

        var configKeys = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string cfgPath in configFiles)
        {
            ExtractJsonKeyNamesOnly(cfgPath, configKeys);
        }

        var dbSetMappings = new Dictionary<string, string>(StringComparer.Ordinal);
        var csContents = new List<(string Path, string Content)>(csFiles.Count);

        foreach (string csPath in csFiles)
        {
            string content = File.ReadAllText(csPath, Encoding.UTF8);
            csContents.Add((csPath, content));

            foreach (Match match in DbSetPropertyRegex.Matches(content))
            {
                string entityName = match.Groups["entity"].Value;
                string tableProp = match.Groups["tableProp"].Value;
                if (StrictIdentifierValidator.IsValid(tableProp))
                {
                    dbSetMappings.TryAdd(entityName, tableProp);
                }
            }
        }

        var discoveredEntities = new List<DiscoveredEntity>();
        foreach ((_, string content) in csContents)
        {
            discoveredEntities.AddRange(ExtractEntitiesFromFile(content, dbSetMappings));
        }

        var entityByTypeName = discoveredEntities
            .GroupBy(e => e.TypeName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var tables = new Dictionary<string, TableSchema>(StringComparer.OrdinalIgnoreCase);
        foreach (DiscoveredEntity entity in discoveredEntities)
        {
            if (!includeInternalEtlTables && StrictIdentifierValidator.IsInternalEtlOperationalTable(entity.TableName))
            {
                continue;
            }

            List<ForeignKeySchema> ormFks = ResolveOrmForeignKeys(entity, entityByTypeName);
            var schema = new TableSchema(
                Schema: entity.Schema,
                Name: entity.TableName,
                Origin: "codebase",
                Columns: entity.Columns,
                ForeignKeys: ormFks,
                Indexes: [],
                Warnings: []);

            tables[$"{entity.Schema}.{entity.TableName}"] = schema;
        }

        List<TableSchema> orderedTables = tables.Values
            .OrderBy(t => t.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new CodebaseScanResult(orderedTables, configKeys.ToList());
    }

    private static void CollectCandidateFiles(
        string currentDir,
        List<string> csFiles,
        List<string> configFiles)
    {
        foreach (string filePath in Directory.EnumerateFiles(currentDir))
        {
            string fileName = Path.GetFileName(filePath);
            if (IsForbiddenSecretFileName(fileName))
            {
                continue;
            }

            if (fileName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                csFiles.Add(filePath);
            }
            else if (fileName.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) &&
                     fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                configFiles.Add(filePath);
            }
        }

        foreach (string subDir in Directory.EnumerateDirectories(currentDir))
        {
            string dirName = Path.GetFileName(subDir);
            if (ExcludedDirectories.Contains(dirName) || dirName.StartsWith('.'))
            {
                continue;
            }

            CollectCandidateFiles(subDir, csFiles, configFiles);
        }
    }

    private static bool IsForbiddenSecretFileName(string fileName)
    {
        if (fileName.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string lower = fileName.ToLowerInvariant();
        return lower.Contains("secret", StringComparison.Ordinal) ||
               lower.EndsWith(".pem", StringComparison.Ordinal) ||
               lower.EndsWith(".pfx", StringComparison.Ordinal) ||
               lower.EndsWith(".key", StringComparison.Ordinal) ||
               lower.EndsWith(".p12", StringComparison.Ordinal);
    }

    private static void ExtractJsonKeyNamesOnly(string jsonPath, SortedSet<string> keys)
    {
        try
        {
            using FileStream stream = File.OpenRead(jsonPath);
            using JsonDocument doc = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                WalkJsonKeysOnly(doc.RootElement, prefix: string.Empty, keys);
            }
        }
        catch (JsonException)
        {
            // Malformed developer config JSON is ignored safely without echoing raw file content.
        }
    }

    private static void WalkJsonKeysOnly(JsonElement obj, string prefix, SortedSet<string> keys)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            string propName = prop.Name.Trim();
            if (propName.Length == 0 ||
                propName.Contains('=', StringComparison.Ordinal) ||
                StrictIdentifierValidator.ContainsSecretValuePattern(propName))
            {
                continue;
            }

            string path = string.IsNullOrEmpty(prefix) ? propName : $"{prefix}:{propName}";
            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                WalkJsonKeysOnly(prop.Value, path, keys);
            }
            else
            {
                // Intentionally NEVER inspect prop.Value scalar text/numbers/arrays.
                keys.Add(path);
            }
        }
    }

    private static List<DiscoveredEntity> ExtractEntitiesFromFile(
        string content,
        IReadOnlyDictionary<string, string> dbSetMappings)
    {
        var results = new List<DiscoveredEntity>();
        MatchCollection typeMatches = TypeDeclarationRegex.Matches(content);

        foreach (Match match in typeMatches)
        {
            string kind = match.Groups["kind"].Value;
            string typeName = match.Groups["name"].Value;

            int headerWindowStart = Math.Max(0, match.Index - 320);
            string precedingHeader = content[headerWindowStart..match.Index];
            int prevBoundary = Math.Max(
                precedingHeader.LastIndexOf('}'),
                precedingHeader.LastIndexOf(';'));
            if (prevBoundary >= 0 && prevBoundary + 1 < precedingHeader.Length)
            {
                precedingHeader = precedingHeader[(prevBoundary + 1)..];
            }

            string? resolvedSchema = null;
            string? resolvedTable = null;

            Match tableAttr = TableAttributeRegex.Match(precedingHeader);
            if (tableAttr.Success)
            {
                resolvedTable = tableAttr.Groups["table"].Value;
                resolvedSchema = tableAttr.Groups["schema"].Success && !string.IsNullOrWhiteSpace(tableAttr.Groups["schema"].Value)
                    ? tableAttr.Groups["schema"].Value
                    : "dbo";
            }
            else
            {
                Match summaryRef = SummaryTableRefRegex.Match(precedingHeader);
                if (summaryRef.Success)
                {
                    resolvedSchema = summaryRef.Groups["schema"].Value;
                    resolvedTable = summaryRef.Groups["table"].Value;
                }
                else if (dbSetMappings.TryGetValue(typeName, out string? dbSetTable))
                {
                    resolvedSchema = "dbo";
                    resolvedTable = dbSetTable;
                }
            }

            if (string.IsNullOrWhiteSpace(resolvedTable) ||
                string.IsNullOrWhiteSpace(resolvedSchema) ||
                !StrictIdentifierValidator.IsValid(resolvedTable) ||
                !StrictIdentifierValidator.IsValid(resolvedSchema))
            {
                continue;
            }

            int afterNameIdx = match.Index + match.Length;
            var columns = new List<ColumnSchema>();
            var fkHints = new List<OrmFkHint>();

            if (kind.Equals("record", StringComparison.Ordinal) &&
                TryExtractPositionalRecordColumns(content, afterNameIdx, out List<ColumnSchema> recordCols))
            {
                columns.AddRange(recordCols);
            }

            if (TryExtractClassBodyBlock(content, afterNameIdx, out string bodyBlock))
            {
                ExtractBodyProperties(bodyBlock, columns, fkHints);
            }

            if (columns.Count == 0)
            {
                continue;
            }

            EnsurePrimaryKeySelected(typeName, columns);
            results.Add(new DiscoveredEntity(typeName, resolvedSchema, resolvedTable, columns, fkHints));
        }

        return results;
    }

    private static bool TryExtractPositionalRecordColumns(
        string content,
        int startIndex,
        out List<ColumnSchema> columns)
    {
        columns = [];
        int i = startIndex;
        while (i < content.Length && char.IsWhiteSpace(content[i]))
        {
            i++;
        }

        if (i >= content.Length || content[i] != '(')
        {
            return false;
        }

        int depth = 0;
        int openIdx = i;
        int closeIdx = -1;
        for (; i < content.Length; i++)
        {
            if (content[i] == '(')
            {
                depth++;
            }
            else if (content[i] == ')')
            {
                depth--;
                if (depth == 0)
                {
                    closeIdx = i;
                    break;
                }
            }
        }

        if (closeIdx <= openIdx)
        {
            return false;
        }

        string paramList = content[(openIdx + 1)..closeIdx];
        string[] rawParams = paramList.Split(',', StringSplitOptions.RemoveEmptyEntries);
        foreach (string rawParam in rawParams)
        {
            string trimmed = rawParam.Trim();
            int eqIdx = trimmed.IndexOf('=');
            if (eqIdx > 0)
            {
                trimmed = trimmed[..eqIdx].Trim();
            }

            bool hasKeyAttr = trimmed.Contains("[property: Key]", StringComparison.Ordinal) ||
                              trimmed.Contains("[Key]", StringComparison.Ordinal);

            int lastBracket = trimmed.LastIndexOf(']');
            if (lastBracket >= 0 && lastBracket + 1 < trimmed.Length)
            {
                trimmed = trimmed[(lastBracket + 1)..].Trim();
            }

            string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            string clrType = parts[^2];
            string propName = parts[^1];
            if (!StrictIdentifierValidator.IsValid(propName) ||
                !TryMapClrType(clrType, out string sqlType, out bool isNullable))
            {
                continue;
            }

            columns.Add(new ColumnSchema(
                Name: propName,
                DataType: sqlType,
                MaxLength: null,
                NumericPrecision: sqlType == "DECIMAL" ? 18 : null,
                NumericScale: sqlType == "DECIMAL" ? 2 : null,
                Collation: null,
                Nullable: !hasKeyAttr && isNullable,
                IsPrimaryKey: hasKeyAttr));
        }

        return columns.Count > 0;
    }

    private static bool TryExtractClassBodyBlock(string content, int startIndex, out string bodyBlock)
    {
        bodyBlock = string.Empty;
        int i = startIndex;
        while (i < content.Length && content[i] != '{' && content[i] != ';')
        {
            i++;
        }

        if (i >= content.Length || content[i] != '{')
        {
            return false;
        }

        int openBrace = i;
        int depth = 0;
        for (; i < content.Length; i++)
        {
            if (content[i] == '{')
            {
                depth++;
            }
            else if (content[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    bodyBlock = content[(openBrace + 1)..i];
                    return true;
                }
            }
        }

        return false;
    }

    private static void ExtractBodyProperties(
        string bodyBlock,
        List<ColumnSchema> columns,
        List<OrmFkHint> fkHints)
    {
        var navTypeByPropName = new Dictionary<string, string>(StringComparer.Ordinal);
        var fkAttrByPropName = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match propMatch in AutoPropertyRegex.Matches(bodyBlock))
        {
            string rawClrType = propMatch.Groups["type"].Value;
            string propName = propMatch.Groups["name"].Value;

            int attrWindowStart = Math.Max(0, propMatch.Index - 220);
            string attrBlock = bodyBlock[attrWindowStart..propMatch.Index];
            int prevBrace = attrBlock.LastIndexOf('}');
            int prevSemi = attrBlock.LastIndexOf(';');
            int cut = Math.Max(prevBrace, prevSemi);
            if (cut >= 0 && cut + 1 < attrBlock.Length)
            {
                attrBlock = attrBlock[(cut + 1)..];
            }

            Match fkMatch = ForeignKeyAttrRegex.Match(attrBlock);
            if (fkMatch.Success)
            {
                fkAttrByPropName[propName] = fkMatch.Groups["target"].Value;
            }

            if (!TryMapClrType(rawClrType, out string sqlType, out bool isNullable))
            {
                string cleanNavType = rawClrType.TrimEnd('?');
                if (!cleanNavType.Contains('<', StringComparison.Ordinal) && StrictIdentifierValidator.IsValid(cleanNavType))
                {
                    navTypeByPropName[propName] = cleanNavType;
                }

                continue;
            }

            Match colAttr = ColumnAttrRegex.Match(attrBlock);
            string colName = colAttr.Success ? colAttr.Groups["col"].Value : propName;
            if (!StrictIdentifierValidator.IsValid(colName))
            {
                continue;
            }

            bool isKey = attrBlock.Contains("[Key]", StringComparison.Ordinal);
            bool isRequired = attrBlock.Contains("[Required]", StringComparison.Ordinal);
            int? maxLen = null;
            Match lenMatch = MaxLengthAttrRegex.Match(attrBlock);
            if (lenMatch.Success && int.TryParse(lenMatch.Groups["len"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLen))
            {
                maxLen = parsedLen;
            }

            columns.Add(new ColumnSchema(
                Name: colName,
                DataType: sqlType,
                MaxLength: maxLen,
                NumericPrecision: sqlType == "DECIMAL" ? 18 : null,
                NumericScale: sqlType == "DECIMAL" ? 2 : null,
                Collation: null,
                Nullable: !isKey && !isRequired && isNullable,
                IsPrimaryKey: isKey));
        }

        // Pair [ForeignKey] attributes on scalar FK properties or navigation properties
        foreach ((string annotatedProp, string targetProp) in fkAttrByPropName)
        {
            if (navTypeByPropName.TryGetValue(annotatedProp, out string? navEntityType))
            {
                // [ForeignKey(nameof(AccountId))] public Account? Account { get; set; }
                fkHints.Add(new OrmFkHint(FkColumnName: targetProp, TargetEntityTypeName: navEntityType));
            }
            else if (navTypeByPropName.TryGetValue(targetProp, out string? targetNavEntityType))
            {
                // [ForeignKey(nameof(Account))] public string AccountId { get; set; }
                fkHints.Add(new OrmFkHint(FkColumnName: annotatedProp, TargetEntityTypeName: targetNavEntityType));
            }
        }
    }

    private static List<ForeignKeySchema> ResolveOrmForeignKeys(
        DiscoveredEntity entity,
        IReadOnlyDictionary<string, DiscoveredEntity> entityByTypeName)
    {
        var fks = new List<ForeignKeySchema>();
        foreach (OrmFkHint hint in entity.FkHints)
        {
            if (!entityByTypeName.TryGetValue(hint.TargetEntityTypeName, out DiscoveredEntity? targetEntity))
            {
                continue;
            }

            ColumnSchema? localCol = entity.Columns.FirstOrDefault(
                c => c.Name.Equals(hint.FkColumnName, StringComparison.OrdinalIgnoreCase));
            ColumnSchema? targetPk = targetEntity.Columns.FirstOrDefault(c => c.IsPrimaryKey);
            if (localCol is null || targetPk is null)
            {
                continue;
            }

            fks.Add(new ForeignKeySchema(
                Column: localCol.Name,
                RefSchema: targetEntity.Schema,
                RefTable: targetEntity.TableName,
                RefColumn: targetPk.Name,
                ConstraintName: null,
                Source: ForeignKeySchema.SourceOrm,
                Confidence: 0.95));
        }

        return fks;
    }

    private static void EnsurePrimaryKeySelected(string typeName, List<ColumnSchema> columns)
    {
        if (columns.Any(c => c.IsPrimaryKey))
        {
            return;
        }

        int pkIndex = columns.FindIndex(c => c.Name.Equals("Id", StringComparison.OrdinalIgnoreCase));
        if (pkIndex < 0)
        {
            string stem = typeName.StartsWith("Gw", StringComparison.Ordinal) && typeName.Length > 2
                ? typeName[2..]
                : typeName;

            pkIndex = columns.FindIndex(c =>
                c.Name.Equals(stem + "Id", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Equals(stem, StringComparison.OrdinalIgnoreCase));
        }

        if (pkIndex < 0 && columns.Count > 0)
        {
            ColumnSchema first = columns[0];
            if (first.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase) ||
                first.Name.EndsWith("Code", StringComparison.OrdinalIgnoreCase) ||
                first.Name.EndsWith("Number", StringComparison.OrdinalIgnoreCase))
            {
                pkIndex = 0;
            }
        }

        if (pkIndex >= 0)
        {
            columns[pkIndex] = columns[pkIndex] with { IsPrimaryKey = true, Nullable = false };
        }
    }

    private static bool TryMapClrType(string rawClrType, out string sqlType, out bool isNullable)
    {
        isNullable = rawClrType.EndsWith('?');
        string clean = rawClrType.TrimEnd('?');

        sqlType = clean switch
        {
            "string" or "String" => "NVARCHAR",
            "int" or "Int32" => "INT",
            "long" or "Int64" => "BIGINT",
            "short" or "Int16" => "SMALLINT",
            "byte" or "Byte" => "TINYINT",
            "decimal" or "Decimal" => "DECIMAL",
            "double" or "Double" or "float" or "Single" => "FLOAT",
            "bool" or "Boolean" => "BIT",
            "DateOnly" => "DATE",
            "DateTime" or "DateTimeOffset" => "DATETIME2",
            "Guid" => "UNIQUEIDENTIFIER",
            _ => string.Empty
        };

        return sqlType.Length > 0;
    }

    private sealed record OrmFkHint(string FkColumnName, string TargetEntityTypeName);

    private sealed record DiscoveredEntity(
        string TypeName,
        string Schema,
        string TableName,
        List<ColumnSchema> Columns,
        List<OrmFkHint> FkHints);
}
