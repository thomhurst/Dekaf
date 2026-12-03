using System.Buffers;
using Dekaf.Metadata;
#if !NET9_0_OR_GREATER
using TopicPartitionSet = System.Collections.Generic.IReadOnlyCollection<Dekaf.TopicPartition>;
#else
using TopicPartitionSet = System.Collections.Generic.IReadOnlySet<Dekaf.TopicPartition>;
#endif

namespace Dekaf.ShareConsumer;

/// <summary>
/// Keeps acknowledgement ownership in pooled batch indexes. Caller acknowledgement writes
/// are indexed; merging, retry lookup, and reclamation happen at batch/network boundaries.
/// </summary>
internal sealed class ShareBatchAcknowledgements<TKey, TValue> : IDisposable
{
    private readonly Dictionary<TopicPartition, PartitionIndex> _partitions = new();
    private readonly List<ShareBatchStorage<TKey, TValue>> _storages = new();
    private readonly Action<TopicPartition, long>? _onRenewal;
    private readonly Action? _onReplay;
    private int _pendingStorageCount;
    private int _gapPartitionCount;
    private bool _disposed;

    internal ShareBatchAcknowledgements(Action<TopicPartition, long>? onRenewal = null, Action? onReplay = null)
    {
        _onRenewal = onRenewal;
        _onReplay = onReplay;
    }
    internal void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
    internal void RecordRenewal(TopicPartition partition, long offset)
    {
        _onRenewal?.Invoke(partition, offset);
    }
    internal void RecordReplay()
    {
        _onReplay?.Invoke();
    }
    internal int RetainedBatchCount => _storages.Count;

    internal bool HasPending => _pendingStorageCount != 0 || _gapPartitionCount != 0;

    internal void AddPendingStorage()
    {
        _pendingStorageCount++;
    }
    internal void RemovePendingStorage()
    {
        _pendingStorageCount--;
    }

    internal void Register(ShareConsumeBatch<TKey, TValue> batch, Metadata.TopicInfo? acquisitionTopic = null)
    {
        ThrowIfDisposed();
        ShareBatchStorage<TKey, TValue> storage = batch.Storage;
        if (storage.Tracker is not null)
        {
            throw new InvalidOperationException("The batch is already tracked.");
        }

        if (storage.Count == 0)
        {
            return;
        }

        if (!_partitions.TryGetValue(storage.TopicPartition, out PartitionIndex? partition))
        {
            partition = PartitionIndex.Rent(this);
            _partitions.Add(storage.TopicPartition, partition);
        }

        storage.AcquisitionTopic = acquisitionTopic;
        partition.ObserveStorageTopic(acquisitionTopic);
        storage.Retain();
        storage.PartitionIndex = partition;
        storage.TrackerIndex = _storages.Count;
        if (storage.PendingCount != 0)
        {
            AddPendingStorage();
        }

        _storages.Add(storage);
        partition.Add(storage);
    }

    /// <summary>
    /// Queues acquired offsets without a data record (control records or compacted offsets)
    /// as <see cref="AcknowledgeType.Gap"/> for the next acknowledgement boundary.
    /// </summary>
    internal void AddGap(TopicPartition topicPartition, long firstOffset, long lastOffset, Metadata.TopicInfo? acquisitionTopic = null)
    {
        ThrowIfDisposed();
        if (!_partitions.TryGetValue(topicPartition, out PartitionIndex? partition))
        {
            partition = PartitionIndex.Rent(this);
            _partitions.Add(topicPartition, partition);
        }

        partition.AddGap(firstOffset, lastOffset, acquisitionTopic);
    }

    internal Dictionary<TopicPartition, List<AcknowledgementBatchData>> Flush(bool releaseImplicit = false)
    {
        ThrowIfDisposed();
        var result = new Dictionary<TopicPartition, List<AcknowledgementBatchData>>();
        foreach ((TopicPartition partition, PartitionIndex? index) in _partitions)
        {
            index.Flush(releaseImplicit, partition, ref result);
        }

        return result;
    }

