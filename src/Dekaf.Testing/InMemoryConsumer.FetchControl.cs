using Dekaf.Consumer;

namespace Dekaf.Testing;

public sealed partial class InMemoryConsumer<TKey, TValue>
{
    // Non-null while fetching is stopped: the end offset each partition had at the stop. The records
    // below it stand in for the fetch buffer of a real consumer. Written under _gate.
    private Dictionary<TopicPartition, long>? _fetchEndOffsets;

    private bool IsFetchingStopped => Volatile.Read(ref _fetchEndOffsets) is not null;

    void IConsumerFetchControl.StopFetching()
    {
        lock (_gate)
        {
            // A repeated stop keeps the first end offsets, so records produced in between stay out.
            if (_fetchEndOffsets is not null)
            {
                return;
            }

            // _assignment also holds subscribed partitions that other group members own.
            IReadOnlySet<TopicPartition> owned = GetCurrentAssignmentUnderLock();
            var endOffsets = new Dictionary<TopicPartition, long>(owned.Count);
            foreach (TopicPartition partition in owned)
            {
                endOffsets[partition] = _cluster.GetWatermarks(partition, _options.IsolationLevel).High;
            }

            Volatile.Write(ref _fetchEndOffsets, endOffsets);
        }

        // Wake a waiting ConsumeOneAsync call, which has nothing left to wait for.
        _cluster.SignalRecordsChanged();
    }

    private void ResumeFetching()
    {
        lock (_gate)
        {
            Volatile.Write(ref _fetchEndOffsets, null);
        }
    }

    /// <summary>
    /// Returns the offset that delivery must stay below. A partition assigned after the stop has
    /// nothing buffered, even if this consumer owned it before: losing or repositioning a partition
    /// drops its end offset.
    /// </summary>
    private long GetFetchEndOffsetUnderLock(TopicPartition partition)
    {
        if (_fetchEndOffsets is not { } endOffsets)
        {
            return long.MaxValue;
        }

        return endOffsets.TryGetValue(partition, out long endOffset) ? endOffset : 0;
    }

    /// <summary>
    /// Removes records appended after the stop. The first record was selected under the same limit.
    /// </summary>
    private void TrimToFetchEndOffset(TopicPartition partition, List<InMemoryRecord> records)
    {
        long endOffset;
        lock (_gate)
        {
            endOffset = GetFetchEndOffsetUnderLock(partition);
        }

        int count = records.Count;
        while (count > 1 && records[count - 1].Offset >= endOffset)
        {
            count--;
        }

        records.RemoveRange(count, records.Count - count);
    }
}
