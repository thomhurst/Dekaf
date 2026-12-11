using Dekaf.Metadata;
using System.Buffers;
using System.Runtime.CompilerServices;

#if !NET9_0_OR_GREATER
using TopicPartitionSet = System.Collections.Generic.IReadOnlyCollection<Dekaf.TopicPartition>;
#else
using TopicPartitionSet = System.Collections.Generic.IReadOnlySet<Dekaf.TopicPartition>;
#endif

namespace Dekaf.ShareConsumer;

/// <summary>
/// Tracks per-record acknowledgement state between polls and builds wire-format
/// acknowledgement batches for ShareFetch (inline acks) or ShareAcknowledge requests.
/// <para>
/// Thread-safety: This class is designed for single-threaded access from the consumer's
/// poll loop. <see cref="TrackDeliveredRecords"/>, <see cref="Acknowledge"/>, and
/// <see cref="Flush"/> must all be called from the same thread (the PollAsync caller).
/// </para>
/// </summary>
internal sealed class AcknowledgementTracker
{
    // Provisional delivery state, never sent on the wire. Requeued wire outcomes
    // retain their actual type, so close cannot undo an already submitted Accept.
    private const AcknowledgeType ImplicitDelivery = (AcknowledgeType)byte.MaxValue;

    private Dictionary<AcquiredPartition, PartitionAcknowledgements> _pendingAcks = new();
    private PartitionAcknowledgements? _freePartitions;
    private int _peakPendingPartitions;
    private PollBatchPool? _pollBatchPool;
    // The partition the last implicit delivery tracked. A poll yields runs of records from one
    // partition, so most deliveries skip the dictionary. Flushes reset or detach every pending
    // partition, so they clear it before a pooled instance can be reused for another key.
    private AcquiredPartition _lastDeliveredKey;
    private PartitionAcknowledgements? _lastDeliveredPartition;

    private sealed class PollBatchPool(int capacity)
    {
        internal readonly Dictionary<TopicPartition, List<AcknowledgementBatchData>> Batches = new(capacity);
        internal readonly List<List<AcknowledgementBatchData>> Spare = [];
        internal bool InUse;
    }

    // Only the callback-free classic fetch path borrows these containers. Request
    // models copy batch descriptors and keep their immutable disposition arrays.
    internal Dictionary<TopicPartition, List<AcknowledgementBatchData>> FlushForPoll()
    {
        return FlushCore(false, reuseForPoll: true);
    }

    internal void ReturnPollBatches(Dictionary<TopicPartition, List<AcknowledgementBatchData>>? batches)
    {
        PollBatchPool? pool = _pollBatchPool;
        if (pool is not { InUse: true } || !ReferenceEquals(batches, pool.Batches))
        {
            return;
        }

        foreach (List<AcknowledgementBatchData> list in batches!.Values)
        {
            ((AcquisitionBatches)list).AcquisitionTopic = null;
            list.Clear();
            pool.Spare.Add(list);
        }

        batches.Clear();
        pool.InUse = false;
    }

    /// <summary>
    /// Tracks delivered records awaiting implicit acceptance by the next poll or commit.
    /// </summary>
    internal void TrackDeliveredRecords(TopicPartition tp, long firstOffset, long lastOffset, TopicInfo? acquisitionTopic = null)
    {
        // Bypasses the last-delivery cache, which stays valid: until the next flush, a key maps to the
        // same instance. Keeping this path cache-free lets a short-lived tracker stay stack-allocated.
        GetOrAddPartition(tp, acquisitionTopic).TrackRange(firstOffset, lastOffset, ImplicitDelivery);
    }

    /// <summary>
    /// Tracks a delivered record awaiting implicit acceptance, reusing the partition the previous
    /// delivery tracked when the record comes from the same acquisition.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void TrackDeliveredRecord(in AcquiredPartition partition, long offset)
    {
        TrackDeliveredRecord(partition, offset, offset);
    }

    private void TrackDeliveredRecord(in AcquiredPartition partition, long firstOffset, long lastOffset)
    {
        PartitionAcknowledgements? partitionAcks = _lastDeliveredPartition;
        if (partitionAcks is null || !_lastDeliveredKey.Equals(partition))
        {
            partitionAcks = GetOrAddPartition(partition);
            _lastDeliveredKey = partition;
            _lastDeliveredPartition = partitionAcks;
        }

        partitionAcks.TrackRange(firstOffset, lastOffset, ImplicitDelivery);
    }

    // Subscription changes can relinquish whole acquired ranges without allocating one
    // explicit acknowledgement per undisclosed record. Explicit caller outcomes take priority.
    // Gaps keep their outcome: releasing one would only make the broker acquire it again.
    internal void ReleaseUndeliveredRecords(TopicPartition tp, long firstOffset, long lastOffset, TopicInfo? acquisitionTopic = null)
    {
        GetOrAddPartition(tp, acquisitionTopic).TrackRangeAroundGaps(firstOffset, lastOffset, AcknowledgeType.Release);
    }

