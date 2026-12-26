using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Security;

namespace GuidewireSalesforceEtl.Infrastructure.Scanning;

public sealed record MigrationScanRequest(
    string? SourceDirectory,
    IReadOnlyList<string> DdlFilePaths,
    string? DbProvider = null,
    string? ConnectionEnvironmentVariable = null,
    bool IncludeAggregateProfile = false,
    bool IncludeInternalEtlTables = false,
    DateTimeOffset? ScannedAtUtcOverride = null);

/// <summary>
/// Coordinates DDL scanning, codebase ORM/config-key scanning, read-only live DB introspection,
/// and confidence-scored FK heuristic inference into a single zero-PII <see cref="SchemaInventory"/>.
/// </summary>
public sealed class MigrationScannerService
{
    private readonly SqlDdlScanner _ddlScanner;
    private readonly CodebaseSchemaScanner _codebaseScanner;
    private readonly IReadOnlyDictionary<string, ISchemaIntrospector> _introspectors;

    public MigrationScannerService()
        : this(
            new SqlDdlScanner(),
            new CodebaseSchemaScanner(),
            [new SqlServerSchemaIntrospector(), new PostgresSchemaIntrospector()])
    {
    }

    public MigrationScannerService(
        SqlDdlScanner ddlScanner,
        CodebaseSchemaScanner codebaseScanner,
        IEnumerable<ISchemaIntrospector> introspectors)
    {
        _ddlScanner = ddlScanner ?? throw new ArgumentNullException(nameof(ddlScanner));
        _codebaseScanner = codebaseScanner ?? throw new ArgumentNullException(nameof(codebaseScanner));
        ArgumentNullException.ThrowIfNull(introspectors);

        var map = new Dictionary<string, ISchemaIntrospector>(StringComparer.OrdinalIgnoreCase);
        foreach (ISchemaIntrospector introspector in introspectors)
        {
            map[introspector.ProviderName] = introspector;
        }

        _introspectors = map;
    }

