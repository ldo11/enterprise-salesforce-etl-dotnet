using System.Text;
using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Mapping;
using GuidewireSalesforceEtl.Core.Models;
using GuidewireSalesforceEtl.Infrastructure.Scanning;
using GuidewireSalesforceEtl.Worker.Cli;

namespace GuidewireSalesforceEtl.Tests.Migration;

public sealed class M2MappingValidatorAndApprovalTests
{
    [Fact]
    public async Task GuidewireMappingYaml_ValidatesCleanlyPassesApprovalGateAndProducesAccountContactOpportunityOrder()
    {
        string repoRoot = FindRepoRoot();
        string ddlPath = Path.Combine(repoRoot, "sql", "01_init_guidewire_ods.sql");
        string mappingPath = Path.Combine(repoRoot, "examples", "guidewire", "mapping.yaml");
        string tempDir = CreateTempWorkDirectory();

        try
        {
            string inventoryPath = Path.Combine(tempDir, "guidewire-inventory.json");
            string metadataPlanPath = Path.Combine(tempDir, "salesforce-metadata-plan.md");

            using var scanOut = new StringWriter();
            using var scanErr = new StringWriter();
            int scanExit = await WorkerCommandExecutor.ExecuteAsync(
                ["scan", "--source-dir", repoRoot, "--ddl", ddlPath, "--out", inventoryPath],
                scanOut,
                scanErr);
            Assert.Equal(0, scanExit);

            using var valOut = new StringWriter();
            using var valErr = new StringWriter();
            int valExit = await WorkerCommandExecutor.ExecuteAsync(
                [
                    "validate-mapping",
                    "--inventory", inventoryPath,
                    "--mapping", mappingPath,
                    "--out-metadata-plan", metadataPlanPath,
                    "--require-approved"
                ],
                valOut,
                valErr);

            Assert.True(valExit == 0, $"validate-mapping failed: {valErr}");
            Assert.True(File.Exists(metadataPlanPath));

            SchemaInventory inventory = SchemaInventorySerializer.Deserialize(
                await File.ReadAllTextAsync(inventoryPath, Encoding.UTF8));
            MigrationMappingSpec spec = MappingYamlSerializer.Deserialize(
                await File.ReadAllTextAsync(mappingPath, Encoding.UTF8));

            MappingApprovalGate.VerifyApprovalOrThrow(spec);

            MappingValidationResult validation = MappingValidator.Validate(spec, inventory, requireApproval: true);
            Assert.True(validation.IsValid);
            Assert.Empty(validation.Errors);

            // Verify topological execution order and 100% CSV header parity with hardcoded DTOs
            Assert.Equal(3, validation.ExecutionPlan.Count);
            Assert.Equal(["Account", "Contact", "Opportunity"], validation.ExecutionPlan.Select(s => s.TargetObject).ToArray());
            Assert.All(validation.ExecutionPlan, step => Assert.Equal(1, step.PassNumber));

            Assert.Equal(SalesforceAccountRecord.Headers, validation.ExecutionPlan[0].ActiveTargetHeaders);
            Assert.Equal(SalesforceContactRecord.Headers, validation.ExecutionPlan[1].ActiveTargetHeaders);
            Assert.Equal(SalesforceOpportunityRecord.Headers, validation.ExecutionPlan[2].ActiveTargetHeaders);

            // Verify latent Guidewire field-length warnings (FirstName 80 > 40, Email 254 > 80) are surfaced
            Assert.Contains(validation.Warnings, w => w.Contains("FirstName", StringComparison.Ordinal) && w.Contains("DQ-05", StringComparison.Ordinal));
            Assert.Contains(validation.Warnings, w => w.Contains("Email", StringComparison.Ordinal) && w.Contains("DQ-05", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task ApproveMappingSubcommandAndTamperCheck_BlocksModifiedOrDraftMappingSpecs()
    {
        string repoRoot = FindRepoRoot();
        string ddlPath = Path.Combine(repoRoot, "sql", "01_init_guidewire_ods.sql");
        string referenceMappingPath = Path.Combine(repoRoot, "examples", "guidewire", "mapping.yaml");
        string tempDir = CreateTempWorkDirectory();

        try
        {
            string inventoryPath = Path.Combine(tempDir, "inventory.json");
            string workingMappingPath = Path.Combine(tempDir, "mapping.yaml");

            var scanner = new MigrationScannerService();
            SchemaInventory inventory = await scanner.ScanAsync(new MigrationScanRequest(null, [ddlPath]));
            await File.WriteAllTextAsync(inventoryPath, SchemaInventorySerializer.Serialize(inventory), Encoding.UTF8);

            MigrationMappingSpec draftSpec = MappingYamlSerializer.Deserialize(
                await File.ReadAllTextAsync(referenceMappingPath, Encoding.UTF8));
            draftSpec.Approval = new MappingApprovalMetadata { Status = MappingApprovalMetadata.StatusDraft };
            await File.WriteAllTextAsync(workingMappingPath, MappingYamlSerializer.Serialize(draftSpec), Encoding.UTF8);

            // 1. Draft mapping fails --require-approved
            Assert.Throws<InvalidOperationException>(() => MappingApprovalGate.VerifyApprovalOrThrow(draftSpec));

            using var errDraft = new StringWriter();
            int draftExit = await WorkerCommandExecutor.ExecuteAsync(
                ["validate-mapping", "--inventory", inventoryPath, "--mapping", workingMappingPath, "--require-approved"],
                new StringWriter(),
                errDraft);
            Assert.NotEqual(0, draftExit);

            // 2. Run approve-mapping CLI subcommand
            using var approveOut = new StringWriter();
            int approveExit = await WorkerCommandExecutor.ExecuteAsync(
                ["approve-mapping", "--mapping", workingMappingPath, "--approver", "Jane Architect"],
                approveOut,
                new StringWriter());
            Assert.Equal(0, approveExit);

            int approvedValExit = await WorkerCommandExecutor.ExecuteAsync(
                ["validate-mapping", "--inventory", inventoryPath, "--mapping", workingMappingPath, "--require-approved"],
                new StringWriter(),
                new StringWriter());
            Assert.Equal(0, approvedValExit);

            // 3. Tamper with a single transform constant after approval -> SHA-256 lock must reject it
            string approvedText = await File.ReadAllTextAsync(workingMappingPath, Encoding.UTF8);
            string tamperedText = approvedText.Replace("value: Broker", "value: TamperedType", StringComparison.Ordinal);
            Assert.NotEqual(approvedText, tamperedText);
            await File.WriteAllTextAsync(workingMappingPath, tamperedText, Encoding.UTF8);

            MigrationMappingSpec tamperedSpec = MappingYamlSerializer.Deserialize(tamperedText);
            InvalidOperationException tamperEx = Assert.Throws<InvalidOperationException>(
                () => MappingApprovalGate.VerifyApprovalOrThrow(tamperedSpec));
            Assert.Contains("SHA-256 integrity check failed", tamperEx.Message, StringComparison.Ordinal);

            int tamperedValExit = await WorkerCommandExecutor.ExecuteAsync(
                ["validate-mapping", "--inventory", inventoryPath, "--mapping", workingMappingPath, "--require-approved"],
                new StringWriter(),
                new StringWriter());
            Assert.NotEqual(0, tamperedValExit);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void DependencyGraphSorter_SplitsSelfReferencingEntityIntoTwoPassPlanAndRejectsMissingPass2Declaration()
    {
        var spec = new MigrationMappingSpec
        {
            MigrationId = "acme-self-ref-test",
            Entities =
            [
                new EntityMappingSpec
                {
                    Id = "contact",
                    SourceSchema = "public",
                    SourceTable = "crm_contacts",
                    TargetObject = "Contact",
                    SourceKeyColumn = "contact_id",
                    LoadMode = "full",
                    DependsOn = ["account"],
                    Fields =
                    [
                        new FieldMappingSpec { Target = "Legacy_ID__c", Source = "contact_id", Rationale = "PK" },
                        new FieldMappingSpec { Target = "Account.Legacy_ID__c", Source = "org_id", Rationale = "Parent org" },
                        new FieldMappingSpec { Target = "LastName", Source = "last_name", Pii = true, Rationale = "Required name" }
                    ]
                },
                new EntityMappingSpec
                {
                    Id = "account",
                    SourceSchema = "public",
                    SourceTable = "crm_organizations",
                    TargetObject = "Account",
                    SourceKeyColumn = "org_id",
                    LoadMode = "full",
                    SelfReferencePass2Fields = ["Parent.Legacy_ID__c"],
                    Fields =
                    [
                        new FieldMappingSpec { Target = "Legacy_ID__c", Source = "org_id", Rationale = "PK" },
                        new FieldMappingSpec { Target = "Name", Source = "legal_name", Rationale = "Account name" },
                        new FieldMappingSpec { Target = "Parent.Legacy_ID__c", Source = "parent_org_id", NullableClear = true, Rationale = "Self parent hierarchy" }
                    ]
                }
            ]
        };

        IReadOnlyList<LoadExecutionStep> plan = DependencyGraphSorter.BuildExecutionPlan(spec);

        Assert.Equal(3, plan.Count);

        // Step 1: Account Pass 1 (excludes Parent.Legacy_ID__c)
        Assert.Equal("account", plan[0].EntityId);
        Assert.Equal(1, plan[0].PassNumber);
        Assert.False(plan[0].IsSelfReferenceFollowUpPass);
        Assert.Equal(["Legacy_ID__c", "Name"], plan[0].ActiveTargetHeaders);

        // Step 2: Account Pass 2 (External ID + Parent.Legacy_ID__c only)
        Assert.Equal("account", plan[1].EntityId);
        Assert.Equal(2, plan[1].PassNumber);
        Assert.True(plan[1].IsSelfReferenceFollowUpPass);
        Assert.Equal(["Legacy_ID__c", "Parent.Legacy_ID__c"], plan[1].ActiveTargetHeaders);

        // Step 3: Contact Pass 1 (runs after Account completes)
        Assert.Equal("contact", plan[2].EntityId);
        Assert.Equal(1, plan[2].PassNumber);

        // Removing selfReferencePass2Fields while keeping Parent.Legacy_ID__c must throw
        spec.Entities[1].SelfReferencePass2Fields = [];
        InvalidOperationException missingPass2 = Assert.Throws<InvalidOperationException>(
            () => DependencyGraphSorter.BuildExecutionPlan(spec));
        Assert.Contains("selfReferencePass2Fields", missingPass2.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DependencyGraphSorter_RejectsCircularMultiEntityDependenciesWithExplicitCyclePath()
    {
        var cyclicSpec = new MigrationMappingSpec
        {
            MigrationId = "cyclic-test",
            Entities =
            [
                new EntityMappingSpec
                {
                    Id = "alpha",
                    TargetObject = "Account",
                    DependsOn = ["gamma"],
                    Fields = [new FieldMappingSpec { Target = "Legacy_ID__c", Source = "id", Rationale = "id" }]
                },
                new EntityMappingSpec
                {
                    Id = "beta",
                    TargetObject = "Contact",
                    DependsOn = ["alpha"],
                    Fields = [new FieldMappingSpec { Target = "Legacy_ID__c", Source = "id", Rationale = "id" }]
                },
                new EntityMappingSpec
                {
                    Id = "gamma",
                    TargetObject = "Opportunity",
                    DependsOn = ["beta"],
                    Fields = [new FieldMappingSpec { Target = "Legacy_ID__c", Source = "id", Rationale = "id" }]
                }
            ]
        };

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
            () => DependencyGraphSorter.BuildExecutionPlan(cyclicSpec));

        Assert.Contains("Circular multi-entity dependency detected", ex.Message, StringComparison.Ordinal);
        Assert.Contains("->", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MappingValidator_RejectsDestructiveOperationsSqlInjectionMissingColumnsCustomObjectsAndInvalidPicklists()
    {
        var inventory = new SchemaInventory(
            SchemaInventory.CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            "ddl",
            Tables:
            [
                new TableSchema(
                    Schema: "dbo",
                    Name: "legacy_accounts",
                    Origin: "ddl",
                    Columns:
                    [
                        new ColumnSchema("account_id", "NVARCHAR", 40, null, null, null, false, true),
                        new ColumnSchema("company_name", "NVARCHAR", 200, null, null, null, false, false),
                        new ColumnSchema("status_code", "NVARCHAR", 20, null, null, null, false, false)
                    ],
                    ForeignKeys: [],
                    Indexes: [],
                    Warnings: [])
            ],
            DiscoveredConfigKeys: [],
            Warnings: []);

        var badSpec = new MigrationMappingSpec
        {
            MigrationId = "bad-spec",
            Source = new SourceMappingConfig { Provider = "sqlserver", Timezone = "UTC" },
            Target = new TargetMappingConfig
            {
                ApiVersion = "v60.0",
                Operation = "hardDelete", // Prohibited R-12
                AllowCustomObjects = false
            },
            Entities =
            [
                new EntityMappingSpec
                {
                    Id = "custom-obj",
                    SourceSchema = "dbo",
                    SourceTable = "legacy_accounts",
                    TargetObject = "Policy_Archive__c", // Custom object blocked when AllowCustomObjects == false
                    SourceKeyColumn = "account_id",
                    LoadMode = "full",
                    Filter = new RowFilterSpec
                    {
                        Column = "status_code; DROP TABLE dbo.legacy_accounts;--", // SQLi blocked R-04
                        Op = "raw_sql",
                        Value = "1"
                    },
                    Fields =
                    [
                        new FieldMappingSpec
                        {
                            Target = "Legacy_ID__c",
                            Source = "non_existent_column", // Missing column
                            Transform = "trim",
                            Rationale = string.Empty // Missing rationale R-01
                        },
                        new FieldMappingSpec
                        {
                            Target = "Status__c",
                            Source = "status_code",
                            Transform = "map_values",
                            ValueMap = new Dictionary<string, string>(), // Empty valueMap
                            OnUnmapped = "silently_ignore", // Invalid unmapped policy R-09
                            Rationale = "Status map"
                        }
                    ]
                }
            ]
        };

        MappingValidationResult result = MappingValidator.Validate(badSpec, inventory);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("hardDelete", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("allowCustomObjects", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("filter.column", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("non_existent_column", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("rationale", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("valueMap", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("onUnmapped", StringComparison.Ordinal));
    }

    [Fact]
    public void SalesforceMetadataPlanGenerator_ListsExternalIdsCustomFieldsPicklistSetsAndExecutionSteps()
    {
        var inventory = new SchemaInventory(
            SchemaInventory.CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            "ddl",
            Tables:
            [
                new TableSchema(
                    Schema: "public",
                    Name: "crm_orgs",
                    Origin: "ddl",
                    Columns:
                    [
                        new ColumnSchema("org_id", "VARCHAR", 40, null, null, null, false, true),
                        new ColumnSchema("parent_org_id", "VARCHAR", 40, null, null, null, true, false),
                        new ColumnSchema("name", "VARCHAR", 255, null, null, null, false, false),
                        new ColumnSchema("segment", "VARCHAR", 40, null, null, null, false, false),
                        new ColumnSchema("arr_band", "VARCHAR", 40, null, null, null, true, false)
                    ],
                    ForeignKeys: [],
                    Indexes: [],
                    Warnings: [])
            ],
            DiscoveredConfigKeys: [],
            Warnings: []);

        var spec = new MigrationMappingSpec
        {
            MigrationId = "acme-plan-test",
            Source = new SourceMappingConfig { Provider = "postgres", Timezone = "UTC" },
            Target = new TargetMappingConfig { ApiVersion = "v60.0", AllowCustomObjects = true },
            Entities =
            [
                new EntityMappingSpec
                {
                    Id = "account",
                    SourceSchema = "public",
                    SourceTable = "crm_orgs",
                    TargetObject = "Account",
                    SourceKeyColumn = "org_id",
                    LoadMode = "full",
                    SelfReferencePass2Fields = ["Parent.Legacy_ID__c"],
                    Fields =
                    [
                        new FieldMappingSpec { Target = "Legacy_ID__c", Source = "org_id", Transform = "trim", Rationale = "External ID" },
                        new FieldMappingSpec { Target = "Name", Source = "name", Transform = "trim", Rationale = "Account Name" },
                        new FieldMappingSpec { Target = "Parent.Legacy_ID__c", Source = "parent_org_id", Transform = "trim", NullableClear = true, Rationale = "Parent org" },
                        new FieldMappingSpec
                        {
                            Target = "Type",
                            Source = "segment",
                            Transform = "map_values",
                            ValueMap = new Dictionary<string, string> { ["ENT"] = "Enterprise", ["SMB"] = "Customer - Direct" },
                            OnUnmapped = "fail",
                            Rationale = "Segment picklist"
                        },
                        new FieldMappingSpec { Target = "ARR_Band__c", Source = "arr_band", Transform = "trim", Rationale = "Custom ARR band" }
                    ]
                }
            ]
        };

        MappingValidationResult validation = MappingValidator.Validate(spec, inventory);
        Assert.True(validation.IsValid);

        string planMd = SalesforceMetadataPlanGenerator.GenerateMarkdown(spec, inventory, validation);
        Assert.Contains("`Account` | `Legacy_ID__c`", planMd, StringComparison.Ordinal);
        Assert.Contains("`Account` | `ARR_Band__c`", planMd, StringComparison.Ordinal);
        Assert.Contains("`Enterprise`", planMd, StringComparison.Ordinal);
        Assert.Contains("Self-FK Pass 2 Update", planMd, StringComparison.Ordinal);
    }

    [Fact]
    public void SkillPackAndCliParser_ExistWithMandatoryHumanApprovalRulesAndParseM2Subcommands()
    {
        string repoRoot = FindRepoRoot();
        string skillPath = Path.Combine(repoRoot, ".agents", "skills", "salesforce-migration", "SKILL.md");
        Assert.True(File.Exists(skillPath));

        string skillMarkdown = File.ReadAllText(skillPath, Encoding.UTF8);
        Assert.Contains("name: salesforce-migration", skillMarkdown, StringComparison.Ordinal);
        Assert.Contains("MANDATORY HUMAN GATE", skillMarkdown, StringComparison.Ordinal);
        Assert.Contains("approve-mapping", skillMarkdown, StringComparison.Ordinal);
        Assert.Contains("R-17", skillMarkdown, StringComparison.Ordinal);
        Assert.Contains("Never Target Production Salesforce", skillMarkdown, StringComparison.Ordinal);

        CommandLineOptions validateCmd = CommandLineOptions.Parse([
            "validate-mapping",
            "--inventory", "inv.json",
            "--mapping", "examples/guidewire/mapping.yaml",
            "--out-metadata-plan", "plan.md",
            "--require-approved"
        ]);
        Assert.Equal(CliSubcommand.ValidateMapping, validateCmd.Subcommand);
        Assert.NotNull(validateCmd.ValidateMappingOptions);
        Assert.True(validateCmd.ValidateMappingOptions!.RequireApproved);
        Assert.Equal("plan.md", validateCmd.ValidateMappingOptions.MetadataPlanOutputPath);

        CommandLineOptions approveCmd = CommandLineOptions.Parse([
            "approve-mapping",
            "--mapping", "examples/guidewire/mapping.yaml",
            "--approver", "Security Reviewer"
        ]);
        Assert.Equal(CliSubcommand.ApproveMapping, approveCmd.Subcommand);
        Assert.Equal("Security Reviewer", approveCmd.ApproveMappingOptions!.Approver);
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
        string path = Path.Combine(Path.GetTempPath(), "sf-migration-m2-tests-" + Guid.NewGuid().ToString("N"));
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
