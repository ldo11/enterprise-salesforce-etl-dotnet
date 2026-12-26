using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Csv;
using GuidewireSalesforceEtl.Core.Migration.Execution;
using GuidewireSalesforceEtl.Core.Migration.Mapping;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Core.Models;

namespace GuidewireSalesforceEtl.Infrastructure.Salesforce;

/// <summary>
/// Deterministic in-memory Salesforce Bulk API 2.0 simulator enabled by default (<c>UseMock = true</c>).
/// Supports both the legacy Guidewire preset and schema-driven validation configured from
/// <see cref="MigrationMappingSpec"/> (any standard or allowed custom Salesforce object, 2-pass self-FKs,
/// dynamic parent relationship lookups, <c>#N/A</c> null clearing, sanitized error messages, and manifest IDs).
/// </summary>
public sealed partial class MockSalesforceBulkClient : ISalesforceBulkClient, ISchemaConfigurableBulkClient
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DefaultGuidewireHeadersByObject =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [SalesforceEntityNames.Account] = SalesforceAccountRecord.Headers,
            [SalesforceEntityNames.Contact] = SalesforceContactRecord.Headers,
            [SalesforceEntityNames.Opportunity] = SalesforceOpportunityRecord.Headers
        };

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, StoredMockSObject>> _store =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, ConfiguredObjectSchema> _configuredSchemas =
        new(StringComparer.OrdinalIgnoreCase);

    private long _jobSequence;
    private long _recordIdSequence;

    public int TotalJobsProcessed => (int)Interlocked.Read(ref _jobSequence);

    public void ConfigureFromMappingSpec(MigrationMappingSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        MappingYamlSerializer.NormalizeNullCollections(spec);

        _configuredSchemas.Clear();

        foreach (EntityMappingSpec entity in spec.Entities)
        {
            string obj = entity.TargetObject.Trim();
            var allowedHeaders = new HashSet<string>(
                entity.Fields.Select(f => f.Target.Trim()),
                StringComparer.OrdinalIgnoreCase);

            var optionalRelationshipHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FieldMappingSpec field in entity.Fields)
            {
                string target = field.Target.Trim();
                if (SalesforceFieldCatalog.TryParseRelationshipHeader(obj, target, out string relName, out _, out _))
                {
                    if (field.NullableClear || relName.Equals("Parent", StringComparison.OrdinalIgnoreCase))
                    {
                        optionalRelationshipHeaders.Add(target);
                    }
                }
            }

            _configuredSchemas[obj] = new ConfiguredObjectSchema(
                ObjectName: obj,
                AllowedHeaders: allowedHeaders,
                OptionalRelationshipHeaders: optionalRelationshipHeaders);
        }
    }

    public int GetRecordCount(string objectName) =>
        _store.TryGetValue(objectName, out ConcurrentDictionary<string, StoredMockSObject>? table)
            ? table.Count
            : 0;

    public bool TryGetRecordFields(
        string objectName,
        string legacyId,
        out string? salesforceId,
        out IReadOnlyDictionary<string, string?>? fields)
    {
        if (_store.TryGetValue(objectName, out ConcurrentDictionary<string, StoredMockSObject>? table) &&
            table.TryGetValue(legacyId, out StoredMockSObject? stored))
        {
            salesforceId = stored.SalesforceId;
            fields = new Dictionary<string, string?>(stored.Fields, StringComparer.OrdinalIgnoreCase);
            return true;
        }

        salesforceId = null;
        fields = null;
        return false;
    }

    public async Task<BulkUpsertBatchResult> UpsertCsvStreamAsync(
        string objectName,
        string externalIdFieldName,
        Stream csvStream,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(externalIdFieldName);
        ArgumentNullException.ThrowIfNull(csvStream);

        bool isConfiguredMode = _configuredSchemas.TryGetValue(objectName, out ConfiguredObjectSchema? configuredSchema);
        IReadOnlyList<string>? legacyExpectedHeaders = null;

        if (!isConfiguredMode && !DefaultGuidewireHeadersByObject.TryGetValue(objectName, out legacyExpectedHeaders))
        {
            throw new InvalidOperationException($"Unsupported Salesforce object '{objectName}' in MockSalesforceBulkClient.");
        }

        using var buffer = new MemoryStream();
        await csvStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        byte[] rawBytes = buffer.ToArray();

        ValidateBinaryBulkApiInvariants(rawBytes);

        buffer.Position = 0;
        (IReadOnlyList<string> actualHeaders, List<string[]> rows) = Rfc4180CsvReader.ParseAll(buffer);

        if (isConfiguredMode)
        {
            ValidateConfiguredHeaders(objectName, externalIdFieldName, configuredSchema!, actualHeaders);
        }
        else
        {
            ValidateLegacyHeaders(objectName, externalIdFieldName, legacyExpectedHeaders!, actualHeaders);
        }

        long jobNum = Interlocked.Increment(ref _jobSequence);
        string jobId = $"750MOCK{jobNum:D11}";

        ConcurrentDictionary<string, StoredMockSObject> objectTable = _store.GetOrAdd(
            objectName,
            _ => new ConcurrentDictionary<string, StoredMockSObject>(StringComparer.OrdinalIgnoreCase));

        int inserted = 0;
        int updated = 0;
        var failed = new List<BulkFailedRecord>();
        var succeeded = new List<BulkSuccessfulRecord>(rows.Count);

        int legacyIdx = IndexOfHeader(actualHeaders, externalIdFieldName);

        foreach (string[] row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (row.Length != actualHeaders.Count)
            {
                string badId = legacyIdx >= 0 && legacyIdx < row.Length ? row[legacyIdx] : string.Empty;
                failed.Add(new BulkFailedRecord(
                    badId,
                    "INVALID_CSV_ROW",
                    $"Expected {actualHeaders.Count} columns but row contained {row.Length}."));
                continue;
            }

            var rowMap = new Dictionary<string, string>(actualHeaders.Count, StringComparer.OrdinalIgnoreCase);
            for (int c = 0; c < actualHeaders.Count; c++)
            {
                rowMap[actualHeaders[c]] = row[c];
            }

            string legacyId = rowMap[externalIdFieldName];
            if (IsNullOrMissing(legacyId))
            {
                failed.Add(new BulkFailedRecord(
                    string.Empty,
                    "MISSING_ARGUMENT",
                    $"{externalIdFieldName} not specified."));
                continue;
            }

            bool isExistingRecord = objectTable.ContainsKey(legacyId);
            BulkFailedRecord? validationFailure = isConfiguredMode
                ? ValidateSchemaDrivenRecord(objectName, legacyId, rowMap, configuredSchema!, isExistingRecord)
                : ValidateLegacyGuidewireRecord(objectName, legacyId, rowMap);

            if (validationFailure is not null)
            {
                failed.Add(validationFailure);
                continue;
            }

            bool created = false;
            StoredMockSObject persisted = objectTable.AddOrUpdate(
                legacyId,
                addValueFactory: key =>
                {
                    created = true;
                    string sfId = GenerateSalesforceId(objectName);
                    var fields = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    ApplyFieldsWithNullTokens(fields, rowMap);
                    return new StoredMockSObject(sfId, key, fields);
                },
                updateValueFactory: (_, existing) =>
                {
                    created = false;
                    var merged = new Dictionary<string, string?>(existing.Fields, StringComparer.OrdinalIgnoreCase);
                    ApplyFieldsWithNullTokens(merged, rowMap);
                    return existing with { Fields = merged };
                });

            if (created)
            {
                inserted++;
            }
            else
            {
                updated++;
            }

            succeeded.Add(new BulkSuccessfulRecord(legacyId, persisted.SalesforceId, created));
        }

        return new BulkUpsertBatchResult(
            SalesforceJobId: jobId,
            InsertedCount: inserted,
            UpdatedCount: updated,
            FailedRecords: failed,
            UnprocessedCount: 0,
            SuccessfulRecords: succeeded);
    }

    private static void ValidateBinaryBulkApiInvariants(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
        {
            throw new FormatException("Bulk API 2.0 CSV stream cannot be empty.");
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            throw new FormatException("Bulk API 2.0 CSV payload must be UTF-8 without BOM.");
        }

        bool inQuotes = false;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (b == (byte)'"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && b == (byte)'\r')
            {
                throw new FormatException(
                    "Bulk API 2.0 CSV payload violated lineEnding='LF': unquoted CR ('\\r') byte detected.");
            }
        }
    }

    private static void ValidateLegacyHeaders(
        string objectName,
        string externalIdFieldName,
        IReadOnlyList<string> expectedHeaders,
        IReadOnlyList<string> actualHeaders)
    {
        if (IndexOfHeader(actualHeaders, externalIdFieldName) < 0)
        {
            throw new FormatException(
                $"CSV header for {objectName} is missing External ID column '{externalIdFieldName}'.");
        }

        foreach (string expected in expectedHeaders)
        {
            if (IndexOfHeader(actualHeaders, expected) < 0)
            {
                throw new FormatException(
                    $"CSV header for {objectName} is missing required mapped column '{expected}'.");
            }
        }
    }

    private static void ValidateConfiguredHeaders(
        string objectName,
        string externalIdFieldName,
        ConfiguredObjectSchema configured,
        IReadOnlyList<string> actualHeaders)
    {
        if (IndexOfHeader(actualHeaders, externalIdFieldName) < 0)
        {
            throw new FormatException(
                $"CSV header for {objectName} is missing External ID column '{externalIdFieldName}'.");
        }

        foreach (string header in actualHeaders)
        {
            if (!configured.AllowedHeaders.Contains(header))
            {
                throw new FormatException(
                    $"CSV header '{header}' on {objectName} is not declared in mapping.yaml.");
            }
        }
    }

    private BulkFailedRecord? ValidateSchemaDrivenRecord(
        string objectName,
        string legacyId,
        IReadOnlyDictionary<string, string> rowMap,
        ConfiguredObjectSchema configured,
        bool isExistingRecord)
    {
        // 1. Validate relationship lookups present in this pass
        foreach ((string header, string rawCell) in rowMap)
        {
            if (!SalesforceFieldCatalog.TryParseRelationshipHeader(
                    objectName,
                    header,
                    out _,
                    out string parentObject,
                    out string refExtIdField))
            {
                continue;
            }

            if (IsNullOrMissing(rawCell))
            {
                if (configured.OptionalRelationshipHeaders.Contains(header))
                {
                    continue;
                }

                return new BulkFailedRecord(
                    legacyId,
                    "INVALID_FIELD",
                    $"Foreign key external ID not specified for field {refExtIdField} in entity {parentObject}");
            }

            if (!ParentRecordExists(parentObject, rawCell))
            {
                string safeParentKey = PiiRedactor.SanitizeErrorMessage(rawCell, 64);
                return new BulkFailedRecord(
                    legacyId,
                    "INVALID_FIELD",
                    $"Foreign key external ID: {safeParentKey} not found for field {refExtIdField} in entity {parentObject}");
            }
        }

        // 2. Validate standard Salesforce required fields (on create, or if explicitly cleared in update CSV)
        foreach (SalesforceStandardFieldConstraint std in SalesforceFieldCatalog.GetConstraintsForObject(objectName))
        {
            bool headerPresent = rowMap.TryGetValue(std.FieldName, out string? cellVal);

            if (std.RequiredOnCreate)
            {
                if ((!isExistingRecord && (!headerPresent || IsNullOrMissing(cellVal))) ||
                    (isExistingRecord && headerPresent && IsNullOrMissing(cellVal)))
                {
                    return new BulkFailedRecord(
                        legacyId,
                        "REQUIRED_FIELD_MISSING",
                        $"Required fields are missing: [{std.FieldName}]");
                }
            }

            if (!headerPresent || IsNullOrMissing(cellVal))
            {
                continue;
            }

            if (std.MaxLength is int maxLen && cellVal!.Length > maxLen)
            {
                return new BulkFailedRecord(
                    legacyId,
                    "STRING_TOO_LONG",
                    $"{std.FieldName}: data value too large (max length={maxLen}).");
            }

            switch (std.Kind)
            {
                case SalesforceFieldKind.Email:
                    if (!SimpleEmailRegex().IsMatch(cellVal!))
                    {
                        return new BulkFailedRecord(
                            legacyId,
                            "INVALID_EMAIL_ADDRESS",
                            "Email: invalid email address format (raw value redacted).");
                    }

                    break;

                case SalesforceFieldKind.Date:
                    if (!DateOnly.TryParseExact(cellVal!, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d) ||
                        d < ConfigDrivenRecordMapper.SalesforceMinDate ||
                        d > ConfigDrivenRecordMapper.SalesforceMaxDate)
                    {
                        return new BulkFailedRecord(
                            legacyId,
                            "INVALID_DATE_FIELD",
                            $"{std.FieldName} must be formatted as YYYY-MM-DD within 1700-01-01..4000-12-31.");
                    }

                    break;

                case SalesforceFieldKind.Decimal:
                    if (!decimal.TryParse(cellVal!, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal dec) ||
                        (std.NonNegative && dec < 0m))
                    {
                        return new BulkFailedRecord(
                            legacyId,
                            "FIELD_CUSTOM_VALIDATION_EXCEPTION",
                            $"{std.FieldName} must be a valid {(std.NonNegative ? "non-negative " : string.Empty)}decimal.");
                    }

                    break;

                case SalesforceFieldKind.Integer:
                    if (!long.TryParse(cellVal!, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num) ||
                        (std.NonNegative && num < 0))
                    {
                        return new BulkFailedRecord(
                            legacyId,
                            "FIELD_CUSTOM_VALIDATION_EXCEPTION",
                            $"{std.FieldName} must be a valid {(std.NonNegative ? "non-negative " : string.Empty)}integer.");
                    }

                    break;
            }
        }

        return null;
    }

    private BulkFailedRecord? ValidateLegacyGuidewireRecord(
        string objectName,
        string legacyId,
        IReadOnlyDictionary<string, string> rowMap)
    {
        if (objectName.Equals(SalesforceEntityNames.Account, StringComparison.OrdinalIgnoreCase))
        {
            if (IsNullOrMissing(rowMap["Name"]))
            {
                return new BulkFailedRecord(
                    legacyId,
                    "REQUIRED_FIELD_MISSING",
                    "Required fields are missing: [Name]");
            }

            return null;
        }

        if (objectName.Equals(SalesforceEntityNames.Contact, StringComparison.OrdinalIgnoreCase))
        {
            string parentAgencyId = rowMap["Account.Legacy_ID__c"];
            if (IsNullOrMissing(parentAgencyId) || !ParentRecordExists(SalesforceEntityNames.Account, parentAgencyId))
            {
                return new BulkFailedRecord(
                    legacyId,
                    "INVALID_FIELD",
                    $"Foreign key external ID: {PiiRedactor.SanitizeErrorMessage(parentAgencyId, 64)} not found for field Legacy_ID__c in entity Account");
            }

            if (IsNullOrMissing(rowMap["LastName"]))
            {
                return new BulkFailedRecord(
                    legacyId,
                    "REQUIRED_FIELD_MISSING",
                    "Required fields are missing: [LastName]");
            }

            string email = rowMap["Email"];
            if (!string.IsNullOrEmpty(email) &&
                !email.Equals(Rfc4180CsvStreamWriter.NullToken, StringComparison.Ordinal) &&
                !SimpleEmailRegex().IsMatch(email))
            {
                return new BulkFailedRecord(
                    legacyId,
                    "INVALID_EMAIL_ADDRESS",
                    "Email: invalid email address format (raw value redacted).");
            }

            return null;
        }

        if (objectName.Equals(SalesforceEntityNames.Opportunity, StringComparison.OrdinalIgnoreCase))
        {
            string parentAgencyId = rowMap["Account.Legacy_ID__c"];
            if (IsNullOrMissing(parentAgencyId) || !ParentRecordExists(SalesforceEntityNames.Account, parentAgencyId))
            {
                return new BulkFailedRecord(
                    legacyId,
                    "INVALID_FIELD",
                    $"Foreign key external ID: {PiiRedactor.SanitizeErrorMessage(parentAgencyId, 64)} not found for field Legacy_ID__c in entity Account");
            }

            if (IsNullOrMissing(rowMap["Name"]))
            {
                return new BulkFailedRecord(
                    legacyId,
                    "REQUIRED_FIELD_MISSING",
                    "Required fields are missing: [Name]");
            }

            if (IsNullOrMissing(rowMap["StageName"]))
            {
                return new BulkFailedRecord(
                    legacyId,
                    "REQUIRED_FIELD_MISSING",
                    "Required fields are missing: [StageName]");
            }

            if (IsNullOrMissing(rowMap["CloseDate"]) ||
                !DateOnly.TryParseExact(rowMap["CloseDate"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                return new BulkFailedRecord(
                    legacyId,
                    "INVALID_DATE_FIELD",
                    "CloseDate must be formatted as YYYY-MM-DD.");
            }

            if (!decimal.TryParse(rowMap["Amount"], NumberStyles.Number, CultureInfo.InvariantCulture, out decimal amount) ||
                amount < 0m)
            {
                return new BulkFailedRecord(
                    legacyId,
                    "FIELD_CUSTOM_VALIDATION_EXCEPTION",
                    "Quoted premium Amount cannot be negative or non-numeric.");
            }
        }

        return null;
    }

    private bool ParentRecordExists(string parentObjectName, string parentLegacyId) =>
        _store.TryGetValue(parentObjectName, out ConcurrentDictionary<string, StoredMockSObject>? table) &&
        table.ContainsKey(parentLegacyId);

    private string GenerateSalesforceId(string objectName)
    {
        string prefix = SalesforceFieldCatalog.GetKeyPrefix(objectName);
        long seq = Interlocked.Increment(ref _recordIdSequence);
        return $"{prefix}{seq:D12}AAA";
    }

    private static void ApplyFieldsWithNullTokens(
        Dictionary<string, string?> target,
        IReadOnlyDictionary<string, string> incoming)
    {
        foreach ((string key, string rawVal) in incoming)
        {
            target[key] = rawVal.Equals(Rfc4180CsvStreamWriter.NullToken, StringComparison.Ordinal)
                ? null
                : rawVal;
        }
    }

    private static bool IsNullOrMissing(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ||
        raw.Equals(Rfc4180CsvStreamWriter.NullToken, StringComparison.Ordinal);

    private static int IndexOfHeader(IReadOnlyList<string> headers, string columnName)
    {
        for (int i = 0; i < headers.Count; i++)
        {
            if (headers[i].Equals(columnName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SimpleEmailRegex();

    private sealed record ConfiguredObjectSchema(
        string ObjectName,
        HashSet<string> AllowedHeaders,
        HashSet<string> OptionalRelationshipHeaders);

    private sealed record StoredMockSObject(
        string SalesforceId,
        string LegacyId,
        IReadOnlyDictionary<string, string?> Fields);
}
