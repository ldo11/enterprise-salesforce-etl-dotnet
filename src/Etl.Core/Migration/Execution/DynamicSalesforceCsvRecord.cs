using System.Text.Json;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Core.Models;

namespace GuidewireSalesforceEtl.Core.Migration.Execution;

/// <summary>
/// Schema-driven implementation of <see cref="ISalesforceCsvRecord"/> driven by <c>mapping.yaml</c>
/// headers and <c>pii</c> field flags, enabling zero-modification reuse of
/// <see cref="Csv.CsvChunkingProcessor"/> and <see cref="Csv.Rfc4180CsvStreamWriter"/>.
/// </summary>
public sealed class DynamicSalesforceCsvRecord : ISalesforceCsvRecord
{
    private readonly string _entityName;
    private readonly IReadOnlyList<string> _headers;
    private readonly string?[] _values;
    private readonly bool[] _piiFlags;

    public DynamicSalesforceCsvRecord(
        string entityName,
        string legacyId,
        IReadOnlyList<string> headers,
        string?[] values,
        bool[] piiFlags)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(piiFlags);

        if (headers.Count != values.Length || headers.Count != piiFlags.Length)
        {
            throw new ArgumentException("Headers, values, and PII flags must have identical lengths.");
        }

        _entityName = entityName;
        LegacyId = legacyId ?? string.Empty;
        _headers = headers;
        _values = values;
        _piiFlags = piiFlags;
    }

    public string LegacyId { get; }

    public IReadOnlyList<string> Headers => _headers;

    public ReadOnlySpan<string?> Values => _values;

    public void WriteValues(string?[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        _values.AsSpan().CopyTo(buffer);
    }

    public string ToRedactedDiagnosticJson()
    {
        var diagnosticFields = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < _headers.Count; i++)
        {
            string header = _headers[i];
            string? val = _values[i];

            if (_piiFlags[i])
            {
                diagnosticFields[header] = val is null
                    ? "NULL_CLEAR"
                    : (string.IsNullOrWhiteSpace(val) ? "EMPTY" : "REDACTED_PII");
            }
            else
            {
                diagnosticFields[header] = val is null
                    ? "NULL_CLEAR"
                    : PiiRedactor.SanitizeErrorMessage(val, 120);
            }
        }

        return JsonSerializer.Serialize(new
        {
            entity = _entityName,
            legacyId = PiiRedactor.SanitizeErrorMessage(LegacyId, 80),
            fields = diagnosticFields
        });
    }
}
