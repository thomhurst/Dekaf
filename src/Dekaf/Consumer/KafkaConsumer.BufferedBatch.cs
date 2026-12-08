using System.Runtime.CompilerServices;

namespace Dekaf.Consumer;

public sealed partial class KafkaConsumer<TKey, TValue>
{
    // Value-type modes let the JIT remove proof selection from the record loop.
    private readonly struct RecordProofMode;

    private readonly struct BufferedBatchProofMode;

    private BufferedBatchProof? _bufferedBatchProof;

    internal sealed class ConsumeStream(KafkaConsumer<TKey, TValue> consumer, CancellationToken sourceToken)
        : IAsyncEnumerable<ConsumeResult<TKey, TValue>>, IProcessedRecordStream, IBufferedBatchStream<TKey, TValue>
    {
        public IAsyncEnumerator<ConsumeResult<TKey, TValue>> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            lock (consumer._coordinatorRevokedPartitionsPendingFetchClearLock)
            {
                if (consumer._bufferedBatchProof is { Active: true })
                {
                    throw new InvalidOperationException("Cannot consume records while a buffered batch stream is active.");
                }

                consumer._bufferedBatchProof?.PreserveForExplicitCommit();
            }

            return consumer.SelectConsumeCore<RecordProofMode>(sourceToken).GetAsyncEnumerator(cancellationToken);
        }

        public IAsyncEnumerable<IReadOnlyList<ConsumeResult<TKey, TValue>>> Batch(int batchSize)
        {
            return consumer.ConsumeBufferedBatchesAsync(batchSize, sourceToken);
        }