    /// <summary>
    /// Tracks acquired offsets that carry no data record (control records or compacted
    /// offsets). They are acknowledged as <see cref="AcknowledgeType.Gap"/> at the next
    /// acknowledgement boundary in every acknowledgement mode.
    /// </summary>
    internal void TrackGapRecords(TopicPartition tp, long firstOffset, long lastOffset, TopicInfo? acquisitionTopic = null)
    {
        GetOrAddPartition(tp, acquisitionTopic).TrackRange(firstOffset, lastOffset, AcknowledgeType.Gap);
    }

    /// <summary>
    /// Sets an explicit acknowledgement type for a specific record.
    /// Throws if the record was not delivered by the current poll unless requireTracked is false.
    /// </summary>
    /// <returns>Whether the acknowledgement started tracking a partition that had nothing pending.</returns>
    internal bool Acknowledge(TopicPartition tp, long offset, AcknowledgeType type, bool requireTracked = true, TopicInfo? acquisitionTopic = null)
    {
        var key = new AcquiredPartition(tp, acquisitionTopic);
        bool added = false;
        if (!_pendingAcks.TryGetValue(key, out PartitionAcknowledgements? partitionAcks))
        {
            if (requireTracked)
            {
                throw new InvalidOperationException(
                    $"Cannot acknowledge offset {offset} for {tp} — record was not delivered by the current poll.");
            }

            partitionAcks = RentPartition();
            _pendingAcks[key] = partitionAcks;
            added = true;
        }
        else if (requireTracked && !partitionAcks.ContainsOffset(offset))
        {
            throw new InvalidOperationException(
                $"Cannot acknowledge offset {offset} for {tp} — record was not delivered by the current poll.");
        }

        partitionAcks.SetExplicit(offset, type);
        return added;
    }

    // Forgets an acquisition the broker no longer holds. Any outcome sent for it would be rejected.
    internal void Discard(TopicPartition tp, long offset, TopicInfo? acquisitionTopic)
    {
        if (_pendingAcks.TryGetValue(new AcquiredPartition(tp, acquisitionTopic), out PartitionAcknowledgements? partitionAcks))
        {
            partitionAcks.Discard(offset);
        }
    }

    /// <summary>
    /// Whether there are any pending acknowledgements.
    /// </summary>
    internal bool HasPending => _pendingAcks.Count > 0;

