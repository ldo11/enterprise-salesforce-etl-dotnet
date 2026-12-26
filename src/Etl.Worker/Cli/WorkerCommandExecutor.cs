using System.Text;
using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Migration.Inventory;
using GuidewireSalesforceEtl.Core.Migration.Security;
using GuidewireSalesforceEtl.Core.Models;
using GuidewireSalesforceEtl.Core.Orchestration;
using GuidewireSalesforceEtl.Infrastructure;
using GuidewireSalesforceEtl.Infrastructure.Scanning;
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
            string safeMessage = StrictIdentifierValidator.SanitizeSingleLine(ex.Message, 240);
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

    private static async Task<int> ExecuteLegacyGuidewireAsync(
        string[] args,
        CommandLineOptions cli,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

        builder.Configuration
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .AddUserSecrets<Program>(optional: true)
            .AddEnvironmentVariables();

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "HH:mm:ss ";
        });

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
