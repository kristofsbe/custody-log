using CustodyLog.Worker;

var builder = Host.CreateApplicationBuilder(args);
await WorkerHost.ConfigureAsync(builder, CancellationToken.None);
using var host = builder.Build();
await host.RunAsync();