    public async Task<SchemaInventory> ScanAsync(
        MigrationScanRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        bool hasSourceDir = !string.IsNullOrWhiteSpace(request.SourceDirectory);
        bool hasDdl = request.DdlFilePaths is { Count: > 0 };
        bool hasLiveDb = !string.IsNullOrWhiteSpace(request.DbProvider);

        if (!hasSourceDir && !hasDdl && !hasLiveDb)
        {
            throw new ArgumentException(
                "At least one scan source (--source-dir, --ddl, or --db-provider) must be provided.",
                nameof(request));
        }

        var sourceKinds = new List<string>(3);
        var mergedTables = new Dictionary<string, TableSchema>(StringComparer.OrdinalIgnoreCase);
        var discoveredConfigKeys = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var globalWarnings = new List<string>();

        if (hasSourceDir)
        {
            sourceKinds.Add("codebase");
            CodebaseScanResult codeScan = _codebaseScanner.ScanDirectory(
                request.SourceDirectory!,
                request.IncludeInternalEtlTables);

            foreach (string key in codeScan.DiscoveredConfigKeys)
            {
                discoveredConfigKeys.Add(key);
            }

            foreach (TableSchema table in codeScan.Tables)
            {
                mergedTables[$"{table.Schema}.{table.Name}"] = table;
            }
        }

        if (hasDdl)
        {
            sourceKinds.Add("ddl");
            IReadOnlyList<TableSchema> ddlTables = _ddlScanner.ScanFiles(
                request.DdlFilePaths,
                defaultSchema: null,
                includeInternalEtlTables: request.IncludeInternalEtlTables);

            foreach (TableSchema ddlTable in ddlTables)
            {
                string key = $"{ddlTable.Schema}.{ddlTable.Name}";
                mergedTables[key] = mergedTables.TryGetValue(key, out TableSchema? existing)
                    ? MergeAuthoritativeWithSupplemental(authoritative: ddlTable, supplemental: existing)
                    : ddlTable;
            }
        }

        if (hasLiveDb)
        {
            string providerKey = request.DbProvider!.Trim().ToLowerInvariant() switch
            {
                "sqlserver" or "mssql" => "sqlserver",
                "postgres" or "postgresql" => "postgres",
                _ => throw new ArgumentException(
                    $"Unsupported --db-provider '{request.DbProvider}'. Supported v1 providers: sqlserver, postgres (MySQL/Oracle are documented extensions).")
            };

            if (string.IsNullOrWhiteSpace(request.ConnectionEnvironmentVariable) ||
                !StrictIdentifierValidator.IsValid(request.ConnectionEnvironmentVariable))
            {
                throw new ArgumentException(
                    "Live DB introspection requires a valid --connection-env <ENV_VAR> name (never pass raw connection strings on the CLI).");
            }

            string? connString = Environment.GetEnvironmentVariable(request.ConnectionEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(connString))
            {
                throw new InvalidOperationException(
                    $"Environment variable '{request.ConnectionEnvironmentVariable}' is not set or empty.");
            }

            if (!_introspectors.TryGetValue(providerKey, out ISchemaIntrospector? introspector))
            {
                throw new InvalidOperationException($"No schema introspector registered for provider '{providerKey}'.");
            }

            sourceKinds.Add(providerKey);
            IReadOnlyList<TableSchema> dbTables = await introspector.IntrospectAsync(
                connString,
                request.IncludeAggregateProfile,
                request.IncludeInternalEtlTables,
                cancellationToken).ConfigureAwait(false);

            foreach (TableSchema dbTable in dbTables)
            {
                string key = $"{dbTable.Schema}.{dbTable.Name}";
                mergedTables[key] = mergedTables.TryGetValue(key, out TableSchema? existing)
                    ? MergeAuthoritativeWithSupplemental(authoritative: dbTable, supplemental: existing)
                    : dbTable;
            }
        }
        else if (request.IncludeAggregateProfile)
        {
            globalWarnings.Add(
                "Sample-free aggregate profiling (--profile) requires live read-only DB introspection (--db-provider + --connection-env); skipped in offline DDL/codebase mode.");
        }

        List<TableSchema> orderedMerged = mergedTables.Values
            .OrderBy(t => t.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        IReadOnlyList<TableSchema> withInferredFks = FkHeuristicInferrer.InferMissingForeignKeys(orderedMerged);

        if (withInferredFks.Count == 0)
        {
            globalWarnings.Add("No tables were discovered from the specified scan inputs.");
        }

        return new SchemaInventory(
            SchemaVersion: SchemaInventory.CurrentSchemaVersion,
            ScannedAtUtc: request.ScannedAtUtcOverride ?? DateTimeOffset.UtcNow,
            SourceKind: string.Join('+', sourceKinds),
            Tables: withInferredFks,
            DiscoveredConfigKeys: discoveredConfigKeys.ToList(),
            Warnings: globalWarnings);
    }

    private static TableSchema MergeAuthoritativeWithSupplemental(
        TableSchema authoritative,
        TableSchema supplemental)
    {
        var fkList = new List<ForeignKeySchema>(authoritative.ForeignKeys);
        var existingFkCols = new HashSet<string>(fkList.Select(f => f.Column), StringComparer.OrdinalIgnoreCase);

        foreach (ForeignKeySchema suppFk in supplemental.ForeignKeys)
        {
            if (!existingFkCols.Contains(suppFk.Column))
            {
                fkList.Add(suppFk);
                existingFkCols.Add(suppFk.Column);
            }
        }

        var ixList = new List<IndexSchema>(authoritative.Indexes);
        var existingIxNames = new HashSet<string>(ixList.Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
        foreach (IndexSchema suppIx in supplemental.Indexes)
        {
            if (!existingIxNames.Contains(suppIx.Name))
            {
                ixList.Add(suppIx);
                existingIxNames.Add(suppIx.Name);
            }
        }

        List<string> combinedOrigins = authoritative.Origin
            .Split('+', StringSplitOptions.RemoveEmptyEntries)
            .Concat(supplemental.Origin.Split('+', StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<string> warnings = authoritative.Warnings
            .Concat(supplemental.Warnings)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return authoritative with
        {
            Origin = string.Join('+', combinedOrigins),
            ForeignKeys = fkList,
            Indexes = ixList,
            Warnings = warnings
        };
    }
}
