using System.Text;
using GuidewireSalesforceEtl.Core.Csv;
using GuidewireSalesforceEtl.Core.Entities;
using GuidewireSalesforceEtl.Core.Mapping;
using GuidewireSalesforceEtl.Core.Models;

namespace GuidewireSalesforceEtl.Tests.Csv;

public sealed class Rfc4180CsvAndChunkingTests
{
    [Fact]
    public async Task Rfc4180CsvStreamWriter_EnforcesUtf8NoBomStrictLfAndSalesforceNullTokens()
    {
        using var stream = new MemoryStream();
        await using (var writer = new Rfc4180CsvStreamWriter(stream, leaveOpen: true))
        {
            await writer.WriteHeaderAsync(SalesforceContactRecord.Headers);
            await writer.WriteRowAsync(new string?[]
            {
                "GW-CNT-5001",
                "GW-AGY-1001",
                null,
                "O'Connor, \"Premier\" Jr.",
                null,
                ""
            });
            await writer.FlushAsync();
        }

        byte[] bytes = stream.ToArray();

        // Must NOT emit a UTF-8 BOM (0xEF, 0xBB, 0xBF)
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);

        // Must NOT emit CR ('\r') bytes anywhere outside quoted fields
        Assert.DoesNotContain((byte)'\r', bytes);
        Assert.Equal((byte)'\n', bytes[^1]);

        string csvText = Encoding.UTF8.GetString(bytes);
        string[] lines = csvText.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, lines.Length);
        Assert.Equal("Legacy_ID__c,Account.Legacy_ID__c,FirstName,LastName,Email,Phone", lines[0]);
        Assert.Equal("GW-CNT-5001,GW-AGY-1001,#N/A,\"O'Connor, \"\"Premier\"\" Jr.\",#N/A,", lines[1]);
    }

    [Fact]
    public void Rfc4180CsvReader_RoundTripsEmbeddedNewlinesCommasAndQuotes()
    {
        string?[] originalRow =
        [
            "SUB-2026-00099",
            "GW-AGY-1005",
            "Cascade \"Timber\", LLC\nDivision B",
            "Qualification",
            "125000.50",
            "2026-12-01",
            "General Liability"
        ];

        string header = Rfc4180CsvStreamWriter.FormatHeaderRow(SalesforceOpportunityRecord.Headers);
        string data = Rfc4180CsvStreamWriter.FormatDataRow(originalRow);

        using var reader = new StringReader(header + data);
        (IReadOnlyList<string> parsedHeaders, List<string[]> rows) = Rfc4180CsvReader.ParseAll(reader);

        Assert.Equal(SalesforceOpportunityRecord.Headers, parsedHeaders);
        Assert.Single(rows);
        Assert.Equal("Cascade \"Timber\", LLC\nDivision B", rows[0][2]);
    }

    [Fact]
    public async Task CsvChunkingProcessor_SplitsBatchesBelowByteCeilingAndRepeatsHeaders()
    {
        var baseUtc = new DateTime(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);
        var agencies = Enumerable.Range(1, 25)
            .Select(i => new GwProducerCode(
                ProducerCode: $"GW-AGY-{1000 + i}",
                AgencyName: $"Continental Commercial Risk Brokerage Partner #{1000 + i}",
                AgencyStatus: "Active",
                Tier: "Gold",
                StateCode: "NY",
                WrittenPremiumYtd: 1_500_000.00m + i,
                LastModifiedUtc: baseUtc.AddMinutes(i)))
            .ToList();

        const int tightMaxBytes = 420;
        var chunks = new List<(int RowCount, int ByteLength, List<string[]> ParsedRows, IReadOnlyList<string> Headers)>();

        await foreach (CsvPayloadChunk chunk in CsvChunkingProcessor.CreateChunksAsync(
            ToAsyncEnumerable(agencies),
            SalesforceAccountRecord.Headers,
            a => (GuidewireToSalesforceMapper.MapAccount(a), a.LastModifiedUtc),
            maxChunkBytes: tightMaxBytes))
        {
            using (chunk)
            {
                Assert.True(chunk.ByteLength <= tightMaxBytes, $"Chunk size {chunk.ByteLength} exceeded {tightMaxBytes}.");
                (IReadOnlyList<string> headers, List<string[]> rows) = Rfc4180CsvReader.ParseAll(chunk.CsvStream);
                chunks.Add((chunk.RowCount, chunk.ByteLength, rows, headers));
            }
        }

        Assert.True(chunks.Count >= 5, "Expected payload to be split across multiple small chunks.");
        Assert.Equal(25, chunks.Sum(c => c.RowCount));
        Assert.All(chunks, c => Assert.Equal(SalesforceAccountRecord.Headers, c.Headers));
    }

    [Fact]
    public async Task CsvChunkingProcessor_RejectsMaxChunkBytesAtOrAbove150MbLimit()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await foreach (CsvPayloadChunk _ in CsvChunkingProcessor.CreateChunksAsync(
                ToAsyncEnumerable(Array.Empty<GwProducerCode>()),
                SalesforceAccountRecord.Headers,
                a => (GuidewireToSalesforceMapper.MapAccount(a), a.LastModifiedUtc),
                maxChunkBytes: CsvChunkingProcessor.SalesforceHardCeilingBytes))
            {
            }
        });
    }

    private static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(IEnumerable<T> items)
    {
        foreach (T item in items)
        {
            await Task.Yield();
            yield return item;
        }
    }
}
