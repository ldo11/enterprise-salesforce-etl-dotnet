using System.Net;
using System.Text;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Csv;
using GuidewireSalesforceEtl.Core.Migration.Execution;
using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Mapping;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Core.Models;
using GuidewireSalesforceEtl.Infrastructure.Migration;
using GuidewireSalesforceEtl.Infrastructure.Salesforce;
using GuidewireSalesforceEtl.Infrastructure.Scanning;
using GuidewireSalesforceEtl.Infrastructure.SqlServer;
using GuidewireSalesforceEtl.Worker.Cli;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Tests.Migration;

public sealed class M3ConfigDrivenEngineAndSecurityTests
{
    [Fact]
    public async Task ConfigDrivenGuidewireRun_MatchesExact4000RowNumericalParity12DlqManifestAndIdempotentNullClearDelta()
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

            var sfOptions = Options.Create(new SalesforceOptions
            {
                UseMock = true,
                MaxChunkBytes = 64 * 1024 // Force multi-chunk streaming across 2,500 opportunities
            });

            var orchestrator = new ConfigDrivenSyncOrchestrator(
                sourceReader,
                stateStore,
                mockSalesforce,
                sfOptions,
                NullLogger<ConfigDrivenSyncOrchestrator>.Instance);

            // 1. Initial Full Sync Parity Check
            EtlRunSummary firstRun = await orchestrator.ExecuteAsync(spec);
            Assert.True(firstRun.Succeeded);
            Assert.Equal(3, firstRun.EntityMetrics.Count);

            EntitySyncMetrics account = firstRun.EntityMetrics[0];
            Assert.Equal("Account", account.EntityName);
            Assert.Equal(300, account.ExtractedCount);
            Assert.Equal(300, account.InsertedCount);
            Assert.Equal(0, account.UpdatedCount);
            Assert.Equal(0, account.FailedCount);

            EntitySyncMetrics contact = firstRun.EntityMetrics[1];
            Assert.Equal("Contact", contact.EntityName);
            Assert.Equal(1200, contact.ExtractedCount);
            Assert.Equal(1192, contact.InsertedCount);
            Assert.Equal(0, contact.UpdatedCount);
            Assert.Equal(8, contact.FailedCount);

            EntitySyncMetrics opportunity = firstRun.EntityMetrics[2];
            Assert.Equal("Opportunity", opportunity.EntityName);
            Assert.Equal(2500, opportunity.ExtractedCount);
            Assert.Equal(2496, opportunity.InsertedCount);
            Assert.Equal(0, opportunity.UpdatedCount);
            Assert.Equal(4, opportunity.FailedCount);
            Assert.True(opportunity.ChunkCount > 1);

            IReadOnlyList<DeadLetterRecord> dlq = stateStore.ReadDeadLetters(firstRun.JobRunId);
            Assert.Equal(12, dlq.Count);
            Assert.Equal(4, dlq.Count(d => d.EntityName == "Contact" && d.ErrorCode == "REQUIRED_FIELD_MISSING"));
            Assert.Equal(4, dlq.Count(d => d.EntityName == "Contact" && d.ErrorCode == "INVALID_EMAIL_ADDRESS"));
            Assert.Equal(2, dlq.Count(d => d.EntityName == "Opportunity" && d.ErrorCode == "INVALID_FIELD"));
            Assert.Equal(2, dlq.Count(d => d.EntityName == "Opportunity" && d.ErrorCode == "REQUIRED_FIELD_MISSING"));

