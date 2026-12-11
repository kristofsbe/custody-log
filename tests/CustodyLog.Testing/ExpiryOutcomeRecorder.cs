using System.Collections.Concurrent;
using System.Globalization;
using Azure.Messaging.ServiceBus;
using CustodyLog.Adapters.Broker;

namespace CustodyLog.Testing;

/// <summary>
/// Records the outcome of every expiry message the worker completed (register it as an
/// <see cref="IExpiryOutcomeObserver"/> in the worker host), so a test can check what happened to one
/// specific message id instead of inferring it from an empty queue.
/// </summary>
public sealed class ExpiryOutcomeRecorder : IExpiryOutcomeObserver
{
    private readonly ConcurrentQueue<ExpiryMessageHandled> _handled = new();

    /// <summary>Every completed message so far, in completion order.</summary>
    public IReadOnlyList<ExpiryMessageHandled> Handled => [.. _handled];

    public void OnHandled(ExpiryMessageHandled handled) => _handled.Enqueue(handled);

    /// <summary>The completed messages for <paramref name="handoverId"/>.</summary>
    public IReadOnlyList<ExpiryMessageHandled> For(Guid handoverId) =>
        [.. _handled.Where(h => h.HandoverId == handoverId)];

    /// <summary>The outcome reported for message id <paramref name="messageId"/>, or null if not completed yet.</summary>
    public ExpiryOutcomeKind? OutcomeOf(string messageId) =>
        _handled.LastOrDefault(h => h.MessageId == messageId)?.Outcome;

    /// <summary>The message id of the first expiry message for a handover (the handover id).</summary>
    public static string FirstMessageId(Guid handoverId) =>
        handoverId.ToString("D", CultureInfo.InvariantCulture);

    /// <summary>The message id of recovery attempt <paramref name="attempt"/> for a handover.</summary>
    public static string RecoveryMessageId(Guid handoverId, int attempt) =>
        ExpiryMessages.CreateRecovery(handoverId, attempt).MessageId;

    /// <summary>One line per completed message, for failure messages and proof details.</summary>
    public string Describe(Guid handoverId) =>
        string.Join(", ", For(handoverId).Select(h => $"{h.MessageId}: {h.Outcome}"));

    /// <summary>Peeks the dead-letter subqueue of <paramref name="queue"/> (up to 10 messages, none removed).</summary>
    public static async Task<IReadOnlyList<ServiceBusReceivedMessage>> PeekDeadLettersAsync(
        string connectionString,
        string queue,
        CancellationToken cancellationToken
    )
    {
        await using var client = new ServiceBusClient(connectionString);
        await using var receiver = client.CreateReceiver(
            queue,
            new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter }
        );
        return await receiver.PeekMessagesAsync(10, 0, cancellationToken);
    }
}
