using System.Diagnostics.CodeAnalysis;
using Dekaf.Consumer;
using Dekaf.Protocol;

namespace Dekaf.Testing;

internal sealed class InMemoryPendingGroupOffsets
{
    public List<TopicPartitionOffset> Offsets
    {
        get;
    } = [];
    public List<ConsumerGroupMetadata> MetadataSnapshots
    {
        get;
    } = [];

    /// <summary>
    /// When the transaction last sent an offset for each partition. A partition is removed when a newer offset is
    /// committed for it. The commit of this transaction then keeps that offset.
    /// </summary>
    public Dictionary<TopicPartition, long> SendOrder
    {
        get;
    } = [];
}

public sealed partial class InMemoryKafkaCluster
{
    private long _lastGroupOffsetSendOrder;

    /// <summary>
    /// Adds the offsets to the transaction. Returns the first offset whose partition does not exist, or null.
    /// Like the real producer, this creates a missing topic when the cluster allows that, and keeps the other offsets.
    /// </summary>
    internal TopicPartitionOffset? StageConsumerGroupOffsets(
        InMemoryTransactionMarker transactionMarker,
        Dictionary<string, InMemoryPendingGroupOffsets> pendingOffsets,
        string groupId,
        TopicPartitionOffset[] offsets,
        ConsumerGroupMetadata? metadata)
    {
        lock (_gate)
        {
            TopicPartitionOffset? missing = null;
            var existing = new List<TopicPartitionOffset>(offsets.Length);
            foreach (TopicPartitionOffset offset in offsets)
            {
                if (GetOrAutoCreateTopicUnderLock(offset.Topic, out TopicState? topic) == ErrorCode.None &&
                    (uint)offset.Partition < (uint)topic!.Partitions.Count)
                {
                    existing.Add(offset);
                }
                else
                {
                    missing ??= offset;
                }
            }

            if (missing is not null && existing.Count == 0)
            {
                return missing;
            }

            // The broker drops the offsets of missing partitions before it checks the producer epoch.
            if (existing.Count != 0)
            {
                ThrowIfOffsetsFencedUnderLock(transactionMarker, groupId);
            }

            if (!pendingOffsets.TryGetValue(groupId, out InMemoryPendingGroupOffsets? pending))
            {
                pending = new InMemoryPendingGroupOffsets();
                pendingOffsets.Add(groupId, pending);
            }

            if (metadata is not null)
            {
                pending.MetadataSnapshots.Add(metadata);
            }

            pending.Offsets.AddRange(existing);
            foreach (TopicPartitionOffset offset in existing)
            {
                pending.SendOrder[new TopicPartition(offset.Topic, offset.Partition)] = ++_lastGroupOffsetSendOrder;
            }

            if (existing.Count != 0)
            {
                _pendingConsumerGroupOffsets ??= [];
                _pendingConsumerGroupOffsets.TryAdd(transactionMarker, pendingOffsets);
                JoinTransactionUnderLock(transactionMarker, GetGroupOffsetsPartition(groupId));

                // Like a broker, create the group now and keep it when the transaction aborts.
                GetOrCreateConsumerGroupOffsetsUnderLock(groupId);
            }

            return missing;
        }
    }

    /// <summary>Stores an offset that is committed outside a transaction.</summary>
    private void StoreConsumerGroupOffsetUnderLock(
        string groupId,
        Dictionary<TopicPartition, TopicPartitionOffset> groupOffsets,
        TopicPartitionOffset offset)
    {
        var partition = new TopicPartition(offset.Topic, offset.Partition);
        groupOffsets[partition] = offset;
        SupersedePendingConsumerGroupOffsetsUnderLock(groupId, partition, long.MaxValue);
    }

    /// <summary>
    /// Stores the offsets of a committed transaction. Like a broker, the offset that was sent last wins, not the
    /// transaction that commits last.
    /// </summary>
    private void StorePendingConsumerGroupOffsetsUnderLock(string groupId, InMemoryPendingGroupOffsets pending)
    {
        Dictionary<TopicPartition, TopicPartitionOffset> groupOffsets = GetOrCreateConsumerGroupOffsetsUnderLock(groupId);
        foreach (TopicPartitionOffset offset in pending.Offsets)
        {
            var partition = new TopicPartition(offset.Topic, offset.Partition);
            if (pending.SendOrder.TryGetValue(partition, out long sendOrder))
            {
                groupOffsets[partition] = offset;
                SupersedePendingConsumerGroupOffsetsUnderLock(groupId, partition, sendOrder);
            }
        }
    }

    /// <summary>
    /// Marks the offsets that open transactions sent before <paramref name="sendOrder"/> as older than the committed
    /// offset. They stay pending, so queries for stable offsets still wait for their transactions.
    /// </summary>
    private void SupersedePendingConsumerGroupOffsetsUnderLock(string groupId, TopicPartition partition, long sendOrder)
    {
        if (_pendingConsumerGroupOffsets is null)
        {
            return;
        }

        foreach (Dictionary<string, InMemoryPendingGroupOffsets> groups in _pendingConsumerGroupOffsets.Values)
        {
            if (groups.TryGetValue(groupId, out InMemoryPendingGroupOffsets? pending) &&
                pending.SendOrder.TryGetValue(partition, out long pendingOrder) &&
                pendingOrder < sendOrder)
            {
                pending.SendOrder.Remove(partition);
            }
        }
    }