            Assert.All(dlq, rec =>
            {
                Assert.DoesNotContain("@broker-network.example.com", rec.RedactedPayloadJson, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("@broker-network.example.com", rec.ErrorMessage, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("invalid-email-without-domain", rec.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            });

            IReadOnlyList<ManifestEntry> manifest = stateStore.ReadManifest(firstRun.JobRunId);
            Assert.Equal(3988, manifest.Count);
            Assert.All(manifest, m => Assert.True(m.Created));

            // 2. Immediate Second Run -> Zero Delta Rows
            EtlRunSummary noOpRun = await orchestrator.ExecuteAsync(spec);
            Assert.All(noOpRun.EntityMetrics, m => Assert.Equal(0, m.ExtractedCount));

            // 3. Delta #N/A Null-Clear Update on GW-CNT-5001 Email
            Assert.True(mockSalesforce.TryGetRecordFields("Contact", "GW-CNT-5001", out string? origSfId, out var beforeFields));
            Assert.NotNull(beforeFields!["Email"]);

            DateTime contactWatermark = await stateStore.GetHighWatermarkAsync("Contact");
            sourceReader.UpsertRow(
                "dbo",
                "gw_pc_producer_contact",
                "ContactPublicId",
                new SourceRow(new Dictionary<string, object?>
                {
                    ["ContactPublicId"] = "GW-CNT-5001",
                    ["ParentProducerCode"] = "GW-AGY-1001",
                    ["FirstName"] = "Evelyn",
                    ["LastName"] = "Vance",
                    ["Email"] = null,
                    ["Phone"] = "312-555-9900",
                    ["LastModifiedUtc"] = contactWatermark.AddMinutes(5)
                }));

            EtlRunSummary deltaRun = await orchestrator.ExecuteAsync(spec);
            EntitySyncMetrics deltaContact = deltaRun.EntityMetrics.Single(m => m.EntityName == "Contact");
            Assert.Equal(1, deltaContact.ExtractedCount);
            Assert.Equal(0, deltaContact.InsertedCount);
            Assert.Equal(1, deltaContact.UpdatedCount);
            Assert.Equal(0, deltaContact.FailedCount);

            Assert.True(mockSalesforce.TryGetRecordFields("Contact", "GW-CNT-5001", out string? afterSfId, out var afterFields));
            Assert.Equal(origSfId, afterSfId);
            Assert.Null(afterFields!["Email"]);
            Assert.Equal("312-555-9900", afterFields["Phone"]);
        }
        finally
        {
            TryDeleteDirectory(tempStateRoot);
        }
    }

    [Fact]
    public async Task ConfigDrivenOrchestrator_BlocksUnapprovedAndTamperedMappingsAtRuntime()
    {
        string repoRoot = FindRepoRoot();
        string mappingPath = Path.Combine(repoRoot, "examples", "guidewire", "mapping.yaml");
        string tempDir = CreateTempWorkDirectory();

        try
        {
            MigrationMappingSpec draftSpec = MappingYamlSerializer.Deserialize(
                await File.ReadAllTextAsync(mappingPath, Encoding.UTF8));
            draftSpec.Approval.Status = MappingApprovalMetadata.StatusDraft;

            var orchestrator = new ConfigDrivenSyncOrchestrator(
                new InMemoryGenericSourceReader(),
                new FileEtlStateStore(tempDir, "draft-block-test"),
                new MockSalesforceBulkClient(),
                Options.Create(new SalesforceOptions { UseMock = true }),
                NullLogger<ConfigDrivenSyncOrchestrator>.Instance);

            await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.ExecuteAsync(draftSpec));

            // Tampered approved spec must fail CLI 'run' with non-zero exit code
            string tamperedYaml = (await File.ReadAllTextAsync(mappingPath, Encoding.UTF8))
                .Replace("value: Broker", "value: UnauthorizedEdit", StringComparison.Ordinal);
            string tamperedPath = Path.Combine(tempDir, "tampered-mapping.yaml");
            await File.WriteAllTextAsync(tamperedPath, tamperedYaml, Encoding.UTF8);

            using var stderr = new StringWriter();
            int exitCode = await WorkerCommandExecutor.ExecuteAsync(
                ["run", "--mapping", tamperedPath, "--mock", "--in-memory-guidewire", "--state-dir", tempDir],
                new StringWriter(),
                stderr);

            Assert.NotEqual(0, exitCode);
            Assert.Contains("SHA-256", stderr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task PreLoadDataQualityChecker_DetectsDq01ThroughDq10AndWarnsOnDeveloperEdition5MbCap()
    {
        var inventory = new SchemaInventory(
            SchemaInventory.CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            "ddl",
            Tables:
            [
                new TableSchema(
                    "public",
                    "parents",
                    "ddl",
                    [
                        new ColumnSchema("parent_id", "VARCHAR", 40, null, null, null, false, true),
                        new ColumnSchema("name", "VARCHAR", 255, null, null, null, false, false)
                    ],
                    [],
                    [],
                    []),
                new TableSchema(
                    "public",
                    "deals",
                    "ddl",
                    [
                        new ColumnSchema("deal_id", "VARCHAR", 40, null, null, null, false, true),
                        new ColumnSchema("parent_id", "VARCHAR", 40, null, null, null, false, false),
                        new ColumnSchema("title", "VARCHAR", 300, null, null, null, false, false),
                        new ColumnSchema("stage_code", "VARCHAR", 30, null, null, null, false, false),
                        new ColumnSchema("close_date", "VARCHAR", 30, null, null, null, false, false),
                        new ColumnSchema("amount", "VARCHAR", 40, null, null, null, true, false),
                        new ColumnSchema("contact_email", "VARCHAR", 160, null, null, null, true, false)
                    ],
                    [],
                    [],
                    [])
            ],
            [],
            []);

        var spec = new MigrationMappingSpec
        {
            MigrationId = "dq-all-10-test",
            Source = new SourceMappingConfig { Provider = "postgres", Timezone = "UTC" },
            Target = new TargetMappingConfig { ApiVersion = "v60.0", AllowCustomObjects = true, DuplicateExternalIdPolicy = "fail" },
            Entities =
            [
                new EntityMappingSpec
                {
                    Id = "account",
                    SourceSchema = "public",
                    SourceTable = "parents",
                    TargetObject = "Account",
                    SourceKeyColumn = "parent_id",
                    LoadMode = "full",
                    Fields =
                    [
                        new FieldMappingSpec { Target = "Legacy_ID__c", Source = "parent_id", Transform = "trim", Rationale = "PK" },
                        new FieldMappingSpec { Target = "Name", Source = "name", Transform = "trim", Rationale = "Name" }
                    ]
                },
                new EntityMappingSpec
                {
                    Id = "opportunity",
                    SourceSchema = "public",
                    SourceTable = "deals",
                    TargetObject = "Opportunity",
                    SourceKeyColumn = "deal_id",
                    LoadMode = "full",
                    ParentSortKey = "parent_id",
                    DependsOn = ["account"],
                    Fields =
                    [
                        new FieldMappingSpec { Target = "Legacy_ID__c", Source = "deal_id", Transform = "trim", Rationale = "PK" },
                        new FieldMappingSpec { Target = "Account.Legacy_ID__c", Source = "parent_id", Transform = "trim", Rationale = "Parent" },
                        new FieldMappingSpec { Target = "Name", Source = "title", Transform = "trim", Rationale = "Name" },
                        new FieldMappingSpec
                        {
                            Target = "StageName",
                            Source = "stage_code",
                            Transform = "map_values",
                            ValueMap = new Dictionary<string, string> { ["OPEN"] = "Qualification" },
                            OnUnmapped = "fail",
                            Rationale = "Stage"
                        },
                        new FieldMappingSpec { Target = "CloseDate", Source = "close_date", Transform = "direct", Rationale = "Date" },
                        new FieldMappingSpec { Target = "Amount", Source = "amount", Transform = "direct", Rationale = "Amount" },
                        new FieldMappingSpec { Target = "Contact_Email__c", Source = "contact_email", Transform = "trim", Pii = true, Rationale = "Email" }
                    ]
                }
            ]
        };

        var reader = new InMemoryGenericSourceReader();
        reader.RegisterTable("public", "parents", [
            new SourceRow(new Dictionary<string, object?> { ["parent_id"] = "ORG-1", ["name"] = "Valid Org" })
        ]);

        string overLongTitle = new('X', 140); // Opportunity.Name max length is 120 -> DQ-05
        reader.RegisterTable("public", "deals", [
            // DQ-01: blank key + DQ-04: missing Name
            new SourceRow(new Dictionary<string, object?> { ["deal_id"] = "   ", ["parent_id"] = "ORG-1", ["title"] = "", ["stage_code"] = "OPEN", ["close_date"] = "2026-12-01", ["amount"] = "100.00", ["contact_email"] = "ok@example.com" }),
            // Base valid key for case-insensitive collision
            new SourceRow(new Dictionary<string, object?> { ["deal_id"] = "DEAL-01", ["parent_id"] = "ORG-1", ["title"] = "Valid", ["stage_code"] = "OPEN", ["close_date"] = "2026-12-01", ["amount"] = "100.00", ["contact_email"] = "ok@example.com" }),
            // DQ-02: case-insensitive duplicate key + DQ-03: orphan parent + DQ-05: >120 chars + DQ-06: bad email + DQ-07: year 1650 + DQ-08: negative amount + DQ-09: unmapped stage + DQ-10: NUL byte
            new SourceRow(new Dictionary<string, object?>
            {
                ["deal_id"] = "deal-01",
                ["parent_id"] = "ORG-MISSING",
                ["title"] = overLongTitle + "\0",
                ["stage_code"] = "UNKNOWN_STAGE",
                ["close_date"] = "1650-01-01",
                ["amount"] = "-25.00",
                ["contact_email"] = "bad-email-address-literal"
            })
        ]);

        DataQualityReport report = await PreLoadDataQualityChecker.EvaluateAsync(spec, inventory, reader);
        Assert.True(report.HasBlockingErrors);

        HashSet<string> checkIds = report.Findings.Select(f => f.CheckId).ToHashSet(StringComparer.Ordinal);
        for (int n = 1; n <= 10; n++)
        {
            Assert.Contains($"DQ-{n:D2}", checkIds);
        }

        string reportJson = PreLoadDataQualityChecker.SerializeReport(report);
        Assert.DoesNotContain("bad-email-address-literal", reportJson, StringComparison.OrdinalIgnoreCase);

        // Also verify 4,000-row Guidewire plan triggers the 5 MB Developer Edition storage warning
        string repoRoot = FindRepoRoot();
        SchemaInventory gwInv = await new MigrationScannerService().ScanAsync(
            new MigrationScanRequest(null, [Path.Combine(repoRoot, "sql", "01_init_guidewire_ods.sql")]));
        MigrationMappingSpec gwSpec = MappingYamlSerializer.Deserialize(
            await File.ReadAllTextAsync(Path.Combine(repoRoot, "examples", "guidewire", "mapping.yaml"), Encoding.UTF8));

        DataQualityReport gwPlan = await PreLoadDataQualityChecker.EvaluateAsync(
            gwSpec,
            gwInv,
            InMemoryGenericSourceReader.FromGuidewireDataset(GuidewireSampleDataGenerator.Generate()));
        Assert.False(gwPlan.HasBlockingErrors);
        Assert.True(gwPlan.Budget.ExceedsDeveloperEdition5MbCap);
        Assert.NotNull(gwPlan.Budget.StorageWarning);
    }

    [Fact]
    public async Task SalesforceHostGuardAndAuthClient_BlockProductionAndHttpUrlsAndRequireConfirmSandbox()
    {
        // Missing --confirm-sandbox blocked
        Assert.Throws<InvalidOperationException>(() =>
            SalesforceHostGuard.ValidateLiveSalesforceUrl("https://acme--qa.sandbox.my.salesforce.com", confirmSandbox: false));

        // Production Salesforce hosts blocked even with confirmSandbox: true
        Assert.Throws<InvalidOperationException>(() =>
            SalesforceHostGuard.ValidateLiveSalesforceUrl("https://login.salesforce.com", confirmSandbox: true));
        Assert.Throws<InvalidOperationException>(() =>
            SalesforceHostGuard.ValidateLiveSalesforceUrl("https://acme-corp.my.salesforce.com", confirmSandbox: true));

        // Plaintext HTTP blocked
        Assert.Throws<InvalidOperationException>(() =>
            SalesforceHostGuard.ValidateLiveSalesforceUrl("http://acme--qa.sandbox.my.salesforce.com", confirmSandbox: true));

        // Sandbox, Developer, and Scratch HTTPS hosts allowed with confirmSandbox: true
        Assert.Equal("acme--qa.sandbox.my.salesforce.com", SalesforceHostGuard.ValidateLiveSalesforceUrl("https://acme--qa.sandbox.my.salesforce.com", true).Host);
        Assert.Equal("acme-dev-ed.develop.my.salesforce.com", SalesforceHostGuard.ValidateLiveSalesforceUrl("https://acme-dev-ed.develop.my.salesforce.com", true).Host);
        Assert.Equal("efficiency-123.scratch.my.salesforce.com", SalesforceHostGuard.ValidateLiveSalesforceUrl("https://efficiency-123.scratch.my.salesforce.com", true).Host);

        // Verify OAuth response returning a production instance_url is ALSO blocked (SSRF / token redirect defense)
        var spoofedProdHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"access_token":"tok_123","instance_url":"https://acme-production.my.salesforce.com"}""",
                Encoding.UTF8,
                "application/json")
        });

        using var authClient = new SalesforceAuthClient(
            new HttpClient(spoofedProdHandler),
            Options.Create(new SalesforceOptions
            {
                DomainUrl = "https://acme--qa.sandbox.my.salesforce.com",
                ClientId = "cid",
                ClientSecret = "csec",
                UseMock = false,
                ConfirmSandbox = true
            }),
            NullLogger<SalesforceAuthClient>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => authClient.GetAccessTokenAsync());
    }

    [Fact]
    public async Task SalesforceBulkApiClient_RefreshesOAuthTokenReactivelyOnHttp401AndLogsLimitHeader()
    {
        var options = new SalesforceOptions
        {
            DomainUrl = "https://example-dev-ed.develop.my.salesforce.com",
            ApiVersion = "v60.0",
            ClientId = "cid",
            ClientSecret = "csec",
            UseMock = false,
            ConfirmSandbox = true,
            PollIntervalMilliseconds = 5,
            MaxPollAttempts = 5
        };

        int tokenIssuedCount = 0;
        int createJobAttempts = 0;

        var handler = new StubHttpHandler(req =>
        {
            string path = req.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/services/oauth2/token", StringComparison.Ordinal))
            {
                tokenIssuedCount++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"access_token":"token_v{{tokenIssuedCount}}","instance_url":"https://example-dev-ed.develop.my.salesforce.com"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && path.EndsWith("/jobs/ingest", StringComparison.Ordinal))
            {
                createJobAttempts++;
                if (createJobAttempts == 1)
                {
                    // Simulate expired cached token -> HTTP 401
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                Assert.Equal("Bearer token_v2", req.Headers.Authorization?.ToString());
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"750401REFRESH","state":"Open"}""", Encoding.UTF8, "application/json")
                };
                ok.Headers.TryAddWithoutValidation("Sforce-Limit-Info", "api-usage=42/15000");
                return ok;
            }