    internal void ApplySuccessfulAcknowledgements(Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements)
    {
        Complete(acknowledgements, successful: true);
    }

    // dropRenewals: a broker that cannot renew never accepts these Renew acknowledgements, so
    // their records stay delivered without a disposition instead of being queued again.
    internal void RequeueAcknowledgements(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements,
        bool dropRenewals = false)
    {
        Complete(acknowledgements, successful: false, dropRenewals);
    }

    internal void DiscardStale(TopicPartition partition, List<AcknowledgementBatchData> batches)
    {
        if (_partitions.TryGetValue(partition, out PartitionIndex? index))
        {
            foreach (AcknowledgementBatchData batch in batches)
            {
                index.DiscardStale(batch);
            }
        }
    }

    private void Complete(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>>? acknowledgements,
        bool successful,
        bool dropRenewals = false)
    {
        if (acknowledgements is null)
        {
            return;
        }

        foreach ((TopicPartition partition, List<AcknowledgementBatchData>? batches) in acknowledgements)
        {
            if (!_partitions.TryGetValue(partition, out PartitionIndex? index))
            {
                continue;
            }

            foreach (AcknowledgementBatchData batch in batches)
            {
                index.Complete(batch, successful, dropRenewals, (batches as AcquisitionBatches)?.AcquisitionTopic);
            }
        }
    }

    // Keep the response boundary available to benchmark fixtures compiled against both
    // revisions. Lease and acknowledgement cleanup no longer needs a deferred sweep.
    internal DeliveryScope BeginDelivery()
    {
        ThrowIfDisposed();
        return default;
    }

    internal readonly struct DeliveryScope : IDisposable
    {
        public void Dispose()
        {
        }
    }

    internal void Prune()
    {
        foreach (PartitionIndex partition in _partitions.Values)
        {
            partition.Prune();
        }
    }

    internal List<ShareConsumeBatch<TKey, TValue>>? GetReplays(int maxRecords)
    {
        ThrowIfDisposed();
        List<ShareConsumeBatch<TKey, TValue>>? batches = null;
        foreach (ShareBatchStorage<TKey, TValue> storage in _storages)
        {
            if (maxRecords <= 0)
            {
                break;
            }

            int[]? indices = null;
            int count = 0;
            for (int index = storage.ReplayStart; index < storage.Count && count < maxRecords; index++)
            {
                ref readonly ShareBatchEntry<TKey, TValue> entry = ref storage.Entries[index];
                if (!entry.Renewed || entry.Superseded)
                {
                    if (indices is null)
                    {
                        storage.ReplayStart = index + 1;
                    }

                    continue;
                }
                // Keep the first eligible record until its disposition changes. An
                // unread or unacknowledged replay must remain available next poll.
                indices ??= ArrayPool<int>.Shared.Rent(Math.Min(storage.Count, maxRecords));
                indices[count++] = index;
            }

            if (indices is null)
            {
                continue;
            }

            (batches ??= []).Add(new ShareConsumeBatch<TKey, TValue>(storage, indices, count));
            maxRecords -= count;
        }

        return batches;
    }

    private void ReleaseCompletedStorage(ShareBatchStorage<TKey, TValue> storage)
    {
        int index = storage.TrackerIndex;
        ShareBatchStorage<TKey, TValue> moved = _storages[^1];
        _storages[index] = moved;
        moved.TrackerIndex = index;
        _storages.RemoveAt(_storages.Count - 1);
        if (storage.PendingCount != 0)
        {
            RemovePendingStorage();
            storage.PartitionIndex!.RemovePending(storage.PendingCount);
        }

        storage.PartitionIndex = null;
        storage.Release();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Clear();
    }

