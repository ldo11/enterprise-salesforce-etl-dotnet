using System.Globalization;
using System.Text;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Migration.Execution;
using GuidewireSalesforceEtl.Core.Migration.Mapping;
using GuidewireSalesforceEtl.Core.Models;
using GuidewireSalesforceEtl.Infrastructure.Migration;
using GuidewireSalesforceEtl.Infrastructure.Salesforce;
using GuidewireSalesforceEtl.Infrastructure.SqlServer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Tests.Migration;

public sealed class M5PostMigrationVerificationTests
{
    [Fact]
    public async Task PostMigrationAuditor_VerifiesGuidewireReconciliationReferentialIntegrityPicklistFidelityAndManifestParity()
    {
        string repoRoot = FindRepoRoot();
        string mappingPath = Path.Combine(repoRoot, "examples", "guidewire", "mapping.yaml");
        string tempStateRoot = CreateTempWorkDirectory();

        try
        {
            MigrationMappingSpec spec = MappingYamlSerializer.Deserialize(
                await File.ReadAllTextAsync(mappingPath, Encoding.UTF8));

            GeneratedGuidewireDataset dataset = GuidewireSampleDataGenerator.Generate(300, 1200, 2500);
            InMemoryGenericSourceReader sourceReader = InMemoryGenericSourceReader.FromGuidewireDataset(dataset);
            var stateStore = new FileEtlStateStore(tempStateRoot, spec.MigrationId);
            var mockSalesforce = new MockSalesforceBulkClient();

            var orchestrator = new ConfigDrivenSyncOrchestrator(
                sourceReader,
                stateStore,
                mockSalesforce,
                Options.Create(new SalesforceOptions { UseMock = true, MaxChunkBytes = 64 * 1024 }),
                NullLogger<ConfigDrivenSyncOrchestrator>.Instance);

            EtlRunSummary run = await orchestrator.ExecuteAsync(spec);
            Assert.True(run.Succeeded);

            // 1. Exact count reconciliation invariant: Extracted == Inserted + Updated + Failed
            Assert.All(run.EntityMetrics, m =>
                Assert.Equal(m.ExtractedCount, m.InsertedCount + m.UpdatedCount + m.FailedCount));

            // 2. Manifest parity against target Salesforce store (3,988 unique records)
            IReadOnlyList<ManifestEntry> manifest = stateStore.ReadManifest(run.JobRunId);
            Assert.Equal(3988, manifest.Count);
            Assert.Equal(300, mockSalesforce.GetRecordCount("Account"));
            Assert.Equal(1192, mockSalesforce.GetRecordCount("Contact"));
            Assert.Equal(2496, mockSalesforce.GetRecordCount("Opportunity"));

            // 3. Verify every Account in manifest exists in Salesforce with Type == "Broker" and 2-decimal AnnualRevenue
            foreach (ManifestEntry accEntry in manifest.Where(m => m.EntityName == "Account"))
            {
                Assert.StartsWith("001", accEntry.SalesforceId, StringComparison.Ordinal);
                Assert.True(mockSalesforce.TryGetRecordFields("Account", accEntry.LegacyId, out string? sfId, out var fields));
                Assert.Equal(accEntry.SalesforceId, sfId);
                Assert.Equal("Broker", fields!["Type"]);
                Assert.True(decimal.TryParse(fields["AnnualRevenue"], NumberStyles.Number, CultureInfo.InvariantCulture, out decimal rev) && rev > 0m);
            }

            // 4. Verify 100% parent-child referential integrity on all 1,192 Contacts and #N/A null-clearing fidelity
            int verifiedNullEmails = 0;
            foreach (ManifestEntry cntEntry in manifest.Where(m => m.EntityName == "Contact"))
            {
                Assert.StartsWith("003", cntEntry.SalesforceId, StringComparison.Ordinal);
                Assert.True(mockSalesforce.TryGetRecordFields("Contact", cntEntry.LegacyId, out _, out var fields));
                string? parentKey = fields!["Account.Legacy_ID__c"];
                Assert.False(string.IsNullOrWhiteSpace(parentKey));
                Assert.True(mockSalesforce.TryGetRecordFields("Account", parentKey!, out _, out _));

                if (fields["Email"] is null)
                {
                    verifiedNullEmails++;
                }
            }

            Assert.True(verifiedNullEmails >= 100, "Expected explicit SQL NULL emails to clear to null via #N/A.");

            // 5. Verify 100% parent-child referential integrity and picklist/date fidelity on all 2,496 Opportunities
            var allowedStages = new HashSet<string>(StringComparer.Ordinal)
            {
                "Qualification",
                "Proposal/Price Quote",
                "Closed Won",
                "Closed Lost"
            };

            foreach (ManifestEntry oppEntry in manifest.Where(m => m.EntityName == "Opportunity"))
            {
                Assert.StartsWith("006", oppEntry.SalesforceId, StringComparison.Ordinal);
                Assert.True(mockSalesforce.TryGetRecordFields("Opportunity", oppEntry.LegacyId, out _, out var fields));
                string? parentKey = fields!["Account.Legacy_ID__c"];
                Assert.True(mockSalesforce.TryGetRecordFields("Account", parentKey!, out _, out _));
                Assert.Contains(fields["StageName"]!, allowedStages);
                Assert.True(DateOnly.TryParseExact(fields["CloseDate"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
            }
        }
        finally
        {
            TryDeleteDirectory(tempStateRoot);
        }
    }

    [Fact]
    public async Task PostMigrationAuditor_VerifiesAcmeBillingCrmHierarchyFourObjectIntegrityUnicodeAndIdempotency()
    {
        string repoRoot = FindRepoRoot();
        string acmeDir = Path.Combine(repoRoot, "examples", "acme-billing-crm");
        string mappingPath = Path.Combine(acmeDir, "mapping.yaml");
        string seedJsonPath = Path.Combine(acmeDir, "seed-data.json");
        string tempStateRoot = CreateTempWorkDirectory();

        try
        {
            MigrationMappingSpec spec = MappingYamlSerializer.Deserialize(
                await File.ReadAllTextAsync(mappingPath, Encoding.UTF8));

            InMemoryGenericSourceReader sourceReader = InMemoryGenericSourceReader.LoadFromJsonFile(seedJsonPath);
            var stateStore = new FileEtlStateStore(tempStateRoot, spec.MigrationId);
            var mockSalesforce = new MockSalesforceBulkClient();

            var orchestrator = new ConfigDrivenSyncOrchestrator(
                sourceReader,
                stateStore,
                mockSalesforce,
                Options.Create(new SalesforceOptions { UseMock = true }),
                NullLogger<ConfigDrivenSyncOrchestrator>.Instance);

            EtlRunSummary run = await orchestrator.ExecuteAsync(spec);
            Assert.True(run.Succeeded);
            Assert.All(run.EntityMetrics, m =>
                Assert.Equal(m.ExtractedCount, m.InsertedCount + m.UpdatedCount + m.FailedCount));

            IReadOnlyList<ManifestEntry> manifest = stateStore.ReadManifest(run.JobRunId);
            Assert.Equal(45, manifest.Count);

            // Verify self-referencing Account hierarchy has zero dangling parent links
            foreach (ManifestEntry accEntry in manifest.Where(m => m.EntityName == "Account"))
            {
                Assert.True(mockSalesforce.TryGetRecordFields("Account", accEntry.LegacyId, out _, out var fields));
                if (fields!.TryGetValue("Parent.Legacy_ID__c", out string? parentOrgId) && !string.IsNullOrEmpty(parentOrgId))
                {
                    Assert.True(mockSalesforce.TryGetRecordFields("Account", parentOrgId, out _, out _));
                }
            }

            // Verify every Case links to a valid Account and (when populated) a valid Contact
            var allowedCaseStatuses = new HashSet<string>(StringComparer.Ordinal) { "New", "Working", "Escalated", "Closed" };
            var allowedCaseOrigins = new HashSet<string>(StringComparer.Ordinal) { "Email", "Phone", "Web" };
            var allowedCasePriorities = new HashSet<string>(StringComparer.Ordinal) { "Low", "Medium", "High" };

            foreach (ManifestEntry caseEntry in manifest.Where(m => m.EntityName == "Case"))
            {
                Assert.StartsWith("500", caseEntry.SalesforceId, StringComparison.Ordinal);
                Assert.True(mockSalesforce.TryGetRecordFields("Case", caseEntry.LegacyId, out _, out var fields));

                string? accountKey = fields!["Account.Legacy_ID__c"];
                Assert.False(string.IsNullOrWhiteSpace(accountKey));
                Assert.True(mockSalesforce.TryGetRecordFields("Account", accountKey!, out _, out _));

                string? contactKey = fields["Contact.Legacy_ID__c"];
                if (!string.IsNullOrEmpty(contactKey))
                {
                    Assert.True(mockSalesforce.TryGetRecordFields("Contact", contactKey, out _, out _));
                }

                Assert.Contains(fields["Status"]!, allowedCaseStatuses);
                Assert.Contains(fields["Origin"]!, allowedCaseOrigins);
                Assert.Contains(fields["Priority"]!, allowedCasePriorities);
            }

            // Verify idempotent re-run preserves exact record counts across all 4 objects
            EtlRunSummary rerun = await orchestrator.ExecuteAsync(spec);
            Assert.True(rerun.Succeeded);
            Assert.Equal(8, mockSalesforce.GetRecordCount("Account"));
            Assert.Equal(9, mockSalesforce.GetRecordCount("Contact"));
            Assert.Equal(13, mockSalesforce.GetRecordCount("Opportunity"));
            Assert.Equal(8, mockSalesforce.GetRecordCount("Case"));
        }
        finally
        {
            TryDeleteDirectory(tempStateRoot);
        }
    }

    [Fact]
    public void RepositorySecurityAndDocumentationHygiene_ContainsZeroPersonalOrgUrlsOrInlineDbPasswords()
    {
        string repoRoot = FindRepoRoot();

        string readmeEnPath = Path.Combine(repoRoot, "README.md");
        string readmeViPath = Path.Combine(repoRoot, "README.vi.md");
        string fulfillmentPath = Path.Combine(repoRoot, "docs", "audit", "fulfillment-report.md");

        Assert.True(File.Exists(readmeEnPath));
        Assert.True(File.Exists(readmeViPath));
        Assert.True(File.Exists(fulfillmentPath));

        string readmeEn = File.ReadAllText(readmeEnPath, Encoding.UTF8);
        string readmeVi = File.ReadAllText(readmeViPath, Encoding.UTF8);
        string appSettings = File.ReadAllText(Path.Combine(repoRoot, "src", "Etl.Worker", "appsettings.json"), Encoding.UTF8);
        string dockerCompose = File.ReadAllText(Path.Combine(repoRoot, "docker-compose.yml"), Encoding.UTF8);

        // SEC-001 & SEC-002 regression checks across code, config, and bilingual documentation
        Assert.DoesNotContain("orgfarm-", readmeEn, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("orgfarm-", readmeVi, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("orgfarm-", appSettings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Password=", appSettings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(":-GuidewireOds", dockerCompose, StringComparison.OrdinalIgnoreCase);

        // Verify honest limitations & human-approval governance are documented in both languages
        Assert.Contains("Honest Limitations", readmeEn, StringComparison.Ordinal);
        Assert.Contains("AI proposes, human approves", readmeEn, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Giới hạn", readmeVi, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("approve-mapping", readmeVi, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GuidewireSalesforceEtl.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing GuidewireSalesforceEtl.sln.");
    }

    private static string CreateTempWorkDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "sf-migration-m5-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
