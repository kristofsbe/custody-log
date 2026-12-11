using CustodyLog.Adapters.Blob;
using CustodyLog.Adapters.Broker;
using CustodyLog.ServiceDefaults;

namespace CustodyLog.Worker;

/// <summary>Runs <see cref="ExpiryDispatcher"/> every <c>DispatchIntervalSeconds</c>.</summary>
internal sealed partial class DispatcherService(
    ExpiryDispatcher dispatcher,
    TimeSpan interval,
    int batchSize,
    TimeProvider time,
    ILogger<DispatcherService> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var dispatched = 0;
            try
            {
                dispatched = await dispatcher.DispatchOnceAsync(batchSize, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogPassFailed(ex);
            }

            // A full batch means more rows are waiting: go again at once.
            if (dispatched < batchSize)
            {
                await Task.Delay(interval, time, stoppingToken);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Expiry outbox pass failed")]
    private partial void LogPassFailed(Exception exception);
}

/// <summary>Hosts the <see cref="ExpiryConsumer"/> for the lifetime of the worker.</summary>
internal sealed class ExpiryConsumerService(ExpiryConsumer consumer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        consumer.StartAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) =>
        consumer.StopAsync(cancellationToken);
}

/// <summary>
/// Runs the checkpoint job at start and then every <c>CheckpointIntervalSeconds</c>. The job signs only a
/// committed head and refuses to sign over a ledger that conflicts with the latest checkpoint.
/// </summary>
internal sealed partial class CheckpointScheduler(
    CheckpointJob job,
    TimeSpan interval,
    TimeProvider time,
    ILogger<CheckpointScheduler> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval, time);
        do
        {
            await RunOnceAsync(stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One checkpoint run with its span and log line; errors are logged, never thrown.</summary>
    public async Task<CheckpointRun?> RunOnceAsync(CancellationToken cancellationToken)
    {
        using var activity = CustodyTelemetry.Source.StartActivity("checkpoint.run");
        try
        {
            var run = await job.RunOnceAsync(cancellationToken);
            activity?.SetTag("custody.outcome", run.Outcome.ToString());
            activity?.SetTag("custody.head_seq", run.Head.Seq);
            if (run.Outcome == CheckpointOutcome.Conflict)
            {
                activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, "conflict");
                LogConflict(run.Head.Seq, run.LatestCheckpointSeq);
            }
            else if (run.Outcome == CheckpointOutcome.Written)
            {
                LogWritten(run.Head.Seq);
            }

            return run;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.GetType().Name);
            LogFailed(ex);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Checkpoint written for seq {Seq}")]
    private partial void LogWritten(ulong seq);

    [LoggerMessage(
        Level = LogLevel.Critical,
        Message = "Ledger conflicts with the latest checkpoint (head seq {HeadSeq}, checkpoint seq {CheckpointSeq}); nothing signed, run custody verify"
    )]
    private partial void LogConflict(ulong headSeq, ulong checkpointSeq);

    [LoggerMessage(Level = LogLevel.Error, Message = "Checkpoint run failed")]
    private partial void LogFailed(Exception exception);
}