    // Called after discarded acquisitions or assignment changes, not on ordinary poll windows.
    internal bool HasPendingOutsideAssignment(TopicPartitionSet assignment)
    {
        foreach (KeyValuePair<AcquiredPartition, PartitionAcknowledgements> partition in _pendingAcks)
        {
            if (!assignment.Contains(partition.Key.Partition))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Flushes all pending acknowledgements, building wire-format batches.
    /// Returned batches own their arrays independently of the reusable tracking state.
    /// </summary>
    /// <returns>Per-TopicPartition acknowledgement batches for the wire format.</returns>
    // Keep the owned path independently inlineable so short-lived trackers can remain stack-allocated.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Dictionary<TopicPartition, List<AcknowledgementBatchData>> Flush(bool releaseImplicit = false)
    {
        _lastDeliveredPartition = null;
        Dictionary<AcquiredPartition, PartitionAcknowledgements> pending = _pendingAcks;
        int count = pending.Count;
        bool reusePending = count >= _peakPendingPartitions / 4;
        if (!reusePending)
        {
            // A smaller assignment must not keep clearing the old peak dictionary
            // capacity on every poll. Drop idle scratch at the same boundary.
            _pendingAcks = new Dictionary<AcquiredPartition, PartitionAcknowledgements>();
            _freePartitions = null;
            _peakPendingPartitions = count;
            if (_pollBatchPool is not { InUse: true })
            {
                _pollBatchPool = null;
            }
        }
        else if (count > _peakPendingPartitions)
        {
            _peakPendingPartitions = count;
        }

        try
        {
            var result = new Dictionary<TopicPartition, List<AcknowledgementBatchData>>(count);
            foreach ((AcquiredPartition key, PartitionAcknowledgements? partitionAcks) in pending)
            {
                AcquisitionBatches batches = partitionAcks.BuildBatches(releaseImplicit ? AcknowledgeType.Release : AcknowledgeType.Accept);
                if (batches.Count > 0)
                {
                    batches.AcquisitionTopic = key.Topic;
                    MixedAcquisitionAcknowledgements.Add(ref result, key.Partition, batches);
                }

                partitionAcks.Reset();
                partitionAcks.Next = _freePartitions;
                _freePartitions = partitionAcks;
            }

            return result;
        }
        finally
        {
            // Flush is synchronous and single-threaded. Detach even when materialization
            // throws, preserving the previous swap's consumption of the pending state.
            if (reusePending)
            {
                pending.Clear();
            }
        }
    }

    private Dictionary<TopicPartition, List<AcknowledgementBatchData>> FlushCore(bool releaseImplicit, bool reuseForPoll)
    {
        _lastDeliveredPartition = null;
        Dictionary<AcquiredPartition, PartitionAcknowledgements> pending = _pendingAcks;
        int count = pending.Count;
        bool reusePending = count >= _peakPendingPartitions / 4;
        if (!reusePending)
        {
            // A smaller assignment must not keep clearing the old peak dictionary
            // capacity on every poll. Drop idle scratch at the same boundary.
            _pendingAcks = new Dictionary<AcquiredPartition, PartitionAcknowledgements>();
            _freePartitions = null;
            _peakPendingPartitions = count;
            if (_pollBatchPool is not { InUse: true })
            {
                _pollBatchPool = null;
            }
        }
        else if (count > _peakPendingPartitions)
        {
            _peakPendingPartitions = count;
        }

        try
        {
            reuseForPoll &= _pollBatchPool is not { InUse: true };
            PollBatchPool? pool = null;
            if (reuseForPoll)
            {
                pool = _pollBatchPool ??= new(count);
                pool.InUse = true;
            }

            Dictionary<TopicPartition, List<AcknowledgementBatchData>> result = pool?.Batches ?? new Dictionary<TopicPartition, List<AcknowledgementBatchData>>(count);
            foreach ((AcquiredPartition key, PartitionAcknowledgements? partitionAcks) in pending)
            {
                List<AcknowledgementBatchData>? scratch = null;
                if (pool is not null && pool.Spare.Count != 0)
                {
                    int last = pool.Spare.Count - 1;
                    scratch = pool.Spare[last];
                    pool.Spare.RemoveAt(last);
                }

                AcquisitionBatches batches = partitionAcks.BuildBatches(releaseImplicit ? AcknowledgeType.Release : AcknowledgeType.Accept, scratch);
                if (batches.Count > 0)
                {
                    batches.AcquisitionTopic = key.Topic;
                    MixedAcquisitionAcknowledgements.Add(ref result, key.Partition, batches);
                }

                partitionAcks.Reset();
                partitionAcks.Next = _freePartitions;
                _freePartitions = partitionAcks;
            }

            if (pool is not null && !ReferenceEquals(result, pool.Batches))
            {
                // The mixed window now owns these lists, including callback offset views.
                pool.Batches.Clear();
                pool.InUse = false;
            }

            return result;
        }
        catch
        {
            if (reuseForPoll)
            {
                ReturnPollBatches(_pollBatchPool?.Batches);
            }

            throw;
        }
        finally
        {
            // Flush is synchronous and single-threaded. Detach even when materialization
            // throws, preserving the previous swap's consumption of the pending state.
            if (reusePending)
            {
                pending.Clear();
            }
        }
    }

    /// <summary>
    /// Re-queues previously flushed acknowledgement data back into the tracker.
    /// Used when CommitAsync partially fails — the failed partitions' acks are
    /// restored so the next commit can retry them. <paramref name="dropRenewals"/> leaves out
    /// Renew acknowledgements, which a broker that cannot renew never accepts.
    /// </summary>
    internal void RequeueAcks(
        Dictionary<TopicPartition, List<AcknowledgementBatchData>> acks,
        bool dropRenewals = false)
    {
        foreach ((TopicPartition tp, List<AcknowledgementBatchData>? batches) in acks)
        {
            PartitionAcknowledgements partitionAcks = GetOrAddPartition(tp, (batches as AcquisitionBatches)?.AcquisitionTopic);

            foreach (AcknowledgementBatchData batch in batches)
            {
                // A gap batch can cover a large compacted hole. Gap tracking merges with any
                // gap queued since the flush, so it needs no per-offset walk.
                if (batch.IsGapOnly)
                {
                    partitionAcks.TrackRange(batch.FirstOffset, batch.LastOffset, AcknowledgeType.Gap);
                    continue;
                }

                long? runStart = null;
                long runEnd = 0;
                AcknowledgeType runType = AcknowledgeType.Accept;

                for (int i = 0; i < batch.OffsetCount; i++)
                {
                    long offset = batch.FirstOffset + i;
                    // Preserve any acknowledgement tracked after the flush. A newer
                    // Acknowledge() call takes priority over stale re-queued acks
                    // from a failed CommitAsync.
                    if (partitionAcks.ContainsOffset(offset))
                    {
                        if (runStart is not null)
                        {
                            partitionAcks.TrackRange(runStart.Value, runEnd, runType);
                            runStart = null;
                        }

                        continue;
                    }

                    var type = (AcknowledgeType)batch.GetAcknowledgeType(i);
                    if (dropRenewals && type == AcknowledgeType.Renew)
                    {
                        if (runStart is not null)
                        {
                            partitionAcks.TrackRange(runStart.Value, runEnd, runType);
                            runStart = null;
                        }

                        continue;
                    }

                    if (runStart is not null && type == runType && offset == runEnd + 1)
                    {
                        runEnd = offset;
                        continue;
                    }

                    if (runStart is not null)
                    {
                        partitionAcks.TrackRange(runStart.Value, runEnd, runType);
                    }

                    runStart = offset;
                    runEnd = offset;
                    runType = type;
                }

                if (runStart is not null)
                {
                    partitionAcks.TrackRange(runStart.Value, runEnd, runType);
                }
            }
        }
    }

    private PartitionAcknowledgements GetOrAddPartition(TopicPartition tp, TopicInfo? acquisitionTopic)
    {
        return GetOrAddPartition(new AcquiredPartition(tp, acquisitionTopic));
    }

    private PartitionAcknowledgements GetOrAddPartition(in AcquiredPartition key)
    {
#if NET6_0_OR_GREATER
        ref PartitionAcknowledgements? entry = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_pendingAcks, key, out _);
        PartitionAcknowledgements partition = entry ??= RentPartition();
#else
        if (!_pendingAcks.TryGetValue(key, out PartitionAcknowledgements partition))
        {
            partition = RentPartition();
            _pendingAcks[key] = partition;
        }
#endif
        return partition;
    }

    private PartitionAcknowledgements RentPartition()
    {
        PartitionAcknowledgements? partition = _freePartitions;
        if (partition is null)
        {
            return new PartitionAcknowledgements();
        }

        _freePartitions = partition.Next;
        partition.Next = null;
        return partition;
    }

    private sealed class PartitionAcknowledgements
    {
        private readonly List<AckRange> _ranges = [];
        // Gaps are kept apart from delivery ranges. The parser queues them ahead of the
        // records it later delivers, so mixing them would turn every delivered record's
        // append into an ordered insert. Allocated on the first gap: most partitions
        // never see a control record or a compacted offset.
        private List<AckRange>? _gaps;
        // Explicit outcomes recorded in ascending offset order, as ordered disjoint runs of one
        // type. Callers usually acknowledge in delivery order, so this is the common shape and
        // keeps its capacity across flushes. An offset at or below the last run moves every
        // outcome into _explicitAcks; at most one of the two holds outcomes.
        private readonly List<AckRange> _explicitRuns = [];
        private Dictionary<long, AcknowledgeType>? _explicitAcks;
        internal PartitionAcknowledgements? Next;

        internal void Reset()
        {
            _ranges.Clear();
            _gaps?.Clear();
            _explicitRuns.Clear();
            // Explicit dictionaries can be large and need not follow a pooled state to
            // another partition. Retain only the range scratch storage between flushes.
            _explicitAcks = null;
        }

        internal void TrackRange(long firstOffset, long lastOffset, AcknowledgeType type)
        {
            if (lastOffset < firstOffset)
            {
                return;
            }

            var incoming = new AckRange(firstOffset, lastOffset, type);
            if (type == AcknowledgeType.Gap)
            {
                TrackGap(incoming);
                return;
            }

            if (_ranges.Count == 0)
            {
                _ranges.Add(incoming);
                return;
            }

            AckRange last = _ranges[^1];
            if (last.AcknowledgeType == type && TouchesOrOverlaps(last, incoming))
            {
                _ranges[^1] = Merge(last, incoming);
                return;
            }

            if (firstOffset > last.LastOffset)
            {
                _ranges.Add(incoming);
                return;
            }

            InsertRange(incoming);
        }

        internal void TrackRangeAroundGaps(long firstOffset, long lastOffset, AcknowledgeType type)
        {
            // Release paths are cold. Gap ranges are ordered and disjoint.
            if (_gaps is null)
            {
                TrackRange(firstOffset, lastOffset, type);
                return;
            }

            long next = firstOffset;
            foreach (AckRange gap in _gaps)
            {
                if (gap.LastOffset < next)
                {
                    continue;
                }

                if (gap.FirstOffset > lastOffset)
                {
                    break;
                }

                if (gap.FirstOffset > next)
                {
                    TrackRange(next, gap.FirstOffset - 1, type);
                }

                if (gap.LastOffset >= lastOffset)
                {
                    return;
                }

                next = gap.LastOffset + 1;
            }

            TrackRange(next, lastOffset, type);
        }

        private void TrackGap(AckRange incoming)
        {
            // Deliveries lie below the parser's gaps. Only a release recorded before the
            // gap can cover it; the gap outcome wins there.
            if (_ranges.Count != 0 && _ranges[^1].LastOffset >= incoming.FirstOffset)
            {
                RemoveFrom(_ranges, incoming);
            }

            List<AckRange> gaps = _gaps ??= [];
            // The parser walks offsets upwards, so gaps normally append.
            if (gaps.Count == 0 || incoming.FirstOffset > gaps[^1].LastOffset)
            {
                if (gaps.Count != 0 && gaps[^1].LastOffset + 1 == incoming.FirstOffset)
                {
                    gaps[^1] = Merge(gaps[^1], incoming);
                }
                else
                {
                    gaps.Add(incoming);
                }

                return;
            }

            // Re-queued gaps after a failed commit can arrive out of order; merge every
            // range they touch.
            int index = 0;
            while (index < gaps.Count && EndsBeforeWithGap(gaps[index].LastOffset, incoming.FirstOffset))
            {
                index++;
            }

            while (index < gaps.Count && TouchesOrOverlaps(gaps[index], incoming))
            {
                incoming = Merge(gaps[index], incoming);
                gaps.RemoveAt(index);
            }

            gaps.Insert(index, incoming);
        }

        private static void RemoveFrom(List<AckRange> ranges, AckRange removed)
        {
            int index = 0;
            while (index < ranges.Count)
            {
                AckRange current = ranges[index];
                if (!Overlaps(current, removed))
                {
                    if (current.FirstOffset > removed.LastOffset)
                    {
                        return;
                    }

                    index++;
                    continue;
                }

                ranges.RemoveAt(index);
                if (current.FirstOffset < removed.FirstOffset)
                {
                    ranges.Insert(index++, current with
                    {
                        LastOffset = removed.FirstOffset - 1
                    });
                }

                if (current.LastOffset > removed.LastOffset)
                {
                    ranges.Insert(index++, current with
                    {
                        FirstOffset = removed.LastOffset + 1
                    });
                }
            }
        }

        private void InsertRange(AckRange incoming)
        {
            int index = 0;
            while (index < _ranges.Count)
            {
                AckRange current = _ranges[index];
                if (current.AcknowledgeType == incoming.AcknowledgeType && TouchesOrOverlaps(current, incoming))
                {
                    incoming = Merge(current, incoming);
                    _ranges.RemoveAt(index);
                    continue;
                }

                if (Overlaps(current, incoming))
                {
                    _ranges.RemoveAt(index);

                    if (current.FirstOffset < incoming.FirstOffset)
                    {
                        _ranges.Insert(
                            index,
                            current with
                            {
                                LastOffset = incoming.FirstOffset - 1
                            });
                        index++;
                    }

                    if (current.LastOffset > incoming.LastOffset)
                    {
                        _ranges.Insert(
                            index,
                            current with
                            {
                                FirstOffset = incoming.LastOffset + 1
                            });
                        index++;
                    }

                    continue;
                }

                if (incoming.LastOffset < current.FirstOffset)
                {
                    break;
                }

                index++;
            }

            index = 0;
            while (index < _ranges.Count && _ranges[index].FirstOffset < incoming.FirstOffset)
            {
                index++;
            }

            _ranges.Insert(index, incoming);
        }

        private static AckRange Merge(AckRange left, AckRange right)
        {
            return new AckRange(
                Math.Min(left.FirstOffset, right.FirstOffset),
                Math.Max(left.LastOffset, right.LastOffset),
                left.AcknowledgeType);
        }

        private static bool TouchesOrOverlaps(AckRange left, AckRange right)
        {
            return !EndsBeforeWithGap(left.LastOffset, right.FirstOffset) &&
                   !EndsBeforeWithGap(right.LastOffset, left.FirstOffset);
        }

        private static bool Overlaps(AckRange left, AckRange right)
        {
            return left.FirstOffset <= right.LastOffset &&
                   right.FirstOffset <= left.LastOffset;
        }

        private static bool EndsBeforeWithGap(long lastOffset, long firstOffset)
        {
            return lastOffset < firstOffset && lastOffset + 1 < firstOffset;
        }

        internal bool ContainsOffset(long offset)
        {
            if (_explicitAcks is not null && _explicitAcks.ContainsKey(offset))
            {
                return true;
            }

            return IndexOf(_ranges, offset) >= 0
                || (_explicitRuns.Count != 0 && IndexOf(_explicitRuns, offset) >= 0)
                || (_gaps is not null && IndexOf(_gaps, offset) >= 0);
        }

        // Delivery and gap ranges are each ordered and disjoint, so a lookup is a binary search.
        private static int IndexOf(List<AckRange> ranges, long offset)
        {
            int low = 0;
            int high = ranges.Count - 1;
            while (low <= high)
            {
                int mid = low + ((high - low) >> 1);
                AckRange range = ranges[mid];
                if (offset < range.FirstOffset)
                {
                    high = mid - 1;
                }
                else if (offset > range.LastOffset)
                {
                    low = mid + 1;
                }
                else
                {
                    return mid;
                }
            }

            return -1;
        }

        internal void Discard(long offset)
        {
            var removed = new AckRange(offset, offset, AcknowledgeType.Release);
            _explicitAcks?.Remove(offset);
            RemoveFrom(_explicitRuns, removed);
            RemoveFrom(_ranges, removed);
        }

        internal void SetExplicit(long offset, AcknowledgeType type)
        {
            Dictionary<long, AcknowledgeType>? explicitAcks = _explicitAcks;
            if (explicitAcks is null)
            {
                List<AckRange> runs = _explicitRuns;
                if (runs.Count == 0)
                {
                    runs.Add(new AckRange(offset, offset, type));
                    return;
                }

                AckRange last = runs[^1];
                if (offset > last.LastOffset)
                {
                    if (offset == last.LastOffset + 1 && last.AcknowledgeType == type)
                    {
                        runs[^1] = last with
                        {
                            LastOffset = offset
                        };
                    }
                    else
                    {
                        runs.Add(new AckRange(offset, offset, type));
                    }

                    return;
                }

                // Out of order or replacing an outcome: keep per-offset outcomes until the flush.
                explicitAcks = _explicitAcks = new Dictionary<long, AcknowledgeType>();
                foreach (AckRange run in runs)
                {
                    // Stop at LastOffset before incrementing, so a run ending at long.MaxValue does not wrap.
                    for (long runOffset = run.FirstOffset; ; runOffset++)
                    {
                        explicitAcks[runOffset] = run.AcknowledgeType;
                        if (runOffset == run.LastOffset)
                        {
                            break;
                        }
                    }
                }

                runs.Clear();
            }

            explicitAcks[offset] = type;
        }

        internal AcquisitionBatches BuildBatches(AcknowledgeType implicitDisposition, List<AcknowledgementBatchData>? scratch = null)
        {
            List<AckRange> runs = _explicitRuns;
            // Runs outside every tracked range are sent as they are, one shared byte each.
            bool standaloneRuns = runs.Count != 0
                && !AnyOverlap(runs, _ranges)
                && (_gaps is null || !AnyOverlap(runs, _gaps));
            int capacity = _ranges.Count + (_gaps?.Count ?? 0) + (standaloneRuns ? runs.Count : 0);
            if (capacity == 0 && _explicitAcks?.Count == 1)
            {
                capacity = 1;
            }

            AcquisitionBatches batches = (AcquisitionBatches?)scratch ?? new AcquisitionBatches(capacity);

            // Explicit outcomes are sorted once. Each range then reads only the outcomes
            // inside it, so a flush is O((N + R + G) log N) rather than O(N x (R + G)) when
            // transaction markers split the delivered offsets into many ranges.
            ExplicitOutcomes explicitOutcomes = _explicitAcks is not null
                ? ExplicitOutcomes.From(_explicitAcks)
                : runs.Count != 0 && !standaloneRuns ? ExplicitOutcomes.From(runs) : default;
            try
            {
                foreach (AckRange range in _ranges)
                {
                    batches.Add(BuildRangeBatch(range, implicitDisposition, explicitOutcomes));
                }

                // A gap range can span a large compacted hole, so it stays single-type unless an
                // explicit outcome falls inside it.
                if (_gaps is not null)
                {
                    foreach (AckRange gap in _gaps)
                    {
                        batches.Add(BuildRangeBatch(gap, implicitDisposition, explicitOutcomes));
                    }
                }

                if (standaloneRuns)
                {
                    foreach (AckRange run in runs)
                    {
                        batches.Add(new AcknowledgementBatchData(
                            run.FirstOffset, run.LastOffset, AcknowledgementBatchData.UniformTypes((byte)run.AcknowledgeType)));
                    }
                }
                else if (explicitOutcomes.Count != 0)
                {
                    AddStandaloneExplicitBatches(batches, explicitOutcomes);
                }
            }
            finally
            {
                explicitOutcomes.Return();
            }

            if (batches.Count <= 1)
            {
                return batches;
            }

            batches.Sort(static (left, right) => left.FirstOffset.CompareTo(right.FirstOffset));
            return MergeConsecutiveBatches(batches);
        }

        // Both lists are ordered and disjoint, so one merge walk finds any shared offset.
        private static bool AnyOverlap(List<AckRange> left, List<AckRange> right)
        {
            int leftIndex = 0;
            int rightIndex = 0;
            while (leftIndex < left.Count && rightIndex < right.Count)
            {
                AckRange leftRange = left[leftIndex];
                AckRange rightRange = right[rightIndex];
                if (leftRange.LastOffset < rightRange.FirstOffset)
                {
                    leftIndex++;
                }
                else if (rightRange.LastOffset < leftRange.FirstOffset)
                {
                    rightIndex++;
                }
                else
                {
                    return true;
                }
            }

            return false;
        }

        private static AcknowledgementBatchData BuildRangeBatch(
            AckRange range,
            AcknowledgeType implicitDisposition,
            ExplicitOutcomes explicitOutcomes)
        {
            byte rangeType = (byte)(range.AcknowledgeType == ImplicitDelivery
                ? implicitDisposition
                : range.AcknowledgeType);
            // Kafka applies a single disposition to a whole range, so a range without
            // explicit outcomes needs no per-offset storage.
            int index = explicitOutcomes.LowerBound(range.FirstOffset);
            if (index >= explicitOutcomes.Count || explicitOutcomes.Offsets![index] > range.LastOffset)
            {
                return new AcknowledgementBatchData(range.FirstOffset, range.LastOffset, AcknowledgementBatchData.UniformTypes(rangeType));
            }

            long[] offsets = explicitOutcomes.Offsets;
            byte[] types = explicitOutcomes.Types!;
            byte[] acknowledgeTypes = new byte[checked((int)(range.LastOffset - range.FirstOffset + 1))];
            Array.Fill(acknowledgeTypes, rangeType);
            for (; index < explicitOutcomes.Count && offsets[index] <= range.LastOffset; index++)
            {
                acknowledgeTypes[offsets[index] - range.FirstOffset] = (byte)(types[index] & ~ExplicitOutcomes.Applied);
                types[index] |= ExplicitOutcomes.Applied;
            }

            return new AcknowledgementBatchData(range.FirstOffset, range.LastOffset, acknowledgeTypes);
        }

        // Outcomes outside every range are sent as their own batches, in offset order.
        private static void AddStandaloneExplicitBatches(
            List<AcknowledgementBatchData> batches,
            ExplicitOutcomes explicitOutcomes)
        {
            long[] offsets = explicitOutcomes.Offsets!;
            byte[] types = explicitOutcomes.Types!;
            int count = explicitOutcomes.Count;
            int index = 0;
            while (index < count)
            {
                byte type = types[index];
                if ((type & ExplicitOutcomes.Applied) != 0)
                {
                    index++;
                    continue;
                }

                bool uniform = true;
                int end = index + 1;
                while (end < count
                       && (types[end] & ExplicitOutcomes.Applied) == 0
                       && offsets[end] == offsets[end - 1] + 1)
                {
                    uniform &= types[end] == type;
                    end++;
                }

                batches.Add(new AcknowledgementBatchData(
                    offsets[index],
                    offsets[end - 1],
                    uniform ? AcknowledgementBatchData.UniformTypes(type) : types.AsSpan(index, end - index).ToArray()));
                index = end;
            }
        }

        // Joins touching batches into one wire batch. A multi-offset gap batch absorbs
        // touching gaps and is never expanded into per-offset storage, so a large hole
        // costs one byte. Other runs are copied once.
        private static AcquisitionBatches MergeConsecutiveBatches(AcquisitionBatches batches)
        {
            int writeIndex = 0;
            int index = 0;
            while (index < batches.Count)
            {
                AcknowledgementBatchData first = batches[index];
                int end = index + 1;
                if (first.IsGapRange)
                {
                    long lastOffset = first.LastOffset;
                    while (end < batches.Count
                           && batches[end].FirstOffset == lastOffset + 1
                           && batches[end].IsGapOnly)
                    {
                        lastOffset = batches[end].LastOffset;
                        end++;
                    }

                    batches[writeIndex++] = end == index + 1
                        ? first
                        : new AcknowledgementBatchData(first.FirstOffset, lastOffset, first.AcknowledgeTypes);
                    index = end;
                    continue;
                }

                // Touching batches that share one disposition stay a single shared byte.
                bool uniform = first.AcknowledgeTypes.Length == 1;
                while (end < batches.Count
                       && batches[end].FirstOffset == batches[end - 1].LastOffset + 1
                       && !batches[end].IsGapRange)
                {
                    byte[] types = batches[end].AcknowledgeTypes;
                    uniform &= types.Length == 1 && types[0] == first.AcknowledgeTypes[0];
                    end++;
                }

                if (end == index + 1)
                {
                    batches[writeIndex++] = first;
                }
                else if (uniform)
                {
                    batches[writeIndex++] = new AcknowledgementBatchData(
                        first.FirstOffset,
                        batches[end - 1].LastOffset,
                        AcknowledgementBatchData.UniformTypes(first.AcknowledgeTypes[0]));
                }
                else
                {
                    int offsetCount = 0;
                    for (int i = index; i < end; i++)
                    {
                        offsetCount = checked(offsetCount + batches[i].OffsetCount);
                    }

                    byte[] combinedTypes = new byte[offsetCount];
                    int position = 0;
                    for (int i = index; i < end; i++)
                    {
                        int count = batches[i].OffsetCount;
                        batches[i].CopyTypesTo(combinedTypes.AsSpan(position, count));
                        position += count;
                    }

                    batches[writeIndex++] = new AcknowledgementBatchData(
                        first.FirstOffset, batches[end - 1].LastOffset, combinedTypes);
                }

                index = end;
            }

            batches.RemoveRange(writeIndex, batches.Count - writeIndex);
            return batches;
        }
    }

    private readonly record struct AckRange(long FirstOffset, long LastOffset, AcknowledgeType AcknowledgeType);

    // Explicit outcomes sorted by offset in pooled scratch arrays, for ranges they fall inside.
    // A type with the Applied bit set was written into such a range.
    private readonly struct ExplicitOutcomes(long[]? offsets, byte[]? types, int count)
    {
        internal const byte Applied = 0x80;

        internal long[]? Offsets
        {
            get;
        } = offsets;
        internal byte[]? Types
        {
            get;
        } = types;
        internal int Count
        {
            get;
        } = count;

        internal static ExplicitOutcomes From(Dictionary<long, AcknowledgeType> explicitAcks)
        {
            int count = explicitAcks.Count;
            long[] offsets = ArrayPool<long>.Shared.Rent(count);
            byte[] types = ArrayPool<byte>.Shared.Rent(count);
            int index = 0;
            foreach (KeyValuePair<long, AcknowledgeType> explicitAck in explicitAcks)
            {
                offsets[index] = explicitAck.Key;
                types[index++] = (byte)explicitAck.Value;
            }

            System.Array.Sort(offsets, types, 0, count);
            return new ExplicitOutcomes(offsets, types, count);
        }

        internal static ExplicitOutcomes From(List<AckRange> runs)
        {
            int count = 0;
            foreach (AckRange run in runs)
            {
                count = checked(count + (int)(run.LastOffset - run.FirstOffset + 1));
            }

            long[] offsets = ArrayPool<long>.Shared.Rent(count);
            byte[] types = ArrayPool<byte>.Shared.Rent(count);
            int index = 0;
            foreach (AckRange run in runs)
            {
                // Stop at LastOffset before incrementing, so a run ending at long.MaxValue does not wrap.
                for (long offset = run.FirstOffset; ; offset++)
                {
                    offsets[index] = offset;
                    types[index++] = (byte)run.AcknowledgeType;
                    if (offset == run.LastOffset)
                    {
                        break;
                    }
                }
            }

            return new ExplicitOutcomes(offsets, types, count);
        }

        // First index whose offset is at least the given offset.
        internal int LowerBound(long offset)
        {
            int low = 0;
            int high = Count;
            while (low < high)
            {
                int mid = low + ((high - low) >> 1);
                if (Offsets![mid] < offset)
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid;
                }
            }

            return low;
        }

        internal void Return()
        {
            if (Offsets is not null)
            {
                ArrayPool<long>.Shared.Return(Offsets);
                ArrayPool<byte>.Shared.Return(Types!);
            }
        }
    }
}

