using Dekaf.Errors;

namespace Dekaf.ShareConsumer;

/// <summary>Acknowledges records that a share consumer could not deserialize.</summary>
public static class ShareConsumerDeserializationExtensions
{
    /// <summary>
    /// Sets the acknowledgement type for the record that <paramref name="exception"/> describes. Call it before
    /// the next poll or commit, which otherwise releases the record for redelivery.
    /// </summary>
    /// <param name="consumer">The consumer whose <c>PollAsync</c> threw <paramref name="exception"/>.</param>
    /// <param name="exception">The failure thrown by <c>PollAsync</c>.</param>
    /// <param name="type">
    /// Reject to discard the record, Accept after storing it elsewhere, or Release to have it delivered again.
    /// </param>
    /// <exception cref="ArgumentException">A share consumer of these types did not throw the exception.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="type"/> is not Accept, Release or Reject. Renewal would deliver the record again without a value.
    /// </exception>
    public static void Acknowledge<TKey, TValue>(
        this IKafkaShareConsumer<TKey, TValue> consumer,
        RecordDeserializationException exception,
        AcknowledgeType type)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        ArgumentNullException.ThrowIfNull(exception);
        if (type is not (AcknowledgeType.Accept or AcknowledgeType.Release or AcknowledgeType.Reject))
        {
            throw new ArgumentOutOfRangeException(nameof(type), type, "A record that cannot be deserialized can be accepted, released or rejected.");
        }

        if (exception.ShareRecord is not ShareConsumeResult<TKey, TValue> record)
        {
            throw new ArgumentException("The exception was not thrown by PollAsync of this share consumer.", nameof(exception));
        }

        consumer.Acknowledge(record, type);
    }
}
