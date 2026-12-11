using CustodyLog.Adapters.Broker;
using CustodyLog.Adapters.Sql;
using CustodyLog.Adapters.Sql.Outbox;
using CustodyLog.ServiceDefaults;

namespace CustodyLog.Worker;

/// <summary>
/// Recovers lost expiries. When the database is down through every delivery of an expiry message, the message
/// is dead-lettered and the handover would stay pending for ever. One pass reads up to N handovers that are
/// still pending more than the grace period after <c>expiresAt</c> (database clock) although their message was
/// dispatched, sends each a recovery message with a fresh message id (<c>&lt;handoverId&gt;/recovery/&lt;n&gt;</c>)
/// and records the attempt with a backoff that doubles per attempt up to a maximum, so a handover that keeps
/// failing is retried less and less often and a pass never floods the queue. The expiry handler stays the only
/// writer and is idempotent: a recovery message for a handover resolved in the meantime is a no-op.
/// </summary>
internal sealed partial class ExpiryRecovery(
    Func<CustodyDbContext> createContext,
    IExpiryScheduler scheduler,
    TimeSpan grace,
    TimeSpan maxBackoff,
    ILogger<ExpiryRecovery> logger
)
{
    /// <summary>One pass over up to <paramref name="batchSize"/> handovers; returns how many recovery messages were sent.</summary>
    public async Task<int> RecoverOnceAsync(int batchSize, CancellationToken cancellationToken)
    {
        await using var db = createContext();
        var outbox = new ExpiryOutboxStore(db);
        var overdue = await outbox.ReadOverdueAsync(grace, batchSize, cancellationToken);
        var sent = 0;
        foreach (var row in overdue)
        {
            using var activity = CustodyTelemetry.Source.StartActivity("expiry.recover");
            activity?.SetTag("custody.handover_id", row.HandoverId);
            var attempt = row.RecoveryAttempts + 1;
            try
            {
                // Send, then record: a crash in between sends the same attempt (same message id) again.
                await scheduler.SendRecoveryAsync(row.HandoverId, attempt, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.GetType().Name);
                LogSendFailed(ex, row.HandoverId, attempt);
                continue;
            }

            if (
                await outbox.RecordRecoveryAsync(
                    row.HandoverId,
                    attempt,
                    Backoff(attempt),
                    cancellationToken
                )
            )
            {
                sent++;
                LogRecovered(row.HandoverId, row.ExpiresAt, attempt);
            }
        }

        return sent;
    }

    /// <summary>The grace period doubled per attempt (attempt 1: one grace period), at most the maximum.</summary>
    public TimeSpan Backoff(int attempt) =>
        TimeSpan.FromSeconds(
            Math.Min(
                grace.TotalSeconds * Math.Pow(2, Math.Max(0, attempt - 1)),
                maxBackoff.TotalSeconds
            )
        );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Handover {HandoverId} still pending after expiresAt {ExpiresAt:O}; sent recovery attempt {Attempt}"
    )]
    private partial void LogRecovered(Guid handoverId, DateTimeOffset expiresAt, int attempt);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Sending recovery attempt {Attempt} for handover {HandoverId} failed; retrying on the next pass"
    )]
    private partial void LogSendFailed(Exception exception, Guid handoverId, int attempt);
}