    internal void RemoveOutsideAssignment(TopicPartitionSet assignment)
    {
        List<TopicPartition>? removed = null;
        foreach (TopicPartition topicPartition in _partitions.Keys)
        {
            if (assignment.Contains(topicPartition))
            {
                continue;
            }

            (removed ??= []).Add(topicPartition);
        }

        if (removed is null)
        {
            return;
        }

        for (int storageIndex = _storages.Count - 1; storageIndex >= 0; storageIndex--)
        {
            ShareBatchStorage<TKey, TValue> storage = _storages[storageIndex];
            if (assignment.Contains(storage.TopicPartition))
            {
                continue;
            }

            for (int index = 0; index < storage.Count; index++)
            {
                storage.Supersede(index);
            }

            storage.TrackedCount = 0;
            ReleaseCompletedStorage(storage);
        }

        foreach (TopicPartition topicPartition in removed)
        {
            _partitions[topicPartition].Dispose();
            _partitions.Remove(topicPartition);
        }
    }

    internal void Clear()
    {
        foreach (ShareBatchStorage<TKey, TValue> storage in _storages)
        {
            for (int index = 0; index < storage.Count; index++)
            {
                storage.Supersede(index);
            }

            storage.TrackedCount = 0;
            storage.PartitionIndex = null;
            storage.Release();
        }

        _storages.Clear();
        foreach (PartitionIndex partition in _partitions.Values)
        {
            partition.Dispose();
        }

        _partitions.Clear();
    }

    internal void ReleaseActiveAcquisitions()
    {
        foreach (ShareBatchStorage<TKey, TValue> storage in _storages)
        {
            storage.ReleaseActiveAcquisitions();
        }
    }

    private readonly record struct IndexedRecord(long Offset, ShareBatchStorage<TKey, TValue>? Storage, int Index);

    internal sealed class PartitionIndex : IDisposable
    {
        // Index bookkeeping is per assigned partition. Reuse the cleared object across
        // consumer lifetimes; the bounded pool retains neither payloads nor consumer owners.
        private static readonly Reservoir.ObjectPool<PartitionIndex, IndexPolicy> s_pool = new(new(), 128);
        internal ShareBatchAcknowledgements<TKey, TValue> Owner
        {
            get; private set;
        } = null!;
        private IndexedRecord[] _records = [];
        private int _start;
        private int _count;
        private int _liveCount;
        private int _pendingCount;
        private long _firstPending = long.MaxValue;
        private long _lastPending = long.MinValue;
        // Gaps have no batch entry. They are sent once and re-queued only when that send fails.
        private BatchGroups _gaps;
        private AcquisitionBatches? _spareGaps;
        private AcquisitionIdentity _storageIdentity;

        internal void ObserveStorageTopic(Metadata.TopicInfo? topic)
        {
            if (_liveCount == 0)
            {
                _storageIdentity = default;
            }

            _storageIdentity.Observe(topic);
        }

        internal static PartitionIndex Rent(ShareBatchAcknowledgements<TKey, TValue> owner)
        {
            PartitionIndex index = s_pool.Rent();
            index.Owner = owner;
            return index;
        }

        internal void AddGap(long firstOffset, long lastOffset, Metadata.TopicInfo? acquisitionTopic)
        {
            if (_gaps.First is null)
            {
                Owner._gapPartitionCount++;
                if (_spareGaps is { } spare)
                {
                    spare.AcquisitionTopic = acquisitionTopic;
                    _gaps.First = spare;
                    _spareGaps = null;
                }
            }

            AcquisitionBatches gaps = _gaps.ForTopic(acquisitionTopic);
            if (gaps.Count > 0 && firstOffset <= gaps[^1].LastOffset + 1)
            {
                MergeGap(gaps, firstOffset, lastOffset);
                return;
            }

            gaps.Add(new AcknowledgementBatchData(firstOffset, lastOffset, AcknowledgementBatchData.GapTypes));
        }

