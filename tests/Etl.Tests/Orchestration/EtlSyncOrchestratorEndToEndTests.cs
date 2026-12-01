using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Entities;
using GuidewireSalesforceEtl.Core.Models;
using GuidewireSalesforceEtl.Core.Orchestration;
using GuidewireSalesforceEtl.Infrastructure.Salesforce;
using GuidewireSalesforceEtl.Infrastructure.SqlServer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Tests.Orchestration;

public sealed class EtlSyncOrchestratorEndToEndTests
{
    [Fact]
    public async Task ExecuteSyncAsync_Reconciles4000SeededRowsIsolates12InvalidToDlqAndSupportsIdempotentDeltaUpdates()
    {
        var jobOptions = Options.Create(new EtlJobOptions
        {
            SeedAgencyCount = 300,
            SeedContactCount = 1200,
            SeedSubmissionCount = 2500
        });

        var sfOptions = Options.Create(new SalesforceOptions
        {
            UseMock = true,
            MaxChunkBytes = 64 * 1024 // Force multi-chunk streaming across 2,500 submissions
        });

        var odsStore = new InMemoryGuidewireOdsStore(jobOptions);
        var mockSalesforce = new MockSalesforceBulkClient();

        SeedSummary seed = await odsStore.SeedAsync();
        Assert.Equal(300, seed.AgenciesSeeded);
        Assert.Equal(1200, seed.ContactsSeeded);
        Assert.Equal(2500, seed.SubmissionsSeeded);
        Assert.Equal(12, seed.IntentionalInvalidRows);

        var orchestrator = new EtlSyncOrchestrator(
            odsStore,
            odsStore,
            mockSalesforce,
            sfOptions,
            NullLogger<EtlSyncOrchestrator>.Instance);

        // 1. Initial Full Delta Run
        EtlRunSummary firstRun = await orchestrator.ExecuteSyncAsync();

        Assert.True(firstRun.Succeeded);
        Assert.Equal(3, firstRun.EntityMetrics.Count);

        EntitySyncMetrics accountMetrics = firstRun.EntityMetrics[0];
        Assert.Equal(SalesforceEntityNames.Account, accountMetrics.EntityName);
        Assert.Equal(300, accountMetrics.ExtractedCount);
        Assert.Equal(300, accountMetrics.InsertedCount);
        Assert.Equal(0, accountMetrics.UpdatedCount);
        Assert.Equal(0, accountMetrics.FailedCount);

        EntitySyncMetrics contactMetrics = firstRun.EntityMetrics[1];
        Assert.Equal(SalesforceEntityNames.Contact, contactMetrics.EntityName);
        Assert.Equal(1200, contactMetrics.ExtractedCount);
        Assert.Equal(1192, contactMetrics.InsertedCount);
        Assert.Equal(0, contactMetrics.UpdatedCount);
        Assert.Equal(8, contactMetrics.FailedCount);

        EntitySyncMetrics opportunityMetrics = firstRun.EntityMetrics[2];
        Assert.Equal(SalesforceEntityNames.Opportunity, opportunityMetrics.EntityName);
        Assert.Equal(2500, opportunityMetrics.ExtractedCount);
        Assert.Equal(2496, opportunityMetrics.InsertedCount);
        Assert.Equal(0, opportunityMetrics.UpdatedCount);
        Assert.Equal(4, opportunityMetrics.FailedCount);
        Assert.True(opportunityMetrics.ChunkCount > 1, "Expected 2,500 opportunities to stream across multiple 64 KiB chunks.");

        Assert.Equal(12, odsStore.DeadLetters.Count);
        Assert.Equal(4, odsStore.DeadLetters.Count(d => d.EntityName == "Contact" && d.ErrorCode == "REQUIRED_FIELD_MISSING"));
        Assert.Equal(4, odsStore.DeadLetters.Count(d => d.EntityName == "Contact" && d.ErrorCode == "INVALID_EMAIL_ADDRESS"));
        Assert.Equal(2, odsStore.DeadLetters.Count(d => d.EntityName == "Opportunity" && d.ErrorCode == "INVALID_FIELD"));
        Assert.Equal(2, odsStore.DeadLetters.Count(d => d.EntityName == "Opportunity" && d.ErrorCode == "REQUIRED_FIELD_MISSING"));

        // Verify Zero-PII rule on persisted Dead-Letter payloads
        Assert.All(odsStore.DeadLetters, dlq =>
            Assert.DoesNotContain("@broker-network.example.com", dlq.RedactedPayloadJson, StringComparison.OrdinalIgnoreCase));

        // 2. Immediate Second Run with Zero ODS Changes -> Zero Extracted Rows
        EtlRunSummary noOpRun = await orchestrator.ExecuteSyncAsync();
        Assert.All(noOpRun.EntityMetrics, m => Assert.Equal(0, m.ExtractedCount));

        // 3. Delta Update Run: Clear an existing Contact's Email via explicit SQL NULL -> '#N/A'
        Assert.True(mockSalesforce.TryGetRecordFields("Contact", "GW-CNT-5001", out string? originalSfId, out var beforeFields));
        Assert.NotNull(beforeFields!["Email"]);

        DateTime currentContactWatermark = await odsStore.GetHighWatermarkAsync(SalesforceEntityNames.Contact);
        odsStore.UpsertContact(new GwProducerContact(
            ContactPublicId: "GW-CNT-5001",
            ParentProducerCode: "GW-AGY-1001",
            FirstName: "Evelyn",
            LastName: "Vance",
            Email: null, // Explicit SQL NULL -> clears Email in Salesforce via '#N/A'
            Phone: "312-555-9900",
            LastModifiedUtc: currentContactWatermark.AddMinutes(5)));

        EtlRunSummary deltaRun = await orchestrator.ExecuteSyncAsync();
        EntitySyncMetrics deltaContactMetrics = deltaRun.EntityMetrics.Single(m => m.EntityName == SalesforceEntityNames.Contact);

        Assert.Equal(1, deltaContactMetrics.ExtractedCount);
        Assert.Equal(0, deltaContactMetrics.InsertedCount);
        Assert.Equal(1, deltaContactMetrics.UpdatedCount);
        Assert.Equal(0, deltaContactMetrics.FailedCount);

        Assert.True(mockSalesforce.TryGetRecordFields("Contact", "GW-CNT-5001", out string? updatedSfId, out var afterFields));
        Assert.Equal(originalSfId, updatedSfId);
        Assert.Null(afterFields!["Email"]);
        Assert.Equal("312-555-9900", afterFields["Phone"]);
    }

