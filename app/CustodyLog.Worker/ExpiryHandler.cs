using CustodyLog.Adapters.Broker;
using CustodyLog.Adapters.Sql;
using CustodyLog.Adapters.Sql.Commands;
using CustodyLog.Core.Handovers;
using CustodyLog.ServiceDefaults;

namespace CustodyLog.Worker;

/// <summary>
/// Runs the expiry transaction for one message. Idempotent: a resolved or unknown handover and a duplicate
/// message change nothing. A message delivered before <c>expiresAt</c> by the database clock changes nothing
/// and is put back for the remaining time.
/// </summary>
internal sealed partial class ExpiryHandler(
    Func<CustodyDbContext> createContext,
    ILogger<ExpiryHandler> logger
)
{
    public async Task<ExpiryOutcome> HandleAsync(
        Guid handoverId,
        CancellationToken cancellationToken
    )
    {
        using var activity = CustodyTelemetry.Source.StartActivity("handover.expire");
        activity?.SetTag("custody.handover_id", handoverId);
        await using var db = createContext();
        var result = await new CustodyCommands(db).ExpireHandoverAsync(
            handoverId,
            cancellationToken
        );
        activity?.SetTag("custody.outcome", Describe(result.Decision));
        switch (result.Decision)
        {
            case ExpireGranted:
                LogExpired(handoverId);
                return ExpiryOutcome.Expired;
            case ExpireNotDue notDue:
                var now = await DbClock.NowAsync(db, cancellationToken);
                var remaining = TimeSpan.FromMicroseconds(notDue.ExpiresAt.Micros - now.Micros);
                LogEarly(handoverId, remaining);
                return ExpiryOutcome.NotDue(remaining);
            case null:
                LogUnknown(handoverId);
                return ExpiryOutcome.NoOp;
            default:
                return ExpiryOutcome.NoOp;
        }
    }

    private static string Describe(ExpireDecision? decision) =>
        decision switch
        {
            ExpireGranted => "expired",
            ExpireNotDue => "not-due",
            ExpireAlreadyResolved => "already-resolved",
            null => "not-found",
            _ => "other",
        };

    [LoggerMessage(Level = LogLevel.Information, Message = "Handover {HandoverId} expired")]
    private partial void LogExpired(Guid handoverId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Expiry message for handover {HandoverId} arrived {Remaining} early; rescheduled"
    )]
    private partial void LogEarly(Guid handoverId, TimeSpan remaining);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Expiry message for unknown handover {HandoverId}; completed"
    )]
    private partial void LogUnknown(Guid handoverId);
}
