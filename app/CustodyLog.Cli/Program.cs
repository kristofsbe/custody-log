using CustodyLog.Cli;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

return await CustodyCli.RunAsync(args, CliEnvironment.FromConsole(), cancellation.Token);
