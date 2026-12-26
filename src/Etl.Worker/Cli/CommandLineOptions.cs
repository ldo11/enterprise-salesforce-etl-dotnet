namespace GuidewireSalesforceEtl.Worker.Cli;

public enum CliSubcommand
{
    LegacyGuidewire = 0,
    Scan = 1,
    Doc = 2,
    ValidateMapping = 3,
    ApproveMapping = 4,
    Plan = 5,
    Run = 6,
    Reconcile = 7
}

public sealed record ScanCliOptions(
    string? SourceDirectory,
    IReadOnlyList<string> DdlFiles,
    string? DbProvider,
    string? ConnectionEnvironmentVariable,
    bool IncludeProfile,
    bool IncludeEtlTables,
    string OutputPath);

public sealed record DocCliOptions(
    string InventoryPath,
    string OutputPath);

public sealed record ValidateMappingCliOptions(
    string InventoryPath,
    string MappingPath,
    string? MetadataPlanOutputPath,
    bool RequireApproved);

public sealed record ApproveMappingCliOptions(
    string MappingPath,
    string Approver);

public sealed record PlanCliOptions(
    string InventoryPath,
    string MappingPath,
    string? SeedJsonPath,
    bool UseInMemoryGuidewire,
    string? ConnectionEnvironmentVariable,
    int? Limit,
    string OutputPath);

public sealed record RunCliOptions(
    string MappingPath,
    bool UseMock,
    bool ConfirmSandbox,
    string? SeedJsonPath,
    bool UseInMemoryGuidewire,
    string? ConnectionEnvironmentVariable,
    string StateDirectory,
    int? Limit);

public sealed record ReconcileCliOptions(
    string RunDirectory,
    string OutputPath,
    string? DlqCsvOutputPath);

