using System.Text;
using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Infrastructure.Scanning;
using GuidewireSalesforceEtl.Worker.Cli;

namespace GuidewireSalesforceEtl.Tests.Migration;

public sealed class M1ScannerAndDbDocTests
{
    [Fact]
    public async Task ScanGuidewireRepoAndDdl_DiscoversThreeOdsTablesCoveringIndexesAndHeuristicParentFksWithZeroSecrets()
    {
        string repoRoot = FindRepoRoot();
        string ddlPath = Path.Combine(repoRoot, "sql", "01_init_guidewire_ods.sql");
        string tempDir = CreateTempWorkDirectory();

        try
        {
            string inventoryPath = Path.Combine(tempDir, "guidewire-inventory.json");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            int exitCode = await WorkerCommandExecutor.ExecuteAsync(
                ["scan", "--source-dir", repoRoot, "--ddl", ddlPath, "--out", inventoryPath],
                stdout,
                stderr);

            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(inventoryPath));

            string rawJson = await File.ReadAllTextAsync(inventoryPath, Encoding.UTF8);
            Assert.DoesNotContain("Password=", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("orgfarm-", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.False(StrictIdentifierValidator.ContainsSecretValuePattern(rawJson));

            SchemaInventory inventory = SchemaInventorySerializer.Deserialize(rawJson);
            Assert.Equal("1.0", inventory.SchemaVersion);
            Assert.Equal("codebase+ddl", inventory.SourceKind);

            // Internal etl_* tables must be excluded by default, leaving strictly the 3 Guidewire ODS tables.
            Assert.Equal(3, inventory.Tables.Count);
            Assert.Equal(
                ["gw_pc_job_submission", "gw_pc_producer_contact", "gw_pc_producercode"],
                inventory.Tables.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

            TableSchema agency = inventory.Tables.Single(t => t.Name == "gw_pc_producercode");
            Assert.Equal("dbo", agency.Schema);
            Assert.Equal("ddl+codebase", agency.Origin);
            Assert.Equal("ProducerCode", Assert.Single(agency.Columns, c => c.IsPrimaryKey).Name);
            Assert.Contains(agency.Indexes, ix => ix.Name == "IX_gw_pc_producercode_Watermark" && ix.IncludedColumns.Contains("AgencyName"));

            TableSchema contact = inventory.Tables.Single(t => t.Name == "gw_pc_producer_contact");
            Assert.Equal("ContactPublicId", Assert.Single(contact.Columns, c => c.IsPrimaryKey).Name);
            ForeignKeySchema contactFk = Assert.Single(contact.ForeignKeys);
            Assert.Equal("ParentProducerCode", contactFk.Column);
            Assert.Equal("dbo", contactFk.RefSchema);
            Assert.Equal("gw_pc_producercode", contactFk.RefTable);
            Assert.Equal("ProducerCode", contactFk.RefColumn);
            Assert.Equal(ForeignKeySchema.SourceHeuristic, contactFk.Source);
            Assert.InRange(contactFk.Confidence, 0.70, 0.79);

            TableSchema submission = inventory.Tables.Single(t => t.Name == "gw_pc_job_submission");
            Assert.Equal("JobNumber", Assert.Single(submission.Columns, c => c.IsPrimaryKey).Name);
            ForeignKeySchema submissionFk = Assert.Single(submission.ForeignKeys);
            Assert.Equal("ProducerCode", submissionFk.Column);
            Assert.Equal("gw_pc_producercode", submissionFk.RefTable);
            Assert.Equal("ProducerCode", submissionFk.RefColumn);
            Assert.Equal(ForeignKeySchema.SourceHeuristic, submissionFk.Source);
            Assert.InRange(submissionFk.Confidence, 0.70, 0.79);

            Assert.Contains("ConnectionStrings:GuidewireOds", inventory.DiscoveredConfigKeys);
            Assert.Contains("Salesforce:DomainUrl", inventory.DiscoveredConfigKeys);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void PostgresDdlScanner_ParsesExplicitConstraintsSelfReferenceUniqueIndexesAndFlagsNonUtf8Collation()
    {
        const string postgresDdl = """
            -- Sample PostgreSQL SaaS CRM DDL with embedded seed string that must be scrubbed
            CREATE TABLE IF NOT EXISTS public.crm_organizations (
                org_id VARCHAR(40) NOT NULL PRIMARY KEY,
                parent_org_id VARCHAR(40) NULL REFERENCES public.crm_organizations(org_id),
                legal_name CHARACTER VARYING(255) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
                arr_usd NUMERIC(14, 2) NOT NULL DEFAULT 0.00,
                updated_at TIMESTAMP WITH TIME ZONE NOT NULL
            );

            CREATE TABLE public.crm_billing_contacts (
                contact_id VARCHAR(40) NOT NULL,
                org_id VARCHAR(40) NOT NULL,
                email VARCHAR(160) NULL,
                CONSTRAINT pk_crm_billing_contacts PRIMARY KEY (contact_id),
                CONSTRAINT fk_billing_contacts_org FOREIGN KEY (org_id) REFERENCES public.crm_organizations (org_id)
            );

            CREATE UNIQUE INDEX IF NOT EXISTS ix_crm_billing_contacts_email
                ON public.crm_billing_contacts (email) INCLUDE (org_id);

            INSERT INTO public.crm_billing_contacts VALUES ('CNT-1', 'ORG-1', 'pii.leak@customer.example.org');
            """;

        var scanner = new SqlDdlScanner();
        IReadOnlyList<TableSchema> tables = scanner.ScanDdlText(postgresDdl);

        Assert.Equal(2, tables.Count);

        TableSchema orgs = tables.Single(t => t.Name == "crm_organizations");
        Assert.Equal("public", orgs.Schema);
        Assert.Equal("org_id", Assert.Single(orgs.Columns, c => c.IsPrimaryKey).Name);

        ColumnSchema arrCol = orgs.Columns.Single(c => c.Name == "arr_usd");
        Assert.Equal("NUMERIC", arrCol.DataType);
        Assert.Equal(14, arrCol.NumericPrecision);
        Assert.Equal(2, arrCol.NumericScale);

        ColumnSchema updatedCol = orgs.Columns.Single(c => c.Name == "updated_at");
        Assert.Equal("TIMESTAMPTZ", updatedCol.DataType);

        ForeignKeySchema selfFk = Assert.Single(orgs.ForeignKeys);
        Assert.Equal("parent_org_id", selfFk.Column);
        Assert.Equal("crm_organizations", selfFk.RefTable);
        Assert.Equal("org_id", selfFk.RefColumn);
        Assert.Equal(ForeignKeySchema.SourceDbConstraint, selfFk.Source);
        Assert.Equal(1.0, selfFk.Confidence);

        Assert.Contains(orgs.Warnings, w => w.Contains("SQL_Latin1_General_CP1_CI_AS", StringComparison.Ordinal));

        TableSchema contacts = tables.Single(t => t.Name == "crm_billing_contacts");
        ForeignKeySchema orgFk = Assert.Single(contacts.ForeignKeys);
        Assert.Equal("fk_billing_contacts_org", orgFk.ConstraintName);
        Assert.Equal(1.0, orgFk.Confidence);

        IndexSchema uniqueEmailIx = Assert.Single(contacts.Indexes);
        Assert.True(uniqueEmailIx.IsUnique);
        Assert.Equal(["email"], uniqueEmailIx.KeyColumns);
        Assert.Equal(["org_id"], uniqueEmailIx.IncludedColumns);

        string serialized = SchemaInventorySerializer.Serialize(new SchemaInventory(
            SchemaInventory.CurrentSchemaVersion,
            DateTimeOffset.UtcNow,
            "ddl",
            tables,
            [],
            []));
        Assert.DoesNotContain("pii.leak@customer.example.org", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CodebaseScannerAndSerializer_CaptureOrmMetadataAndConfigKeyNamesWhileBlockingSecrets()
    {
        string tempDir = CreateTempWorkDirectory();
        const string fakeConfigSecret = "SYNTHETIC_APPSETTINGS_CREDENTIAL_991";
        const string fakeEnvSecret = "SYNTHETIC_DOTENV_CREDENTIAL_992";

        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, ".env"),
                $"DATABASE_URL=postgres://admin:{fakeEnvSecret}@db.internal:5432/prod\n");

            File.WriteAllText(
                Path.Combine(tempDir, "appsettings.Production.json"),
                $$"""
                {
                  "ConnectionStrings": {
                    "LegacyCrm": "Host=db.internal;Username=readonly;Password={{fakeConfigSecret}}"
                  },
                  "Salesforce": {
                    "ClientSecret": "{{fakeConfigSecret}}"
                  }
                }
                """);

            File.WriteAllText(
                Path.Combine(tempDir, "LegacyModels.cs"),
                """
                using System.ComponentModel.DataAnnotations;
                using System.ComponentModel.DataAnnotations.Schema;

                namespace SampleLegacyApp;

                [Table("legacy_customers", Schema = "sales")]
                public sealed class LegacyCustomer
                {
                    [Key]
                    [MaxLength(36)]
                    public string CustomerId { get; set; } = string.Empty;

                    [Required]
                    [MaxLength(200)]
                    public string CompanyName { get; set; } = string.Empty;
                }

                [Table("legacy_invoices", Schema = "sales")]
                public sealed class LegacyInvoice
                {
                    [Key]
                    [MaxLength(36)]
                    public string InvoiceId { get; set; } = string.Empty;

                    [Required]
                    [MaxLength(36)]
                    [ForeignKey(nameof(Customer))]
                    public string CustomerId { get; set; } = string.Empty;

                    public LegacyCustomer? Customer { get; set; }

                    public decimal TotalAmount { get; set; }
                }
                """);

            var scanner = new CodebaseSchemaScanner();
            CodebaseScanResult result = scanner.ScanDirectory(tempDir);

            Assert.Equal(2, result.Tables.Count);
            Assert.Contains("ConnectionStrings:LegacyCrm", result.DiscoveredConfigKeys);
            Assert.Contains("Salesforce:ClientSecret", result.DiscoveredConfigKeys);

            TableSchema invoiceTable = result.Tables.Single(t => t.Name == "legacy_invoices");
            Assert.Equal("sales", invoiceTable.Schema);
            ForeignKeySchema ormFk = Assert.Single(invoiceTable.ForeignKeys);
            Assert.Equal("CustomerId", ormFk.Column);
            Assert.Equal("sales", ormFk.RefSchema);
            Assert.Equal("legacy_customers", ormFk.RefTable);
            Assert.Equal("CustomerId", ormFk.RefColumn);
            Assert.Equal(ForeignKeySchema.SourceOrm, ormFk.Source);
            Assert.Equal(0.95, ormFk.Confidence);

            var inventory = new SchemaInventory(
                SchemaInventory.CurrentSchemaVersion,
                DateTimeOffset.UtcNow,
                "codebase",
                result.Tables,
                result.DiscoveredConfigKeys,
                []);

            string json = SchemaInventorySerializer.Serialize(inventory);
            Assert.DoesNotContain(fakeConfigSecret, json, StringComparison.Ordinal);
            Assert.DoesNotContain(fakeEnvSecret, json, StringComparison.Ordinal);

            // Verify serializer actively rejects accidental credential pattern injection in warnings
            SchemaInventory poisoned = inventory with
            {
                Warnings = ["Leaked Connection: Server=prod;User Id=sa;Password=AccidentalValue123;"]
            };
            Assert.Throws<InvalidOperationException>(() => SchemaInventorySerializer.Serialize(poisoned));
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void IntrospectorReadOnlyGuardsAndAggregateQueries_EnforceReadOnlyAndRejectSqlInjectionIdentifiers()
    {
        string sqlServerReadOnly = SqlServerSchemaIntrospector.BuildReadOnlyConnectionString(
            "Server=localhost,1433;Database=LegacyErp;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;");
        Assert.Contains("Application Intent=ReadOnly", sqlServerReadOnly, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Encrypt=True", sqlServerReadOnly, StringComparison.OrdinalIgnoreCase);

        string postgresReadOnly = PostgresSchemaIntrospector.BuildReadOnlyConnectionString(
            "Host=localhost;Port=5432;Database=legacy_crm;Username=ro_scanner;");
        Assert.Contains("default_transaction_read_only=on", postgresReadOnly, StringComparison.OrdinalIgnoreCase);

        var table = new TableSchema(
            Schema: "dbo",
            Name: "gw_pc_producer_contact",
            Origin: "db",
            Columns:
            [
                new ColumnSchema("ContactPublicId", "NVARCHAR", 40, null, null, null, false, true),
                new ColumnSchema("Email", "NVARCHAR", 254, null, null, null, true, false),
                new ColumnSchema("LastModifiedUtc", "DATETIME2", null, null, null, null, false, false)
            ],
            ForeignKeys: [],
            Indexes: [],
            Warnings: []);

        string tsqlProfile = SqlServerSchemaIntrospector.BuildAggregateProfileQuery(table);
        Assert.Contains("COUNT_BIG(*)", tsqlProfile, StringComparison.Ordinal);
        Assert.Contains("COUNT_BIG(DISTINCT [Email])", tsqlProfile, StringComparison.Ordinal);
        Assert.Contains("MIN(LEN([Email]))", tsqlProfile, StringComparison.Ordinal);
        Assert.Contains("MAX(LEN([Email]))", tsqlProfile, StringComparison.Ordinal);
        Assert.DoesNotContain("TOP ", tsqlProfile, StringComparison.OrdinalIgnoreCase);

        string pgProfile = PostgresSchemaIntrospector.BuildAggregateProfileQuery(table with { Schema = "public" });
        Assert.Contains("COUNT(*)::BIGINT", pgProfile, StringComparison.Ordinal);
        Assert.Contains("COUNT(DISTINCT \"Email\")::BIGINT", pgProfile, StringComparison.Ordinal);
        Assert.Contains("MIN(CHAR_LENGTH(\"Email\"))::INT", pgProfile, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() =>
            StrictIdentifierValidator.QuoteSqlServer("users]; DROP TABLE dbo.users; --"));
        Assert.Throws<ArgumentException>(() =>
            StrictIdentifierValidator.QuotePostgres("users\"; DELETE FROM public.users; --"));
    }

    [Fact]
    public void FkHeuristicInferrer_DetectsParentSkewRiskWhenMaxChildrenPerParentExceedsThreshold()
    {
        var parentTable = new TableSchema(
            Schema: "public",
            Name: "crm_organizations",
            Origin: "db",
            Columns:
            [
                new ColumnSchema("id", "VARCHAR", 40, null, null, null, false, true)
            ],
            ForeignKeys: [],
            Indexes: [],
            Warnings: []);

        var childTable = new TableSchema(
            Schema: "public",
            Name: "crm_billing_contacts",
            Origin: "db",
            Columns:
            [
                new ColumnSchema("id", "VARCHAR", 40, null, null, null, false, true),
                new ColumnSchema(
                    "organization_id",
                    "VARCHAR",
                    40,
                    null,
                    null,
                    null,
                    false,
                    false,
                    Profile: new ColumnProfile(
                        RowCount: 14_500,
                        NullCount: 0,
                        NullRate: 0.0,
                        DistinctCount: 50,
                        MinLength: 8,
                        MaxLength: 12,
                        MaxFrequency: 12_400))
            ],
            ForeignKeys: [],
            Indexes: [new IndexSchema("ix_contacts_org", false, ["organization_id"], [])],
            Warnings: []);

        IReadOnlyList<TableSchema> inferred = FkHeuristicInferrer.InferMissingForeignKeys([parentTable, childTable]);
        TableSchema updatedChild = inferred.Single(t => t.Name == "crm_billing_contacts");

        ForeignKeySchema fk = Assert.Single(updatedChild.ForeignKeys);
        Assert.Equal("organization_id", fk.Column);
        Assert.Equal("crm_organizations", fk.RefTable);
        Assert.Equal("id", fk.RefColumn);
        Assert.Equal(ForeignKeySchema.SourceHeuristic, fk.Source);
        Assert.True(fk.Confidence < 0.80);

        Assert.Contains(updatedChild.Warnings, w => w.Contains("UNABLE_TO_LOCK_ROW", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DocSubcommand_RendersDeterministicMarkdownWithMermaidErDiagramAndZeroSecrets()
    {
        string repoRoot = FindRepoRoot();
        string ddlPath = Path.Combine(repoRoot, "sql", "01_init_guidewire_ods.sql");
        string tempDir = CreateTempWorkDirectory();

        try
        {
            string inventoryPath = Path.Combine(tempDir, "inventory.json");
            string docPath = Path.Combine(tempDir, "db-schema-doc.md");

            var scanner = new MigrationScannerService();
            SchemaInventory inventory = await scanner.ScanAsync(new MigrationScanRequest(
                SourceDirectory: null,
                DdlFilePaths: [ddlPath],
                ScannedAtUtcOverride: new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero)));

            await File.WriteAllTextAsync(inventoryPath, SchemaInventorySerializer.Serialize(inventory), Encoding.UTF8);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exitCode = await WorkerCommandExecutor.ExecuteAsync(
                ["doc", "--inventory", inventoryPath, "--out", docPath],
                stdout,
                stderr);

            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(docPath));

            string markdown = await File.ReadAllTextAsync(docPath, Encoding.UTF8);
            Assert.Contains("# Database Schema Documentation", markdown, StringComparison.Ordinal);
            Assert.Contains("```mermaid\nerDiagram\n", markdown, StringComparison.Ordinal);
            Assert.Contains("gw_pc_producercode ||--o{ gw_pc_producer_contact", markdown, StringComparison.Ordinal);
            Assert.Contains("gw_pc_producercode ||--o{ gw_pc_job_submission", markdown, StringComparison.Ordinal);
            Assert.Contains("### `dbo.gw_pc_producercode`", markdown, StringComparison.Ordinal);
            Assert.Contains("`DECIMAL(18,2)`", markdown, StringComparison.Ordinal);
            Assert.DoesNotContain("\r\n", markdown, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void CommandLineOptions_ParsesScanAndDocSubcommandsAndPreservesLegacyGuidewireFlags()
    {
        CommandLineOptions legacy = CommandLineOptions.Parse(["--in-memory-ods", "--seed", "--run-sync"]);
        Assert.Equal(CliSubcommand.LegacyGuidewire, legacy.Subcommand);
        Assert.True(legacy.UseInMemoryOds);
        Assert.True(legacy.Seed);
        Assert.True(legacy.RunSync);
        Assert.False(legacy.ShowHelp);

        CommandLineOptions emptyShowsHelp = CommandLineOptions.Parse([]);
        Assert.True(emptyShowsHelp.ShowHelp);

        CommandLineOptions scan = CommandLineOptions.Parse([
            "scan",
            "--source-dir", ".",
            "--ddl", "sql/01_init_guidewire_ods.sql",
            "--db-provider", "postgres",
            "--connection-env", "READONLY_PG_CONN",
            "--profile",
            "--out", "migration-work/inventory.json"
        ]);
        Assert.Equal(CliSubcommand.Scan, scan.Subcommand);
        Assert.NotNull(scan.ScanOptions);
        Assert.Equal(".", scan.ScanOptions!.SourceDirectory);
        Assert.Equal(["sql/01_init_guidewire_ods.sql"], scan.ScanOptions.DdlFiles);
        Assert.Equal("postgres", scan.ScanOptions.DbProvider);
        Assert.Equal("READONLY_PG_CONN", scan.ScanOptions.ConnectionEnvironmentVariable);
        Assert.True(scan.ScanOptions.IncludeProfile);
        Assert.Equal("migration-work/inventory.json", scan.ScanOptions.OutputPath);

        CommandLineOptions doc = CommandLineOptions.Parse([
            "doc",
            "--inventory", "migration-work/inventory.json",
            "--out", "migration-work/db-schema-doc.md"
        ]);
        Assert.Equal(CliSubcommand.Doc, doc.Subcommand);
        Assert.NotNull(doc.DocOptions);
        Assert.Equal("migration-work/inventory.json", doc.DocOptions!.InventoryPath);
        Assert.Equal("migration-work/db-schema-doc.md", doc.DocOptions.OutputPath);

        Assert.Throws<ArgumentException>(() =>
            CommandLineOptions.Parse(["scan", "--db-provider", "postgres", "--out", "out.json"]));
        Assert.Throws<ArgumentException>(() =>
            CommandLineOptions.Parse(["--unknown-flag"]));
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
        string path = Path.Combine(Path.GetTempPath(), "sf-migration-m1-tests-" + Guid.NewGuid().ToString("N"));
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