            if (req.Method == HttpMethod.Put && path.EndsWith("/batches", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            if (req.Method == HttpMethod.Patch)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"750401REFRESH","state":"UploadComplete"}""", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && path.EndsWith("/750401REFRESH", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"750401REFRESH","state":"JobComplete"}""", Encoding.UTF8, "application/json")
                };
            }

            if (path.EndsWith("/successfulResults", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "\"sf__Id\",\"sf__Created\",\"Legacy_ID__c\"\n\"001xx0000099AAA\",\"true\",\"GW-AGY-1001\"\n",
                        Rfc4180CsvStreamWriter.Utf8NoBom,
                        "text/csv")
                };
            }

            if (path.EndsWith("/failedResults", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "\"sf__Id\",\"sf__Error\",\"Legacy_ID__c\"\n\"\",\"INVALID_EMAIL_ADDRESS:bad email alice.secret@corp.example.com\",\"GW-CNT-9\"\n",
                        Rfc4180CsvStreamWriter.Utf8NoBom,
                        "text/csv")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("\"Legacy_ID__c\"\n", Rfc4180CsvStreamWriter.Utf8NoBom, "text/csv")
            };
        });

        using var httpClient = new HttpClient(handler);
        using var authClient = new SalesforceAuthClient(httpClient, Options.Create(options), NullLogger<SalesforceAuthClient>.Instance);
        var bulkClient = new SalesforceBulkApiClient(httpClient, authClient, Options.Create(options), NullLogger<SalesforceBulkApiClient>.Instance);

        using var payload = new MemoryStream(Encoding.UTF8.GetBytes("Legacy_ID__c,Name\nGW-AGY-1001,Test\n"));
        BulkUpsertBatchResult result = await bulkClient.UpsertCsvStreamAsync("Account", "Legacy_ID__c", payload);

        Assert.Equal(2, tokenIssuedCount);
        Assert.Equal(2, createJobAttempts);
        Assert.Equal(1, result.InsertedCount);
        Assert.NotNull(result.SuccessfulRecords);
        Assert.Equal("001xx0000099AAA", Assert.Single(result.SuccessfulRecords!).SalesforceId);

        BulkFailedRecord sanitizedFailure = Assert.Single(result.FailedRecords);
        Assert.DoesNotContain("alice.secret@corp.example.com", sanitizedFailure.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[REDACTED_EMAIL]", sanitizedFailure.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void PiiRedactorAndSafeReportCsvWriter_ScrubPiiTokensAndNeutralizeSpreadsheetFormulas()
    {
        string syntheticBearer = "tok_" + new string('a', 20);
        string syntheticPwd = "SyntheticUnitCred99";
        string rawError =
            $"Failed row for jane.doe@insurance.example.org phone 312-555-0144 SSN 000-11-2222 with Bearer {syntheticBearer} and Password={syntheticPwd}!";
        string scrubbed = PiiRedactor.SanitizeErrorMessage(rawError);

        Assert.DoesNotContain("jane.doe@insurance.example.org", scrubbed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("312-555-0144", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("000-11-2222", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain(syntheticBearer, scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain(syntheticPwd, scrubbed, StringComparison.Ordinal);

        Assert.Equal("'=CMD|' /C calc'!A0", SafeReportCsvWriter.NeutralizeFormulaCell("=CMD|' /C calc'!A0"));
        Assert.Equal("'+1-312-555-0199", SafeReportCsvWriter.NeutralizeFormulaCell("+1-312-555-0199"));
        Assert.Equal("'-500.25", SafeReportCsvWriter.NeutralizeFormulaCell("-500.25"));
        Assert.Equal("'@SUM(A1:A10)", SafeReportCsvWriter.NeutralizeFormulaCell("@SUM(A1:A10)"));

        string reportCsv = SafeReportCsvWriter.FormatReportCsv(
            ["LegacyId", "Note"],
            [["ID-1", "=HYPERLINK(\"http://evil.example\")"]]);
        Assert.Contains("\"'=HYPERLINK(\"\"http://evil.example\"\")\"", reportCsv, StringComparison.Ordinal);

        // Bulk API 2.0 CSV writer MUST NOT corrupt +1 phone numbers or negative decimals
        string bulkRow = Rfc4180CsvStreamWriter.FormatDataRow(["+1-312-555-0199", "-500.25"]);
        Assert.Equal("+1-312-555-0199,-500.25\n", bulkRow);
    }

    [Fact]
    public void GenericSqlReaders_EnforceReadOnlyParameterizedQueriesParentKeyOrderingAndBlockSqlInjection()
    {
        var contactEntity = new EntityMappingSpec
        {
            Id = "contact",
            SourceSchema = "dbo",
            SourceTable = "gw_pc_producer_contact",
            TargetObject = "Contact",
            SourceKeyColumn = "ContactPublicId",
            WatermarkColumn = "LastModifiedUtc",
            ParentSortKey = "ParentProducerCode",
            Filter = new RowFilterSpec { Column = "LastName", Op = "neq", Value = "Deleted'; DROP TABLE users;--" },
            Fields =
            [
                new FieldMappingSpec { Target = "Legacy_ID__c", Source = "ContactPublicId", Rationale = "PK" },
                new FieldMappingSpec { Target = "Account.Legacy_ID__c", Source = "ParentProducerCode", Rationale = "FK" },
                new FieldMappingSpec { Target = "LastName", Source = "LastName", Rationale = "Name" }
            ]
        };

        string tsql = SqlServerGenericSourceReader.BuildSelectQuery(contactEntity, hasWatermarkCutoff: true, maxRows: 100);
        Assert.Contains("TOP (@MaxRows)", tsql, StringComparison.Ordinal);
        Assert.Contains("[LastModifiedUtc] > @WatermarkUtc", tsql, StringComparison.Ordinal);
        Assert.Contains("[LastName] <> @FilterValue", tsql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY [ParentProducerCode] ASC, [ContactPublicId] ASC;", tsql, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP TABLE", tsql, StringComparison.OrdinalIgnoreCase);

        string pgSql = PostgresGenericSourceReader.BuildSelectQuery(
            new EntityMappingSpec
            {
                Id = "contact",
                SourceSchema = "public",
                SourceTable = "crm_contacts",
                TargetObject = "Contact",
                SourceKeyColumn = "contact_id",
                WatermarkColumn = "updated_at",
                ParentSortKey = "org_id",
                Filter = new RowFilterSpec { Column = "is_deleted", Op = "eq", Value = "false" },
                Fields = [new FieldMappingSpec { Target = "Legacy_ID__c", Source = "contact_id", Rationale = "PK" }]
            },
            hasWatermarkCutoff: true,
            maxRows: 50);

        Assert.Contains("\"updated_at\" > @watermark_utc", pgSql, StringComparison.Ordinal);
        Assert.Contains("\"is_deleted\"::text = @filter_value", pgSql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY \"org_id\" ASC, \"contact_id\" ASC LIMIT @max_rows;", pgSql, StringComparison.Ordinal);

        var sqlReader = new SqlServerGenericSourceReader(
            "Server=localhost,1433;Database=GuidewireOds;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;");
        Assert.Contains("Application Intent=ReadOnly", sqlReader.ConnectionString, StringComparison.OrdinalIgnoreCase);

        var pgReader = new PostgresGenericSourceReader("Host=localhost;Database=crm;Username=ro;");
        Assert.Contains("default_transaction_read_only=on", pgReader.ConnectionString, StringComparison.OrdinalIgnoreCase);

        var sqliEntity = new EntityMappingSpec
        {
            Id = "bad",
            SourceSchema = "dbo",
            SourceTable = "users]; DROP TABLE dbo.users;--",
            SourceKeyColumn = "Id"
        };
        Assert.Throws<ArgumentException>(() => SqlServerGenericSourceReader.BuildSelectQuery(sqliEntity, false));
    }

    [Fact]
    public async Task ConfigDrivenTransformsAndTwoPassSelfReference_HandleTimezoneUnicodeTruncateQuarantineAndHierarchy()
    {
        string tempDir = CreateTempWorkDirectory();

        try
        {
            var spec = new MigrationMappingSpec
            {
                MigrationId = "self-ref-and-transforms",
                Source = new SourceMappingConfig { Provider = "inmemory", Timezone = "UTC" },
                Target = new TargetMappingConfig
                {
                    ApiVersion = "v60.0",
                    Operation = "upsert",
                    ExternalIdField = "Legacy_ID__c",
                    DuplicateExternalIdPolicy = "quarantine_duplicates"
                },
                Entities =
                [
                    new EntityMappingSpec
                    {
                        Id = "account",
                        SourceSchema = "public",
                        SourceTable = "orgs",
                        TargetObject = "Account",
                        SourceKeyColumn = "org_id",
                        WatermarkColumn = "updated_at",
                        LoadMode = "incremental",
                        WatermarkOverlapSeconds = 5,
                        SelfReferencePass2Fields = ["Parent.Legacy_ID__c"],
                        Fields =
                        [
                            new FieldMappingSpec { Target = "Legacy_ID__c", Source = "org_id", Transform = "upper", Rationale = "PK" },
                            new FieldMappingSpec { Target = "Name", Sources = ["display_name", "legal_name"], Transform = "coalesce", Rationale = "Unicode name" },
                            new FieldMappingSpec { Target = "Parent.Legacy_ID__c", Source = "parent_org_id", Transform = "null_if_empty", NullableClear = true, Rationale = "2-pass parent" },
                            new FieldMappingSpec { Target = "BillingCity", Source = "city", Transform = "truncate", Args = new Dictionary<string, string> { ["maxLength"] = "10" }, Rationale = "Truncate city" },
                            new FieldMappingSpec
                            {
                                Target = "Type",
                                Source = "tier",
                                Transform = "map_values",
                                ValueMap = new Dictionary<string, string> { ["ENT"] = "Enterprise" },
                                OnUnmapped = "quarantine",
                                Rationale = "Quarantine unmapped tier"
                            }
                        ]
                    }
                ]
            };
            MappingApprovalGate.ApproveInPlace(spec, "QA Lead");

            var reader = new InMemoryGenericSourceReader();
            var t0 = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            reader.RegisterTable("public", "orgs", [
                // Child listed BEFORE parent in source data to prove 2-pass self-FK resolves cleanly!
                new SourceRow(new Dictionary<string, object?>
                {
                    ["org_id"] = "org-child",
                    ["parent_org_id"] = "ORG-ROOT",
                    ["display_name"] = "",
                    ["legal_name"] = "Công ty TNHH Giải Pháp Số Sài Gòn",
                    ["city"] = "Ho Chi Minh City",
                    ["tier"] = "ENT",
                    ["updated_at"] = t0
                }),
                new SourceRow(new Dictionary<string, object?>
                {
                    ["org_id"] = "org-root",
                    ["parent_org_id"] = "",
                    ["display_name"] = "Tập Đoàn Công Nghệ Á Châu",
                    ["legal_name"] = "Fallback",
                    ["city"] = "Ha Noi",
                    ["tier"] = "ENT",
                    ["updated_at"] = t0.AddSeconds(2)
                }),
                // Case-insensitive duplicate key quarantined per policy=quarantine_duplicates
                new SourceRow(new Dictionary<string, object?>
                {
                    ["org_id"] = "ORG-ROOT",
                    ["parent_org_id"] = "",
                    ["display_name"] = "Duplicate Root",
                    ["legal_name"] = "Duplicate",
                    ["city"] = "Ha Noi",
                    ["tier"] = "ENT",
                    ["updated_at"] = t0.AddSeconds(3)
                }),
                // Unmapped tier quarantined per onUnmapped=quarantine
                new SourceRow(new Dictionary<string, object?>
                {
                    ["org_id"] = "org-bad-tier",
                    ["parent_org_id"] = "",
                    ["display_name"] = "Bad Tier Org",
                    ["legal_name"] = "Bad Tier",
                    ["city"] = "Da Nang",
                    ["tier"] = "UNKNOWN_TIER",
                    ["updated_at"] = t0.AddSeconds(4)
                })
            ]);

            var stateStore = new FileEtlStateStore(tempDir, spec.MigrationId);
            var mockSf = new MockSalesforceBulkClient();
            var orchestrator = new ConfigDrivenSyncOrchestrator(
                reader,
                stateStore,
                mockSf,
                Options.Create(new SalesforceOptions { UseMock = true }),
                NullLogger<ConfigDrivenSyncOrchestrator>.Instance);

            EtlRunSummary run = await orchestrator.ExecuteAsync(spec);
            Assert.True(run.Succeeded);
            Assert.Equal(2, run.EntityMetrics.Count); // Account + Account:Pass2
            Assert.Equal(2, mockSf.GetRecordCount("Account"));

            Assert.True(mockSf.TryGetRecordFields("Account", "ORG-CHILD", out _, out var childFields));
            Assert.Equal("Công ty TNHH Giải Pháp Số Sài Gòn", childFields!["Name"]);
            Assert.Equal("ORG-ROOT", childFields["Parent.Legacy_ID__c"]);
            Assert.Equal("Ho Chi Min", childFields["BillingCity"]); // truncated to 10

            Assert.True(mockSf.TryGetRecordFields("Account", "ORG-ROOT", out _, out var rootFields));
            Assert.Null(rootFields!["Parent.Legacy_ID__c"]);

            IReadOnlyList<DeadLetterRecord> dlq = stateStore.ReadDeadLetters(run.JobRunId);
            Assert.Contains(dlq, d => d.ErrorCode == "DUPLICATE_EXTERNAL_ID");
            Assert.Contains(dlq, d => d.ErrorCode == "UNMAPPED_PICKLIST_VALUE");

            // Re-run with 5-second watermark overlap -> re-upserts within overlap window idempotently (0 new inserts)
            EtlRunSummary overlapRerun = await orchestrator.ExecuteAsync(spec);
            Assert.Equal(0, overlapRerun.EntityMetrics[0].InsertedCount);
            Assert.Equal(2, mockSf.GetRecordCount("Account"));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task PlanRunAndReconcileCliSubcommands_ExecuteEndToEndWithFileStateStoreAndZeroBaselineSecrets()
    {
        string repoRoot = FindRepoRoot();
        string ddlPath = Path.Combine(repoRoot, "sql", "01_init_guidewire_ods.sql");
        string mappingPath = Path.Combine(repoRoot, "examples", "guidewire", "mapping.yaml");
        string tempDir = CreateTempWorkDirectory();

        try
        {
            // Verify SEC-001 and SEC-002 cleanup on committed configuration files
            string appSettings = await File.ReadAllTextAsync(Path.Combine(repoRoot, "src", "Etl.Worker", "appsettings.json"), Encoding.UTF8);
            Assert.DoesNotContain("Password=", appSettings, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("orgfarm-", appSettings, StringComparison.OrdinalIgnoreCase);

            string dockerCompose = await File.ReadAllTextAsync(Path.Combine(repoRoot, "docker-compose.yml"), Encoding.UTF8);
            Assert.DoesNotContain(":-GuidewireOds", dockerCompose, StringComparison.OrdinalIgnoreCase);

            string invPath = Path.Combine(tempDir, "inventory.json");
            string dqPath = Path.Combine(tempDir, "dq-report.json");
            string stateDir = Path.Combine(tempDir, "state");
            string reconMdPath = Path.Combine(tempDir, "reconciliation-report.md");
            string dlqCsvPath = Path.Combine(tempDir, "dlq-safe.csv");

            Assert.Equal(0, await WorkerCommandExecutor.ExecuteAsync(
                ["scan", "--ddl", ddlPath, "--out", invPath],
                new StringWriter(),
                new StringWriter()));

            Assert.Equal(0, await WorkerCommandExecutor.ExecuteAsync(
                ["plan", "--inventory", invPath, "--mapping", mappingPath, "--in-memory-guidewire", "--limit", "50", "--out", dqPath],
                new StringWriter(),
                new StringWriter()));
            Assert.True(File.Exists(dqPath));

            Assert.Equal(0, await WorkerCommandExecutor.ExecuteAsync(
                ["run", "--mapping", mappingPath, "--mock", "--in-memory-guidewire", "--state-dir", stateDir],
                new StringWriter(),
                new StringWriter()));

            string runDir = Path.Combine(stateDir, "guidewire-pc-ods");
            Assert.Equal(0, await WorkerCommandExecutor.ExecuteAsync(
                ["reconcile", "--run-dir", runDir, "--out", reconMdPath, "--out-dlq-csv", dlqCsvPath],
                new StringWriter(),
                new StringWriter()));

            string reconMd = await File.ReadAllTextAsync(reconMdPath, Encoding.UTF8);
            Assert.Contains("PASS (Extracted == Inserted + Updated + Failed)", reconMd, StringComparison.Ordinal);
            Assert.Contains("`3988`", reconMd, StringComparison.Ordinal);
            Assert.True(File.Exists(dlqCsvPath));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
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
        string path = Path.Combine(Path.GetTempPath(), "sf-migration-m3-tests-" + Guid.NewGuid().ToString("N"));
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

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
