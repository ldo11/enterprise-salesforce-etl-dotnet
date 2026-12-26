using System.Text;

namespace GuidewireSalesforceEtl.Core.Migration.Security;

/// <summary>
/// Neutralizes spreadsheet formula injection / DDE payloads (<c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>,
/// <c>\t</c>, <c>\r</c>) strictly for human-downloadable CSV reports (DQ, DLQ, reconciliation exports).
/// Never used on Salesforce Bulk API 2.0 ingest streams so phone numbers (<c>+1...</c>) and negative
/// decimals (<c>-50.00</c>) sent to Salesforce remain untouched (R-18).
/// </summary>
public static class SafeReportCsvWriter
{
    public static string NeutralizeFormulaCell(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        char first = value[0];
        if (IsFormulaTrigger(first))
        {
            return "'" + value;
        }

        string trimmedStart = value.TrimStart(' ');
        if (trimmedStart.Length > 0 && IsFormulaTrigger(trimmedStart[0]))
        {
            return "'" + value;
        }

        return value;
    }

    public static string FormatReportCsv(
        IReadOnlyList<string> headers,
        IEnumerable<IReadOnlyList<string?>> rows)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);

        var sb = new StringBuilder(1024);
        AppendEscapedRow(sb, headers, neutralizeFormulas: true);

        foreach (IReadOnlyList<string?> row in rows)
        {
            AppendEscapedRow(sb, row, neutralizeFormulas: true);
        }

        return sb.ToString();
    }

    private static void AppendEscapedRow(
        StringBuilder sb,
        IReadOnlyList<string?> cells,
        bool neutralizeFormulas)
    {
        for (int i = 0; i < cells.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            string cell = neutralizeFormulas
                ? NeutralizeFormulaCell(cells[i])
                : (cells[i] ?? string.Empty);

            if (cell.IndexOfAny([',', '"', '\r', '\n']) >= 0)
            {
                sb.Append('"');
                sb.Append(cell.Replace("\"", "\"\"", StringComparison.Ordinal));
                sb.Append('"');
            }
            else
            {
                sb.Append(cell);
            }
        }

        sb.Append('\n');
    }

    private static bool IsFormulaTrigger(char c) =>
        c is '=' or '+' or '-' or '@' or '\t' or '\r';
}
