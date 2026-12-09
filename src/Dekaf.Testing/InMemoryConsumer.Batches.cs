using System.Runtime.CompilerServices;
using Dekaf.Consumer;
using Dekaf.Protocol.Records;

namespace Dekaf.Testing;

public sealed partial class InMemoryConsumer<TKey, TValue>
{
    private readonly record struct BatchSelection(
        TopicPartition Partition,
        long Position,
        long RepositionSequence,
        List<InMemoryRecord> Records);

    // A batch stays current only while its partition keeps the position it was selected at and
    // is not seeked, revoked or reassigned after selection, even back to the same offset. Each
    // reposition takes the next value of one increasing sequence; a partition with no entry
    // reads the last full reset.
    private readonly Dictionary<TopicPartition, long> _repositionVersions = [];

    private readonly record struct UnprovenBatch(
        BatchSelection Selection,
        object? Batch,
        long NextOffset,
        long CommittedOffset);

    // The batch being enumerated, or the enumerated progress of the last batch of a stream the
    // caller broke out of. Only an explicit CommitAsync vouches for it, as in the real consumer;
    // auto-commit and close never do. CommittedOffset is the progress an explicit commit already
    // vouched for while the batch was enumerated; the position reaches it when the stream ends.
    private UnprovenBatch? _unprovenBatch;

    // Set while a revocation reads the batch checkpoint, so the batch guard skips the assignment
    // check: that check refreshes the assignment, which would revoke the partition again.
    private bool _readingDepartingCheckpoint;
    private TopicPartition? _lastBatchPartition;
    private long _repositionSequence;
    private long _repositionResetVersion;

