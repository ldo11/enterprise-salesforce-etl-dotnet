using System.Net;
using System.Net.Http.Headers;
using System.Text;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Csv;
using GuidewireSalesforceEtl.Core.Models;
using GuidewireSalesforceEtl.Infrastructure.Salesforce;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Tests.Salesforce;

public sealed class SalesforceBulkApiClientPollyTests
{
    [Fact]
    public async Task UpsertCsvStreamAsync_RetriesOnHttp429And503AndCompletesFiveStepLifecycle()
    {
        var options = new SalesforceOptions
        {
            DomainUrl = "https://example-dev-ed.develop.my.salesforce.com",
            ApiVersion = "v60.0",
            ClientId = "test-client-id",
            ClientSecret = "test-client-secret",
            UseMock = false,
            ConfirmSandbox = true,
            PollIntervalMilliseconds = 5,
            MaxPollAttempts = 10,
            HttpRetryCount = 3,
            HttpBaseDelayMilliseconds = 10
        };

        var fakeServer = new SimulatedSalesforceHttpHandler();

        var services = new ServiceCollection();
        services.AddSingleton<IOptions<SalesforceOptions>>(Options.Create(options));

        services
            .AddHttpClient<ISalesforceAuthClient, SalesforceAuthClient>()
            .ConfigurePrimaryHttpMessageHandler(() => fakeServer)
            .AddPolicyHandler(SalesforceResiliencePolicies.CreateRetryPolicy(options));

        services
            .AddHttpClient<SalesforceBulkApiClient>()
            .ConfigurePrimaryHttpMessageHandler(() => fakeServer)
            .AddPolicyHandler(SalesforceResiliencePolicies.CreateRetryPolicy(options));

        await using ServiceProvider provider = services.BuildServiceProvider();
        SalesforceBulkApiClient client = provider.GetRequiredService<SalesforceBulkApiClient>();

        using var csvPayload = new MemoryStream();
        await using (var writer = new Rfc4180CsvStreamWriter(csvPayload, leaveOpen: true))
        {
            await writer.WriteHeaderAsync(SalesforceAccountRecord.Headers);
            await writer.WriteRowAsync(new string?[] { "GW-AGY-1001", "Apex Risk", "Broker", "IL", "1200000.00" });
            await writer.WriteRowAsync(new string?[] { "GW-AGY-1002", "Harbor Risk", "Broker", "NY", "3400000.00" });
            await writer.WriteRowAsync(new string?[] { "GW-AGY-1003", "", "Broker", "TX", "500000.00" });
            await writer.WriteRowAsync(new string?[] { "GW-AGY-1004", "Deferred Risk", "Broker", "CA", "750000.00" });
            await writer.FlushAsync();
        }

        csvPayload.Position = 0;

        BulkUpsertBatchResult result = await client.UpsertCsvStreamAsync(
            SalesforceEntityNames.Account,
            SalesforceEntityNames.ExternalIdField,
            csvPayload);

        Assert.Equal("750xx0000042ABC", result.SalesforceJobId);
        Assert.Equal(1, result.InsertedCount);
        Assert.Equal(1, result.UpdatedCount);
        Assert.Equal(1, result.UnprocessedCount);
        Assert.Equal(2, result.FailedRecords.Count);

        Assert.Contains(result.FailedRecords, f =>
            f.LegacyId == "GW-AGY-1003" && f.ErrorCode == "REQUIRED_FIELD_MISSING" && !f.IsUnprocessed);
        Assert.Contains(result.FailedRecords, f =>
            f.LegacyId == "GW-AGY-1004" && f.ErrorCode == "UNPROCESSED_RECORD" && f.IsUnprocessed);

        // Verify Polly retried transient 429 on OAuth and 503 on PUT /batches without losing the CSV payload
        Assert.Equal(2, fakeServer.TokenCalls);
        Assert.Equal(2, fakeServer.BatchPutCalls);
        Assert.Contains("GW-AGY-1001", fakeServer.LastUploadedCsvBody, StringComparison.Ordinal);
        Assert.Contains("GW-AGY-1004", fakeServer.LastUploadedCsvBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MockSalesforceBulkClient_RejectsUnquotedCrLfPayloads()
    {
        var mock = new MockSalesforceBulkClient();
        byte[] crlfBytes = Encoding.UTF8.GetBytes(
            "Legacy_ID__c,Name,Type,BillingState,AnnualRevenue\r\nGW-AGY-1001,Test,Broker,IL,100.00\r\n");

        using var badStream = new MemoryStream(crlfBytes);

        await Assert.ThrowsAsync<FormatException>(() =>
            mock.UpsertCsvStreamAsync(
                SalesforceEntityNames.Account,
                SalesforceEntityNames.ExternalIdField,
                badStream));
    }

    private sealed class SimulatedSalesforceHttpHandler : HttpMessageHandler
    {
        public int TokenCalls { get; private set; }
        public int BatchPutCalls { get; private set; }
        public int PollCalls { get; private set; }
        public string LastUploadedCsvBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath ?? string.Empty;

            if (request.Method == HttpMethod.Post && path.EndsWith("/services/oauth2/token", StringComparison.Ordinal))
            {
                TokenCalls++;
                if (TokenCalls == 1)
                {
                    var throttled = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    throttled.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMilliseconds(15));
                    return throttled;
                }

                return JsonResponse(HttpStatusCode.OK, """
                    {
                      "access_token": "mock_live_access_token",
                      "instance_url": "https://example-dev-ed.develop.my.salesforce.com"
                    }
                    """);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/services/data/v60.0/jobs/ingest", StringComparison.Ordinal))
            {
                string createJson = await request.Content!.ReadAsStringAsync(cancellationToken);
                Assert.Contains("\"lineEnding\":\"LF\"", createJson, StringComparison.Ordinal);
                Assert.Contains("\"operation\":\"upsert\"", createJson, StringComparison.Ordinal);

                return JsonResponse(HttpStatusCode.OK, """{"id":"750xx0000042ABC","state":"Open"}""");
            }

            if (request.Method == HttpMethod.Put && path.EndsWith("/jobs/ingest/750xx0000042ABC/batches", StringComparison.Ordinal))
            {
                BatchPutCalls++;
                LastUploadedCsvBody = await request.Content!.ReadAsStringAsync(cancellationToken);

                if (BatchPutCalls == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                }

                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Patch && path.EndsWith("/jobs/ingest/750xx0000042ABC", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, """{"id":"750xx0000042ABC","state":"UploadComplete"}""");
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/jobs/ingest/750xx0000042ABC", StringComparison.Ordinal))
            {
                PollCalls++;
                string state = PollCalls == 1 ? "InProgress" : "JobComplete";
                return JsonResponse(HttpStatusCode.OK, $$"""{"id":"750xx0000042ABC","state":"{{state}}"}""");
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/successfulResults", StringComparison.Ordinal))
            {
                return CsvResponse(
                    "\"sf__Id\",\"sf__Created\",\"Legacy_ID__c\"\n" +
                    "\"001xx000000001AAA\",\"true\",\"GW-AGY-1001\"\n" +
                    "\"001xx000000002AAA\",\"false\",\"GW-AGY-1002\"\n");
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/failedResults", StringComparison.Ordinal))
            {
                return CsvResponse(
                    "\"sf__Id\",\"sf__Error\",\"Legacy_ID__c\"\n" +
                    "\"\",\"REQUIRED_FIELD_MISSING:Required fields are missing: [Name]:Name --\",\"GW-AGY-1003\"\n");
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/unprocessedRecords", StringComparison.Ordinal))
            {
                return CsvResponse(
                    "\"Legacy_ID__c\",\"Name\",\"Type\",\"BillingState\",\"AnnualRevenue\"\n" +
                    "\"GW-AGY-1004\",\"Deferred Risk\",\"Broker\",\"CA\",\"750000.00\"\n");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonResponse(HttpStatusCode code, string json) =>
            new(code)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };

        private static HttpResponseMessage CsvResponse(string csv) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(csv, Rfc4180CsvStreamWriter.Utf8NoBom, "text/csv")
            };
    }
}