    internal bool TryGetStableGroupOffsetDetails(
        string groupId,
        TopicPartition[]? selectedPartitions,
        [NotNullWhen(true)] out Dictionary<TopicPartition, TopicPartitionOffset>? offsets,
        [NotNullWhen(false)] out Task? changed)
    {
        lock (_gate)
        {
            if (HasPendingConsumerGroupOffsetsUnderLock(groupId, selectedPartitions))
            {
                offsets = null;
                changed = (_groupOffsetsChanged ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                return false;
            }

            // Snapshot and stability check share the same lock, so a new stage cannot slip
            // between the check and the returned checkpoint.
            offsets = _consumerGroupOffsets.TryGetValue(groupId, out Dictionary<TopicPartition, TopicPartitionOffset>? stored)
                ? new Dictionary<TopicPartition, TopicPartitionOffset>(stored)
                : new Dictionary<TopicPartition, TopicPartitionOffset>();
            changed = null;
            return true;
        }
    }

    /// <summary>
    /// Removes a deleted topic's offsets from open transactions. Kafka does not commit them later, even when the
    /// topic is created again first. The transaction still commits its offsets for other topics.
    /// </summary>
    private void RemovePendingConsumerGroupOffsetsUnderLock(string topicName)
    {
        if (_pendingConsumerGroupOffsets is null)
        {
            return;
        }

        int removed = 0;
        foreach (Dictionary<string, InMemoryPendingGroupOffsets> groups in _pendingConsumerGroupOffsets.Values)
        {
            foreach (InMemoryPendingGroupOffsets pending in groups.Values)
            {
                removed += pending.Offsets.RemoveAll(offset => StringComparer.Ordinal.Equals(offset.Topic, topicName));
            }
        }

        if (removed != 0)
        {
            // Queries that wait for stable offsets check again. They may have waited only for this topic.
            SignalGroupOffsetsChangedUnderLock();
        }
    }

    /// <summary>
    /// Removes a deleted group's offsets from open transactions. Kafka does not commit them later, so the commit
    /// does not create the group again.
    /// </summary>
    private void RemovePendingConsumerGroupUnderLock(string groupId)
    {
        if (_pendingConsumerGroupOffsets is null)
        {
            return;
        }

        bool removed = false;
        foreach (Dictionary<string, InMemoryPendingGroupOffsets> groups in _pendingConsumerGroupOffsets.Values)
        {
            removed |= groups.Remove(groupId);
        }

        if (removed)
        {
            SignalGroupOffsetsChangedUnderLock();
        }
    }

    /// <summary>
    /// Removes a partition's offsets from open transactions when the group's offset for it is deleted. Kafka does
    /// not commit them later.
    /// </summary>
    private void RemovePendingConsumerGroupOffsetUnderLock(string groupId, TopicPartition partition)
    {
        if (_pendingConsumerGroupOffsets is null)
        {
            return;
        }

        int removed = 0;
        foreach (Dictionary<string, InMemoryPendingGroupOffsets> groups in _pendingConsumerGroupOffsets.Values)
        {
            if (groups.TryGetValue(groupId, out InMemoryPendingGroupOffsets? pending))
            {
                removed += pending.Offsets.RemoveAll(offset => new TopicPartition(offset.Topic, offset.Partition) == partition);
            }
        }

        if (removed != 0)
        {
            SignalGroupOffsetsChangedUnderLock();
        }
    }

    private void SignalGroupOffsetsChangedUnderLock()
    {
        _groupOffsetsChanged?.TrySetResult();
        _groupOffsetsChanged = null;
    }

    private bool HasPendingConsumerGroupOffsetsUnderLock(string groupId, TopicPartition[]? selectedPartitions)
    {
        if (_pendingConsumerGroupOffsets is null || selectedPartitions is { Length: 0 })
        {
            return false;
        }

        Dictionary<TopicPartition, TopicPartitionOffset>? committed = null;
        if (selectedPartitions is null && !_consumerGroupOffsets.TryGetValue(groupId, out committed))
        {
            return false;
        }

        // Only administrative stability queries scan pending offsets. Staging reuses the
        // transaction's existing state; completion removes its registration in O(1).
        foreach (Dictionary<string, InMemoryPendingGroupOffsets> groups in _pendingConsumerGroupOffsets.Values)
        {
            if (!groups.TryGetValue(groupId, out InMemoryPendingGroupOffsets? pending))
            {
                continue;
            }

            for (int i = 0; i < pending.Offsets.Count; i++)
            {
                TopicPartitionOffset offset = pending.Offsets[i];
                if (selectedPartitions is null)
                {
                    // Like a broker, a query for all partitions checks only the partitions with a committed offset.
                    if (committed!.ContainsKey(new TopicPartition(offset.Topic, offset.Partition)))
                    {
                        return true;
                    }

                    continue;
                }

                for (int j = 0; j < selectedPartitions.Length; j++)
                {
                    TopicPartition selected = selectedPartitions[j];
                    if (selected.Partition == offset.Partition && selected.Topic == offset.Topic)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }
}
