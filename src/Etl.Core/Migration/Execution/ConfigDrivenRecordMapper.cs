using System.Globalization;
using System.Text.RegularExpressions;
using GuidewireSalesforceEtl.Core.Migration.Mapping;

namespace GuidewireSalesforceEtl.Core.Migration.Execution;

/// <summary>
/// Deterministic allowlisted field transformation engine executing <c>mapping.yaml</c> rules:
/// <c>direct</c>, <c>trim</c>, <c>upper</c>, <c>lower</c>, <c>constant</c>, <c>map_values</c>,
/// <c>coalesce</c>, <c>template</c>, <c>date_format</c>, <c>decimal_format</c>,
/// <c>null_if_empty</c>, and <c>truncate</c>, with explicit <c>#N/A</c> null-clearing preservation.
/// </summary>
public static class ConfigDrivenRecordMapper
{
    public static readonly DateOnly SalesforceMinDate = new(1700, 1, 1);
    public static readonly DateOnly SalesforceMaxDate = new(4000, 12, 31);

    private static readonly Regex TemplateTokenRegex = new(
        @"\{(?<col>[A-Za-z_][A-Za-z0-9_]*)\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    public static DynamicSalesforceCsvRecord MapRow(
        SourceRow row,
        EntityMappingSpec entity,
        TargetMappingConfig target,
        IReadOnlyList<string> activeHeaders,
        TimeZoneInfo sourceTimeZone)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(activeHeaders);
        ArgumentNullException.ThrowIfNull(sourceTimeZone);

        var fieldByTarget = entity.Fields.ToDictionary(
            f => f.Target.Trim(),
            f => f,
            StringComparer.OrdinalIgnoreCase);

        string extIdHeader = entity.EffectiveExternalIdField(target);
        string?[] values = new string?[activeHeaders.Count];
        bool[] piiFlags = new bool[activeHeaders.Count];
        string resolvedLegacyId = row.GetRawString(entity.SourceKeyColumn)?.Trim() ?? string.Empty;

        for (int i = 0; i < activeHeaders.Count; i++)
        {
            string header = activeHeaders[i];
            FieldMappingSpec field = fieldByTarget[header];
            piiFlags[i] = field.Pii;

            string? transformed = ApplyFieldTransform(row, entity, field, sourceTimeZone);
            values[i] = transformed;

            if (header.Equals(extIdHeader, StringComparison.OrdinalIgnoreCase) && transformed is not null)
            {
                resolvedLegacyId = transformed;
            }
        }

