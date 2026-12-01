using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Csv;
using GuidewireSalesforceEtl.Core.Models;

namespace GuidewireSalesforceEtl.Infrastructure.Salesforce;

/// <summary>
/// Deterministic in-memory Salesforce Bulk API 2.0 simulator enabled by default (<c>UseMock = true</c>).
/// Validates strict LF line endings, expected object CSV headers, External ID relationships
/// (<c>Account.Legacy_ID__c</c>), <c>#N/A</c> null clearing, <c>sf__Id</c>/<c>sf__Created</c> upsert idempotency,
/// and routes malformed records to <c>FailedRecords</c> so CI and local runs execute without external secrets.
/// </summary>
public sealed partial class MockSalesforceBulkClient : ISalesforceBulkClient
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> ExpectedHeadersByObject =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [SalesforceEntityNames.Account] = SalesforceAccountRecord.Headers,
            [SalesforceEntityNames.Contact] = SalesforceContactRecord.Headers,
            [SalesforceEntityNames.Opportunity] = SalesforceOpportunityRecord.Headers
        };

    private static readonly IReadOnlyDictionary<string, string> KeyPrefixByObject =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [SalesforceEntityNames.Account] = "001",
            [SalesforceEntityNames.Contact] = "003",
            [SalesforceEntityNames.Opportunity] = "006"
        };

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, StoredMockSObject>> _store =
        new(StringComparer.OrdinalIgnoreCase);

    private long _jobSequence;
    private long _recordIdSequence;

    public int TotalJobsProcessed => (int)Interlocked.Read(ref _jobSequence);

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

        if (!ExpectedHeadersByObject.TryGetValue(objectName, out IReadOnlyList<string>? expectedHeaders))
        {
            throw new InvalidOperationException($"Unsupported Salesforce object '{objectName}' in MockSalesforceBulkClient.");
        }

        using var buffer = new MemoryStream();
        await csvStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        byte[] rawBytes = buffer.ToArray();

        ValidateBinaryBulkApiInvariants(rawBytes);

        buffer.Position = 0;
        (IReadOnlyList<string> actualHeaders, List<string[]> rows) = Rfc4180CsvReader.ParseAll(buffer);

        ValidateHeaders(objectName, externalIdFieldName, expectedHeaders, actualHeaders);

        long jobNum = Interlocked.Increment(ref _jobSequence);
        string jobId = $"750MOCK{jobNum:D11}";

        ConcurrentDictionary<string, StoredMockSObject> objectTable = _store.GetOrAdd(
            objectName,
            _ => new ConcurrentDictionary<string, StoredMockSObject>(StringComparer.OrdinalIgnoreCase));

        int inserted = 0;
        int updated = 0;
        var failed = new List<BulkFailedRecord>();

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

            BulkFailedRecord? validationFailure = ValidateDomainRecord(objectName, legacyId, rowMap);
            if (validationFailure is not null)
            {
                failed.Add(validationFailure);
                continue;
            }

            bool created = false;
            objectTable.AddOrUpdate(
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
        }

        return new BulkUpsertBatchResult(
            SalesforceJobId: jobId,
            InsertedCount: inserted,
            UpdatedCount: updated,
            FailedRecords: failed,
            UnprocessedCount: 0);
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

    private static void ValidateHeaders(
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

    private BulkFailedRecord? ValidateDomainRecord(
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
            if (IsNullOrMissing(parentAgencyId) || !AccountExists(parentAgencyId))
            {
                return new BulkFailedRecord(
                    legacyId,
                    "INVALID_FIELD",
                    $"Foreign key external ID: {parentAgencyId} not found for field Legacy_ID__c in entity Account");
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
                    $"Email: invalid email address: {email}");
            }

            return null;
        }

        if (objectName.Equals(SalesforceEntityNames.Opportunity, StringComparison.OrdinalIgnoreCase))
        {
            string parentAgencyId = rowMap["Account.Legacy_ID__c"];
            if (IsNullOrMissing(parentAgencyId) || !AccountExists(parentAgencyId))
            {
                return new BulkFailedRecord(
                    legacyId,
                    "INVALID_FIELD",
                    $"Foreign key external ID: {parentAgencyId} not found for field Legacy_ID__c in entity Account");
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

    private bool AccountExists(string accountLegacyId) =>
        _store.TryGetValue(SalesforceEntityNames.Account, out ConcurrentDictionary<string, StoredMockSObject>? accounts)
        && accounts.ContainsKey(accountLegacyId);

    private string GenerateSalesforceId(string objectName)
    {
        string prefix = KeyPrefixByObject.TryGetValue(objectName, out string? p) ? p : "a00";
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

    private sealed record StoredMockSObject(
        string SalesforceId,
        string LegacyId,
        IReadOnlyDictionary<string, string?> Fields);
}
