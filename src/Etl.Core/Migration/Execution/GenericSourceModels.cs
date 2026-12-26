using System.Globalization;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Migration.Mapping;
using GuidewireSalesforceEtl.Core.Models;

namespace GuidewireSalesforceEtl.Core.Migration.Execution;

/// <summary>
/// Case-insensitive row representation streamed by generic SQL Server, PostgreSQL, and in-memory readers.
/// </summary>
public sealed class SourceRow
{
    private readonly Dictionary<string, object?> _values;

    public SourceRow(IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _values = new Dictionary<string, object?>(values.Count, StringComparer.OrdinalIgnoreCase);
        foreach ((string k, object? v) in values)
        {
            _values[k] = v is DBNull ? null : v;
        }
    }

    public IReadOnlyDictionary<string, object?> Values => _values;

    public object? GetValue(string columnName) =>
        _values.TryGetValue(columnName, out object? val) ? val : null;

    public string? GetRawString(string columnName)
    {
        object? raw = GetValue(columnName);
        if (raw is null)
        {
            return null;
        }

        return raw switch
        {
            string s => s,
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => raw.ToString()
        };
    }

    public bool TryGetWatermarkUtc(string columnName, TimeZoneInfo sourceTimeZone, out DateTime utcValue)
    {
        utcValue = DateTime.MinValue;
        object? raw = GetValue(columnName);
        if (raw is null)
        {
            return false;
        }

        switch (raw)
        {
            case DateTime dt:
                utcValue = ConvertDateTimeToUtc(dt, sourceTimeZone);
                return true;
            case DateTimeOffset dto:
                utcValue = dto.UtcDateTime;
                return true;
            case DateOnly d:
                utcValue = d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
                return true;
            case string s when DateTimeOffset.TryParse(
                s,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsedDto):
                utcValue = parsedDto.UtcDateTime;
                return true;
            default:
                return false;
        }
    }

    public static DateTime ConvertDateTimeToUtc(DateTime value, TimeZoneInfo sourceTimeZone)
    {
        if (value.Kind == DateTimeKind.Utc)
        {
            return value;
        }

        if (value.Kind == DateTimeKind.Local)
        {
            return value.ToUniversalTime();
        }

        DateTime unspecified = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(unspecified, sourceTimeZone);
    }
}

public interface IGenericSourceReader
{
    IAsyncEnumerable<SourceRow> ReadRowsAsync(
        EntityMappingSpec entity,
        DateTime? watermarkCutoffUtc,
        int? maxRows = null,
        CancellationToken cancellationToken = default);
}

public interface ISchemaConfigurableBulkClient
{
    void ConfigureFromMappingSpec(MigrationMappingSpec spec);
}

public sealed record ManifestEntry(
    Guid JobRunId,
    string EntityName,
    string SalesforceJobId,
    string LegacyId,
    string SalesforceId,
    bool Created,
    DateTime RecordedAtUtc);

public sealed record StoredRunSummary(
    string MigrationId,
    bool MockMode,
    EtlRunSummary Summary);

public interface IMigrationStateStore : IEtlStateStore
{
    Task RecordSuccessfulManifestAsync(
        Guid jobRunId,
        string entityName,
        string salesforceJobId,
        IReadOnlyList<BulkSuccessfulRecord> records,
        CancellationToken cancellationToken = default);

    Task SaveRunSummaryAsync(
        EtlRunSummary summary,
        string migrationId,
        bool mockMode,
        CancellationToken cancellationToken = default);

    IReadOnlyList<DeadLetterRecord> ReadDeadLetters(Guid? jobRunId = null);

    IReadOnlyList<ManifestEntry> ReadManifest(Guid? jobRunId = null);

    StoredRunSummary? ReadLatestRunSummary();
}

/// <summary>
/// Thrown by row-level transforms (e.g., <c>onUnmapped: quarantine</c>) when a single source record
/// should be isolated into the Dead-Letter Queue without aborting valid sibling rows.
/// </summary>
public sealed class RecordQuarantineException : Exception
{
    public RecordQuarantineException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }
}
