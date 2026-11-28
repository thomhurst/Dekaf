using Dekaf.Consumer;
using Dekaf.ShareConsumer;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    private readonly Dictionary<string, InMemoryShareConsumerOptions> _shareOffsetResetOptions = new(StringComparer.Ordinal);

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
}