/// <summary>
/// Wire-format acknowledgement batch data ready for serialization.
/// </summary>
internal readonly record struct AcknowledgementBatchData(long FirstOffset, long LastOffset, byte[] AcknowledgeTypes)
{
    internal static readonly byte[] GapTypes = [(byte)AcknowledgeType.Gap];
    internal static readonly byte[] AcceptTypes = [(byte)AcknowledgeType.Accept];
    internal static readonly byte[] ReleaseTypes = [(byte)AcknowledgeType.Release];
    internal static readonly byte[] RejectTypes = [(byte)AcknowledgeType.Reject];
    internal static readonly byte[] RenewTypes = [(byte)AcknowledgeType.Renew];
    // Indexed by acknowledge type. One shared byte applies to every offset of a batch. Never
    // write to these arrays: requests expose them only through read-only wrappers.
    private static readonly byte[][] s_uniformTypes = [GapTypes, AcceptTypes, ReleaseTypes, RejectTypes, RenewTypes];
    private static readonly IReadOnlyList<byte>[] s_readOnlyUniformTypes =
    [
        System.Array.AsReadOnly(GapTypes),
        System.Array.AsReadOnly(AcceptTypes),
        System.Array.AsReadOnly(ReleaseTypes),
        System.Array.AsReadOnly(RejectTypes),
        System.Array.AsReadOnly(RenewTypes)
    ];

    internal IReadOnlyList<byte> PublicAcknowledgeTypes => AcknowledgeTypes.Length == 1
        && AcknowledgeTypes[0] < s_uniformTypes.Length
        && ReferenceEquals(AcknowledgeTypes, s_uniformTypes[AcknowledgeTypes[0]])
            ? s_readOnlyUniformTypes[AcknowledgeTypes[0]]
            : AcknowledgeTypes;

    internal static byte[] UniformTypes(byte type)
    {
        return s_uniformTypes[type];
    }

    internal bool IsGapOnly => AcknowledgeTypes.Length == 1 && AcknowledgeTypes[0] == (byte)AcknowledgeType.Gap;
    // One shared gap byte covering more than one offset; a compacted hole can be large.
    internal bool IsGapRange => IsGapOnly && LastOffset > FirstOffset;
    internal int OffsetCount => AcknowledgeTypes.Length == 1
        ? checked((int)(LastOffset - FirstOffset + 1)) : AcknowledgeTypes.Length;
    internal byte GetAcknowledgeType(int index)
    {
        return AcknowledgeTypes.Length == 1 ? AcknowledgeTypes[0] : AcknowledgeTypes[index];
    }

    internal void CopyTypesTo(Span<byte> destination)
    {
        if (AcknowledgeTypes.Length == 1)
        {
            destination.Fill(AcknowledgeTypes[0]);
        }
        else
        {
            AcknowledgeTypes.AsSpan().CopyTo(destination);
        }
    }
}

