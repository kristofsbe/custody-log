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
