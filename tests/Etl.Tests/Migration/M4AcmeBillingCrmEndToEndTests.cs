using System.Text;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Migration.Execution;
using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Mapping;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Core.Models;
using GuidewireSalesforceEtl.Infrastructure.Migration;
using GuidewireSalesforceEtl.Infrastructure.Salesforce;
using GuidewireSalesforceEtl.Worker.Cli;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Tests.Migration;

public sealed class M4AcmeBillingCrmEndToEndTests
{
    [Fact]
    public async Task AcmeBillingCrm_MigratesFourObjectsWithTwoPassSelfHierarchyIdempotentDeltaAndZeroPiiViaConfigOnly()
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
            MappingApprovalGate.VerifyApprovalOrThrow(spec);

            InMemoryGenericSourceReader sourceReader = InMemoryGenericSourceReader.LoadFromJsonFile(seedJsonPath);
            var stateStore = new FileEtlStateStore(tempStateRoot, spec.MigrationId);
            var mockSalesforce = new MockSalesforceBulkClient();

            var orchestrator = new ConfigDrivenSyncOrchestrator(
                sourceReader,
                stateStore,
                mockSalesforce,
                Options.Create(new SalesforceOptions { UseMock = true, MaxChunkBytes = 32 * 1024 }),
                NullLogger<ConfigDrivenSyncOrchestrator>.Instance);

            // 1. Initial Full Migration Run (Account Pass 1 -> Account Pass 2 -> Contact -> Opportunity -> Case)
            EtlRunSummary firstRun = await orchestrator.ExecuteAsync(spec);
            Assert.True(firstRun.Succeeded);
            Assert.Equal(5, firstRun.EntityMetrics.Count);

            // Step 1: Account Pass 1 (9 orgs in seed, 1 soft-deleted filtered out -> 8 active orgs inserted)
            EntitySyncMetrics accountPass1 = firstRun.EntityMetrics[0];
            Assert.Equal("Account", accountPass1.EntityName);
            Assert.Equal(8, accountPass1.ExtractedCount);
            Assert.Equal(8, accountPass1.InsertedCount);
            Assert.Equal(0, accountPass1.UpdatedCount);
            Assert.Equal(0, accountPass1.FailedCount);

            // Step 2: Account Pass 2 Self-FK (7 parent links updated/cleared, 1 orphan ACME-ORG-9999 -> DLQ)
            EntitySyncMetrics accountPass2 = firstRun.EntityMetrics[1];
            Assert.Equal("Account:Pass2", accountPass2.EntityName);
            Assert.Equal(8, accountPass2.ExtractedCount);
            Assert.Equal(0, accountPass2.InsertedCount);
            Assert.Equal(7, accountPass2.UpdatedCount);
            Assert.Equal(1, accountPass2.FailedCount);

            // Step 3: Contact (12 extracted -> 9 inserted, 3 DLQ: 1 duplicate key, 1 missing LastName, 1 invalid Email)
            EntitySyncMetrics contact = firstRun.EntityMetrics[2];
            Assert.Equal("Contact", contact.EntityName);
            Assert.Equal(12, contact.ExtractedCount);
            Assert.Equal(9, contact.InsertedCount);
            Assert.Equal(0, contact.UpdatedCount);
            Assert.Equal(3, contact.FailedCount);

            // Step 4: Opportunity (15 extracted -> 13 inserted, 2 DLQ: 1 orphan org, 1 negative MRR)
            EntitySyncMetrics opportunity = firstRun.EntityMetrics[3];
            Assert.Equal("Opportunity", opportunity.EntityName);
            Assert.Equal(15, opportunity.ExtractedCount);
            Assert.Equal(13, opportunity.InsertedCount);
            Assert.Equal(0, opportunity.UpdatedCount);
            Assert.Equal(2, opportunity.FailedCount);

            // Step 5: Case (10 extracted -> 8 inserted, 2 DLQ: 1 unmapped status, 1 orphan contact)
            EntitySyncMetrics supportCase = firstRun.EntityMetrics[4];
            Assert.Equal("Case", supportCase.EntityName);
            Assert.Equal(10, supportCase.ExtractedCount);
            Assert.Equal(8, supportCase.InsertedCount);
            Assert.Equal(0, supportCase.UpdatedCount);
            Assert.Equal(2, supportCase.FailedCount);

