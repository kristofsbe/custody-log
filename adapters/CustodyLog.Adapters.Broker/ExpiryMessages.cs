using System.Globalization;
using Azure.Messaging.ServiceBus;

namespace CustodyLog.Adapters.Broker;

/// <summary>
/// The expiry message format. The body is the handover id; the first message for a handover has
/// <c>MessageId</c> = the handover id, so a second schedule of the same handover (a dispatcher that crashed
/// before marking its outbox row, or two dispatchers) is dropped by the queue's duplicate detection.
/// </summary>
public static class ExpiryMessages
{
    /// <summary>Application property: how many times an early message was put back (0 for the first one).</summary>
    public const string RescheduleProperty = "reschedule";

    /// <summary>The message for <paramref name="handoverId"/>; <paramref name="reschedule"/> &gt; 0 gives a new message id.</summary>
    public static ServiceBusMessage Create(Guid handoverId, int reschedule = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(reschedule);
        var id = handoverId.ToString("D", CultureInfo.InvariantCulture);
        var message = new ServiceBusMessage(BinaryData.FromString(id))
        {
            // Duplicate early deliveries of one message produce the same reschedule id, so they collapse too.
            MessageId =
                reschedule == 0 ? id : $"{id}/{reschedule.ToString(CultureInfo.InvariantCulture)}",
            ContentType = "text/plain",
            Subject = "handover-expiry",
        };
        message.ApplicationProperties[RescheduleProperty] = reschedule;
        return message;
    }

    /// <summary>
    /// Recovery attempt <paramref name="attempt"/> for <paramref name="handoverId"/>, sent by the worker's recovery
    /// pass when the handover is still pending well after <c>expiresAt</c> (its scheduled message was lost or
    /// dead-lettered). The message id <c>&lt;handoverId&gt;/recovery/&lt;attempt&gt;</c> is new for every attempt, so
    /// duplicate detection never drops it as a repeat of the lost message, while two workers sending the same
    /// attempt collapse into one message.
    /// </summary>
    public static ServiceBusMessage CreateRecovery(Guid handoverId, int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attempt);
        var message = Create(handoverId);
        message.MessageId =
            $"{message.MessageId}/recovery/{attempt.ToString(CultureInfo.InvariantCulture)}";
        return message;
    }

    /// <summary>Reads the handover id and reschedule count; false for a message that is not an expiry message.</summary>
    public static bool TryRead(
        ServiceBusReceivedMessage message,
        out Guid handoverId,
        out int reschedule
    )
    {
        ArgumentNullException.ThrowIfNull(message);
        reschedule =
            message.ApplicationProperties.TryGetValue(RescheduleProperty, out var value)
            && value is int count
            && count >= 0
                ? count
                : 0;
        return Guid.TryParseExact(message.Body.ToString(), "D", out handoverId);
    }
}
