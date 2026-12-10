using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Mirroring;

/// <summary>
/// Reads MirrorMaker 2's topics through a root <see cref="KafkaClient"/>.
/// </summary>
internal sealed class KafkaMirrorTopicSource : IMirrorTopicSource
{
    private static readonly TimeSpan s_pollTimeout = TimeSpan.FromMilliseconds(500);

    private readonly KafkaClient _client;

    public KafkaMirrorTopicSource(KafkaClient client)
    {
        _client = client;
    }

    public async ValueTask<IReadOnlyList<string>> ListTopicsAsync(CancellationToken cancellationToken)
    {
        await using IAdminClient admin = _client.CreateAdminClient().Build();
        IReadOnlyList<TopicListing> listings = await admin.ListTopicsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return [.. listings.Select(static listing => listing.Name)];
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, long>> ListConsumerGroupOffsetsAsync(
        string consumerGroupId,
        CancellationToken cancellationToken)
    {
        await using IAdminClient admin = _client.CreateAdminClient().Build();
        return await admin.ListConsumerGroupOffsetsAsync(consumerGroupId, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<MirrorTopicRecord>> ReadTopicAsync(string topic, CancellationToken cancellationToken)
    {
        Dictionary<int, (long Start, long End)> ranges;
        await using (IAdminClient admin = _client.CreateAdminClient().Build())
        {
            ranges = await GetOffsetRangesAsync(admin, topic, cancellationToken).ConfigureAwait(false);
        }

        var records = new List<MirrorTopicRecord>();
        var pending = new Dictionary<TopicPartition, long>();
        var assignment = new List<TopicPartitionOffset>();
        foreach (KeyValuePair<int, (long Start, long End)> range in ranges)
        {
            if (range.Value.Start < range.Value.End)
            {
                pending.Add(new TopicPartition(topic, range.Key), range.Value.End);
                assignment.Add(new TopicPartitionOffset(topic, range.Key, range.Value.Start));
            }
        }

        if (pending.Count == 0)
        {
            return records;
        }

        await using IKafkaConsumer<byte[]?, byte[]?> consumer = await _client.CreateConsumer<byte[]?, byte[]?>()
            .WithIsolationLevel(IsolationLevel.ReadCommitted)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .BuildAsync(cancellationToken)
            .ConfigureAwait(false);
        consumer.IncrementalAssign(assignment);
        await ReadUntilEndsAsync(consumer, topic, pending, records, cancellationToken).ConfigureAwait(false);
        return records;
    }

    /// <summary>
    /// Consumes until every partition in <paramref name="pending"/> reaches its captured end offset,
    /// adding the records before that end to <paramref name="records"/>.
    /// </summary>
    /// <remarks>
    /// A partition can end in a transaction marker or a compaction gap, so no record has offset
    /// <c>end - 1</c>. Completion therefore also uses the consumer's position, checked after every
    /// poll: while MirrorMaker 2 keeps writing, polls may never come back empty. Completed partitions
    /// are paused so that later writes to them stop arriving.
    /// </remarks>
    internal static async ValueTask ReadUntilEndsAsync(
        IKafkaConsumer<byte[]?, byte[]?> consumer,
        string topic,
        Dictionary<TopicPartition, long> pending,
        List<MirrorTopicRecord> records,
        CancellationToken cancellationToken)
    {
        List<TopicPartition>? completed = null;
        while (pending.Count > 0)
        {
            ConsumeResult<byte[]?, byte[]?>? result = await consumer
                .ConsumeOneAsync(s_pollTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (result is { } record)
            {
                var partition = new TopicPartition(topic, record.Partition);
                if (pending.TryGetValue(partition, out long end))
                {
                    if (record.Offset < end)
                    {
                        records.Add(new MirrorTopicRecord(record.Partition, record.Offset, record.Key, record.Value));
                    }

                    if (record.Offset + 1 >= end)
                    {
                        pending.Remove(partition);
                        (completed ??= []).Add(partition);
                    }
                }
            }

            foreach (KeyValuePair<TopicPartition, long> partition in pending)
            {
                if (consumer.GetPosition(partition.Key) is { } position && position >= partition.Value)
                {
                    (completed ??= []).Add(partition.Key);
                }
            }

            if (completed is { Count: > 0 })
            {
                foreach (TopicPartition partition in completed)
                {
                    pending.Remove(partition);
                }

                consumer.Pause([.. completed]);
                completed.Clear();
            }
        }
    }

    private static async ValueTask<Dictionary<int, (long Start, long End)>> GetOffsetRangesAsync(
        IAdminClient admin,
        string topic,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, TopicDescription> descriptions = await admin
            .DescribeTopicsAsync([topic], cancellationToken)
            .ConfigureAwait(false);
        if (!descriptions.TryGetValue(topic, out TopicDescription? description)
            || description.ErrorCode == ErrorCode.UnknownTopicOrPartition)
        {
            throw new KafkaException(
                ErrorCode.UnknownTopicOrPartition,
                $"The MirrorMaker 2 topic '{topic}' does not exist on this cluster. Check the cluster alias, the replication policy, and which cluster holds the topic.");
        }

        if (description.ErrorCode != ErrorCode.None)
        {
            throw KafkaException.FromErrorCode(
                description.ErrorCode,
                $"The MirrorMaker 2 topic '{topic}' cannot be described: {description.ErrorCode}.");
        }

        var specs = new List<TopicPartitionOffsetSpec>(description.Partitions.Count);
        foreach (Metadata.PartitionInfo partition in description.Partitions)
        {
            var topicPartition = new TopicPartition(topic, partition.PartitionIndex);
            specs.Add(new TopicPartitionOffsetSpec { TopicPartition = topicPartition, Spec = OffsetSpec.Earliest });
        }

        var options = new ListOffsetsOptions { IsolationLevel = IsolationLevel.ReadCommitted };
        List<TopicPartitionOffsetSpec> latestSpecs = specs.ConvertAll(
            static spec => new TopicPartitionOffsetSpec { TopicPartition = spec.TopicPartition, Spec = OffsetSpec.Latest });
        Task<IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo>> startsTask =
            admin.ListOffsetsAsync(specs, options, cancellationToken).AsTask();
        Task<IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo>> endsTask =
            admin.ListOffsetsAsync(latestSpecs, options, cancellationToken).AsTask();
        await Task.WhenAll(startsTask, endsTask).ConfigureAwait(false);
        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> starts = await startsTask.ConfigureAwait(false);
        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> ends = await endsTask.ConfigureAwait(false);

        var ranges = new Dictionary<int, (long Start, long End)>(description.Partitions.Count);
        foreach (TopicPartitionOffsetSpec spec in specs)
        {
            ranges.Add(spec.TopicPartition.Partition, (starts[spec.TopicPartition].Offset, ends[spec.TopicPartition].Offset));
        }

        return ranges;
    }
}
