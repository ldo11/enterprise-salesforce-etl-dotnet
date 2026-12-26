using GuidewireSalesforceEtl.Worker.Cli;

using var cts = new CancellationTokenSource();

Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cts.Cancel();
};

return await WorkerCommandExecutor.ExecuteAsync(args, Console.Out, Console.Error, cts.Token);

public partial class Program;
