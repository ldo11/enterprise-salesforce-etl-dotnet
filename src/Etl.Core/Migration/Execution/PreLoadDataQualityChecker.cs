using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GuidewireSalesforceEtl.Core.Csv;
using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Mapping;
using GuidewireSalesforceEtl.Core.Migration.Security;

namespace GuidewireSalesforceEtl.Core.Migration.Execution;

public sealed record DataQualityCheckFinding(
    string CheckId,
    string EntityId,
    string TargetObject,
    string Severity,
    int AffectedCount,
    string Summary,
    IReadOnlyList<string> SampleNonPiiKeys);

public sealed record SalesforceBudgetEstimate(
    int TotalRowsEvaluated,
    int EstimatedValidRows,
    long EstimatedCsvBytes,
    int EstimatedBulkChunks,
    int EstimatedRestApiCalls,
    double EstimatedSalesforceStorageMb,
    bool ExceedsDeveloperEdition5MbCap,
    string? StorageWarning);

public sealed record DataQualityReport(
    string SchemaVersion,
    string MigrationId,
    DateTimeOffset EvaluatedAtUtc,
    bool HasBlockingErrors,
    IReadOnlyList<DataQualityCheckFinding> Findings,
    SalesforceBudgetEstimate Budget)
{
    public const string CurrentSchemaVersion = "1.0";
}

/// <summary>
/// Deterministic pre-load Data Quality engine (<c>DQ-01</c>..<c>DQ-10</c>) and Bulk API 2.0
/// quota/storage estimator (<c>plan</c> command). Emits strictly zero-PII counts and non-PII key IDs.
/// </summary>
public static class PreLoadDataQualityChecker
{
    public const double DeveloperEditionStorageLimitMb = 5.0;
    public const int SalesforceEstimatedBytesPerRecord = 2048;

    private static readonly Regex BasicEmailSyntaxRegex = new(
        @"^[^@\s]+@[^@\s]+\.[^@\s]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static async Task<DataQualityReport> EvaluateAsync(
        MigrationMappingSpec spec,
        SchemaInventory inventory,
        IGenericSourceReader? sourceReader = null,
        int maxChunkBytes = 100 * 1024 * 1024,
        int? rowLimit = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(inventory);

        MappingValidationResult validation = MappingValidator.Validate(spec, inventory, requireApproval: false);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException(
                $"Mapping failed validation and cannot run DQ planning: {string.Join("; ", validation.Errors)}");
        }

        var findings = new List<DataQualityCheckFinding>();
        bool blocking = false;

        // Schema-level DQ-05 check from inventory.json even when sourceReader is not connected
        var tableMap = inventory.Tables.ToDictionary(
            t => $"{t.Schema}.{t.Name}",
            t => t,
            StringComparer.OrdinalIgnoreCase);

