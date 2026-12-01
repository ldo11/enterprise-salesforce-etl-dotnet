using System.Text;

namespace GuidewireSalesforceEtl.Core.Csv;

/// <summary>
/// Streaming RFC 4180 CSV parser supporting quoted fields, escaped quotes (""),
/// and embedded newlines—used to parse Bulk API 2.0 result streams and Mock uploads.
/// </summary>
public static class Rfc4180CsvReader
{
    public static (IReadOnlyList<string> Headers, List<string[]> Rows) ParseAll(Stream csvStream)
    {
        ArgumentNullException.ThrowIfNull(csvStream);

        using var reader = new StreamReader(
            csvStream,
            Rfc4180CsvStreamWriter.Utf8NoBom,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 16 * 1024,
            leaveOpen: true);

        return ParseAll(reader);
    }

    public static (IReadOnlyList<string> Headers, List<string[]> Rows) ParseAll(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        IReadOnlyList<string>? headers = null;
        var rows = new List<string[]>();

        foreach (string[] record in ReadRecords(reader))
        {
            if (headers is null)
            {
                headers = record;
            }
            else
            {
                rows.Add(record);
            }
        }

        return (headers ?? Array.Empty<string>(), rows);
    }

    public static IEnumerable<string[]> ReadRecords(TextReader reader)
    {
        var currentField = new StringBuilder(128);
        var currentRecord = new List<string>(8);
        bool inQuotes = false;
        bool fieldStarted = false;

        int nextInt;
        while ((nextInt = reader.Read()) != -1)
        {
            char c = (char)nextInt;

            if (inQuotes)
            {
                if (c == '"')
                {
                    int peek = reader.Peek();
                    if (peek == '"')
                    {
                        reader.Read();
                        currentField.Append('"');
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    currentField.Append(c);
                }
            }
            else
            {
                if (c == '"' && !fieldStarted && currentField.Length == 0)
                {
                    inQuotes = true;
                    fieldStarted = true;
                }
                else if (c == ',')
                {
                    currentRecord.Add(currentField.ToString());
                    currentField.Clear();
                    fieldStarted = false;
                }
                else if (c is '\r' or '\n')
                {
                    if (c == '\r' && reader.Peek() == '\n')
                    {
                        reader.Read();
                    }

                    currentRecord.Add(currentField.ToString());
                    currentField.Clear();
                    fieldStarted = false;

                    yield return currentRecord.ToArray();
                    currentRecord.Clear();
                }
                else
                {
                    currentField.Append(c);
                    fieldStarted = true;
                }
            }
        }

        if (inQuotes)
        {
            throw new FormatException("Malformed RFC 4180 CSV payload: unterminated quoted field at end of stream.");
        }

        if (fieldStarted || currentField.Length > 0 || currentRecord.Count > 0)
        {
            currentRecord.Add(currentField.ToString());
            yield return currentRecord.ToArray();
        }
    }
}