        // The parser queues gaps in offset order, but a failed send re-queues its gaps behind
        // newer ones, and an expired acquisition can bring the same offsets back. The broker
        // rejects overlapping batches, so keep the ranges sorted and disjoint.
        private static void MergeGap(List<AcknowledgementBatchData> gaps, long firstOffset, long lastOffset)
        {
            int start = gaps.Count;
            while (start > 0 && gaps[start - 1].LastOffset + 1 >= firstOffset)
            {
                start--;
            }

            int end = start;
            while (end < gaps.Count && gaps[end].FirstOffset <= lastOffset + 1)
            {
                firstOffset = Math.Min(firstOffset, gaps[end].FirstOffset);
                lastOffset = Math.Max(lastOffset, gaps[end].LastOffset);
                end++;
            }

            if (end == start + 1)
            {
                gaps[start] = new AcknowledgementBatchData(firstOffset, lastOffset, AcknowledgementBatchData.GapTypes);
                return;
            }

            gaps.RemoveRange(start, end - start);
            gaps.Insert(start, new AcknowledgementBatchData(firstOffset, lastOffset, AcknowledgementBatchData.GapTypes));
        }

        // The usual window owns one list. Allocate the other lists only when topic
        // recreation leaves dispositions for the same partition in a single flush.
        private struct BatchGroups
        {
            internal AcquisitionBatches? First;
            internal List<AcquisitionBatches>? Others;

            internal AcquisitionBatches ForTopic(TopicInfo? topic, int capacity = 0)
            {
                if (First is null)
                {
                    return First = new AcquisitionBatches(capacity) { AcquisitionTopic = topic };
                }

                if (AcquisitionBatches.SameTopic(First.AcquisitionTopic, topic))
                {
                    return First;
                }

                if (Others is not null)
                {
                    foreach (AcquisitionBatches batches in Others)
                    {
                        if (AcquisitionBatches.SameTopic(batches.AcquisitionTopic, topic))
                        {
                            return batches;
                        }
                    }
                }

                var additional = new AcquisitionBatches(capacity) { AcquisitionTopic = topic };
                (Others ??= []).Add(additional);
                return additional;
            }

            internal void WriteTo(TopicPartition partition, ref Dictionary<TopicPartition, List<AcknowledgementBatchData>> result)
            {
                if (First is not null)
                {
                    MixedAcquisitionAcknowledgements.Add(ref result, partition, First);
                }

                if (Others is not null)
                {
                    foreach (AcquisitionBatches other in Others)
                    {
                        MixedAcquisitionAcknowledgements.Add(ref result, partition, other);
                    }
                }
            }

            internal void MergeGaps(AcquisitionBatches gaps)
            {
                AcquisitionBatches target = ForTopic(gaps.AcquisitionTopic, gaps.Count);
                target.AddRange(gaps);
                if (target.Count > 1)
                {
                    target.Sort(static (left, right) => left.FirstOffset.CompareTo(right.FirstOffset));
                }
            }
        }

        internal void AddPending(long offset)
        {
            _pendingCount++;
            _firstPending = Math.Min(_firstPending, offset);
            _lastPending = Math.Max(_lastPending, offset);
        }

        internal void RemovePending(int count = 1)
        {
            _pendingCount -= count;
            if (_pendingCount != 0)
            {
                return;
            }

            _firstPending = long.MaxValue;
            _lastPending = long.MinValue;
        }

