using CustodyLog.Adapters.Broker;
using CustodyLog.Adapters.Sql;
using CustodyLog.Adapters.Sql.Outbox;
using CustodyLog.ServiceDefaults;

namespace CustodyLog.Worker;

/// <summary>
/// Moves expiry outbox rows to the broker. Reads undispatched rows (committed by the request transaction),
/// schedules each message, then marks the row dispatched. At least once: a crash between schedule and mark
/// schedules the same handover again on the next pass; the queue's duplicate detection (message id =
/// handover id) and the idempotent expiry handler absorb the repeat.
/// </summary>
internal sealed partial class ExpiryDispatcher(
    Func<CustodyDbContext> createContext,
    IExpiryScheduler scheduler,
    ILogger<ExpiryDispatcher> logger
)
{
    /// <summary>One pass over up to <paramref name="batchSize"/> rows; returns how many were marked dispatched.</summary>
    public async Task<int> DispatchOnceAsync(int batchSize, CancellationToken cancellationToken)
    {
        await using var db = createContext();
        var outbox = new ExpiryOutboxStore(db);
        var pending = await outbox.ReadUndispatchedAsync(batchSize, cancellationToken);
        var dispatched = 0;
        foreach (var row in pending)
        {
            using var activity = CustodyTelemetry.Source.StartActivity("expiry.dispatch");
            activity?.SetTag("custody.handover_id", row.HandoverId);
            try
            {
                await scheduler.ScheduleAsync(row.HandoverId, row.DueAt, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.GetType().Name);
                LogScheduleFailed(ex, row.HandoverId, row.Attempts + 1);
                await outbox.RecordFailedAttemptAsync(row.HandoverId, cancellationToken);
                continue;
            }

            if (await outbox.MarkDispatchedAsync(row.HandoverId, cancellationToken))
            {
                dispatched++;
                LogDispatched(row.HandoverId, row.DueAt);
            }
        }

        return dispatched;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Scheduled expiry of handover {HandoverId} at {DueAt:O}"
    )]
    private partial void LogDispatched(Guid handoverId, DateTimeOffset dueAt);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Scheduling expiry of handover {HandoverId} failed (attempt {Attempt}); retrying on the next pass"
    )]
    private partial void LogScheduleFailed(Exception exception, Guid handoverId, int attempt);
}
