using Azure.Messaging.ServiceBus;

namespace CustodyLog.Adapters.Broker;

/// <summary>Schedules handover expiry messages.</summary>
public interface IExpiryScheduler
{
    /// <summary>
    /// Schedules the expiry message for <paramref name="handoverId"/> at <paramref name="dueAt"/>. Scheduling
    /// the same handover again within the queue's duplicate-detection window delivers one message.
    /// </summary>
    Task ScheduleAsync(Guid handoverId, DateTimeOffset dueAt, CancellationToken cancellationToken);

    /// <summary>
    /// Sends recovery attempt <paramref name="attempt"/> for <paramref name="handoverId"/> for delivery now
    /// (message id <c>&lt;handoverId&gt;/recovery/&lt;attempt&gt;</c>, see <see cref="ExpiryMessages.CreateRecovery"/>).
    /// </summary>
    Task SendRecoveryAsync(Guid handoverId, int attempt, CancellationToken cancellationToken);
}

/// <summary>
/// Scheduled messages on a queue with duplicate detection. Messages are never cancelled: the Service Bus
/// emulator does not cancel reliably, and the handler is idempotent, so a message for a resolved handover is
/// a no-op (docs/decisions.md).
/// </summary>
public sealed class ExpiryScheduler(ServiceBusSender sender) : IExpiryScheduler
{
    /// <inheritdoc />
    public async Task ScheduleAsync(
        Guid handoverId,
        DateTimeOffset dueAt,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(sender);
        // The returned sequence number is not kept: the emulator gives the activated message a new one.
        await sender.ScheduleMessageAsync(
            ExpiryMessages.Create(handoverId),
            dueAt,
            cancellationToken
        );
    }

    /// <inheritdoc />
    public async Task SendRecoveryAsync(
        Guid handoverId,
        int attempt,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(sender);
        await sender.SendMessageAsync(
            ExpiryMessages.CreateRecovery(handoverId, attempt),
            cancellationToken
        );
    }
}