        return new DynamicSalesforceCsvRecord(
            entityName: entity.TargetObject.Trim(),
            legacyId: resolvedLegacyId,
            headers: activeHeaders,
            values: values,
            piiFlags: piiFlags);
    }

    public static TimeZoneInfo ResolveTimeZone(string? timezoneId)
    {
        if (string.IsNullOrWhiteSpace(timezoneId) ||
            timezoneId.Trim().Equals("UTC", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        return TimeZoneInfo.FindSystemTimeZoneById(timezoneId.Trim());
    }

    public static string? ApplyFieldTransform(
        SourceRow row,
        EntityMappingSpec entity,
        FieldMappingSpec field,
        TimeZoneInfo sourceTimeZone)
    {
        string transform = (field.Transform ?? "direct").Trim().ToLowerInvariant();

        return transform switch
        {
            "direct" => TransformDirect(row, field),
            "trim" => TransformTrim(row, field),
            "null_if_empty" => TransformNullIfEmpty(row, field),
            "upper" => TransformCase(row, field, upper: true),
            "lower" => TransformCase(row, field, upper: false),
            "truncate" => TransformTruncate(row, field),
            "constant" => field.Args.GetValueOrDefault("value", string.Empty),
            "coalesce" => TransformCoalesce(row, field),
            "template" => TransformTemplate(row, field),
            "map_values" => TransformMapValues(row, entity, field),
            "date_format" => TransformDateFormat(row, entity, field, sourceTimeZone),
            "decimal_format" => TransformDecimalFormat(row, entity, field),
            _ => throw new InvalidOperationException(
                $"Unsupported transform '{field.Transform}' on '{entity.TargetObject}.{field.Target}'.")
        };
    }

    private static string? TransformDirect(SourceRow row, FieldMappingSpec field)
    {
        string? raw = row.GetRawString(field.Source!);
        if (raw is null)
        {
            return NullOutcome(field);
        }

        return raw;
    }

    private static string? TransformTrim(SourceRow row, FieldMappingSpec field)
    {
        string? raw = row.GetRawString(field.Source!);
        if (raw is null)
        {
            return NullOutcome(field);
        }

        return raw.Trim();
    }

    private static string? TransformNullIfEmpty(SourceRow row, FieldMappingSpec field)
    {
        string? raw = row.GetRawString(field.Source!);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return NullOutcome(field);
        }

        return raw.Trim();
    }

    private static string? TransformCase(SourceRow row, FieldMappingSpec field, bool upper)
    {
        string? raw = row.GetRawString(field.Source!);
        if (raw is null)
        {
            return NullOutcome(field);
        }

        string trimmed = raw.Trim();
        return upper ? trimmed.ToUpperInvariant() : trimmed.ToLowerInvariant();
    }

    private static string? TransformTruncate(SourceRow row, FieldMappingSpec field)
    {
        string? raw = row.GetRawString(field.Source!);
        if (raw is null)
        {
            return NullOutcome(field);
        }

        string trimmed = raw.Trim();
        int maxLen = int.Parse(field.Args["maxLength"], CultureInfo.InvariantCulture);
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen];
    }

    private static string? TransformCoalesce(SourceRow row, FieldMappingSpec field)
    {
        IReadOnlyList<string> cols = field.Sources.Count > 0
            ? field.Sources
            : (!string.IsNullOrWhiteSpace(field.Source) ? [field.Source] : []);

        foreach (string col in cols)
        {
            string? val = row.GetRawString(col);
            if (!string.IsNullOrWhiteSpace(val))
            {
                return val.Trim();
            }
        }

        if (field.Args.TryGetValue("defaultValue", out string? fallback))
        {
            return fallback;
        }

        return NullOutcome(field);
    }

    private static string? TransformTemplate(SourceRow row, FieldMappingSpec field)
    {
        if (field.Args.TryGetValue("primaryColumn", out string? primaryCol) &&
            !string.IsNullOrWhiteSpace(primaryCol))
        {
            string? primaryVal = row.GetRawString(primaryCol);
            if (!string.IsNullOrWhiteSpace(primaryVal))
            {
                return primaryVal.Trim();
            }
        }

        if (field.Args.TryGetValue("requireNonEmptyColumn", out string? requiredCol) &&
            !string.IsNullOrWhiteSpace(requiredCol))
        {
            string? reqVal = row.GetRawString(requiredCol);
            if (string.IsNullOrWhiteSpace(reqVal))
            {
                return field.Args.TryGetValue("emptyFallback", out string? fb)
                    ? fb
                    : NullOutcome(field);
            }
        }

        string pattern = field.Args["pattern"];
        return TemplateTokenRegex.Replace(
            pattern,
            match =>
            {
                string col = match.Groups["col"].Value;
                return row.GetRawString(col)?.Trim() ?? string.Empty;
            });
    }

    private static string? TransformMapValues(
        SourceRow row,
        EntityMappingSpec entity,
        FieldMappingSpec field)
    {
        string? raw = row.GetRawString(field.Source!);
        if (raw is null && field.NullableClear)
        {
            return null;
        }

        string lookupKey = raw?.Trim() ?? string.Empty;
        StringComparer comparer = field.CaseInsensitive
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        foreach ((string k, string v) in field.ValueMap)
        {
            if (comparer.Equals(k.Trim(), lookupKey))
            {
                return v;
            }
        }

        string policy = (field.OnUnmapped ?? "fail").Trim().ToLowerInvariant();
        if (policy == "default")
        {
            return field.Args.GetValueOrDefault("defaultValue", string.Empty);
        }

        if (policy == "quarantine")
        {
            throw new RecordQuarantineException(
                "UNMAPPED_PICKLIST_VALUE",
                $"Unmapped picklist value for '{entity.TargetObject}.{field.Target}' quarantined per onUnmapped=quarantine.");
        }

        throw new InvalidOperationException(
            $"Unmapped source value for '{entity.TargetObject}.{field.Target}' (onUnmapped=fail).");
    }

    private static string? TransformDateFormat(
        SourceRow row,
        EntityMappingSpec entity,
        FieldMappingSpec field,
        TimeZoneInfo sourceTimeZone)
    {
        object? raw = row.GetValue(field.Source!);
        if (raw is null)
        {
            return NullOutcome(field);
        }

        string format = field.Args.GetValueOrDefault("format", "yyyy-MM-dd");

        DateTime utcDt;
        DateOnly datePart;

        switch (raw)
        {
            case DateOnly d:
                datePart = d;
                utcDt = d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
                break;
            case DateTime dt:
                utcDt = SourceRow.ConvertDateTimeToUtc(dt, sourceTimeZone);
                datePart = DateOnly.FromDateTime(utcDt);
                break;
            case DateTimeOffset dto:
                utcDt = dto.UtcDateTime;
                datePart = DateOnly.FromDateTime(utcDt);
                break;
            case string s when string.IsNullOrWhiteSpace(s):
                return NullOutcome(field);
            case string s when DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsedDateOnly):
                datePart = parsedDateOnly;
                utcDt = parsedDateOnly.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
                break;
            case string s when DateTimeOffset.TryParse(s.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset parsedDto):
                utcDt = s.Contains('Z', StringComparison.OrdinalIgnoreCase) || s.Contains('+', StringComparison.Ordinal) || (s.LastIndexOf('-') > 7)
                    ? parsedDto.UtcDateTime
                    : SourceRow.ConvertDateTimeToUtc(DateTime.SpecifyKind(parsedDto.DateTime, DateTimeKind.Unspecified), sourceTimeZone);
                datePart = DateOnly.FromDateTime(utcDt);
                break;
            default:
                throw new RecordQuarantineException(
                    "INVALID_DATE_FIELD",
                    $"Unparseable date value on '{entity.TargetObject}.{field.Target}'.");
        }

        if (datePart < SalesforceMinDate || datePart > SalesforceMaxDate)
        {
            throw new RecordQuarantineException(
                "DATE_OUT_OF_SALESFORCE_RANGE",
                $"Date on '{entity.TargetObject}.{field.Target}' falls outside Salesforce supported range (1700-01-01..4000-12-31).");
        }

        return format.Contains('H', StringComparison.Ordinal) || format.Contains('t', StringComparison.OrdinalIgnoreCase)
            ? utcDt.ToString(format, CultureInfo.InvariantCulture)
            : datePart.ToString(format, CultureInfo.InvariantCulture);
    }

    private static string? TransformDecimalFormat(
        SourceRow row,
        EntityMappingSpec entity,
        FieldMappingSpec field)
    {
        object? raw = row.GetValue(field.Source!);
        if (raw is null)
        {
            return NullOutcome(field);
        }

        decimal number;
        switch (raw)
        {
            case decimal dec:
                number = dec;
                break;
            case int i:
                number = i;
                break;
            case long l:
                number = l;
                break;
            case short sh:
                number = sh;
                break;
            case double dbl when !double.IsNaN(dbl) && !double.IsInfinity(dbl):
                number = Convert.ToDecimal(dbl, CultureInfo.InvariantCulture);
                break;
            case float flt when !float.IsNaN(flt) && !float.IsInfinity(flt):
                number = Convert.ToDecimal(flt, CultureInfo.InvariantCulture);
                break;
            case string s when string.IsNullOrWhiteSpace(s):
                return NullOutcome(field);
            case string s when decimal.TryParse(s.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed):
                number = parsed;
                break;
            default:
                throw new RecordQuarantineException(
                    "INVALID_NUMBER_FIELD",
                    $"Non-numeric or overflowing decimal value on '{entity.TargetObject}.{field.Target}'.");
        }

        string format = field.Args.GetValueOrDefault("format", "F2");
        return number.ToString(format, CultureInfo.InvariantCulture);
    }

    private static string? NullOutcome(FieldMappingSpec field) =>
        field.NullableClear ? null : string.Empty;
}