public sealed record CommandLineOptions(
    CliSubcommand Subcommand,
    bool Seed,
    bool RunSync,
    bool UseInMemoryOds,
    bool ShowHelp,
    ScanCliOptions? ScanOptions = null,
    DocCliOptions? DocOptions = null,
    ValidateMappingCliOptions? ValidateMappingOptions = null,
    ApproveMappingCliOptions? ApproveMappingOptions = null,
    PlanCliOptions? PlanOptions = null,
    RunCliOptions? RunOptions = null,
    ReconcileCliOptions? ReconcileOptions = null)
{
    public static CommandLineOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length == 0)
        {
            return new CommandLineOptions(
                CliSubcommand.LegacyGuidewire,
                Seed: false,
                RunSync: false,
                UseInMemoryOds: false,
                ShowHelp: true);
        }

        string first = args[0].Trim();
        return first.ToLowerInvariant() switch
        {
            "scan" => ParseScanSubcommand(args[1..]),
            "doc" => ParseDocSubcommand(args[1..]),
            "validate-mapping" => ParseValidateMappingSubcommand(args[1..]),
            "approve-mapping" => ParseApproveMappingSubcommand(args[1..]),
            "plan" => ParsePlanSubcommand(args[1..]),
            "run" => ParseRunSubcommand(args[1..]),
            "reconcile" => ParseReconcileSubcommand(args[1..]),
            _ => ParseLegacyFlags(args)
        };
    }

    private static CommandLineOptions ParseLegacyFlags(string[] args)
    {
        bool seed = false;
        bool runSync = false;
        bool inMemoryOds = false;
        bool showHelp = false;

        foreach (string raw in args)
        {
            string arg = raw.Trim();
            switch (arg.ToLowerInvariant())
            {
                case "--seed":
                    seed = true;
                    break;
                case "--run-sync":
                    runSync = true;
                    break;
                case "--in-memory-ods":
                    inMemoryOds = true;
                    break;
                case "--help" or "-h" or "-?":
                    showHelp = true;
                    break;
                default:
                    throw new ArgumentException(
                        $"Unknown command-line option '{raw}'. Run with --help to inspect supported flags and subcommands.");
            }
        }

        if (!seed && !runSync)
        {
            showHelp = true;
        }

        return new CommandLineOptions(
            CliSubcommand.LegacyGuidewire,
            seed,
            runSync,
            inMemoryOds,
            showHelp);
    }

    private static CommandLineOptions ParseScanSubcommand(string[] args)
    {
        string? sourceDir = null;
        var ddlFiles = new List<string>();
        string? dbProvider = null;
        string? connectionEnv = null;
        bool includeProfile = false;
        bool includeEtlTables = false;
        string? outPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i].Trim();
            switch (flag.ToLowerInvariant())
            {
                case "--help" or "-h" or "-?":
                    return HelpResult(CliSubcommand.Scan);
                case "--source-dir":
                    sourceDir = ReadNextValue(args, ref i, flag);
                    break;
                case "--ddl":
                    ddlFiles.Add(ReadNextValue(args, ref i, flag));
                    break;
                case "--db-provider":
                    dbProvider = ReadNextValue(args, ref i, flag);
                    break;
                case "--connection-env":
                    connectionEnv = ReadNextValue(args, ref i, flag);
                    break;
                case "--profile":
                    includeProfile = true;
                    break;
                case "--include-etl-tables":
                    includeEtlTables = true;
                    break;
                case "--out":
                    outPath = ReadNextValue(args, ref i, flag);
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{flag}' for 'scan' subcommand.");
            }
        }

        if (string.IsNullOrWhiteSpace(outPath))
        {
            throw new ArgumentException("Subcommand 'scan' requires '--out <inventory.json>'.");
        }

        if (string.IsNullOrWhiteSpace(sourceDir) && ddlFiles.Count == 0 && string.IsNullOrWhiteSpace(dbProvider))
        {
            throw new ArgumentException(
                "Subcommand 'scan' requires at least one input source: '--source-dir <path>', '--ddl <file>', or '--db-provider <sqlserver|postgres> --connection-env <ENV_VAR>'.");
        }

        if (!string.IsNullOrWhiteSpace(dbProvider) && string.IsNullOrWhiteSpace(connectionEnv))
        {
            throw new ArgumentException(
                "Subcommand 'scan' with '--db-provider' requires '--connection-env <ENV_VAR>'.");
        }

        return new CommandLineOptions(
            CliSubcommand.Scan,
            Seed: false,
            RunSync: false,
            UseInMemoryOds: false,
            ShowHelp: false,
            ScanOptions: new ScanCliOptions(
                sourceDir,
                ddlFiles,
                dbProvider,
                connectionEnv,
                includeProfile,
                includeEtlTables,
                outPath));
    }

    private static CommandLineOptions ParseDocSubcommand(string[] args)
    {
        string? inventoryPath = null;
        string? outPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i].Trim();
            switch (flag.ToLowerInvariant())
            {
                case "--help" or "-h" or "-?":
                    return HelpResult(CliSubcommand.Doc);
                case "--inventory":
                    inventoryPath = ReadNextValue(args, ref i, flag);
                    break;
                case "--out":
                    outPath = ReadNextValue(args, ref i, flag);
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{flag}' for 'doc' subcommand.");
            }
        }

        if (string.IsNullOrWhiteSpace(inventoryPath))
        {
            throw new ArgumentException("Subcommand 'doc' requires '--inventory <inventory.json>'.");
        }

        if (string.IsNullOrWhiteSpace(outPath))
        {
            throw new ArgumentException("Subcommand 'doc' requires '--out <db-schema-doc.md>'.");
        }

        return new CommandLineOptions(
            CliSubcommand.Doc,
            Seed: false,
            RunSync: false,
            UseInMemoryOds: false,
            ShowHelp: false,
            DocOptions: new DocCliOptions(inventoryPath, outPath));
    }

    private static CommandLineOptions ParseValidateMappingSubcommand(string[] args)
    {
        string? inventoryPath = null;
        string? mappingPath = null;
        string? outMetadataPlan = null;
        bool requireApproved = false;

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i].Trim();
            switch (flag.ToLowerInvariant())
            {
                case "--help" or "-h" or "-?":
                    return HelpResult(CliSubcommand.ValidateMapping);
                case "--inventory":
                    inventoryPath = ReadNextValue(args, ref i, flag);
                    break;
                case "--mapping":
                    mappingPath = ReadNextValue(args, ref i, flag);
                    break;
                case "--out-metadata-plan":
                    outMetadataPlan = ReadNextValue(args, ref i, flag);
                    break;
                case "--require-approved":
                    requireApproved = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{flag}' for 'validate-mapping' subcommand.");
            }
        }

        if (string.IsNullOrWhiteSpace(inventoryPath))
        {
            throw new ArgumentException("Subcommand 'validate-mapping' requires '--inventory <inventory.json>'.");
        }

        if (string.IsNullOrWhiteSpace(mappingPath))
        {
            throw new ArgumentException("Subcommand 'validate-mapping' requires '--mapping <mapping.yaml>'.");
        }

        return new CommandLineOptions(
            CliSubcommand.ValidateMapping,
            Seed: false,
            RunSync: false,
            UseInMemoryOds: false,
            ShowHelp: false,
            ValidateMappingOptions: new ValidateMappingCliOptions(
                inventoryPath,
                mappingPath,
                outMetadataPlan,
                requireApproved));
    }

    private static CommandLineOptions ParseApproveMappingSubcommand(string[] args)
    {
        string? mappingPath = null;
        string? approver = null;

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i].Trim();
            switch (flag.ToLowerInvariant())
            {
                case "--help" or "-h" or "-?":
                    return HelpResult(CliSubcommand.ApproveMapping);
                case "--mapping":
                    mappingPath = ReadNextValue(args, ref i, flag);
                    break;
                case "--approver":
                    approver = ReadNextValue(args, ref i, flag);
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{flag}' for 'approve-mapping' subcommand.");
            }
        }

        if (string.IsNullOrWhiteSpace(mappingPath))
        {
            throw new ArgumentException("Subcommand 'approve-mapping' requires '--mapping <mapping.yaml>'.");
        }

        if (string.IsNullOrWhiteSpace(approver))
        {
            throw new ArgumentException("Subcommand 'approve-mapping' requires '--approver \"<name>\"'.");
        }

        return new CommandLineOptions(
            CliSubcommand.ApproveMapping,
            Seed: false,
            RunSync: false,
            UseInMemoryOds: false,
            ShowHelp: false,
            ApproveMappingOptions: new ApproveMappingCliOptions(mappingPath, approver));
    }

    private static CommandLineOptions ParsePlanSubcommand(string[] args)
    {
        string? inventoryPath = null;
        string? mappingPath = null;
        string? seedJsonPath = null;
        bool inMemoryGuidewire = false;
        string? connectionEnv = null;
        int? limit = null;
        string? outPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i].Trim();
            switch (flag.ToLowerInvariant())
            {
                case "--help" or "-h" or "-?":
                    return HelpResult(CliSubcommand.Plan);
                case "--inventory":
                    inventoryPath = ReadNextValue(args, ref i, flag);
                    break;
                case "--mapping":
                    mappingPath = ReadNextValue(args, ref i, flag);
                    break;
                case "--seed-json":
                    seedJsonPath = ReadNextValue(args, ref i, flag);
                    break;
                case "--in-memory-guidewire":
                    inMemoryGuidewire = true;
                    break;
                case "--connection-env":
                    connectionEnv = ReadNextValue(args, ref i, flag);
                    break;
                case "--limit":
                    limit = ParsePositiveInt(ReadNextValue(args, ref i, flag), flag);
                    break;
                case "--out":
                    outPath = ReadNextValue(args, ref i, flag);
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{flag}' for 'plan' subcommand.");
            }
        }

        if (string.IsNullOrWhiteSpace(inventoryPath))
        {
            throw new ArgumentException("Subcommand 'plan' requires '--inventory <inventory.json>'.");
        }

        if (string.IsNullOrWhiteSpace(mappingPath))
        {
            throw new ArgumentException("Subcommand 'plan' requires '--mapping <mapping.yaml>'.");
        }

        if (string.IsNullOrWhiteSpace(outPath))
        {
            throw new ArgumentException("Subcommand 'plan' requires '--out <dq-report.json>'.");
        }

        return new CommandLineOptions(
            CliSubcommand.Plan,
            Seed: false,
            RunSync: false,
            UseInMemoryOds: false,
            ShowHelp: false,
            PlanOptions: new PlanCliOptions(
                inventoryPath,
                mappingPath,
                seedJsonPath,
                inMemoryGuidewire,
                connectionEnv,
                limit,
                outPath));
    }

    private static CommandLineOptions ParseRunSubcommand(string[] args)
    {
        string? mappingPath = null;
        bool explicitMock = false;
        bool confirmSandbox = false;
        string? seedJsonPath = null;
        bool inMemoryGuidewire = false;
        string? connectionEnv = null;
        string stateDir = ".migration-state";
        int? limit = null;

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i].Trim();
            switch (flag.ToLowerInvariant())
            {
                case "--help" or "-h" or "-?":
                    return HelpResult(CliSubcommand.Run);
                case "--mapping":
                    mappingPath = ReadNextValue(args, ref i, flag);
                    break;
                case "--mock":
                    explicitMock = true;
                    break;
                case "--confirm-sandbox":
                    confirmSandbox = true;
                    break;
                case "--seed-json":
                    seedJsonPath = ReadNextValue(args, ref i, flag);
                    break;
                case "--in-memory-guidewire":
                    inMemoryGuidewire = true;
                    break;
                case "--connection-env":
                    connectionEnv = ReadNextValue(args, ref i, flag);
                    break;
                case "--state-dir":
                    stateDir = ReadNextValue(args, ref i, flag);
                    break;
                case "--limit":
                    limit = ParsePositiveInt(ReadNextValue(args, ref i, flag), flag);
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{flag}' for 'run' subcommand.");
            }
        }

        if (string.IsNullOrWhiteSpace(mappingPath))
        {
            throw new ArgumentException("Subcommand 'run' requires '--mapping <mapping.yaml>'.");
        }

        if (explicitMock && confirmSandbox)
        {
            throw new ArgumentException("Subcommand 'run' cannot combine '--mock' and '--confirm-sandbox'.");
        }

        bool useMock = !confirmSandbox;

        return new CommandLineOptions(
            CliSubcommand.Run,
            Seed: false,
            RunSync: false,
            UseInMemoryOds: false,
            ShowHelp: false,
            RunOptions: new RunCliOptions(
                mappingPath,
                useMock,
                confirmSandbox,
                seedJsonPath,
                inMemoryGuidewire,
                connectionEnv,
                stateDir,
                limit));
    }

    private static CommandLineOptions ParseReconcileSubcommand(string[] args)
    {
        string? runDir = null;
        string? outPath = null;
        string? dlqCsvPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i].Trim();
            switch (flag.ToLowerInvariant())
            {
                case "--help" or "-h" or "-?":
                    return HelpResult(CliSubcommand.Reconcile);
                case "--run-dir":
                    runDir = ReadNextValue(args, ref i, flag);
                    break;
                case "--out":
                    outPath = ReadNextValue(args, ref i, flag);
                    break;
                case "--out-dlq-csv":
                    dlqCsvPath = ReadNextValue(args, ref i, flag);
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{flag}' for 'reconcile' subcommand.");
            }
        }

        if (string.IsNullOrWhiteSpace(runDir))
        {
            throw new ArgumentException("Subcommand 'reconcile' requires '--run-dir <dir>'.");
        }

        if (string.IsNullOrWhiteSpace(outPath))
        {
            throw new ArgumentException("Subcommand 'reconcile' requires '--out <reconciliation-report.md>'.");
        }

        return new CommandLineOptions(
            CliSubcommand.Reconcile,
            Seed: false,
            RunSync: false,
            UseInMemoryOds: false,
            ShowHelp: false,
            ReconcileOptions: new ReconcileCliOptions(runDir, outPath, dlqCsvPath));
    }

    private static int ParsePositiveInt(string raw, string flag)
    {
        if (!int.TryParse(raw, out int val) || val <= 0)
        {
            throw new ArgumentException($"Option '{flag}' requires a positive integer value.");
        }

        return val;
    }

    private static CommandLineOptions HelpResult(CliSubcommand subcommand) =>
        new(
            subcommand,
            Seed: false,
            RunSync: false,
            UseInMemoryOds: false,
            ShowHelp: true);

    private static string ReadNextValue(string[] args, ref int index, string flag)
    {
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            throw new ArgumentException($"Option '{flag}' requires a non-empty argument value.");
        }

        index++;
        return args[index].Trim();
    }

    public static string GetUsageText() =>
        """
        GuidewireSalesforceEtl (.NET 8) - AI-Assisted Config-Driven Salesforce Migration & Bulk API 2.0 Toolkit
        =======================================================================================================
        Usage:
          dotnet run --project src/Etl.Worker -- <subcommand> [options]
          dotnet run --project src/Etl.Worker -- [legacy-guidewire-options]

        Migration Toolkit Subcommands:
          scan              Introspect legacy codebase/ORM, SQL DDL files, and/or read-only SQL Server/PostgreSQL
                            metadata into a zero-PII, zero-secret inventory.json artifact.
                              --source-dir <path>              Scan C# ORM entities and appsettings key names
                              --ddl <file>                     Parse SQL Server or PostgreSQL DDL file (repeatable)
                              --db-provider <sqlserver|postgres> Live read-only DB metadata introspection
                              --connection-env <ENV_VAR>       Env var holding read-only source connection string
                              --profile                        Include sample-free column aggregate statistics
                              --include-etl-tables             Include internal etl_* operational tables
                              --out <inventory.json>           Output path for SchemaInventory v1.0 JSON

          doc               Render a deterministic Markdown database specification (with Mermaid ER diagram)
                            from a previously generated inventory.json artifact.
                              --inventory <inventory.json>     Input SchemaInventory JSON file
                              --out <db-schema-doc.md>         Output Markdown documentation file

          validate-mapping  Validate mapping.yaml against inventory.json, verify Kahn topological load order
                            (and 2-pass self-references), and optionally emit salesforce-metadata-plan.md.
                              --inventory <inventory.json>     Input SchemaInventory JSON file
                              --mapping <mapping.yaml>         Input MigrationMappingSpec YAML file
                              --out-metadata-plan <plan.md>    Optional output Salesforce metadata checklist
                              --require-approved               Fail if approval gate SHA-256 is not approved

          approve-mapping   Stamp canonical SHA-256 human approval metadata onto mapping.yaml after review.
                              --mapping <mapping.yaml>         Target MigrationMappingSpec YAML file
                              --approver "<name>"              Human approver name or handle

          plan              Run deterministic DQ-01..DQ-10 pre-load checks and Bulk API 2.0 / Developer Edition
                            5 MB storage budget estimation into a zero-PII dq-report.json.
                              --inventory <inventory.json>     Input SchemaInventory JSON file
                              --mapping <mapping.yaml>         Input MigrationMappingSpec YAML file
                              --seed-json <seed-data.json>     Optional offline JSON table fixture
                              --in-memory-guidewire            Optional 4,000-row simulated Guidewire dataset
                              --connection-env <ENV_VAR>       Optional env var holding read-only source DB string
                              --limit <n>                      Optional per-table row cap
                              --out <dq-report.json>           Output zero-PII DQ report path

          run               Execute config-driven Bulk API 2.0 Upsert for an approved mapping.yaml using a
                            dedicated local FileEtlStateStore (never writes to source DB; blocks prod Salesforce).
                              --mapping <mapping.yaml>         Approved MigrationMappingSpec YAML file
                              --mock                           Dry-run against MockSalesforceBulkClient (default)
                              --confirm-sandbox                Run live against allowlisted Sandbox/Dev/Scratch org
                              --seed-json <seed-data.json>     Optional offline JSON table fixture
                              --in-memory-guidewire            Optional 4,000-row simulated Guidewire dataset
                              --connection-env <ENV_VAR>       Env var holding read-only source DB string
                              --state-dir <dir>                Local state root (default: .migration-state)
                              --limit <n>                      Optional per-step row cap (canary loads)

          reconcile         Render a zero-PII Markdown reconciliation report (and optional formula-safe DLQ CSV)
                            from a completed local migration state directory.
                              --run-dir <dir>                  Migration state directory (.migration-state/<id>)
                              --out <reconciliation-report.md> Output Markdown reconciliation report
                              --out-dlq-csv <dlq-safe.csv>     Optional formula-neutralized DLQ CSV export

        Legacy Guidewire Demo Options:
          --seed            Generate simulated Guidewire PolicyCenter ODS data in SQL Server
                            (300 Broker Agencies, 1,200 Producers, 2,500 Submissions + 12 DLQ test rows).
          --run-sync        Execute ordered parent-to-child Bulk API 2.0 Upsert (Account -> Contact -> Opportunity),
                            print reconciliation metrics, persist DLQ/audit rows, and advance watermarks.
          --in-memory-ods   Use the in-memory ODS store instead of SQL Server (for Docker-free local preview).
          --help, -h        Show this usage message.

        Live Non-Production Salesforce Credentials (do NOT commit to appsettings.json):
          dotnet user-secrets --project src/Etl.Worker set "Salesforce:DomainUrl" "https://<your-sandbox>.sandbox.my.salesforce.com"
          dotnet user-secrets --project src/Etl.Worker set "Salesforce:ClientId" "<CONNECTED_APP_CONSUMER_KEY>"
          dotnet user-secrets --project src/Etl.Worker set "Salesforce:ClientSecret" "<CONNECTED_APP_CONSUMER_SECRET>"
        """;
}
