using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using GuidewireSalesforceEtl.Core.Migration.Execution;
using GuidewireSalesforceEtl.Core.Migration.Mapping;
using GuidewireSalesforceEtl.Infrastructure.SqlServer;

namespace GuidewireSalesforceEtl.Infrastructure.Migration;

/// <summary>
/// Thread-safe, schema-agnostic in-memory table store for Docker-free CI tests,
/// JSON-seeded legacy application dry-runs (e.g., Acme Billing CRM), and Guidewire parity runs.
/// Applies identical filter, watermark cutoff, row limit, and parent-sort-key invariants as SQL readers.
/// </summary>
public sealed class InMemoryGenericSourceReader : IGenericSourceReader
{
    private readonly Dictionary<string, List<SourceRow>> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeZoneInfo _sourceTimeZone;
    private readonly object _syncRoot = new();

    public InMemoryGenericSourceReader(TimeZoneInfo? sourceTimeZone = null)
    {
        _sourceTimeZone = sourceTimeZone ?? TimeZoneInfo.Utc;
    }

    public static InMemoryGenericSourceReader FromGuidewireDataset(GeneratedGuidewireDataset dataset)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        var store = new InMemoryGenericSourceReader(TimeZoneInfo.Utc);

        store.RegisterTable(
            "dbo",
            "gw_pc_producercode",
            dataset.Agencies.Select(a => new SourceRow(new Dictionary<string, object?>
            {
                ["ProducerCode"] = a.ProducerCode,
                ["AgencyName"] = a.AgencyName,
                ["AgencyStatus"] = a.AgencyStatus,
                ["Tier"] = a.Tier,
                ["StateCode"] = a.StateCode,
                ["WrittenPremiumYtd"] = a.WrittenPremiumYtd,
                ["LastModifiedUtc"] = a.LastModifiedUtc
            })));

        store.RegisterTable(
            "dbo",
            "gw_pc_producer_contact",
            dataset.Contacts.Select(c => new SourceRow(new Dictionary<string, object?>
            {
                ["ContactPublicId"] = c.ContactPublicId,
                ["ParentProducerCode"] = c.ParentProducerCode,
                ["FirstName"] = c.FirstName,
                ["LastName"] = c.LastName,
                ["Email"] = c.Email,
                ["Phone"] = c.Phone,
                ["LastModifiedUtc"] = c.LastModifiedUtc
            })));

        store.RegisterTable(
            "dbo",
            "gw_pc_job_submission",
            dataset.Submissions.Select(s => new SourceRow(new Dictionary<string, object?>
            {
                ["JobNumber"] = s.JobNumber,
                ["ProducerCode"] = s.ProducerCode,
                ["InsuredName"] = s.InsuredName,
                ["SubmissionTitle"] = s.SubmissionTitle,
                ["LineOfBusiness"] = s.LineOfBusiness,
                ["JobStatus"] = s.JobStatus,
                ["QuotedPremiumAmt"] = s.QuotedPremiumAmt,
                ["EffectiveDate"] = s.EffectiveDate,
                ["LastModifiedUtc"] = s.LastModifiedUtc
            })));

