using System.Text;

namespace GuidewireSalesforceEtl.Core.Csv;

/// <summary>
/// RFC 4180 compliant streaming CSV writer tailored for Salesforce Bulk API 2.0:
///   - UTF-8 without BOM (prevents corrupting the first header name with U+FEFF)
///   - Strict LF ('\n', 0x0A) line endings on all operating systems
///   - Explicit '#N/A' token for SQL NULL values so Bulk Upsert clears stale fields
/// </summary>
public sealed class Rfc4180CsvStreamWriter : IAsyncDisposable, IDisposable
{
    public const string NullToken = "#N/A";
    public const char LineFeed = '\n';

    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly StreamWriter _writer;
    private readonly StringBuilder _lineBuilder = new(256);

    public Rfc4180CsvStreamWriter(Stream stream, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 16 * 1024, leaveOpen: leaveOpen)
        {
            NewLine = "\n"
        };
    }

    public async ValueTask WriteHeaderAsync(IReadOnlyList<string> headers, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(headers);
        string line = FormatHeaderRow(headers, _lineBuilder);
        await _writer.WriteAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask WriteRowAsync(ReadOnlyMemory<string?> values, CancellationToken cancellationToken = default)
    {
        string line = FormatDataRow(values.Span, _lineBuilder);
        await _writer.WriteAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    public Task FlushAsync(CancellationToken cancellationToken = default) =>
        _writer.FlushAsync(cancellationToken);

    public static string FormatHeaderRow(IReadOnlyList<string> headers, StringBuilder? reusableBuilder = null)
    {
        ArgumentNullException.ThrowIfNull(headers);
        StringBuilder sb = reusableBuilder ?? new StringBuilder(128);
        sb.Clear();

        for (int i = 0; i < headers.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            AppendEscapedField(sb, headers[i], treatNullAsSalesforceNullToken: false);
        }

        sb.Append(LineFeed);
        return sb.ToString();
    }

    public static string FormatDataRow(ReadOnlySpan<string?> values, StringBuilder? reusableBuilder = null)
    {
        StringBuilder sb = reusableBuilder ?? new StringBuilder(256);
        sb.Clear();

        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            AppendEscapedField(sb, values[i], treatNullAsSalesforceNullToken: true);
        }

        sb.Append(LineFeed);
        return sb.ToString();
    }

    private static void AppendEscapedField(StringBuilder sb, string? value, bool treatNullAsSalesforceNullToken)
    {
        if (value is null)
        {
            if (treatNullAsSalesforceNullToken)
            {
                sb.Append(NullToken);
            }

            return;
        }

        if (value.Length == 0)
        {
            return;
        }

        bool requiresQuotes = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c is ',' or '"' or '\r' or '\n')
            {
                requiresQuotes = true;
                break;
            }
        }

        if (!requiresQuotes)
        {
            sb.Append(value);
            return;
        }

        sb.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '"')
            {
                sb.Append("\"\"");
            }
            else
            {
                sb.Append(c);
            }
        }

        sb.Append('"');
    }

    public void Dispose() => _writer.Dispose();

    public ValueTask DisposeAsync() => _writer.DisposeAsync();
}