            // Verify exact Salesforce object totals in MockSalesforceBulkClient
            Assert.Equal(8, mockSalesforce.GetRecordCount("Account"));
            Assert.Equal(9, mockSalesforce.GetRecordCount("Contact"));
            Assert.Equal(13, mockSalesforce.GetRecordCount("Opportunity"));
            Assert.Equal(8, mockSalesforce.GetRecordCount("Case"));

            // Verify forward-referenced Vietnamese subsidiary (ACME-ORG-002 -> ACME-ORG-005) & 3-level hierarchy (001 -> 003 -> 006)
            Assert.True(mockSalesforce.TryGetRecordFields("Account", "ACME-ORG-002", out _, out var org002));
            Assert.Equal("Công ty Cổ phần Phần mềm Sao Khuê", org002!["Name"]);
            Assert.Equal("ACME-ORG-005", org002["Parent.Legacy_ID__c"]);
            Assert.Equal("Customer - Channel", org002["Type"]);

            Assert.True(mockSalesforce.TryGetRecordFields("Account", "ACME-ORG-006", out _, out var org006));
            Assert.Equal("ACME-ORG-003", org006!["Parent.Legacy_ID__c"]);

            Assert.False(mockSalesforce.TryGetRecordFields("Account", "ACME-ORG-009", out _, out _));

            // Verify Opportunity template fallback when subscription_name was null
            Assert.True(mockSalesforce.TryGetRecordFields("Opportunity", "ACME-SUB-002", out _, out var sub002));
            Assert.Equal("ACME-ORG-002 - MID-ANALYTICS-PRO", sub002!["Name"]);
            Assert.Equal("Closed Won", sub002["StageName"]);

            // Verify Case 500-prefix ID, heuristic Contact lookup, and optional null Contact lookup
            Assert.True(mockSalesforce.TryGetRecordFields("Case", "ACME-CASE-002", out string? case002SfId, out var case002));
            Assert.StartsWith("500", case002SfId, StringComparison.Ordinal);
            Assert.Equal("ACME-ORG-002", case002!["Account.Legacy_ID__c"]);
            Assert.Equal("ACME-CNT-002", case002["Contact.Legacy_ID__c"]);
            Assert.Equal("Working", case002["Status"]);
            Assert.Equal("Web", case002["Origin"]);
            Assert.Equal("High", case002["Priority"]);

            Assert.True(mockSalesforce.TryGetRecordFields("Case", "ACME-CASE-006", out _, out var case006));
            Assert.Null(case006!["Contact.Legacy_ID__c"]);

            // Verify all 8 DLQ rows and strict zero-PII enforcement
            IReadOnlyList<DeadLetterRecord> dlq = stateStore.ReadDeadLetters(firstRun.JobRunId);
            Assert.Equal(8, dlq.Count);
            Assert.Contains(dlq, d => d.EntityName == "Account:Pass2" && d.LegacyId == "ACME-ORG-008" && d.ErrorCode == "INVALID_FIELD");
            Assert.Contains(dlq, d => d.EntityName == "Contact" && d.LegacyId == "acme-cnt-002" && d.ErrorCode == "DUPLICATE_EXTERNAL_ID");
            Assert.Contains(dlq, d => d.EntityName == "Contact" && d.LegacyId == "ACME-CNT-010" && d.ErrorCode == "REQUIRED_FIELD_MISSING");
            Assert.Contains(dlq, d => d.EntityName == "Contact" && d.LegacyId == "ACME-CNT-011" && d.ErrorCode == "INVALID_EMAIL_ADDRESS");
            Assert.Contains(dlq, d => d.EntityName == "Opportunity" && d.LegacyId == "ACME-SUB-014" && d.ErrorCode == "INVALID_FIELD");
            Assert.Contains(dlq, d => d.EntityName == "Opportunity" && d.LegacyId == "ACME-SUB-015" && d.ErrorCode == "FIELD_CUSTOM_VALIDATION_EXCEPTION");
            Assert.Contains(dlq, d => d.EntityName == "Case" && d.LegacyId == "ACME-CASE-009" && d.ErrorCode == "UNMAPPED_PICKLIST_VALUE");
            Assert.Contains(dlq, d => d.EntityName == "Case" && d.LegacyId == "ACME-CASE-010" && d.ErrorCode == "INVALID_FIELD");

