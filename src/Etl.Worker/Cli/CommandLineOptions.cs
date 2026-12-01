namespace GuidewireSalesforceEtl.Worker.Cli;

public sealed record CommandLineOptions(
    bool Seed,
    bool RunSync,
    bool UseInMemoryOds,
    bool ShowHelp)
{
    public static CommandLineOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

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
                        $"Unknown command-line option '{raw}'. Run with --help to inspect supported flags.");
            }
        }

        if (!seed && !runSync)
        {
            showHelp = true;
        }

        return new CommandLineOptions(seed, runSync, inMemoryOds, showHelp);
    }

    public static string GetUsageText() =>
        """
        GuidewireSalesforceEtl (.NET 8) - Commercial P&C ODS -> Salesforce Bulk API 2.0 Worker
        ======================================================================================
        Usage:
          dotnet run --project src/Etl.Worker -- [options]

        Options:
          --seed            Generate simulated Guidewire PolicyCenter ODS data in SQL Server
                            (300 Broker Agencies, 1,200 Producers, 2,500 Submissions + 12 DLQ test rows).
          --run-sync        Execute ordered parent-to-child Bulk API 2.0 Upsert (Account -> Contact -> Opportunity),
                            print reconciliation metrics, persist DLQ/audit rows, and advance watermarks.
          --in-memory-ods   Use the in-memory ODS store instead of SQL Server (for Docker-free local preview).
          --help, -h        Show this usage message.

        Live Salesforce Credentials (do NOT commit to appsettings.json):
          dotnet user-secrets --project src/Etl.Worker set "Salesforce:ClientId" "<CONNECTED_APP_CONSUMER_KEY>"
          dotnet user-secrets --project src/Etl.Worker set "Salesforce:ClientSecret" "<CONNECTED_APP_CONSUMER_SECRET>"
          dotnet user-secrets --project src/Etl.Worker set "Salesforce:UseMock" "false"
        """;
}
