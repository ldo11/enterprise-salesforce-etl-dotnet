using System.Runtime.CompilerServices;
using System.Text;
using GuidewireSalesforceEtl.Core.Models;

namespace GuidewireSalesforceEtl.Core.Csv;

public sealed class CsvPayloadChunk : IDisposable
{
    public CsvPayloadChunk(
        MemoryStream csvStream,
        int rowCount,
        int byteLength,
        DateTime maxLastModifiedUtc,
        IReadOnlyDictionary<string, string> redactedDiagnosticsByLegacyId)
    {
        CsvStream = csvStream;
        RowCount = rowCount;
        ByteLength = byteLength;
        MaxLastModifiedUtc = maxLastModifiedUtc;
        RedactedDiagnosticsByLegacyId = redactedDiagnosticsByLegacyId;
    }

    public MemoryStream CsvStream { get; }

    public int RowCount { get; }

    public int ByteLength { get; }

    public DateTime MaxLastModifiedUtc { get; }

    public IReadOnlyDictionary<string, string> RedactedDiagnosticsByLegacyId { get; }

    public void Dispose() => CsvStream.Dispose();
}

/// <summary>
/// Consumes an asynchronous source entity stream and emits UTF-8 LF CSV chunks strictly
/// bounded below <c>maxChunkBytes</c> (default 100 MiB, safely under Salesforce's 150 MB limit).
/// </summary>
public static class CsvChunkingProcessor
{
    public const int SalesforceHardCeilingBytes = 150 * 1024 * 1024;

    public static async IAsyncEnumerable<CsvPayloadChunk> CreateChunksAsync<TSource, TRecord>(
        IAsyncEnumerable<TSource> sourceStream,
        IReadOnlyList<string> headers,
        Func<TSource, (TRecord Record, DateTime LastModifiedUtc)> mapper,
        int maxChunkBytes,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where TRecord : ISalesforceCsvRecord
    {
        ArgumentNullException.ThrowIfNull(sourceStream);
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(mapper);

        if (maxChunkBytes <= 0 || maxChunkBytes >= SalesforceHardCeilingBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxChunkBytes),
                maxChunkBytes,
                $"maxChunkBytes must be positive and strictly below Salesforce's 150 MB ({SalesforceHardCeilingBytes} bytes) limit.");
        }

        var lineBuilder = new StringBuilder(256);
        string headerRow = Rfc4180CsvStreamWriter.FormatHeaderRow(headers, lineBuilder);
        byte[] headerBytes = Rfc4180CsvStreamWriter.Utf8NoBom.GetBytes(headerRow);

        if (headerBytes.Length >= maxChunkBytes)
        {
            throw new InvalidOperationException(
                $"CSV header ({headerBytes.Length} bytes) exceeds configured maxChunkBytes ({maxChunkBytes} bytes).");
        }

        MemoryStream? chunkStream = null;
        Dictionary<string, string>? diagnostics = null;
        int currentRows = 0;
        DateTime chunkMaxWatermark = DateTime.MinValue;
        string?[] rowValues = new string?[headers.Count];

        await foreach (TSource sourceItem in sourceStream.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            (TRecord record, DateTime lastModifiedUtc) = mapper(sourceItem);
            Array.Clear(rowValues);
            record.WriteValues(rowValues);

            string formattedRow = Rfc4180CsvStreamWriter.FormatDataRow(rowValues, lineBuilder);
            byte[] rowBytes = Rfc4180CsvStreamWriter.Utf8NoBom.GetBytes(formattedRow);

            if (headerBytes.Length + rowBytes.Length > maxChunkBytes)
            {
                chunkStream?.Dispose();
                throw new InvalidOperationException(
                    $"Single CSV record '{record.LegacyId}' ({rowBytes.Length} bytes + {headerBytes.Length} header bytes) exceeds maxChunkBytes ({maxChunkBytes} bytes).");
            }

            if (chunkStream is not null && chunkStream.Length + rowBytes.Length > maxChunkBytes)
            {
                chunkStream.Position = 0;
                yield return new CsvPayloadChunk(
                    chunkStream,
                    currentRows,
                    (int)chunkStream.Length,
                    chunkMaxWatermark,
                    diagnostics!);

                chunkStream = null;
                diagnostics = null;
                currentRows = 0;
                chunkMaxWatermark = DateTime.MinValue;
            }

            if (chunkStream is null)
            {
                chunkStream = new MemoryStream(Math.Min(maxChunkBytes, 64 * 1024));
                chunkStream.Write(headerBytes, 0, headerBytes.Length);
                diagnostics = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            chunkStream.Write(rowBytes, 0, rowBytes.Length);
            currentRows++;

            if (!string.IsNullOrWhiteSpace(record.LegacyId))
            {
                diagnostics![record.LegacyId] = record.ToRedactedDiagnosticJson();
            }

            if (lastModifiedUtc > chunkMaxWatermark)
            {
                chunkMaxWatermark = lastModifiedUtc;
            }
        }

        if (chunkStream is not null && currentRows > 0)
        {
            chunkStream.Position = 0;
            yield return new CsvPayloadChunk(
                chunkStream,
                currentRows,
                (int)chunkStream.Length,
                chunkMaxWatermark,
                diagnostics!);
        }
        else
        {
            chunkStream?.Dispose();
        }
    }
}