        internal void Add(ShareBatchStorage<TKey, TValue> storage)
        {
            // Reclaim tombstones only when capacity needs them and at least half the
            // index is dead. Repeated small completions cannot trigger full compaction.
            if (_records.Length < (long)_count + storage.Count && _liveCount <= _count / 2)
            {
                Compact();
            }

            int required = checked(_count + storage.Count);
            if (_records.Length < required)
            {
                IndexedRecord[] larger = ArrayPool<IndexedRecord>.Shared.Rent(required);
                _records.AsSpan(0, _count).CopyTo(larger);
                if (_records.Length != 0)
                {
                    ArrayPool<IndexedRecord>.Shared.Return(_records, clearArray: true);
                }

                _records = larger;
            }

            if (_count == 0 || (storage.Count != 0
                && _records[_count - 1].Offset < storage.BaseOffset + storage.Entries[0].Raw.OffsetDelta))
            {
                // Normal response batches extend the ordered index. Only overlaps need
                // the merge below; copying the entire prefix for each batch is quadratic.
                for (int index = 0; index < storage.Count; index++)
                {
                    _records[_count++] = new IndexedRecord(
                        storage.BaseOffset + storage.Entries[index].Raw.OffsetDelta, storage, index);
                }

                storage.TrackedCount = storage.Count;
                _liveCount += storage.Count;
                RegisterPending(storage);
                return;
            }

            int existing = _count - 1;
            int incoming = storage.Count - 1;
            int destination = required - 1;
            while (existing >= 0 && incoming >= 0)
            {
                long offset = storage.BaseOffset + storage.Entries[incoming].Raw.OffsetDelta;
                IndexedRecord previous = _records[existing];
                if (previous.Offset > offset)
                {
                    _records[destination--] = previous;
                    existing--;
                    continue;
                }

                if (previous.Offset == offset)
                {
                    if (previous.Storage is { } previousStorage)
                    {
                        previousStorage.Supersede(previous.Index);
                        previousStorage.TrackedCount--;
                        _liveCount--;
                        if (previousStorage.TrackedCount == 0)
                        {
                            Owner.ReleaseCompletedStorage(previousStorage);
                        }
                    }

                    existing--;
                }

                _records[destination--] = new IndexedRecord(offset, storage, incoming--);
            }

            while (incoming >= 0)
            {
                _records[destination--] = new IndexedRecord(
                    storage.BaseOffset + storage.Entries[incoming].Raw.OffsetDelta, storage, incoming);
                incoming--;
            }

            while (existing >= 0)
            {
                _records[destination--] = _records[existing--];
            }

            _count = required - destination - 1;
            _start = 0;
            _records.AsSpan(destination + 1, _count).CopyTo(_records);
            _records.AsSpan(_count, required - _count).Clear();
            storage.TrackedCount = storage.Count;
            _liveCount += storage.Count;
            RegisterPending(storage);
        }

        private void RegisterPending(ShareBatchStorage<TKey, TValue> storage)
        {
            if (storage.PendingCount == 0)
            {
                return;
            }

            for (int index = 0; index < storage.Count; index++)
            {
                if (storage.Entries[index].PendingAcknowledgement != 0)
                {
                    AddPending(storage.BaseOffset + storage.Entries[index].Raw.OffsetDelta);
                }
            }
        }

        internal void Flush(bool releaseImplicit, TopicPartition partition,
            ref Dictionary<TopicPartition, List<AcknowledgementBatchData>> result)
        {
            BatchGroups records = default;
            if (_pendingCount != 0)
            {
                FlushRecords(releaseImplicit, ref records);
            }

            if (_gaps.First is { } gaps)
            {
                Owner._gapPartitionCount--;
                if (records.First is null)
                {
                    records = _gaps;
                }
                else
                {
                    records.MergeGaps(gaps);
                    gaps.Clear();
                    gaps.AcquisitionTopic = null;
                    _spareGaps = gaps;
                    if (_gaps.Others is not null)
                    {
                        foreach (AcquisitionBatches other in _gaps.Others)
                        {
                            records.MergeGaps(other);
                        }
                    }
                }

                _gaps = default;
            }

            records.WriteTo(partition, ref result);
        }

