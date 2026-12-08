using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Dekaf.Diagnostics;

namespace Dekaf.Consumer;

public sealed partial class KafkaConsumer<TKey, TValue>
{
    // One entry per assigned partition, replaced when a new ownership of it starts
    // (StartOwnership/EndOwnership), so the fetch path only looks entries up.
    private readonly ConcurrentDictionary<TopicPartition, PartitionFetchState> _partitionFetchStates = new();

    /// <summary>
    /// Records a partition response without an error. Once per partition response. Returns the
    /// state its records are counted in, or null when the partition was unassigned meanwhile.
    /// </summary>
    private PartitionFetchState? RecordPartitionFetchSuccess(
        TopicPartition partition,
        long visibleEndOffset,
        bool hasRecords)
    {
        if (!_partitionFetchStates.TryGetValue(partition, out PartitionFetchState? state))
        {
            return null;
        }

        state.RecordSuccess(visibleEndOffset, hasRecords);
        return state;
    }

    /// <summary>Records a partition error. Error path only.</summary>
    private void RecordPartitionFetchFailure(TopicPartition partition)
    {
        if (_partitionFetchStates.TryGetValue(partition, out PartitionFetchState? state))
        {
            state.RecordFailure();
        }
    }

    /// <summary>
    /// Records a failed fetch request for every partition it carried, except those unassigned,
    /// reassigned or repositioned since the request started. Error path only.
    /// </summary>
    private void RecordPartitionFetchFailures(
        List<TopicPartition> partitions,
        int startIndex,
        int count,
        int fetchBufferEpoch)
    {
        int endIndex = startIndex + count;
        for (int i = startIndex; i < endIndex; i++)
        {
            TopicPartition partition = partitions[i];

            // State before epoch: a reassignment between the two leaves the failure in the old state.
            if (_partitionFetchStates.TryGetValue(partition, out PartitionFetchState? state)
                && !ShouldDropStaleFetchPartition(partition, fetchBufferEpoch))
            {
                state.RecordFailure();
            }
        }
    }

    /// <summary>Records a successful commit. Once per committed partition.</summary>
    private void RecordPartitionCommit(TopicPartition partition, long committedOffset)
    {
        if (_partitionFetchStates.TryGetValue(partition, out PartitionFetchState? state))
        {
            state.RecordCommit(committedOffset);
        }
    }

    /// <summary>Records the group's committed offset read while the position is initialized.</summary>
    private void SeedPartitionCommittedOffset(TopicPartition partition, long committedOffset)
    {
        if (_partitionFetchStates.TryGetValue(partition, out PartitionFetchState? state))
        {
            state.SeedCommittedOffset(committedOffset);
        }
    }

    private void ClearPartitionLogOffsets(TopicPartition partition)
    {
        if (_partitionFetchStates.TryGetValue(partition, out PartitionFetchState? state))
        {
            state.ClearLogOffsets();
        }
    }

    /// <summary>
    /// Callback for the observable consumer lag gauge. Invoked only during metric collection
    /// (typically every 5-60s by an OTel exporter), not on the hot path.
    /// Returns one measurement per fetched partition: visibleEndOffset - consumedPosition, where
    /// the visible end is the last stable offset under read_committed, else the high watermark.
    /// </summary>
    internal IEnumerable<Measurement<long>> ObserveConsumerLag()
    {
        foreach ((TopicPartition partition, PartitionFetchState state) in _partitionFetchStates)
        {
            if (!state.TryGetVisibleEndOffset(out long visibleEndOffset))
            {
                continue;
            }

            // Use consumed position (ConcurrentDictionary — safe for cross-thread reads).
            long consumedPosition = _positions.GetValueOrDefault(partition, 0);
            long lag = Math.Max(0, visibleEndOffset - consumedPosition);

            yield return new Measurement<long>(lag, CreatePartitionTags(partition));
        }
    }

    /// <summary>
    /// Callback for the per-partition fetch gauges. Invoked only during metric collection.
    /// </summary>
    internal IEnumerable<PartitionFetchSnapshot> ObservePartitionFetchStates()
    {
        long now = Stopwatch.GetTimestamp();
        foreach ((TopicPartition partition, PartitionFetchState state) in _partitionFetchStates)
        {
            int leaderId = _metadataManager.TryGetCachedPartitionLeader(partition.Topic, partition.Partition)?.NodeId ?? -1;

            yield return new PartitionFetchSnapshot(
                CreatePartitionTags(partition),
                GetPartitionFetchStatus(partition, state, leaderId),
                state.GetTimeSinceProgress(now),
                state.BufferedRecords,
                state.BufferedBytes,
                state.CommittedOffset,
                leaderId);
        }
    }

    // The first condition that keeps the partition out of fetch requests wins. The causes the
    // application controls come first, then those that block the ones after them: an unknown
    // leader also stops position lookups and fetches.
    private PartitionFetchStatus GetPartitionFetchStatus(
        TopicPartition partition,
        PartitionFetchState state,
        int leaderId)
    {
        if (_pausedSnapshot.Contains(partition))
        {
            return PartitionFetchStatus.Paused;
        }

        // A pending epoch reset also marks the partition for a fetch clear, so it is checked first.
        if (_pendingDivergingEpochResets.ContainsKey(partition))
        {
            return PartitionFetchStatus.ValidatingEpoch;
        }

        if (_coordinatorRevokedPartitionsPendingFetchClear.ContainsKey(partition))
        {
            return PartitionFetchStatus.Stopping;
        }

        if (leaderId < 0)
        {
            return PartitionFetchStatus.WaitingForLeader;
        }

        // Negative positions are the unresolved earliest/latest sentinels.
        if (!_fetchPositions.TryGetValue(partition, out long fetchPosition) || fetchPosition < 0)
        {
            return PartitionFetchStatus.ResolvingPosition;
        }

        if (state.LastFetchFailed)
        {
            return PartitionFetchStatus.Backoff;
        }

        return state.TryGetVisibleEndOffset(out _)
            ? PartitionFetchStatus.Active
            : PartitionFetchStatus.NotStarted;
    }

    private TagList CreatePartitionTags(TopicPartition partition)
    {
        return new TagList
        {
            { DekafDiagnostics.MessagingDestinationName, partition.Topic },
            { DekafDiagnostics.MessagingDestinationPartitionId, DekafDiagnostics.PartitionIdTagValue(partition.Partition) },
            { DekafDiagnostics.MessagingConsumerGroupName, _options.GroupId }
        };
    }
}
