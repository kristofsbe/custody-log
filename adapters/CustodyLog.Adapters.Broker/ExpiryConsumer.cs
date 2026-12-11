using Azure.Messaging.ServiceBus;

namespace CustodyLog.Adapters.Broker;

/// <summary>What the expiry handler did with one message.</summary>
public enum ExpiryOutcomeKind
{
    /// <summary>The handover was pending and due: <c>HandoverExpired</c> was appended.</summary>
    Expired,

    /// <summary>Nothing changed: already resolved (accepted, declined, expired), a duplicate or an unknown handover.</summary>
    NoOp,

    /// <summary>The message arrived before <c>expiresAt</c>: nothing changed and a new message was scheduled.</summary>
    Rescheduled,
}

/// <summary>What the expiry handler did with one message.</summary>
/// <param name="Kind">Expired, no-op or rescheduled.</param>
/// <param name="NotDueFor">
/// Set only for <see cref="ExpiryOutcomeKind.Rescheduled"/>: the message arrived before <c>expiresAt</c> by the
/// database clock, nothing was changed and the message is put back this much later. A handover is never
/// expired early.
/// </param>
public readonly record struct ExpiryOutcome(ExpiryOutcomeKind Kind, TimeSpan? NotDueFor)
{
    /// <summary><c>HandoverExpired</c> was appended.</summary>
    public static ExpiryOutcome Expired => new(ExpiryOutcomeKind.Expired, null);

    /// <summary>The message changed nothing and needs no further action.</summary>
    public static ExpiryOutcome NoOp => new(ExpiryOutcomeKind.NoOp, null);

    /// <summary>The handover is not due yet; try again after <paramref name="remaining"/>.</summary>
    public static ExpiryOutcome NotDue(TimeSpan remaining) =>
        new(ExpiryOutcomeKind.Rescheduled, remaining);
}

/// <summary>One completed expiry message: its message id, the handover and what the handler did.</summary>
public sealed record ExpiryMessageHandled(
    string MessageId,
    Guid HandoverId,
    ExpiryOutcomeKind Outcome
);

/// <summary>
/// Receives the outcome of every completed expiry message. The worker logs each one; tests and proof scenarios
/// register an observer to check the outcome of a specific message id.
/// </summary>
public interface IExpiryOutcomeObserver
{
    /// <summary>Called once per completed message; must not throw.</summary>
    void OnHandled(ExpiryMessageHandled handled);
}

/// <summary>
/// Receives expiry messages (peek-lock) and runs the handler for each. The message is completed only after
/// the handler returned, so a crash before that redelivers it and the idempotent handler absorbs the repeat.
/// An early message is rescheduled (under a new message id) before it is completed. A handler that throws
/// leaves the message unsettled; it is abandoned and redelivered, and dead-lettered after the queue's
/// maximum delivery count.
/// </summary>
public sealed class ExpiryConsumer : IAsyncDisposable
{
    /// <summary>Extra delay on a rescheduled early message, for clock differences between broker and database.</summary>
    public static readonly TimeSpan RescheduleMargin = TimeSpan.FromSeconds(1);

    private readonly ServiceBusProcessor _processor;
    private readonly ServiceBusSender _sender;
    private readonly Func<Guid, CancellationToken, Task<ExpiryOutcome>> _handle;
    private readonly TimeProvider _time;
    private readonly Func<Exception, Task> _onError;
    private readonly Action<ExpiryMessageHandled>? _onHandled;

    /// <param name="client">Client for the namespace.</param>
    /// <param name="queueName">The expiry queue.</param>
    /// <param name="handle">The idempotent expiry handler.</param>
    /// <param name="time">Clock for rescheduling early messages.</param>
    /// <param name="onError">Receives processing errors (logging); the broker redelivers the message.</param>
    /// <param name="maxConcurrentCalls">Parallel handlers.</param>
    /// <param name="onHandled">Receives the message id and outcome of each message after it was completed.</param>
    public ExpiryConsumer(
        ServiceBusClient client,
        string queueName,
        Func<Guid, CancellationToken, Task<ExpiryOutcome>> handle,
        TimeProvider time,
        Func<Exception, Task> onError,
        int maxConcurrentCalls = 4,
        Action<ExpiryMessageHandled>? onHandled = null
    )
    {
        _onHandled = onHandled;
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(queueName);
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(onError);
        _handle = handle;
        _time = time;
        _onError = onError;
        _sender = client.CreateSender(queueName);
        _processor = client.CreateProcessor(
            queueName,
            new ServiceBusProcessorOptions
            {
                AutoCompleteMessages = false,
                ReceiveMode = ServiceBusReceiveMode.PeekLock,
                MaxConcurrentCalls = maxConcurrentCalls,
            }
        );
        _processor.ProcessMessageAsync += OnMessageAsync;
        _processor.ProcessErrorAsync += OnErrorAsync;
    }

    /// <summary>Starts receiving.</summary>
    public Task StartAsync(CancellationToken cancellationToken) =>
        _processor.StartProcessingAsync(cancellationToken);

    /// <summary>Stops receiving; handlers in flight finish first.</summary>
    public Task StopAsync(CancellationToken cancellationToken) =>
        _processor.StopProcessingAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _processor.DisposeAsync();
        await _sender.DisposeAsync();
    }

    private async Task OnMessageAsync(ProcessMessageEventArgs args)
    {
        if (!ExpiryMessages.TryRead(args.Message, out var handoverId, out var reschedule))
        {
            await args.DeadLetterMessageAsync(
                args.Message,
                "not-an-expiry-message",
                "The body is not a handover id.",
                args.CancellationToken
            );
            return;
        }

        var outcome = await _handle(handoverId, args.CancellationToken);
        if (outcome.NotDueFor is { } notDueFor)
        {
            var remaining = notDueFor > TimeSpan.Zero ? notDueFor : TimeSpan.Zero;
            await _sender.ScheduleMessageAsync(
                ExpiryMessages.Create(handoverId, reschedule + 1),
                _time.GetUtcNow() + remaining + RescheduleMargin,
                args.CancellationToken
            );
        }

        await args.CompleteMessageAsync(args.Message, args.CancellationToken);
        _onHandled?.Invoke(
            new ExpiryMessageHandled(args.Message.MessageId, handoverId, outcome.Kind)
        );
    }

    private Task OnErrorAsync(ProcessErrorEventArgs args) => _onError(args.Exception);
}