        public ValueTask MarkLastRecordProcessedAsync()
        {
            consumer.ProveLastYieldedRecord();
            return default;
        }
    }

    /// <summary>
    /// Marks the last yielded record as processed and stages its offset. Called once when a stream
    /// ends, never per record.
    /// </summary>
    private void ProveLastYieldedRecord()
    {
        // Set while a yielded record is not staged yet, and cleared by a seek or assignment change
        // of its partition. Only automatic commits track it; an explicit commit needs no proof.
        if (!TryReadActiveConsumedPosition(out TopicPartition partition, out long nextOffset, out _, out _))
        {
            return;
        }

        // The record's fetch is normally at the head of the queue. A seek of another partition in the
        // loop body applies pending pause changes, which can park it or put resumed fetches before it.
        if (!TryProveYieldedRecord(_pendingFetches, partition, nextOffset))
        {
            TryProveYieldedRecord(_pausedPendingFetches, partition, nextOffset);
        }
    }

    private bool TryProveYieldedRecord(Queue<PendingFetchData> fetches, TopicPartition partition, long nextOffset)
    {
        foreach (PendingFetchData pending in fetches)
        {
            if (pending.LastYieldedOffset + 1 == nextOffset && pending.TopicPartition.Equals(partition))
            {
                pending.MarkYieldedProcessed();
                FlushConsumedPositions(pending);
                return true;
            }
        }

        return false;
    }

    private async IAsyncEnumerable<IReadOnlyList<ConsumeResult<TKey, TValue>>> ConsumeBufferedBatchesAsync(
        int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        BufferedBatchProof proof;
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            if (_bufferedBatchProof is { Active: true })
            {
                throw new InvalidOperationException("Only one buffered batch stream can be active on a consumer.");
            }

            proof = _bufferedBatchProof ?? new BufferedBatchProof();
            proof.PreserveForExplicitCommit();
            proof.ClearReplacedPositions();
            proof.ClearFillStarts();
            proof.Active = true;
            _bufferedBatchProof = proof;
        }

        var batch = new List<ConsumeResult<TKey, TValue>>(batchSize);
        bool filling = true;
        try
        {
            await foreach (ConsumeResult<TKey, TValue> record in SelectConsumeCore<BufferedBatchProofMode>(cancellationToken).ConfigureAwait(false))
            {
                batch.Add(record);
                if (batch.Count < batchSize)
                {
                    continue;
                }

                filling = false;
                yield return batch;
                ProveBufferedBatch();
                batch = new List<ConsumeResult<TKey, TValue>>(batchSize);
                proof.ClearFillStarts();
                filling = true;
            }

            if (batch.Count > 0)
            {
                filling = false;
                yield return batch;
                ProveBufferedBatch();
            }
        }
        finally
        {
            // Retain the last returned window for an explicit CommitAsync after a break. Close
            // and auto-commit never vouch for these unprocessed offsets.
            lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
            {
                try
                {
                    if (filling && batch.Count > 0)
                    {
                        RewindUnreturnedBatchLocked(proof, batch);
                    }
                }
                finally
                {
                    proof.Active = false;
                }
            }
        }
    }

    /// <summary>
    /// Moves each partition back to its first record in a batch that was cancelled or failed while
    /// it was being filled. The application never received those records, so neither an explicit
    /// commit nor a later read may pass them. Runs only when a fill fails. Caller holds
    /// <c>_coordinatorRevokedPartitionsPendingFetchClearLock</c>.
    /// </summary>
    private void RewindUnreturnedBatchLocked(BufferedBatchProof proof, List<ConsumeResult<TKey, TValue>> batch)
    {
        // OnDelivery stages each record as it is read: at-most-once, also for an unreturned batch.
        if (EagerOffsetStore || Volatile.Read(ref _consumerDisposed) != 0 || Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        var firstOffsets = new Dictionary<TopicPartition, long>();
        if (_interceptors is not null)
        {
            // An interceptor can return a result with other coordinates than the broker's record.
            foreach (BufferedBatchFillStart start in proof.FillStarts)
            {
                AddRewindOffset(proof, firstOffsets, start.Partition, start.Offset, start.FetchGeneration);
            }
        }
        else
        {
            foreach (ConsumeResult<TKey, TValue> record in batch)
            {
                if (!record.IsPartitionEof)
                {
                    AddRewindOffset(
                        proof,
                        firstOffsets,
                        new TopicPartition(record.Topic, record.Partition),
                        record.Offset,
                        record.ResolveFetchGeneration());
                }
            }
        }

        // Bring the positions up to date with every delivered record before they are compared.
        FlushDeliveredPositions(_pendingFetches, firstOffsets.Keys);
        FlushDeliveredPositions(_pausedPendingFetches, firstOffsets.Keys);

        var rewinds = new HashSet<TopicPartition>();
        foreach ((TopicPartition partition, long firstOffset) in firstOffsets)
        {
            // A log truncation can already have moved the position to or below the first record.
            if (!_positions.TryGetValue(partition, out long position) || position > firstOffset)
            {
                rewinds.Add(partition);
            }
        }

        if (rewinds.Count == 0)
        {
            return;
        }

        // A truncation that is staged but not applied yet still bounds the rewound position.
        ClearFetchBufferForRewindLocked(rewinds, preserveDivergingEpochResets: true);
        foreach (TopicPartition partition in rewinds)
        {
            long firstOffset = firstOffsets[partition];
            ClearLastConsumedLeaderEpoch(partition);
            _positions[partition] = firstOffset;
            SetFetchPosition(partition, firstOffset);
            _eofEmitted.TryRemove(partition, out _);
        }
    }

    private void AddRewindOffset(
        BufferedBatchProof proof,
        Dictionary<TopicPartition, long> firstOffsets,
        TopicPartition partition,
        long offset,
        long fetchGeneration)
    {
        if (!IsCurrentlyAssigned(partition) || proof.WasPositionReplacedSince(partition, fetchGeneration))
        {
            return;
        }

        if (!firstOffsets.TryGetValue(partition, out long firstOffset) || offset < firstOffset)
        {
            firstOffsets[partition] = offset;
        }
    }

    /// <summary>
    /// Keeps the broker coordinates of the first record that each fetch adds to a batch. Called per
    /// record, but only with interceptors, and adds at most one entry per fetch and batch.
    /// </summary>
    private void TrackInterceptedFillStart(PendingFetchData pending, long offset)
    {
        if (_bufferedBatchProof is { Active: true, FillStartTracked: false } proof)
        {
            proof.TrackFillStart(pending, offset);
        }
    }

    private void FlushDeliveredPositions(Queue<PendingFetchData> fetches, IReadOnlyCollection<TopicPartition> partitions)
    {
        foreach (PendingFetchData pending in fetches)
        {
            if (pending.LastYieldedOffset >= 0 && partitions.Contains(pending.TopicPartition))
            {
                FlushConsumedPositions(pending);
            }
        }
    }

    /// <summary>
    /// Discards the partitions' fetched records for a rewind to a record that was not delivered.
    /// Unlike a seek, this keeps the returned batches of earlier streams for an explicit commit:
    /// they are all below the rewound position.
    /// </summary>
    private void ClearFetchBufferForRewindLocked(
        HashSet<TopicPartition> partitions,
        bool preserveDivergingEpochResets = false)
    {
        BufferedBatchProof? proof = _bufferedBatchProof;
        if (proof is not null)
        {
            proof.KeepCommitPositions = true;
        }

        try
        {
            ClearFetchBufferForPartitions(partitions, preserveDivergingEpochResets: preserveDivergingEpochResets);
        }
        finally
        {
            if (proof is not null)
            {
                proof.KeepCommitPositions = false;
            }
        }
    }

    /// <summary>
    /// Records that a seek, an assignment or ownership change, or a topic recreation decides where
    /// the partition continues, so a failed fill does not rewind to a record read before it.
    /// Control plane.
    /// </summary>
    private void MarkBufferedBatchPositionReplaced(TopicPartition partition)
    {
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            if (_bufferedBatchProof is { Active: true } proof)
            {
                proof.MarkPositionReplaced(partition);
            }
        }
    }

    private bool BeginBufferedBatchFetch(PendingFetchData pending)
    {
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            if (_bufferedBatchProof is { Active: true } proof)
            {
                proof.Pending = pending;
                proof.HeaderGeneration = pending.HeaderGeneration;
                proof.FillStartTracked = false;
                return proof.Positions.ContainsKey(pending.TopicPartition)
                    || HasUnprovenCommitPosition(proof, pending.TopicPartition);
            }

            return false;
        }
    }

    // Called at fetch boundaries and explicit batch boundaries, never per record.
    private bool CaptureBufferedBatchPosition(PendingFetchData pending)
    {
        if (_bufferedBatchProof is not { Active: true } proof || EagerOffsetStore)
        {
            return false;
        }

        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            // A rejected-only prefix has no application work to prove. Do not defer
            // it unless an earlier fetch or stream left this partition in doubt.
            if (pending.ProvenOffset == pending.LastYieldedOffset
                && !proof.Positions.ContainsKey(pending.TopicPartition)
                && !HasUnprovenCommitPosition(proof, pending.TopicPartition))
            {
                return false;
            }

            CaptureBufferedBatchPositionLocked(proof, pending);
        }

        return true;
    }

    private void CaptureBufferedBatchPositionLocked(BufferedBatchProof proof, PendingFetchData pending)
    {
        if (ReferenceEquals(proof.Pending, pending)
            && pending.TryGetFetchGeneration(proof.HeaderGeneration, out _, out long ownership)
            && !HasPendingFetchClear(pending.TopicPartition)
            && TryGetConsumedPosition(pending, out TopicPartition partition, out long nextOffset, out int leaderEpoch))
        {
            proof.Positions[partition] = new BufferedBatchPosition(
                nextOffset, leaderEpoch, ownership, pending, proof.HeaderGeneration);
        }
    }

    private void ProveBufferedBatch(bool includePreviousStreams = false)
    {
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            if (_bufferedBatchProof is not { } proof)
            {
                return;
            }

            // The core is suspended at the batch boundary. Released fetches have
            // already contributed snapshots; capture the remaining live fetch now.
            if (proof.Active && proof.Pending is { } pending)
            {
                CaptureBufferedBatchPositionLocked(proof, pending);
            }

            if (_options.EnableAutoOffsetStore)
            {
                if (includePreviousStreams)
                {
                    StoreBufferedBatchPositions(proof.CommitPositions, preserveNewerOffsets: true);
                }

                StoreBufferedBatchPositions(proof.Positions);
            }

            proof.Positions.Clear();
            if (includePreviousStreams)
            {
                proof.CommitPositions.Clear();
            }
        }
    }

    private bool HasUnprovenCommitPosition(BufferedBatchProof proof, TopicPartition partition)
    {
        if (!proof.CommitPositions.TryGetValue(partition, out BufferedBatchPosition position))
        {
            return false;
        }

        if (!IsBufferedBatchPositionStored(partition, position))
        {
            return true;
        }

        proof.CommitPositions.Remove(partition);
        return false;
    }

    private bool IsBufferedBatchPositionStored(TopicPartition partition, BufferedBatchPosition position)
    {
        if (!_storedOffsetSlots.TryGetValue(partition, out StoredOffsetSlot? slot))
        {
            return false;
        }

        slot.TryReadDirty(out long storedOwnership, out long storedOffset, out _);
        long ownership = IsGroupManagedSubscription() ? position.Ownership : 0;
        return storedOwnership == ownership && storedOffset >= position.NextOffset;
    }

    private void StoreBufferedBatchPositions(Dictionary<TopicPartition, BufferedBatchPosition> positions,
        bool preserveNewerOffsets = false)
    {
        foreach ((TopicPartition partition, BufferedBatchPosition position) in positions)
        {
            if (HasPendingFetchClear(partition) || !IsCurrentlyAssigned(partition))
            {
                continue;
            }
            // Another stream may already have proven a later offset. An explicit
            // commit must not replace that progress with an abandoned checkpoint.
            if (preserveNewerOffsets && IsBufferedBatchPositionStored(partition, position))
            {
                continue;
            }

            StoreOffsetCore(partition, IsGroupManagedSubscription() ? position.Ownership : 0,
                position.NextOffset, position.LeaderEpoch);
            if (position.Pending.TryGetFetchGeneration(position.HeaderGeneration, out _))
            {
                position.Pending.MarkYieldedProcessed();
            }
        }
    }

    private readonly record struct BufferedBatchPosition(
        long NextOffset, int LeaderEpoch, long Ownership, PendingFetchData Pending, int HeaderGeneration);

    private readonly record struct BufferedBatchFillStart(TopicPartition Partition, long Offset, long FetchGeneration);

    private sealed class BufferedBatchProof
    {
        public bool Active = true;
        public PendingFetchData? Pending;
        public int HeaderGeneration;
        public bool KeepCommitPositions;

        // Used only with interceptors, by the thread that reads records. The list is reused.
        public bool FillStartTracked;
        public readonly List<BufferedBatchFillStart> FillStarts = [];

        // Fetch generations are ordered, so they tell whether a record was read before or after
        // its partition's position was replaced. Only control-plane operations write these.
        private readonly Dictionary<TopicPartition, long> _replacedPositions = new();
        private long _allPositionsReplaced;

        public Dictionary<TopicPartition, BufferedBatchPosition> Positions
        {
            get;
        } = new();
        public Dictionary<TopicPartition, BufferedBatchPosition> CommitPositions
        {
            get;
        } = new();

        public void PreserveForExplicitCommit()
        {
            foreach ((TopicPartition partition, BufferedBatchPosition position) in Positions)
            {
                CommitPositions[partition] = position;
            }

            Positions.Clear();
            Pending = null;
        }

        public void TrackFillStart(PendingFetchData pending, long offset)
        {
            pending.TryGetFetchGeneration(pending.HeaderGeneration, out long fetchGeneration);
            FillStarts.Add(new BufferedBatchFillStart(pending.TopicPartition, offset, fetchGeneration));
            FillStartTracked = true;
        }

        public void ClearFillStarts()
        {
            FillStarts.Clear();
            FillStartTracked = false;
        }

        public void MarkPositionReplaced(TopicPartition partition)
        {
            _replacedPositions[partition] = PendingFetchData.NextFetchGeneration();
        }

        public void MarkAllPositionsReplaced()
        {
            _allPositionsReplaced = PendingFetchData.NextFetchGeneration();
        }

        public void ClearReplacedPositions()
        {
            _replacedPositions.Clear();
            _allPositionsReplaced = 0;
        }

        // Generation 0 (unknown) is older than any replacement.
        public bool WasPositionReplacedSince(TopicPartition partition, long fetchGeneration)
        {
            return fetchGeneration < _allPositionsReplaced
                || (_replacedPositions.TryGetValue(partition, out long replaced) && fetchGeneration < replaced);
        }

        public void Invalidate(TopicPartition partition)
        {
            Positions.Remove(partition);
            if (!KeepCommitPositions)
            {
                CommitPositions.Remove(partition);
            }

            if (Pending is { } pending && pending.TopicPartition.Equals(partition))
            {
                Pending = null;
            }
        }

        public void InvalidateAll()
        {
            Positions.Clear();
            CommitPositions.Clear();
            Pending = null;
            MarkAllPositionsReplaced();
        }
    }
}
