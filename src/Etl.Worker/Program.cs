using GuidewireSalesforceEtl.Core.Abstractions;
using GuidewireSalesforceEtl.Core.Configuration;
using GuidewireSalesforceEtl.Core.Models;
using GuidewireSalesforceEtl.Core.Orchestration;
using GuidewireSalesforceEtl.Infrastructure;
using GuidewireSalesforceEtl.Worker.Cli;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

CommandLineOptions cli;
try
{
    cli = CommandLineOptions.Parse(args);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    Console.Error.WriteLine();
    Console.Error.WriteLine(CommandLineOptions.GetUsageText());
    return 1;
}

if (cli.ShowHelp)
{
    Console.WriteLine(CommandLineOptions.GetUsageText());
    return 0;
}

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
using var cts = new CancellationTokenSource();

Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cts.Cancel();
};

try
{
    EtlJobOptions jobOptions = host.Services.GetRequiredService<IOptions<EtlJobOptions>>().Value;
    SalesforceOptions sfOptions = host.Services.GetRequiredService<IOptions<SalesforceOptions>>().Value;
    bool effectiveInMemory = cli.UseInMemoryOds || jobOptions.UseInMemoryOds;

    if (cli.Seed)
    {
        IGuidewireOdsSeeder seeder = host.Services.GetRequiredService<IGuidewireOdsSeeder>();
        SeedSummary seedSummary = await seeder.SeedAsync(cts.Token);
        Console.WriteLine(ReconciliationTableRenderer.FormatSeedSummary(seedSummary, effectiveInMemory));
    }

    if (cli.RunSync)
    {
        EtlSyncOrchestrator orchestrator = host.Services.GetRequiredService<EtlSyncOrchestrator>();
        EtlRunSummary runSummary = await orchestrator.ExecuteSyncAsync(cts.Token);
        Console.WriteLine(ReconciliationTableRenderer.FormatRunSummary(runSummary, sfOptions.UseMock));
    }

    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("ETL execution canceled by user.");
    return 130;
}
catch (Exception ex)
{
    ILogger<Program> logger = host.Services.GetRequiredService<ILogger<Program>>();
    logger.LogCritical(ex, "Unhandled ETL failure.");
    return 1;
}

public partial class Program;