    public async IAsyncEnumerable<ConsumeBatch<TKey, TValue>> ConsumeBatchAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_requiresAsyncDeserialization)
        {
            throw new NotSupportedException(
                "ConsumeBatchAsync does not support asynchronous deserializers because batch records " +
                "are deserialized during synchronous iteration. Use ConsumeAsync or ConsumeOneAsync, " +
                "or configure synchronous IDeserializer implementations.");
        }

        ResumeFetching();
        while (!cancellationToken.IsCancellationRequested)
        {
            BatchSelection selection = await WaitForBatchAsync(cancellationToken).ConfigureAwait(false);
            PendingFetchData pending = CreatePendingFetch(selection);
            ConsumeBatch<TKey, TValue>? batch = null;
            try
            {
                batch = new ConsumeBatch<TKey, TValue>(
                    pending,
                    _keyDeserializer,
                    _valueDeserializer,
                    CreateBatchIterationGuard(selection),
                    CreateBatchOffsetStore());
                SetUnprovenBatch(selection, batch);
                yield return batch;
                // Requesting the next batch proves only the records enumerated from this one. A batch
                // that was not enumerated has no checkpoint, so its records are redelivered.
                ClearUnprovenBatch(batch);
                if (batch.TryGetNextOffset(out TopicPartitionOffset checkpoint))
                {
                    CompleteBatch(selection, checkpoint.Offset);
                }
            }
            finally
            {
                RetainUnprovenBatch(batch);
                pending.EndCheckpointWindow(batch);
                pending.Dispose();
            }
        }
    }

    public async IAsyncEnumerable<ConsumeRawBatch> ConsumeRawBatchAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ResumeFetching();
        while (!cancellationToken.IsCancellationRequested)
        {
            BatchSelection selection = await WaitForBatchAsync(cancellationToken).ConfigureAwait(false);
            PendingFetchData pending = CreatePendingFetch(selection);
            ConsumeRawBatch? batch = null;
            try
            {
                batch = new ConsumeRawBatch(
                    pending,
                    CreateBatchIterationGuard(selection),
                    CreateBatchOffsetStore());
                SetUnprovenBatch(selection, batch);
                yield return batch;
                ClearUnprovenBatch(batch);
                if (batch.TryGetNextOffset(out TopicPartitionOffset checkpoint))
                {
                    CompleteBatch(selection, checkpoint.Offset);
                }
            }
            finally
            {
                RetainUnprovenBatch(batch);
                pending.EndCheckpointWindow(batch);
                pending.Dispose();
            }
        }
    }

    private async ValueTask<BatchSelection> WaitForBatchAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            // Observe the wake signal before checking, so a change after the check is not missed.
            Task recordsChanged = _cluster.ObserveRecordsChanged();
            if (_rebalanceListener is { } listener)
            {
                await DeliverRebalanceEventsAsync(listener, cancellationToken).ConfigureAwait(false);
            }

            if (TrySelectBatch(out BatchSelection selection, out bool rebalancePending))
            {
                if (!HasPotentialConsumerFault())
                {
                    return selection;
                }

                await ApplyBatchFaultAsync(KafkaFaultOperation.Fetch, selection.Partition, cancellationToken)
                    .ConfigureAwait(false);
                await ApplyBatchFaultAsync(KafkaFaultOperation.Consume, selection.Partition, cancellationToken)
                    .ConfigureAwait(false);
                if (IsBatchSelectionCurrent(selection))
                {
                    return selection;
                }

                continue;
            }

            if (rebalancePending)
            {
                continue;
            }

            await recordsChanged.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask ApplyBatchFaultAsync(
        KafkaFaultOperation operation,
        TopicPartition partition,
        CancellationToken cancellationToken)
    {
        var scope = new KafkaFaultScope(operation, partition.Topic, partition.Partition, _groupId);
        if (!HasMatchingFault(scope))
        {
            return;
        }

        await _cluster.FaultPlan.ApplyAsync(scope, cancellationToken).ConfigureAwait(false);
        ThrowIfDisposed();
    }

    /// <summary>
    /// Selects the first unpaused assigned partition with a readable record, like
    /// <see cref="ConsumeOneAsync"/>, and collects every record readable from its position.
    /// </summary>
    private bool TrySelectBatch(out BatchSelection selection, out bool rebalancePending)
    {
        // Read before selecting, so a reposition that races the selection invalidates the batch.
        long repositionSequence;
        TopicPartition? lastBatchPartition;
        lock (_gate)
        {
            repositionSequence = _repositionSequence;
            lastBatchPartition = _lastBatchPartition;
        }

        bool previousRecordProven = false;
        if (!TrySelectRecordWithVersion(
                ref previousRecordProven,
                capturedProof: null,
                out TopicPartition partition,
                out InMemoryRecord first,
                out long position,
                out _,
                out rebalancePending,
                lastBatchPartition))
        {
            selection = default;
            return false;
        }

        lock (_gate)
        {
            _lastBatchPartition = partition;
        }

        var records = new List<InMemoryRecord> { first };
        _cluster.ReadRecordsFrom(partition, first.Offset + 1, _options.IsolationLevel, _borrowStoredRecords, records);
        TrimToFetchEndOffset(partition, records);

        selection = new BatchSelection(partition, position, repositionSequence, records);
        return true;
    }

    private static PendingFetchData CreatePendingFetch(BatchSelection selection)
    {
        List<InMemoryRecord> records = selection.Records;
        var recordBatches = new List<RecordBatch>(1);
        int start = 0;
        for (int index = 1; index <= records.Count; index++)
        {
            if (index == records.Count || !CanShareRecordBatch(records[start], records[index]))
            {
                recordBatches.Add(CreateRecordBatch(records, start, index - start));
                start = index;
            }
        }

        var pending = PendingFetchData.Create(selection.Partition.Topic, selection.Partition.Partition, recordBatches);
        pending.EagerParseAll();
        return pending;
    }

    // A record batch has one timestamp type, and all records of a LogAppendTime batch have the same timestamp.
    private static bool CanShareRecordBatch(InMemoryRecord first, InMemoryRecord next)
    {
        return first.TimestampType == next.TimestampType &&
            (first.TimestampType != TimestampType.LogAppendTime || first.TimestampMs == next.TimestampMs);
    }

    private static RecordBatch CreateRecordBatch(List<InMemoryRecord> records, int start, int count)
    {
        InMemoryRecord first = records[start];
        long maxTimestamp = first.TimestampMs;
        var kafkaRecords = new Record[count];
        for (int index = 0; index < count; index++)
        {
            InMemoryRecord record = records[start + index];
            Serialization.Header[]? headers = record.Headers.Count == 0 ? null : record.Headers.ToArray();
            maxTimestamp = Math.Max(maxTimestamp, record.TimestampMs);
            kafkaRecords[index] = new Record
            {
                OffsetDelta = checked((int)(record.Offset - first.Offset)),
                TimestampDelta = record.TimestampMs - first.TimestampMs,
                Key = record.Key,
                Value = record.Value,
                IsKeyNull = record.IsKeyNull,
                IsValueNull = record.IsValueNull,
                Headers = headers,
                HeaderCount = headers?.Length ?? 0
            };
        }

        var recordBatch = RecordBatch.RentFromPool();
        recordBatch.BaseOffset = first.Offset;
        recordBatch.BaseTimestamp = first.TimestampMs;
        recordBatch.MaxTimestamp = maxTimestamp;
        recordBatch.LastOffsetDelta = kafkaRecords[^1].OffsetDelta;
        recordBatch.Attributes = first.TimestampType == TimestampType.LogAppendTime
            ? RecordBatchAttributes.TimestampTypeLogAppendTime
            : RecordBatchAttributes.None;
        recordBatch.Records = kafkaRecords;
        return recordBatch;
    }

    // Stops iteration once the partition is revoked or repositioned, and holds the rest of
    // the batch once it is paused, as the real consumer does.
    private BatchIterationGuard CreateBatchIterationGuard(BatchSelection selection)
    {
        return new(epoch: null, capturedVersion: 0, partition =>
        {
            lock (_gate)
            {
                if (_disposed || !_readingDepartingCheckpoint && !IsBatchSelectionCurrentUnderLock(selection))
                {
                    return BatchIterationStatus.Stopped;
                }

                return _paused.Contains(partition)
                    ? BatchIterationStatus.Paused
                    : BatchIterationStatus.Continue;
            }
        });
    }

    private Action<TopicPartition, long, int>? CreateBatchOffsetStore()
    {
        if (!_options.EnableAutoOffsetStore || _options.OffsetStoreTiming != OffsetStoreTiming.OnDelivery)
        {
            return null;
        }

        return (partition, nextOffset, _) =>
        {
            lock (_gate)
            {
                if (!_disposed && GetCurrentAssignmentUnderLock().Contains(partition))
                {
                    StoreOffsetUnderLock(partition, nextOffset);
                }
            }
        };
    }

    /// <summary>
    /// Advances a proven batch's partition to the next unprocessed offset.
    /// </summary>
    private void CompleteBatch(BatchSelection selection, long nextOffset)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (AdvanceBatchUnderLock(selection, nextOffset) &&
                _options.OffsetCommitMode == OffsetCommitMode.Auto)
            {
                CommitStoredOffsets();
            }
        }
    }

    private bool AdvanceBatchUnderLock(BatchSelection selection, long nextOffset, bool storeOffset = true)
    {
        if (!IsBatchSelectionCurrentUnderLock(selection) ||
            _pendingAutoCommitAdvancements is not null &&
            _pendingAutoCommitAdvancements.ContainsKey(selection.Partition))
        {
            return false;
        }

        _positions[selection.Partition] = nextOffset;
        if (storeOffset && _options.EnableAutoOffsetStore)
        {
            StoreOffsetUnderLock(selection.Partition, nextOffset);
        }

        return true;
    }

    private void SetUnprovenBatch(BatchSelection selection, object batch)
    {
        lock (_gate)
        {
            _unprovenBatch = new UnprovenBatch(selection, batch, NextOffset: -1, CommittedOffset: -1);
        }
    }

    private void ClearUnprovenBatch(object batch)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_unprovenBatch?.Batch, batch))
            {
                _unprovenBatch = null;
            }
        }
    }

    /// <summary>
    /// Ends a batch whose stream stopped without requesting the next batch: advances to the
    /// progress an explicit commit already vouched for, and keeps any enumerated progress past it
    /// for a later explicit commit. Runs before its checkpoint window closes.
    /// </summary>
    private void RetainUnprovenBatch(object? batch)
    {
        if (batch is null)
        {
            return;
        }

        lock (_gate)
        {
            if (_unprovenBatch is not { } unproven || !ReferenceEquals(unproven.Batch, batch))
            {
                return;
            }

            _unprovenBatch = null;
            // Read the checkpoint first: advancing the position stops the batch.
            bool hasCheckpoint = TryGetBatchCheckpoint(batch, out long nextOffset);
            BatchSelection selection = unproven.Selection;
            if (unproven.CommittedOffset >= 0)
            {
                // The commit already stored this offset, and OnDelivery may have stored a later one.
                if (!AdvanceBatchUnderLock(selection, unproven.CommittedOffset, storeOffset: false))
                {
                    return;
                }

                selection = selection with
                {
                    Position = unproven.CommittedOffset
                };
            }

            // Only the checkpoint is kept, not the batch's records.
            if (hasCheckpoint && nextOffset > selection.Position)
            {
                _unprovenBatch = new UnprovenBatch(
                    selection with
                    {
                        Records = []
                    },
                    Batch: null,
                    nextOffset,
                    CommittedOffset: -1);
            }
        }
    }

    /// <summary>
    /// Explicit commit staging: the caller vouches for every record enumerated from the current
    /// batch, or from the last batch of a stream it broke out of.
    /// </summary>
    private void StageUnprovenBatchUnderLock()
    {
        if (_unprovenBatch is not { } unproven)
        {
            return;
        }

        if (unproven.Batch is { } active)
        {
            // Still being enumerated: requesting the next batch or ending the stream advances
            // the position.
            if (_options.EnableAutoOffsetStore &&
                IsBatchSelectionCurrentUnderLock(unproven.Selection) &&
                TryGetBatchCheckpoint(active, out long nextOffset))
            {
                StoreOffsetUnderLock(unproven.Selection.Partition, nextOffset);
                _unprovenBatch = unproven with
                {
                    CommittedOffset = nextOffset
                };
            }

            return;
        }

        _unprovenBatch = null;
        _ = AdvanceBatchUnderLock(unproven.Selection, unproven.NextOffset);
    }

    /// <summary>
    /// The enumerated batch progress an explicit commit would vouch for on a partition that is
    /// being revoked, as <see cref="StageUnprovenBatchUnderLock"/> does. Skips the assignment
    /// check because the caller is revoking the partition.
    /// </summary>
    private bool TryGetDepartingBatchCheckpointUnderLock(TopicPartition partition, out long nextOffset)
    {
        nextOffset = -1;
        if (_unprovenBatch is not { } unproven ||
            !unproven.Selection.Partition.Equals(partition) ||
            !_positions.TryGetValue(partition, out long position) ||
            position != unproven.Selection.Position ||
            GetRepositionVersionUnderLock(partition) > unproven.Selection.RepositionSequence)
        {
            return false;
        }

        if (unproven.Batch is { } active)
        {
            _readingDepartingCheckpoint = true;
            try
            {
                return TryGetBatchCheckpoint(active, out nextOffset);
            }
            finally
            {
                _readingDepartingCheckpoint = false;
            }
        }

        nextOffset = unproven.NextOffset;
        return true;
    }

    private static bool TryGetBatchCheckpoint(object batch, out long nextOffset)
    {
        TopicPartitionOffset checkpoint;
        bool captured = batch switch
        {
            ConsumeBatch<TKey, TValue> typed => typed.TryGetNextOffset(out checkpoint),
            ConsumeRawBatch raw => raw.TryGetNextOffset(out checkpoint),
            _ => throw new InvalidOperationException("Unexpected batch type.")
        };
        nextOffset = captured ? checkpoint.Offset : -1;
        return captured;
    }

    private bool IsBatchSelectionCurrent(BatchSelection selection)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return IsBatchSelectionCurrentUnderLock(selection);
        }
    }

    private bool IsBatchSelectionCurrentUnderLock(BatchSelection selection)
    {
        return GetCurrentAssignmentUnderLock().Contains(selection.Partition) &&
        _positions.TryGetValue(selection.Partition, out long position) &&
        position == selection.Position &&
        GetRepositionVersionUnderLock(selection.Partition) <= selection.RepositionSequence;
    }

    private void MarkRepositionedUnderLock(TopicPartition partition)
    {
        DiscardBufferedBatchUnderLock(partition);
        _unresolvedSeeks.Remove(partition);
        InvalidateFetchedRecordsUnderLock(partition);
    }

    private void InvalidateFetchedRecordsUnderLock(TopicPartition partition)
    {
        _repositionVersions[partition] = ++_repositionSequence;
        // A real consumer drops the partition's fetched records here, and stays stopped.
        _fetchEndOffsets?.Remove(partition);
    }

    private void MarkAllRepositionedUnderLock()
    {
        DiscardBufferedBatchesUnderLock();
        _unresolvedSeeks.Clear();
        _repositionVersions.Clear();
        _repositionResetVersion = ++_repositionSequence;
        _fetchEndOffsets?.Clear();
    }

    private long GetRepositionVersionUnderLock(TopicPartition partition)
    {
        return _repositionVersions.TryGetValue(partition, out long version) ? version : _repositionResetVersion;
    }
}