            Assert.All(dlq, rec =>
            {
                Assert.DoesNotContain("@acme-demo.invalid", rec.RedactedPayloadJson, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("@acme-demo.invalid", rec.ErrorMessage, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("malformed-billing-email-no-domain", rec.ErrorMessage, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("555-01", rec.RedactedPayloadJson, StringComparison.OrdinalIgnoreCase);
            });

            // Verify manifest captured 38 creations + 7 Pass-2 updates = 45 entries
            IReadOnlyList<ManifestEntry> manifest = stateStore.ReadManifest(firstRun.JobRunId);
            Assert.Equal(45, manifest.Count);
            Assert.Equal(38, manifest.Count(m => m.Created));
            Assert.Equal(7, manifest.Count(m => !m.Created));

            // 2. Immediate Re-Run -> 0 Delta Rows Extracted
            EtlRunSummary secondRun = await orchestrator.ExecuteAsync(spec);
            Assert.All(secondRun.EntityMetrics, m => Assert.Equal(0, m.ExtractedCount));

            // 3. Delta #N/A Null-Clear Update on ACME-CNT-001 Phone
            DateTime contactWatermark = await stateStore.GetHighWatermarkAsync("Contact");
            sourceReader.UpsertRow(
                "public",
                "crm_billing_contacts",
                "contact_id",
                new SourceRow(new Dictionary<string, object?>
                {
                    ["contact_id"] = "ACME-CNT-001",
                    ["org_id"] = "ACME-ORG-001",
                    ["first_name"] = "Clara",
                    ["last_name"] = "Bennett",
                    ["work_email"] = "billing.cnt001@acme-demo.invalid",
                    ["work_phone"] = null,
                    ["job_title"] = "CFO",
                    ["updated_at"] = contactWatermark.AddMinutes(10)
                }));

            EtlRunSummary deltaRun = await orchestrator.ExecuteAsync(spec);
            EntitySyncMetrics deltaContact = deltaRun.EntityMetrics.Single(m => m.EntityName == "Contact");
            Assert.Equal(1, deltaContact.ExtractedCount);
            Assert.Equal(0, deltaContact.InsertedCount);
            Assert.Equal(1, deltaContact.UpdatedCount);

            Assert.True(mockSalesforce.TryGetRecordFields("Contact", "ACME-CNT-001", out _, out var updatedCnt001));
            Assert.Null(updatedCnt001!["Phone"]);
            Assert.Equal("CFO", updatedCnt001["Title"]);
        }
        finally
        {
            TryDeleteDirectory(tempStateRoot);
        }
    }

    [Fact]
    public async Task AcmeBillingCrmCliPipeline_MatchesCommittedReferenceArtifactsEndToEnd()
    {
        string repoRoot = FindRepoRoot();
        string acmeDir = Path.Combine(repoRoot, "examples", "acme-billing-crm");
        string tempDir = CreateTempWorkDirectory();

        try
        {
            string schemaPath = Path.Combine(acmeDir, "schema.sql");
            string committedInvPath = Path.Combine(acmeDir, "inventory.json");
            string committedDocPath = Path.Combine(acmeDir, "db-schema-doc.md");
            string committedPlanPath = Path.Combine(acmeDir, "salesforce-metadata-plan.md");
            string mappingPath = Path.Combine(acmeDir, "mapping.yaml");
            string seedPath = Path.Combine(acmeDir, "seed-data.json");
            string scriptPath = Path.Combine(acmeDir, "run-migration.sh");

            Assert.True(File.Exists(committedInvPath));
            Assert.True(File.Exists(committedDocPath));
            Assert.True(File.Exists(committedPlanPath));
            Assert.True(File.Exists(scriptPath));

            string freshInvPath = Path.Combine(tempDir, "inventory.json");
            string freshDocPath = Path.Combine(tempDir, "db-schema-doc.md");
            string freshPlanPath = Path.Combine(tempDir, "salesforce-metadata-plan.md");
            string dqPath = Path.Combine(tempDir, "dq-report.json");
            string stateDir = Path.Combine(tempDir, "state");
            string reconPath = Path.Combine(tempDir, "reconciliation-report.md");

            Assert.Equal(0, await WorkerCommandExecutor.ExecuteAsync(
                ["scan", "--ddl", schemaPath, "--out", freshInvPath],
                new StringWriter(),
                new StringWriter()));

            SchemaInventory committedInv = SchemaInventorySerializer.Deserialize(
                await File.ReadAllTextAsync(committedInvPath, Encoding.UTF8));
            SchemaInventory freshInv = SchemaInventorySerializer.Deserialize(
                await File.ReadAllTextAsync(freshInvPath, Encoding.UTF8));

            Assert.Equal(
                committedInv.Tables.Select(t => $"{t.Schema}.{t.Name}"),
                freshInv.Tables.Select(t => $"{t.Schema}.{t.Name}"));
            Assert.Equal(
                committedInv.Tables.Sum(t => t.ForeignKeys.Count),
                freshInv.Tables.Sum(t => t.ForeignKeys.Count));

            // Verify doc & validate-mapping & plan & run & reconcile all succeed via CLI
            Assert.Equal(0, await WorkerCommandExecutor.ExecuteAsync(
                ["doc", "--inventory", committedInvPath, "--out", freshDocPath],
                new StringWriter(),
                new StringWriter()));
            Assert.Equal(
                (await File.ReadAllTextAsync(committedDocPath, Encoding.UTF8)).Trim(),
                (await File.ReadAllTextAsync(freshDocPath, Encoding.UTF8)).Trim());

            Assert.Equal(0, await WorkerCommandExecutor.ExecuteAsync(
                [
                    "validate-mapping",
                    "--inventory", committedInvPath,
                    "--mapping", mappingPath,
                    "--out-metadata-plan", freshPlanPath,
                    "--require-approved"
                ],
                new StringWriter(),
                new StringWriter()));
            Assert.Equal(
                (await File.ReadAllTextAsync(committedPlanPath, Encoding.UTF8)).Trim(),
                (await File.ReadAllTextAsync(freshPlanPath, Encoding.UTF8)).Trim());

            Assert.Equal(0, await WorkerCommandExecutor.ExecuteAsync(
                [
                    "plan",
                    "--inventory", committedInvPath,
                    "--mapping", mappingPath,
                    "--seed-json", seedPath,
                    "--out", dqPath
                ],
                new StringWriter(),
                new StringWriter()));

            Assert.Equal(0, await WorkerCommandExecutor.ExecuteAsync(
                [
                    "run",
                    "--mapping", mappingPath,
                    "--mock",
                    "--seed-json", seedPath,
                    "--state-dir", stateDir
                ],
                new StringWriter(),
                new StringWriter()));

            Assert.Equal(0, await WorkerCommandExecutor.ExecuteAsync(
                [
                    "reconcile",
                    "--run-dir", Path.Combine(stateDir, "acme-billing-crm"),
                    "--out", reconPath
                ],
                new StringWriter(),
                new StringWriter()));

            string reconMd = await File.ReadAllTextAsync(reconPath, Encoding.UTF8);
            Assert.Contains("PASS (Extracted == Inserted + Updated + Failed)", reconMd, StringComparison.Ordinal);
            Assert.Contains("`Account:Pass2`", reconMd, StringComparison.Ordinal);
            Assert.Contains("`Case`", reconMd, StringComparison.Ordinal);
            Assert.False(StrictIdentifierValidator.ContainsSecretValuePattern(reconMd));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void ProductionSourceTree_ContainsZeroAcmeBillingCrmSpecificCSharpEntityOrMapperCode()
    {
        string repoRoot = FindRepoRoot();
        string srcRoot = Path.Combine(repoRoot, "src");

        string[] forbiddenDomainIdentifiers =
        [
            "acme-billing-crm",
            "AcmeBilling",
            "crm_organizations",
            "crm_billing_contacts",
            "crm_subscriptions",
            "crm_support_cases"
        ];

        foreach (string csFile in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (csFile.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                csFile.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string codeWithoutLineComments = string.Join(
                '\n',
                File.ReadAllLines(csFile, Encoding.UTF8)
                    .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));

            foreach (string forbidden in forbiddenDomainIdentifiers)
            {
                Assert.DoesNotContain(forbidden, codeWithoutLineComments, StringComparison.OrdinalIgnoreCase);
            }
        }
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
        string path = Path.Combine(Path.GetTempPath(), "sf-migration-m4-tests-" + Guid.NewGuid().ToString("N"));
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