        foreach (EntityMappingSpec entity in spec.Entities)
        {
            if (!tableMap.TryGetValue($"{entity.SourceSchema}.{entity.SourceTable}", out TableSchema? table))
            {
                continue;
            }

            var cols = table.Columns.ToDictionary(c => c.Name, c => c, StringComparer.OrdinalIgnoreCase);
            foreach (FieldMappingSpec field in entity.Fields)
            {
                if (field.Transform.Equals("truncate", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                SalesforceStandardFieldConstraint? std = SalesforceFieldCatalog.TryGetFieldConstraint(entity.TargetObject, field.Target);
                if (std?.MaxLength is int sfMax &&
                    !string.IsNullOrWhiteSpace(field.Source) &&
                    cols.TryGetValue(field.Source.Trim(), out ColumnSchema? col))
                {
                    int? srcMax = col.Profile?.MaxLength ?? (col.MaxLength == -1 ? int.MaxValue : col.MaxLength);
                    if (srcMax.HasValue && srcMax.Value > sfMax)
                    {
                        string disp = col.MaxLength == -1 ? "MAX" : srcMax.Value.ToString(CultureInfo.InvariantCulture);
                        findings.Add(new DataQualityCheckFinding(
                            CheckId: "DQ-05",
                            EntityId: entity.Id,
                            TargetObject: entity.TargetObject,
                            Severity: "warning",
                            AffectedCount: 1,
                            Summary: $"Source schema column '{col.Name}' max length ({disp}) exceeds Salesforce {entity.TargetObject}.{field.Target} max length ({sfMax}).",
                            SampleNonPiiKeys: []));
                    }
                }
            }
        }

        int totalRows = 0;
        int validRows = 0;
        long totalCsvBytes = 0;
        int totalChunks = 0;

        if (sourceReader is not null)
        {
            TimeZoneInfo sourceTz = ConfigDrivenRecordMapper.ResolveTimeZone(spec.Source.Timezone);
            var knownKeysByObject = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            // Evaluate entities in topological Pass-1 order so parent key sets exist for DQ-03 orphan checks
            IEnumerable<LoadExecutionStep> pass1Steps = validation.ExecutionPlan.Where(s => !s.IsSelfReferenceFollowUpPass);
            var entityById = spec.Entities.ToDictionary(e => e.Id.Trim(), e => e, StringComparer.OrdinalIgnoreCase);

            foreach (LoadExecutionStep step in pass1Steps)
            {
                EntityMappingSpec entity = entityById[step.EntityId];
                EntityDqAccumulator acc = await EvaluateEntityRowsAsync(
                    spec,
                    entity,
                    sourceReader,
                    sourceTz,
                    knownKeysByObject,
                    maxChunkBytes,
                    rowLimit,
                    cancellationToken).ConfigureAwait(false);

                totalRows += acc.RowsRead;
                validRows += acc.ValidRows;
                totalCsvBytes += acc.EstimatedCsvBytes;
                totalChunks += acc.EstimatedChunks;

                if (acc.BlockingTriggered)
                {
                    blocking = true;
                }

                findings.AddRange(acc.ToFindings(entity));
            }
        }
        else
        {
            // Schema-profile-based budget estimate if live rows weren't scanned
            foreach (EntityMappingSpec entity in spec.Entities)
            {
                if (tableMap.TryGetValue($"{entity.SourceSchema}.{entity.SourceTable}", out TableSchema? tbl))
                {
                    long profileRows = tbl.Columns.Select(c => c.Profile?.RowCount ?? 0).DefaultIfEmpty(0).Max();
                    totalRows += (int)Math.Min(int.MaxValue, profileRows);
                }
            }

            validRows = totalRows;
            totalCsvBytes = (long)validRows * 180;
            totalChunks = validRows == 0
                ? 0
                : Math.Max(spec.Entities.Count, (int)Math.Ceiling((double)totalCsvBytes / Math.Max(1, maxChunkBytes)));
        }

        // Bulk API 2.0 call budget: ~10 REST calls per chunk + 1 OAuth call
        int estimatedApiCalls = totalChunks == 0 ? 0 : (totalChunks * 10) + 1;
        double estimatedStorageMb = Math.Round((validRows * (double)SalesforceEstimatedBytesPerRecord) / (1024.0 * 1024.0), 3);
        bool exceedsDevCap = estimatedStorageMb > DeveloperEditionStorageLimitMb;
        string? storageWarning = exceedsDevCap
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"Estimated Salesforce storage ({estimatedStorageMb:F2} MB for {validRows:N0} records @ ~2 KB/record) exceeds Salesforce Developer Edition 5.00 MB data storage cap. Use '--limit' (e.g., --limit 500) for Developer Edition smoke runs or target a Full/Partial Sandbox.")
            : null;

        var budget = new SalesforceBudgetEstimate(
            TotalRowsEvaluated: totalRows,
            EstimatedValidRows: validRows,
            EstimatedCsvBytes: totalCsvBytes,
            EstimatedBulkChunks: totalChunks,
            EstimatedRestApiCalls: estimatedApiCalls,
            EstimatedSalesforceStorageMb: estimatedStorageMb,
            ExceedsDeveloperEdition5MbCap: exceedsDevCap,
            StorageWarning: storageWarning);

        return new DataQualityReport(
            SchemaVersion: DataQualityReport.CurrentSchemaVersion,
            MigrationId: spec.MigrationId,
            EvaluatedAtUtc: DateTimeOffset.UtcNow,
            HasBlockingErrors: blocking,
            Findings: findings,
            Budget: budget);
    }