// A partition can contain outstanding offsets from two incarnations of the same name.
// In that case no single topic ID proves ownership of all its dispositions.
internal struct AcquisitionIdentity
{
    private static readonly TopicInfo s_mixed = new() { Name = string.Empty, Partitions = [] };
    private static readonly TopicInfo s_unknown = new() { Name = string.Empty, Partitions = [] };
    private TopicInfo? _observed;

    internal readonly bool IsMixed => ReferenceEquals(_observed, s_mixed);
    internal readonly TopicInfo? Topic => ReferenceEquals(_observed, s_unknown) ? null : _observed;

    internal void Observe(TopicInfo? topic)
    {
        TopicInfo next = topic ?? s_unknown;
        if (_observed is null)
        {
            _observed = next;
        }
        else if (!ReferenceEquals(_observed, next) && _observed.TopicId != next.TopicId)
        {
            _observed = s_mixed;
        }
    }
}

internal sealed class AcquisitionBatches(int capacity = 0) : List<AcknowledgementBatchData>(capacity)
{
    internal static bool SameTopic(TopicInfo? left, TopicInfo? right)
    {
        return ReferenceEquals(left, right) || (left is not null && right is not null && left.TopicId == right.TopicId);
    }

    internal static bool IsStale(List<AcknowledgementBatchData>? batches, Guid requestedTopicId)
    {
        return batches is AcquisitionBatches { AcquisitionTopic: { } acquired } && acquired.TopicId != requestedTopicId;
    }

    internal TopicInfo? AcquisitionTopic
    {
        get; set;
    }
}
