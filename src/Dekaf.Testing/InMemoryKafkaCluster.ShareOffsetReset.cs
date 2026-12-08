using Dekaf.Consumer;
using Dekaf.ShareConsumer;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    private readonly Dictionary<string, InMemoryShareConsumerOptions> _shareOffsetResetOptions = new(StringComparer.Ordinal);
    // Groups that polled a subscribed topic before it existed, by topic.
    private readonly Dictionary<string, HashSet<string>> _sharePollsOfMissingTopics = new(StringComparer.Ordinal);

    internal static void ValidateShareOffsetReset(InMemoryShareConsumerOptions options)
    {
        ShareAutoOffsetResetStrategy.GetConfigValue(new ShareConsumerOptions
        {
            BootstrapServers = [],
            GroupId = options.GroupId,
            AutoOffsetReset = options.AutoOffsetReset,
            AutoOffsetResetDuration = options.AutoOffsetResetDuration
        });
    }

    internal void ConfigureShareOffsetReset(InMemoryShareConsumerOptions options)
    {
        if (options.AutoOffsetReset is null)
        {
            return;
        }

        lock (_gate)
        {
            _shareOffsetResetOptions[options.GroupId] = options;
        }
    }

    // Called under _gate only after validating the member registration. Even an empty first fetch
    // establishes the delivery window, so subsequent polls and members must reuse this offset.
    private long GetOrInitializeShareOffsetUnderLock(string groupId, TopicPartition partition)
    {
        if (_shareGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? offsets) &&
            offsets.TryGetValue(partition, out TopicPartitionOffset existing))
        {
            return existing.Offset;
        }

        Protocol.Messages.IsolationLevel isolationLevel = GetShareIsolationUnderLock(groupId);
        WatermarkOffsets watermarks = GetWatermarks(partition, isolationLevel);
        _shareOffsetResetOptions.TryGetValue(groupId, out InMemoryShareConsumerOptions? options);
        long offset = watermarks.High;
        switch (options?.AutoOffsetReset)
        {
            case AutoOffsetReset.Earliest:
                offset = watermarks.Low;
                break;
            case AutoOffsetReset.ByDuration:
                long timestamp = AutoOffsetResetStrategy.GetByDurationTimestamp(
                    options.AutoOffsetResetDuration, DateTimeOffset.UtcNow);
                long timestampOffset = GetOffsetForTimestamp(partition, timestamp, isolationLevel);
                if (timestampOffset >= 0)
                {
                    offset = timestampOffset;
                }

                break;
        }

        if (offsets is null)
        {
            _shareGroupOffsets[groupId] = offsets = [];
        }

        offsets[partition] = new TopicPartitionOffset(partition.Topic, partition.Partition, offset);
        return offset;
    }

    /// <summary>
    /// Remembers that a group polled topics that do not exist yet. The first poll fixes the start offset
    /// of a partition, so these groups start at the first record when such a topic is created.
    /// </summary>
    internal void RecordSharePollOfMissingTopics(
        string groupId,
        ShareGroupMemberRegistration registration,
        List<string> topics)
    {
        lock (_gate)
        {
            if (!registration.IsActive)
            {
                return;
            }

            foreach (string topic in topics)
            {
                if (_topics.ContainsKey(topic))
                {
                    continue;
                }

                if (!_sharePollsOfMissingTopics.TryGetValue(topic, out HashSet<string>? groups))
                {
                    _sharePollsOfMissingTopics[topic] = groups = new HashSet<string>(StringComparer.Ordinal);
                }

                groups.Add(groupId);
            }
        }
    }

    private void InitializeShareOffsetsOfNewTopicUnderLock(TopicState topic)
    {
        if (!_sharePollsOfMissingTopics.Remove(topic.Name, out HashSet<string>? groups))
        {
            return;
        }

        foreach (string groupId in groups)
        {
            if (!_shareGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? offsets))
            {
                _shareGroupOffsets[groupId] = offsets = [];
            }

            for (int partition = 0; partition < topic.Partitions.Count; partition++)
            {
                offsets.TryAdd(
                    new TopicPartition(topic.Name, partition),
                    new TopicPartitionOffset(topic.Name, partition, 0));
            }
        }
    }

    private void ForgetSharePollsOfMissingTopicsUnderLock(string groupId)
    {
        foreach (string topic in _sharePollsOfMissingTopics.Keys)
        {
            ForgetSharePollOfMissingTopicUnderLock(groupId, topic);
        }
    }

    private void ForgetSharePollOfMissingTopicUnderLock(string groupId, string topic)
    {
        if (_sharePollsOfMissingTopics.TryGetValue(topic, out HashSet<string>? groups) &&
            groups.Remove(groupId) && groups.Count == 0)
        {
            _sharePollsOfMissingTopics.Remove(topic);
        }
    }
}
