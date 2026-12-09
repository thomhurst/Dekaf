using System.Globalization;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Protocol;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    private const string RejectedReason = "Offset rejected by client.";
    private const string DeliveryLimitReason = "Offset delivery count exceeded the threshold.";

    private readonly Dictionary<string, InMemoryShareConsumerOptions> _shareDeadLetterQueueOptions = new(StringComparer.Ordinal);

    /// <summary>
    /// Sets the group's dead-letter queue, which applies to every member. As on the broker, a member
    /// without a dead-letter topic leaves the group's setting unchanged.
    /// </summary>
    internal void ConfigureShareDeadLetterQueue(InMemoryShareConsumerOptions options)
    {
        if (options.DeadLetterQueueTopic is null)
        {
            return;
        }

        lock (_gate)
        {
            _shareDeadLetterQueueOptions[options.GroupId] = options;
        }
    }

    /// <summary>
    /// Writes the dead-letter record that a KIP-1191 broker writes for a share record that was rejected
    /// or reached the delivery limit. Writes nothing when the group has no dead-letter topic. Like the
    /// broker, a topic that is missing or lacks <c>errors.deadletterqueue.group.enable=true</c>, or that
    /// rejects the dead-letter record, does not fail the acknowledgement; the record is archived without one.
    /// </summary>
    private void AppendShareDeadLetterRecordUnderLock(
        string groupId,
        InMemoryRecord source,
        int deliveryCount,
        string reason)
    {
        if (!_shareDeadLetterQueueOptions.TryGetValue(groupId, out InMemoryShareConsumerOptions? options)
            || options.DeadLetterQueueTopic is not { } deadLetterTopic
            || !_topics.TryGetValue(deadLetterTopic, out TopicState? state)
            || !state.Configs.TryGetValue(ShareDeadLetterQueueConfiguration.TopicEnableConfig, out string? enabled)
            || !string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Kafka 4.4.0 copies the key and value when asked, but never the original headers.
        Header[] headers =
        [
            new Header(ShareGroupDeadLetterHeaders.TopicKey, Utf8(source.Topic)),
            new Header(ShareGroupDeadLetterHeaders.PartitionKey, Utf8(source.Partition.ToString(CultureInfo.InvariantCulture))),
            new Header(ShareGroupDeadLetterHeaders.OffsetKey, Utf8(source.Offset.ToString(CultureInfo.InvariantCulture))),
            new Header(ShareGroupDeadLetterHeaders.GroupKey, Utf8(groupId)),
            new Header(ShareGroupDeadLetterHeaders.DeliveryCountKey, Utf8(deliveryCount.ToString(CultureInfo.InvariantCulture))),
            new Header(ShareGroupDeadLetterHeaders.MessageKey, Utf8(reason))
        ];

        bool copyRecord = options.DeadLetterQueueCopyRecord;
        bool isKeyNull = !copyRecord || source.IsKeyNull;
        byte[] key = copyRecord ? source.Key : [];
        byte[] value = copyRecord ? source.Value : [];
        bool isValueNull = !copyRecord || source.IsValueNull;
        if (ValidateRecord(state, key, isKeyNull, value, isValueNull, headers) != ErrorCode.None)
        {
            return;
        }

        AppendRecordUnderLock(
            deadLetterTopic,
            state,
            SelectPartition(state, requestedPartition: null, key, isKeyNull, partitioner: null),
            key,
            isKeyNull,
            value,
            isValueNull,
            headers,
            DateTimeOffset.UtcNow,
            transactionMarker: null,
            out TaskCompletionSource signal);

        // Waiters resume asynchronously, so this does not run them under the lock.
        signal.TrySetResult();

        static byte[] Utf8(string value)
        {
            return System.Text.Encoding.UTF8.GetBytes(value);
        }
    }
}