        private void FlushRecords(bool releaseImplicit, ref BatchGroups records)
        {
            int index = LowerBound(_firstPending);
            bool mixed = _storageIdentity.IsMixed;
            long lastOffset = _lastPending;
            while (index < _count && _records[index].Offset <= lastOffset)
            {
                while (index < _count && _records[index].Offset <= lastOffset && Pending(index) == 0)
                {
                    index++;
                }

                if (index == _count || _records[index].Offset > lastOffset)
                {
                    break;
                }

                int first = index;
                TopicInfo? topic = mixed ? _records[first].Storage!.AcquisitionTopic : _storageIdentity.Topic;
                // A zero type is GAP on the wire, which archives the record. End the run at
                // the first entry without a pending disposition instead of spanning it.
                while (index + 1 < _count && _records[index].Offset != long.MaxValue
                    && _records[index + 1].Offset <= lastOffset
                    && _records[index + 1].Offset == _records[index].Offset + 1
                    && Pending(index + 1) != 0
                    && (!mixed || AcquisitionBatches.SameTopic(topic, _records[index + 1].Storage!.AcquisitionTopic)))
                {
                    index++;
                }

                int lastPending = index;
                byte[] types = new byte[lastPending - first + 1];
                for (int item = first; item <= lastPending; item++)
                {
                    byte type = Pending(item);
                    if (type == ShareBatchStorage<TKey, TValue>.ImplicitDelivery)
                    {
                        type = (byte)(releaseImplicit ? AcknowledgeType.Release : AcknowledgeType.Accept);
                    }

                    types[item - first] = type;
                    IndexedRecord record = _records[item];
                    record.Storage!.Submit(record.Index, type, types);
                }

                records.ForTopic(topic, index + 1 == _count || _records[index + 1].Offset > lastOffset ? 1 : 4).Add(new AcknowledgementBatchData(
                    _records[first].Offset, _records[lastPending].Offset, types));
                index++;
            }
        }

        internal void Complete(AcknowledgementBatchData batch, bool successful, bool dropRenewals = false, Metadata.TopicInfo? acquisitionTopic = null)
        {
            if (batch.IsGapOnly)
            {
                if (!successful)
                {
                    AddGap(batch.FirstOffset, batch.LastOffset, acquisitionTopic);
                }

                return;
            }

            int index = LowerBound(batch.FirstOffset);
            while (index < _count && _records[index].Offset <= batch.LastOffset)
            {
                int position = index++;
                IndexedRecord record = _records[position];
                if (record.Storage is null)
                {
                    continue;
                }

                long typeIndex = record.Offset - batch.FirstOffset;
                if ((ulong)typeIndex >= (ulong)batch.OffsetCount)
                {
                    continue;
                }

                byte type = batch.GetAcknowledgeType((int)typeIndex);
                if (type != 0)
                {
                    record.Storage.Complete(record.Index, type, batch.AcknowledgeTypes, successful, dropRenewals);
                    PruneRecord(position);
                }
            }

            AdvanceStart();
        }

        internal void DiscardStale(AcknowledgementBatchData batch)
        {
            if (batch.IsGapOnly)
            {
                return;
            }

            for (int index = LowerBound(batch.FirstOffset); index < _count && _records[index].Offset <= batch.LastOffset; index++)
            {
                IndexedRecord record = _records[index];
                if (record.Storage is { } storage
                    && ReferenceEquals(storage.Entries[record.Index].SubmittedAcknowledgements, batch.AcknowledgeTypes))
                {
                    storage.Supersede(record.Index);
                    PruneRecord(index);
                }
            }

            AdvanceStart();
        }