    [Fact]
    public async Task ExecuteSyncAsync_DoesNotAdvanceWatermarksWhenChildEntityThrowsFatalTransportException()
    {
        var jobOptions = Options.Create(new EtlJobOptions
        {
            SeedAgencyCount = 10,
            SeedContactCount = 20,
            SeedSubmissionCount = 30
        });

        var sfOptions = Options.Create(new SalesforceOptions { UseMock = true });
        var odsStore = new InMemoryGuidewireOdsStore(jobOptions);
        await odsStore.SeedAsync();

        var failingClient = new FaultInjectingBulkClient(failOnObject: SalesforceEntityNames.Opportunity);
        var orchestrator = new EtlSyncOrchestrator(
            odsStore,
            odsStore,
            failingClient,
            sfOptions,
            NullLogger<EtlSyncOrchestrator>.Instance);

        await Assert.ThrowsAsync<HttpRequestException>(() => orchestrator.ExecuteSyncAsync());

        // Even though Account and Contact completed before Opportunity threw, NO watermarks may advance.
        Assert.Equal(SqlEtlStateStore.DefaultInitialWatermarkUtc, await odsStore.GetHighWatermarkAsync(SalesforceEntityNames.Account));
        Assert.Equal(SqlEtlStateStore.DefaultInitialWatermarkUtc, await odsStore.GetHighWatermarkAsync(SalesforceEntityNames.Contact));
        Assert.Equal(SqlEtlStateStore.DefaultInitialWatermarkUtc, await odsStore.GetHighWatermarkAsync(SalesforceEntityNames.Opportunity));
    }

    private sealed class FaultInjectingBulkClient(string failOnObject) : ISalesforceBulkClient
    {
        private readonly MockSalesforceBulkClient _inner = new();

        public Task<BulkUpsertBatchResult> UpsertCsvStreamAsync(
            string objectName,
            string externalIdFieldName,
            Stream csvStream,
            CancellationToken cancellationToken = default)
        {
            if (objectName.Equals(failOnObject, StringComparison.OrdinalIgnoreCase))
            {
                throw new HttpRequestException($"Simulated unrecoverable Salesforce outage while syncing {objectName}.");
            }

            return _inner.UpsertCsvStreamAsync(objectName, externalIdFieldName, csvStream, cancellationToken);
        }
    }
}