    public static string SerializeReport(DataQualityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        string json = JsonSerializer.Serialize(report, ReportJsonOptions)
            .Replace("\r\n", "\n", StringComparison.Ordinal);

        if (StrictIdentifierValidator.ContainsSecretValuePattern(json))
        {
            throw new InvalidOperationException("Security guard blocked DQ report serialization: potential secret pattern detected.");
        }

        return json + "\n";
    }

    private static async Task<EntityDqAccumulator> EvaluateEntityRowsAsync(
        MigrationMappingSpec spec,
        EntityMappingSpec entity,
        IGenericSourceReader reader,
        TimeZoneInfo sourceTz,
        Dictionary<string, HashSet<string>> knownKeysByObject,
        int maxChunkBytes,
        int? rowLimit,
        CancellationToken cancellationToken)
    {
        var acc = new EntityDqAccumulator();
        string extIdHeader = entity.EffectiveExternalIdField(spec.Target);
        List<string> allHeaders = entity.Fields.Select(f => f.Target.Trim()).ToList();

        if (!knownKeysByObject.TryGetValue(entity.TargetObject, out HashSet<string>? targetKeySet))
        {
            targetKeySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            knownKeysByObject[entity.TargetObject] = targetKeySet;
        }

        var exactSeen = new HashSet<string>(StringComparer.Ordinal);
        var caseInsensitiveSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool failOnDup = spec.Target.DuplicateExternalIdPolicy.Trim().Equals("fail", StringComparison.OrdinalIgnoreCase);

        long headerBytes = Rfc4180CsvStreamWriter.Utf8NoBom.GetByteCount(
            Rfc4180CsvStreamWriter.FormatHeaderRow(allHeaders));
        acc.EstimatedCsvBytes += headerBytes;

        await foreach (SourceRow row in reader.ReadRowsAsync(entity, watermarkCutoffUtc: null, maxRows: rowLimit, cancellationToken)
                           .ConfigureAwait(false))
        {
            acc.RowsRead++;
            bool rowValid = true;

            string rawSourceKey = row.GetRawString(entity.SourceKeyColumn)?.Trim() ?? string.Empty;
            string safeKeyLabel = string.IsNullOrWhiteSpace(rawSourceKey)
                ? $"<row#{acc.RowsRead}>"
                : PiiRedactor.SanitizeErrorMessage(rawSourceKey, 64);

            // DQ-10: Control characters / NUL byte check across mapped source columns
            if (HasNullByteOrInvalidControlChar(row))
            {
                acc.Record("DQ-10", "error", safeKeyLabel);
                rowValid = false;
            }

            // DQ-01: Missing / blank External ID
            if (string.IsNullOrWhiteSpace(rawSourceKey))
            {
                acc.Record("DQ-01", "error", safeKeyLabel);
                rowValid = false;
            }
            else
            {
                // DQ-02: Exact or case-insensitive duplicate External ID (R-08)
                bool exactDup = !exactSeen.Add(rawSourceKey);
                bool ciDup = !caseInsensitiveSeen.Add(rawSourceKey);
                if (exactDup || ciDup)
                {
                    acc.Record("DQ-02", failOnDup ? "error" : "warning", safeKeyLabel);
                    if (failOnDup)
                    {
                        acc.BlockingTriggered = true;
                    }

                    rowValid = false;
                }
            }

            // Pre-check numeric, date, and picklist rules before/during field mapping
            foreach (FieldMappingSpec field in entity.Fields)
            {
                string targetHeader = field.Target.Trim();
                SalesforceStandardFieldConstraint? std = SalesforceFieldCatalog.TryGetFieldConstraint(entity.TargetObject, targetHeader);

                // DQ-09: Unmapped picklist check
                if (field.Transform.Equals("map_values", StringComparison.OrdinalIgnoreCase))
                {
                    string? rawPick = row.GetRawString(field.Source!);
                    if (!(rawPick is null && field.NullableClear))
                    {
                        string pickKey = rawPick?.Trim() ?? string.Empty;
                        StringComparer cmp = field.CaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                        bool found = field.ValueMap.Keys.Any(k => cmp.Equals(k.Trim(), pickKey));
                        if (!found)
                        {
                            string policy = (field.OnUnmapped ?? "fail").Trim().ToLowerInvariant();
                            if (policy == "fail")
                            {
                                acc.Record("DQ-09", "error", safeKeyLabel);
                                acc.BlockingTriggered = true;
                                rowValid = false;
                            }
                            else if (policy == "quarantine")
                            {
                                acc.Record("DQ-09", "warning", safeKeyLabel);
                                rowValid = false;
                            }
                        }
                    }
                }

                string? mappedVal;
                try
                {
                    mappedVal = ConfigDrivenRecordMapper.ApplyFieldTransform(row, entity, field, sourceTz);
                }
                catch (RecordQuarantineException qex)
                {
                    string dqId = qex.ErrorCode switch
                    {
                        "INVALID_DATE_FIELD" or "DATE_OUT_OF_SALESFORCE_RANGE" => "DQ-07",
                        "INVALID_NUMBER_FIELD" => "DQ-08",
                        "UNMAPPED_PICKLIST_VALUE" => "DQ-09",
                        _ => "DQ-08"
                    };
                    acc.Record(dqId, "warning", safeKeyLabel);
                    rowValid = false;
                    continue;
                }
                catch (InvalidOperationException)
                {
                    // Covered by DQ-09 fail above
                    rowValid = false;
                    continue;
                }

                // DQ-03: Orphan foreign key check (non-self relationships where parent object was evaluated)
                if (SalesforceFieldCatalog.TryParseRelationshipHeader(
                        entity.TargetObject,
                        targetHeader,
                        out _,
                        out string parentObj,
                        out _) &&
                    !parentObj.Equals(entity.TargetObject, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(mappedVal))
                    {
                        if (!field.NullableClear)
                        {
                            acc.Record("DQ-03", "warning", safeKeyLabel);
                            rowValid = false;
                        }
                    }
                    else if (knownKeysByObject.TryGetValue(parentObj, out HashSet<string>? parentKeys) &&
                             !parentKeys.Contains(mappedVal))
                    {
                        acc.Record("DQ-03", "warning", safeKeyLabel);
                        rowValid = false;
                    }
                }

                // DQ-04: Required Salesforce standard field missing
                if (std is { RequiredOnCreate: true } && string.IsNullOrWhiteSpace(mappedVal))
                {
                    acc.Record("DQ-04", "warning", safeKeyLabel);
                    rowValid = false;
                }

                // DQ-05: Actual row string exceeds Salesforce field max length
                if (std?.MaxLength is int maxLen && !string.IsNullOrEmpty(mappedVal) && mappedVal.Length > maxLen)
                {
                    acc.Record("DQ-05", "warning", safeKeyLabel);
                    rowValid = false;
                }

                // DQ-06: Invalid Email syntax (never echo raw email!)
                if ((std?.Kind == SalesforceFieldKind.Email || targetHeader.Contains("Email", StringComparison.OrdinalIgnoreCase)) &&
                    !string.IsNullOrEmpty(mappedVal) &&
                    !BasicEmailSyntaxRegex.IsMatch(mappedVal))
                {
                    acc.Record("DQ-06", "warning", safeKeyLabel);
                    rowValid = false;
                }

                // DQ-07: Date range check on standard Date fields
                if (std?.Kind == SalesforceFieldKind.Date && !string.IsNullOrEmpty(mappedVal))
                {
                    if (!DateOnly.TryParseExact(mappedVal, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d) ||
                        d < ConfigDrivenRecordMapper.SalesforceMinDate ||
                        d > ConfigDrivenRecordMapper.SalesforceMaxDate)
                    {
                        acc.Record("DQ-07", "warning", safeKeyLabel);
                        rowValid = false;
                    }
                }

                // DQ-08: Numeric precision (> 18 digits) or negative value on NonNegative fields
                if (std is { Kind: SalesforceFieldKind.Decimal or SalesforceFieldKind.Integer } &&
                    !string.IsNullOrEmpty(mappedVal))
                {
                    if (!decimal.TryParse(mappedVal, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal decVal) ||
                        CountSignificantDigits(decVal) > 18 ||
                        (std.NonNegative && decVal < 0m))
                    {
                        acc.Record("DQ-08", "warning", safeKeyLabel);
                        rowValid = false;
                    }
                }
            }

            if (rowValid && !string.IsNullOrWhiteSpace(rawSourceKey))
            {
                acc.ValidRows++;
                targetKeySet.Add(rawSourceKey);
                acc.EstimatedCsvBytes += 160;
            }
        }

        acc.EstimatedChunks = acc.RowsRead == 0
            ? 0
            : Math.Max(1, (int)Math.Ceiling((double)acc.EstimatedCsvBytes / Math.Max(1, maxChunkBytes)));

        return acc;
    }