        private int LowerBound(long offset)
        {
            int low = _start;
            int high = _count;
            while (low < high)
            {
                int middle = low + ((high - low) >> 1);
                if (_records[middle].Offset < offset)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            return low;
        }

        private byte Pending(int index)
        {
            IndexedRecord record = _records[index];
            return record.Storage?.Entries[record.Index].PendingAcknowledgement ?? 0;
        }

        internal void PruneClosedLease(ShareBatchStorage<TKey, TValue> storage)
        {
            if (_liveCount == storage.TrackedCount)
            {
                PruneOnlyStorage(storage);
                return;
            }

            int first = LowerBound(storage.BaseOffset + storage.Entries[0].Raw.OffsetDelta);
            long lastOffset = storage.BaseOffset + storage.Entries[storage.Count - 1].Raw.OffsetDelta;
            // Any other open lease contains only renewal entries, which retain their
            // renewal/pending/submission state. Original unread entries can be removed now.
            for (int index = first; index < _count && _records[index].Offset <= lastOffset; index++)
            {
                if (ReferenceEquals(_records[index].Storage, storage))
                {
                    PruneRecord(index, originalLeaseClosed: true);
                }
            }

            AdvanceStart();
        }

        private void PruneOnlyStorage(ShareBatchStorage<TKey, TValue> storage)
        {
            // A lone original batch needs one compacting pass and bulk clear, rather
            // than a tombstone write and storage-removal check for every unread record.
            int retained = 0;
            for (int index = _start; index < _count; index++)
            {
                IndexedRecord record = _records[index];
                if (record.Storage is null)
                {
                    continue;
                }

                ref readonly ShareBatchEntry<TKey, TValue> entry = ref storage.Entries[record.Index];
                if (entry.Settled || entry.Superseded || (entry.PendingAcknowledgement == 0
                    && entry.SubmittedAcknowledgement == 0 && !entry.Renewed))
                {
                    continue;
                }

                _records[retained++] = record;
            }

            _records.AsSpan(retained, _count - retained).Clear();
            _start = 0;
            _count = _liveCount = storage.TrackedCount = retained;
            if (retained == 0)
            {
                Owner.ReleaseCompletedStorage(storage);
            }
        }

        private void PruneRecord(int index, bool originalLeaseClosed = false)
        {
            IndexedRecord record = _records[index];
            if (record.Storage is not { } storage)
            {
                return;
            }

            ref readonly ShareBatchEntry<TKey, TValue> entry = ref storage.Entries[record.Index];
            if (!entry.Settled && !entry.Superseded &&
                ((!originalLeaseClosed && storage.OpenLeases != 0) || entry.PendingAcknowledgement != 0
                    || entry.SubmittedAcknowledgement != 0 || entry.Renewed))
            {
                return;
            }

            _records[index] = new IndexedRecord(record.Offset, null, 0);
            _liveCount--;
            storage.TrackedCount--;
            if (storage.TrackedCount == 0)
            {
                Owner.ReleaseCompletedStorage(storage);
            }
        }

        private void AdvanceStart()
        {
            while (_start < _count && _records[_start].Storage is null)
            {
                _start++;
            }

            if (_start == _count)
            {
                _start = _count = 0;
            }
        }

        internal void Prune()
        {
            for (int index = _start; index < _count; index++)
            {
                PruneRecord(index);
            }

            Compact();
        }

        private void Compact()
        {
            int retained = 0;
            for (int index = _start; index < _count; index++)
            {
                if (_records[index].Storage is not null)
                {
                    _records[retained++] = _records[index];
                }
            }

            _records.AsSpan(retained, _count - retained).Clear();
            _start = 0;
            _count = retained;
        }

        public void Dispose()
        {
            if (Owner is null)
            {
                return;
            }

            if (_records.Length != 0)
            {
                ArrayPool<IndexedRecord>.Shared.Return(_records, clearArray: true);
            }

            _records = [];
            _count = 0;
            _start = 0;
            _liveCount = 0;
            _pendingCount = 0;
            _firstPending = long.MaxValue;
            _lastPending = long.MinValue;
            if (_gaps.First is not null)
            {
                Owner._gapPartitionCount--;
            }

            _gaps = default;
            _storageIdentity = default;
            _spareGaps = null;
            Owner = null!;
            s_pool.Return(this);
        }

        private readonly struct IndexPolicy : Reservoir.IPooledObjectPolicy<PartitionIndex>, Reservoir.INonThrowingResetPolicy
        {
            public PartitionIndex Create()
            {
                return new();
            }
            public bool TryReset(PartitionIndex item)
            {
                return true;
            }
            public void Destroy(PartitionIndex item)
            {
            }
        }
    }
}
