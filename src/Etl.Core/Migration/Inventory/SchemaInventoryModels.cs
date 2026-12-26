namespace GuidewireSalesforceEtl.Core.Migration.Inventory;

/// <summary>
/// Canonical zero-PII, zero-secret source schema inventory (`inventory.json` v1.0).
/// </summary>
public sealed record SchemaInventory(
    string SchemaVersion,
    DateTimeOffset ScannedAtUtc,
    string SourceKind,
    IReadOnlyList<TableSchema> Tables,
    IReadOnlyList<string> DiscoveredConfigKeys,
    IReadOnlyList<string> Warnings)
{
    public const string CurrentSchemaVersion = "1.0";
}

public sealed record TableSchema(
    string Schema,
    string Name,
    string Origin,
    IReadOnlyList<ColumnSchema> Columns,
    IReadOnlyList<ForeignKeySchema> ForeignKeys,
    IReadOnlyList<IndexSchema> Indexes,
    IReadOnlyList<string> Warnings);

public sealed record ColumnSchema(
    string Name,
    string DataType,
    int? MaxLength,
    int? NumericPrecision,
    int? NumericScale,
    string? Collation,
    bool Nullable,
    bool IsPrimaryKey,
    ColumnProfile? Profile = null);

/// <summary>
/// Sample-free aggregate statistics for a column. Never stores raw row values.
/// </summary>
public sealed record ColumnProfile(
    long RowCount,
    long NullCount,
    double NullRate,
    long DistinctCount,
    int? MinLength,
    int? MaxLength,
    long? MaxFrequency = null);

public sealed record ForeignKeySchema(
    string Column,
    string RefSchema,
    string RefTable,
    string RefColumn,
    string? ConstraintName,
    string Source,
    double Confidence)
{
    public const string SourceDbConstraint = "db_constraint";
    public const string SourceOrm = "orm";
    public const string SourceHeuristic = "heuristic";
}

public sealed record IndexSchema(
    string Name,
    bool IsUnique,
    IReadOnlyList<string> KeyColumns,
    IReadOnlyList<string> IncludedColumns);

public interface ISchemaIntrospector
{
    string ProviderName { get; }

    Task<IReadOnlyList<TableSchema>> IntrospectAsync(
        string connectionString,
        bool includeAggregateProfile,
        bool includeInternalEtlTables = false,
        CancellationToken cancellationToken = default);
}
