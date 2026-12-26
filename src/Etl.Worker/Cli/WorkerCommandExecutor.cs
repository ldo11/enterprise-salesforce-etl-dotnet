using System.Text;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Migration.Execution;
using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Mapping;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Core.Models;
using GuidewireSalesforceEtl.Core.Orchestration;
using GuidewireSalesforceEtl.Infrastructure;
using GuidewireSalesforceEtl.Infrastructure.Migration;
using GuidewireSalesforceEtl.Infrastructure.Scanning;
using GuidewireSalesforceEtl.Infrastructure.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GuidewireSalesforceEtl.Worker.Cli;

public static class WorkerCommandExecutor
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<int> ExecuteAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        CommandLineOptions cli;
        try
        {
            cli = CommandLineOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            await stderr.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            await stderr.WriteLineAsync().ConfigureAwait(false);
            await stderr.WriteLineAsync(CommandLineOptions.GetUsageText()).ConfigureAwait(false);
            return 1;
        }

        if (cli.ShowHelp)
        {
            await stdout.WriteLineAsync(CommandLineOptions.GetUsageText()).ConfigureAwait(false);
            return 0;
        }

        try
        {
            return cli.Subcommand switch
            {
                CliSubcommand.Scan => await ExecuteScanAsync(cli.ScanOptions!, stdout, cancellationToken).ConfigureAwait(false),
                CliSubcommand.Doc => await ExecuteDocAsync(cli.DocOptions!, stdout, cancellationToken).ConfigureAwait(false),
                CliSubcommand.ValidateMapping => await ExecuteValidateMappingAsync(cli.ValidateMappingOptions!, stdout, stderr, cancellationToken).ConfigureAwait(false),
                CliSubcommand.ApproveMapping => await ExecuteApproveMappingAsync(cli.ApproveMappingOptions!, stdout, cancellationToken).ConfigureAwait(false),
                CliSubcommand.Plan => await ExecutePlanAsync(cli.PlanOptions!, stdout, stderr, cancellationToken).ConfigureAwait(false),
                CliSubcommand.Run => await ExecuteRunAsync(args, cli.RunOptions!, stdout, cancellationToken).ConfigureAwait(false),
                CliSubcommand.Reconcile => await ExecuteReconcileAsync(cli.ReconcileOptions!, stdout, cancellationToken).ConfigureAwait(false),
                _ => await ExecuteLegacyGuidewireAsync(args, cli, stdout, cancellationToken).ConfigureAwait(false)
            };
        }
        catch (OperationCanceledException)
        {
            await stderr.WriteLineAsync("ETL execution canceled by user.").ConfigureAwait(false);
            return 130;
        }
        catch (Exception ex)
        {
            string safeMessage = PiiRedactor.SanitizeErrorMessage(ex.Message, 240);
            await stderr.WriteLineAsync($"Error: {safeMessage}").ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<int> ExecuteScanAsync(
        ScanCliOptions options,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        var scanner = new MigrationScannerService();
        SchemaInventory inventory = await scanner.ScanAsync(
            new MigrationScanRequest(
                SourceDirectory: options.SourceDirectory,
                DdlFilePaths: options.DdlFiles,
                DbProvider: options.DbProvider,
                ConnectionEnvironmentVariable: options.ConnectionEnvironmentVariable,
                IncludeAggregateProfile: options.IncludeProfile,
                IncludeInternalEtlTables: options.IncludeEtlTables),
            cancellationToken).ConfigureAwait(false);

        string json = SchemaInventorySerializer.Serialize(inventory);
        string fullOutPath = Path.GetFullPath(options.OutputPath);
        EnsureParentDirectory(fullOutPath);
        await File.WriteAllTextAsync(fullOutPath, json, Utf8NoBom, cancellationToken).ConfigureAwait(false);

        int fkCount = inventory.Tables.Sum(t => t.ForeignKeys.Count);
        await stdout.WriteLineAsync(
            $"Scanned {inventory.Tables.Count} table(s) and {fkCount} foreign key(s) [sourceKind={inventory.SourceKind}] -> {fullOutPath}")
            .ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ExecuteDocAsync(
        DocCliOptions options,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        string fullInventoryPath = Path.GetFullPath(options.InventoryPath);
        if (!File.Exists(fullInventoryPath))
        {
            throw new FileNotFoundException($"Inventory file not found: '{fullInventoryPath}'.", fullInventoryPath);
        }

        string rawJson = await File.ReadAllTextAsync(fullInventoryPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        SchemaInventory inventory = SchemaInventorySerializer.Deserialize(rawJson);
        string markdown = DbDocumentRenderer.RenderMarkdown(inventory);

        if (StrictIdentifierValidator.ContainsSecretValuePattern(markdown))
        {
            throw new InvalidOperationException("Security guard blocked Markdown doc generation: potential secret pattern detected.");
        }

        string fullOutPath = Path.GetFullPath(options.OutputPath);
        EnsureParentDirectory(fullOutPath);
        await File.WriteAllTextAsync(fullOutPath, markdown, Utf8NoBom, cancellationToken).ConfigureAwait(false);

        await stdout.WriteLineAsync(
            $"Rendered database schema documentation ({inventory.Tables.Count} table(s)) -> {fullOutPath}")
            .ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ExecuteValidateMappingAsync(
        ValidateMappingCliOptions options,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        string fullInventoryPath = Path.GetFullPath(options.InventoryPath);
        if (!File.Exists(fullInventoryPath))
        {
            throw new FileNotFoundException($"Inventory file not found: '{fullInventoryPath}'.", fullInventoryPath);
        }

        string fullMappingPath = Path.GetFullPath(options.MappingPath);
        if (!File.Exists(fullMappingPath))
        {
            throw new FileNotFoundException($"Mapping file not found: '{fullMappingPath}'.", fullMappingPath);
        }

        string rawInventory = await File.ReadAllTextAsync(fullInventoryPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        string rawYaml = await File.ReadAllTextAsync(fullMappingPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        SchemaInventory inventory = SchemaInventorySerializer.Deserialize(rawInventory);
        MigrationMappingSpec spec = MappingYamlSerializer.Deserialize(rawYaml);

        MappingValidationResult result = MappingValidator.Validate(spec, inventory, requireApproval: options.RequireApproved);

        foreach (string warning in result.Warnings)
        {
            await stdout.WriteLineAsync($"[WARN] {warning}").ConfigureAwait(false);
        }

        if (!result.IsValid)
        {
            foreach (string error in result.Errors)
            {
                await stderr.WriteLineAsync($"[ERROR] {error}").ConfigureAwait(false);
            }

            return 1;
        }

        if (!string.IsNullOrWhiteSpace(options.MetadataPlanOutputPath))
        {
            string fullPlanPath = Path.GetFullPath(options.MetadataPlanOutputPath);
            string planMarkdown = SalesforceMetadataPlanGenerator.GenerateMarkdown(spec, inventory, result);
            EnsureParentDirectory(fullPlanPath);
            await File.WriteAllTextAsync(fullPlanPath, planMarkdown, Utf8NoBom, cancellationToken).ConfigureAwait(false);
            await stdout.WriteLineAsync($"Generated Salesforce metadata plan -> {fullPlanPath}").ConfigureAwait(false);
        }

        string orderSummary = string.Join(
            " -> ",
            result.ExecutionPlan.Select(s => $"{s.TargetObject}(pass {s.PassNumber})"));
        await stdout.WriteLineAsync(
            $"Mapping '{spec.MigrationId}' is valid ({result.ExecutionPlan.Count} execution step(s): {orderSummary}; warnings={result.Warnings.Count}).")
            .ConfigureAwait(false);

        return 0;
    }

    private static async Task<int> ExecuteApproveMappingAsync(
        ApproveMappingCliOptions options,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        string fullMappingPath = Path.GetFullPath(options.MappingPath);
        if (!File.Exists(fullMappingPath))
        {
            throw new FileNotFoundException($"Mapping file not found: '{fullMappingPath}'.", fullMappingPath);
        }

        string rawYaml = await File.ReadAllTextAsync(fullMappingPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        MigrationMappingSpec spec = MappingYamlSerializer.Deserialize(rawYaml);

        MappingApprovalGate.ApproveInPlace(spec, options.Approver);
        string updatedYaml = MappingYamlSerializer.Serialize(spec);
        await File.WriteAllTextAsync(fullMappingPath, updatedYaml, Utf8NoBom, cancellationToken).ConfigureAwait(false);

        await stdout.WriteLineAsync(
            $"Approved mapping '{spec.MigrationId}' by '{spec.Approval.ApprovedBy}' [specSha256={spec.Approval.SpecSha256}].")
            .ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ExecutePlanAsync(
        PlanCliOptions options,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        string fullInventoryPath = Path.GetFullPath(options.InventoryPath);
        if (!File.Exists(fullInventoryPath))
        {
            throw new FileNotFoundException($"Inventory file not found: '{fullInventoryPath}'.", fullInventoryPath);
        }

        string fullMappingPath = Path.GetFullPath(options.MappingPath);
        if (!File.Exists(fullMappingPath))
        {
            throw new FileNotFoundException($"Mapping file not found: '{fullMappingPath}'.", fullMappingPath);
        }

        SchemaInventory inventory = SchemaInventorySerializer.Deserialize(
            await File.ReadAllTextAsync(fullInventoryPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false));
        MigrationMappingSpec spec = MappingYamlSerializer.Deserialize(
            await File.ReadAllTextAsync(fullMappingPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false));

        IGenericSourceReader? reader = TryResolveSourceReaderForPlan(
            spec,
            options.SeedJsonPath,
            options.UseInMemoryGuidewire,
            options.ConnectionEnvironmentVariable);

        DataQualityReport report = await PreLoadDataQualityChecker.EvaluateAsync(
            spec,
            inventory,
            sourceReader: reader,
            rowLimit: options.Limit,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        string reportJson = PreLoadDataQualityChecker.SerializeReport(report);
        string fullOutPath = Path.GetFullPath(options.OutputPath);
        EnsureParentDirectory(fullOutPath);
        await File.WriteAllTextAsync(fullOutPath, reportJson, Utf8NoBom, cancellationToken).ConfigureAwait(false);

        await stdout.WriteLineAsync(
            $"Generated pre-load DQ & API budget plan for '{spec.MigrationId}' (rows={report.Budget.TotalRowsEvaluated}, findings={report.Findings.Count}, estApiCalls={report.Budget.EstimatedRestApiCalls}, estStorageMb={report.Budget.EstimatedSalesforceStorageMb:F2}) -> {fullOutPath}")
            .ConfigureAwait(false);

        if (report.Budget.StorageWarning is not null)
        {
            await stdout.WriteLineAsync($"[WARN] {report.Budget.StorageWarning}").ConfigureAwait(false);
        }

        if (report.HasBlockingErrors)
        {
            await stderr.WriteLineAsync(
                $"Pre-load DQ plan detected blocking errors for '{spec.MigrationId}'. Inspect {fullOutPath} before running.")
                .ConfigureAwait(false);
            return 2;
        }

        return 0;
    }

    private static async Task<int> ExecuteRunAsync(
        string[] rawArgs,
        RunCliOptions options,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        string fullMappingPath = Path.GetFullPath(options.MappingPath);
        if (!File.Exists(fullMappingPath))
        {
            throw new FileNotFoundException($"Mapping file not found: '{fullMappingPath}'.", fullMappingPath);
        }

        MigrationMappingSpec spec = MappingYamlSerializer.Deserialize(
            await File.ReadAllTextAsync(fullMappingPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false));

        // Verify approval gate upfront before building connections or host
        MappingApprovalGate.VerifyApprovalOrThrow(spec);

        IGenericSourceReader sourceReader = ResolveRequiredSourceReaderForRun(spec, options);
        var stateStore = new FileEtlStateStore(options.StateDirectory, spec.MigrationId);

        HostApplicationBuilder builder = BuildStandardWorkerHostBuilder(rawArgs);
        builder.Services.AddMigrationToolkit(
            builder.Configuration,
            sourceReader,
            stateStore,
            useMockSalesforce: options.UseMock,
            confirmSandbox: options.ConfirmSandbox);

        using IHost host = builder.Build();
        ConfigDrivenSyncOrchestrator orchestrator = host.Services.GetRequiredService<ConfigDrivenSyncOrchestrator>();
        EtlRunSummary runSummary = await orchestrator.ExecuteAsync(spec, options.Limit, cancellationToken).ConfigureAwait(false);

        await stdout.WriteLineAsync(ReconciliationTableRenderer.FormatRunSummary(runSummary, options.UseMock))
            .ConfigureAwait(false);
        await stdout.WriteLineAsync($"Persisted local migration state & manifest -> {stateStore.MigrationDirectory}")
            .ConfigureAwait(false);

        return 0;
    }

    private static async Task<int> ExecuteReconcileAsync(
        ReconcileCliOptions options,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        FileEtlStateStore stateStore = FileEtlStateStore.OpenExistingRunDirectory(options.RunDirectory);
        StoredRunSummary? latest = stateStore.ReadLatestRunSummary();
        if (latest is null)
        {
            throw new InvalidOperationException(
                $"No completed run summary ('latest-run-summary.json') found in '{stateStore.MigrationDirectory}'.");
        }

        IReadOnlyList<DeadLetterRecord> deadLetters = stateStore.ReadDeadLetters(latest.Summary.JobRunId);
        IReadOnlyList<ManifestEntry> manifest = stateStore.ReadManifest(latest.Summary.JobRunId);

        string markdown = ReconciliationReportRenderer.RenderMarkdown(latest, deadLetters, manifest);
        if (StrictIdentifierValidator.ContainsSecretValuePattern(markdown))
        {
            throw new InvalidOperationException("Security guard blocked reconciliation report write: potential secret pattern detected.");
        }

        string fullOutPath = Path.GetFullPath(options.OutputPath);
        EnsureParentDirectory(fullOutPath);
        await File.WriteAllTextAsync(fullOutPath, markdown, Utf8NoBom, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(options.DlqCsvOutputPath))
        {
            string safeCsv = ReconciliationReportRenderer.RenderSafeDlqCsv(deadLetters);
            string fullCsvPath = Path.GetFullPath(options.DlqCsvOutputPath);
            EnsureParentDirectory(fullCsvPath);
            await File.WriteAllTextAsync(fullCsvPath, safeCsv, Utf8NoBom, cancellationToken).ConfigureAwait(false);
            await stdout.WriteLineAsync($"Exported formula-safe DLQ CSV ({deadLetters.Count} row(s)) -> {fullCsvPath}")
                .ConfigureAwait(false);
        }

        await stdout.WriteLineAsync(
            $"Rendered reconciliation report for JobRunId={latest.Summary.JobRunId} -> {fullOutPath}")
            .ConfigureAwait(false);
        return 0;
    }

    private static IGenericSourceReader? TryResolveSourceReaderForPlan(
        MigrationMappingSpec spec,
        string? seedJsonPath,
        bool useInMemoryGuidewire,
        string? connectionEnv)
    {
        TimeZoneInfo sourceTz = ConfigDrivenRecordMapper.ResolveTimeZone(spec.Source.Timezone);

        if (!string.IsNullOrWhiteSpace(seedJsonPath))
        {
            return InMemoryGenericSourceReader.LoadFromJsonFile(Path.GetFullPath(seedJsonPath), sourceTz);
        }

        if (useInMemoryGuidewire)
        {
            return InMemoryGenericSourceReader.FromGuidewireDataset(GuidewireSampleDataGenerator.Generate());
        }

        if (!string.IsNullOrWhiteSpace(connectionEnv))
        {
            return CreateDatabaseSourceReader(spec.Source.Provider, connectionEnv);
        }

        return null;
    }

    private static IGenericSourceReader ResolveRequiredSourceReaderForRun(
        MigrationMappingSpec spec,
        RunCliOptions options)
    {
        TimeZoneInfo sourceTz = ConfigDrivenRecordMapper.ResolveTimeZone(spec.Source.Timezone);

        if (!string.IsNullOrWhiteSpace(options.SeedJsonPath))
        {
            return InMemoryGenericSourceReader.LoadFromJsonFile(Path.GetFullPath(options.SeedJsonPath), sourceTz);
        }

        if (options.UseInMemoryGuidewire ||
            (options.UseMock &&
             string.IsNullOrWhiteSpace(options.ConnectionEnvironmentVariable) &&
             spec.MigrationId.Equals("guidewire-pc-ods", StringComparison.OrdinalIgnoreCase)))
        {
            return InMemoryGenericSourceReader.FromGuidewireDataset(GuidewireSampleDataGenerator.Generate());
        }

        if (!string.IsNullOrWhiteSpace(options.ConnectionEnvironmentVariable))
        {
            return CreateDatabaseSourceReader(spec.Source.Provider, options.ConnectionEnvironmentVariable);
        }

        throw new ArgumentException(
            $"Subcommand 'run' for migration '{spec.MigrationId}' requires '--seed-json <file>', '--in-memory-guidewire', or '--connection-env <ENV_VAR>'.");
    }

    private static IGenericSourceReader CreateDatabaseSourceReader(string provider, string envVarName)
    {
        if (!StrictIdentifierValidator.IsValid(envVarName))
        {
            throw new ArgumentException(
                "Invalid --connection-env variable name. Pass the environment variable identifier, never a raw connection string.");
        }

        string? connStr = Environment.GetEnvironmentVariable(envVarName);
        if (string.IsNullOrWhiteSpace(connStr))
        {
            throw new InvalidOperationException($"Environment variable '{envVarName}' is not set or empty.");
        }

        return provider.Trim().ToLowerInvariant() switch
        {
            "sqlserver" => new SqlServerGenericSourceReader(connStr),
            "postgres" => new PostgresGenericSourceReader(connStr),
            _ => throw new ArgumentException($"Live DB reader requires source.provider 'sqlserver' or 'postgres' (got '{provider}').")
        };
    }

    private static HostApplicationBuilder BuildStandardWorkerHostBuilder(string[] args)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

        string appSettingsDir = File.Exists(Path.Combine(AppContext.BaseDirectory, "appsettings.json"))
            ? AppContext.BaseDirectory
            : Directory.GetCurrentDirectory();

        builder.Configuration
            .SetBasePath(appSettingsDir)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddUserSecrets<Program>(optional: true)
            .AddEnvironmentVariables();

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "HH:mm:ss ";
        });

        return builder;
    }

    private static async Task<int> ExecuteLegacyGuidewireAsync(
        string[] args,
        CommandLineOptions cli,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        HostApplicationBuilder builder = BuildStandardWorkerHostBuilder(args);
        builder.Services.AddGuidewireSalesforceEtl(builder.Configuration, forceInMemoryOds: cli.UseInMemoryOds);

        using IHost host = builder.Build();

        EtlJobOptions jobOptions = host.Services.GetRequiredService<IOptions<EtlJobOptions>>().Value;
        SalesforceOptions sfOptions = host.Services.GetRequiredService<IOptions<SalesforceOptions>>().Value;
        bool effectiveInMemory = cli.UseInMemoryOds || jobOptions.UseInMemoryOds;

        if (cli.Seed)
        {
            IGuidewireOdsSeeder seeder = host.Services.GetRequiredService<IGuidewireOdsSeeder>();
            SeedSummary seedSummary = await seeder.SeedAsync(cancellationToken).ConfigureAwait(false);
            await stdout.WriteLineAsync(ReconciliationTableRenderer.FormatSeedSummary(seedSummary, effectiveInMemory))
                .ConfigureAwait(false);
        }

        if (cli.RunSync)
        {
            EtlSyncOrchestrator orchestrator = host.Services.GetRequiredService<EtlSyncOrchestrator>();
            EtlRunSummary runSummary = await orchestrator.ExecuteSyncAsync(cancellationToken).ConfigureAwait(false);
            await stdout.WriteLineAsync(ReconciliationTableRenderer.FormatRunSummary(runSummary, sfOptions.UseMock))
                .ConfigureAwait(false);
        }

        return 0;
    }

    private static void EnsureParentDirectory(string fullFilePath)
    {
        string? parent = Path.GetDirectoryName(fullFilePath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }
    }
}