    private static bool HasNullByteOrInvalidControlChar(SourceRow row)
    {
        foreach ((_, object? val) in row.Values)
        {
            if (val is string s)
            {
                foreach (char c in s)
                {
                    if (c == '\0' || (char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static int CountSignificantDigits(decimal value)
    {
        string text = Math.Abs(value).ToString(CultureInfo.InvariantCulture);
        int count = 0;
        foreach (char c in text)
        {
            if (char.IsDigit(c))
            {
                count++;
            }
        }

        return count;
    }

    private sealed class EntityDqAccumulator
    {
        private static readonly IReadOnlyDictionary<string, string> CheckDescriptions =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DQ-01"] = "Missing or blank External ID source key.",
                ["DQ-02"] = "Duplicate External ID (exact or case-insensitive collision).",
                ["DQ-03"] = "Orphan or missing parent foreign-key reference.",
                ["DQ-04"] = "Required Salesforce field is null or empty.",
                ["DQ-05"] = "Row value exceeds Salesforce target field maximum length.",
                ["DQ-06"] = "Invalid email syntax detected (raw email omitted for zero-PII compliance).",
                ["DQ-07"] = "Unparseable date or date outside Salesforce supported range (1700-01-01..4000-12-31).",
                ["DQ-08"] = "Invalid numeric format, >18 digit precision overflow, or negative value on non-negative field.",
                ["DQ-09"] = "Unmapped source picklist value.",
                ["DQ-10"] = "Null byte (NUL) or disallowed control character detected in source text."
            };

        private readonly Dictionary<string, (string Severity, int Count, List<string> Samples)> _hits =
            new(StringComparer.Ordinal);

        public int RowsRead { get; set; }

        public int ValidRows { get; set; }

        public long EstimatedCsvBytes { get; set; }

        public int EstimatedChunks { get; set; }

        public bool BlockingTriggered { get; set; }

        public void Record(string checkId, string severity, string nonPiiSampleKey)
        {
            if (!_hits.TryGetValue(checkId, out var entry))
            {
                entry = (severity, 0, []);
            }

            string mergedSeverity = entry.Severity == "error" || severity == "error" ? "error" : "warning";
            if (entry.Samples.Count < 5 && !entry.Samples.Contains(nonPiiSampleKey, StringComparer.Ordinal))
            {
                entry.Samples.Add(nonPiiSampleKey);
            }

            _hits[checkId] = (mergedSeverity, entry.Count + 1, entry.Samples);
        }

        public IEnumerable<DataQualityCheckFinding> ToFindings(EntityMappingSpec entity) =>
            _hits
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new DataQualityCheckFinding(
                    CheckId: kv.Key,
                    EntityId: entity.Id,
                    TargetObject: entity.TargetObject,
                    Severity: kv.Value.Severity,
                    AffectedCount: kv.Value.Count,
                    Summary: CheckDescriptions.GetValueOrDefault(kv.Key, "Data quality issue detected."),
                    SampleNonPiiKeys: kv.Value.Samples));
    }
}