        return store;
    }

    /// <summary>
    /// Loads arbitrary multi-table seed fixtures from JSON (<c>{ "tables": { "schema.table": [ { ... } ] } }</c>)
    /// so new legacy applications can be dry-run end-to-end with zero new C# entity classes.
    /// </summary>
    public static InMemoryGenericSourceReader LoadFromJsonFile(string jsonFilePath, TimeZoneInfo? sourceTimeZone = null)
    {
        if (string.IsNullOrWhiteSpace(jsonFilePath))
        {
            throw new ArgumentException("Seed JSON path cannot be empty.", nameof(jsonFilePath));
        }

        string rawJson = File.ReadAllText(jsonFilePath, Encoding.UTF8);
        return LoadFromJsonText(rawJson, sourceTimeZone);
    }

    public static InMemoryGenericSourceReader LoadFromJsonText(string rawJson, TimeZoneInfo? sourceTimeZone = null)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            throw new ArgumentException("Seed JSON content cannot be empty.", nameof(rawJson));
        }

        var store = new InMemoryGenericSourceReader(sourceTimeZone);
        using JsonDocument doc = JsonDocument.Parse(rawJson, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });

        JsonElement tablesElement = doc.RootElement.TryGetProperty("tables", out JsonElement explicitTables)
            ? explicitTables
            : doc.RootElement;

        if (tablesElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Seed JSON must contain a root 'tables' object mapping 'schema.table' to row arrays.");
        }

        foreach (JsonProperty tableProp in tablesElement.EnumerateObject())
        {
            (string schema, string table) = SplitTableKey(tableProp.Name);
            if (tableProp.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var rows = new List<SourceRow>();
            foreach (JsonElement rowEl in tableProp.Value.EnumerateArray())
            {
                if (rowEl.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var rowDict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty cell in rowEl.EnumerateObject())
                {
                    rowDict[cell.Name] = ConvertJsonCell(cell.Value);
                }

                rows.Add(new SourceRow(rowDict));
            }

            store.RegisterTable(schema, table, rows);
        }

        return store;
    }

    public void RegisterTable(string schema, string table, IEnumerable<SourceRow> rows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentNullException.ThrowIfNull(rows);

        string key = $"{schema.Trim()}.{table.Trim()}";
        lock (_syncRoot)
        {
            _tables[key] = rows.ToList();
        }
    }

    public void UpsertRow(string schema, string table, string keyColumn, SourceRow newRow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyColumn);
        ArgumentNullException.ThrowIfNull(newRow);

        string tableKey = $"{schema.Trim()}.{table.Trim()}";
        string? rowId = newRow.GetRawString(keyColumn);

        lock (_syncRoot)
        {
            if (!_tables.TryGetValue(tableKey, out List<SourceRow>? list))
            {
                list = [];
                _tables[tableKey] = list;
            }

            int existingIdx = list.FindIndex(r =>
                string.Equals(r.GetRawString(keyColumn), rowId, StringComparison.OrdinalIgnoreCase));

            if (existingIdx >= 0)
            {
                list[existingIdx] = newRow;
            }
            else
            {
                list.Add(newRow);
            }
        }
    }

    public async IAsyncEnumerable<SourceRow> ReadRowsAsync(
        EntityMappingSpec entity,
        DateTime? watermarkCutoffUtc,
        int? maxRows = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);

        string key = $"{entity.SourceSchema.Trim()}.{entity.SourceTable.Trim()}";
        List<SourceRow> snapshot;

        lock (_syncRoot)
        {
            snapshot = _tables.TryGetValue(key, out List<SourceRow>? found)
                ? found.ToList()
                : [];
        }

        IEnumerable<SourceRow> query = snapshot;

        if (watermarkCutoffUtc.HasValue && !string.IsNullOrWhiteSpace(entity.WatermarkColumn))
        {
            DateTime cutoff = watermarkCutoffUtc.Value;
            string wmCol = entity.WatermarkColumn;
            query = query.Where(r => r.TryGetWatermarkUtc(wmCol, _sourceTimeZone, out DateTime wm) && wm > cutoff);
        }

        if (entity.Filter is not null)
        {
            query = query.Where(r => MatchesFilter(r, entity.Filter));
        }

        if (!string.IsNullOrWhiteSpace(entity.ParentSortKey) &&
            !entity.ParentSortKey.Trim().Equals(entity.SourceKeyColumn.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            string parentCol = entity.ParentSortKey;
            string pkCol = entity.SourceKeyColumn;
            query = query
                .OrderBy(r => r.GetRawString(parentCol) ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(r => r.GetRawString(pkCol) ?? string.Empty, StringComparer.Ordinal);
        }
        else
        {
            string pkCol = entity.SourceKeyColumn;
            query = query.OrderBy(r => r.GetRawString(pkCol) ?? string.Empty, StringComparer.Ordinal);
        }

        if (maxRows is > 0)
        {
            query = query.Take(maxRows.Value);
        }

        foreach (SourceRow row in query.ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return row;
        }
    }

    private static bool MatchesFilter(SourceRow row, RowFilterSpec filter)
    {
        object? raw = row.GetValue(filter.Column);
        string? str = row.GetRawString(filter.Column);
        string op = filter.Op.Trim().ToLowerInvariant();

        return op switch
        {
            "is_null" => raw is null,
            "is_not_null" => raw is not null,
            "eq" => raw is not null && string.Equals(str, filter.Value, StringComparison.OrdinalIgnoreCase),
            "neq" => raw is null || !string.Equals(str, filter.Value, StringComparison.OrdinalIgnoreCase),
            _ => throw new InvalidOperationException($"Unsupported filter operator '{filter.Op}'.")
        };
    }

    private static (string Schema, string Table) SplitTableKey(string key)
    {
        int dot = key.IndexOf('.');
        if (dot <= 0 || dot >= key.Length - 1)
        {
            return ("public", key.Trim());
        }

        return (key[..dot].Trim(), key[(dot + 1)..].Trim());
    }

    private static object? ConvertJsonCell(JsonElement el) =>
        el.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => el.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.TryGetInt64(out long l)
                ? (object)l
                : (el.TryGetDecimal(out decimal d) ? d : el.GetDouble()),
            _ => el.GetRawText()
        };
}
