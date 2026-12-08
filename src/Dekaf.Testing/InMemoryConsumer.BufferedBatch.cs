using System.Runtime.CompilerServices;
using Dekaf.Consumer;

namespace Dekaf.Testing;

public sealed partial class InMemoryConsumer<TKey, TValue>
{
    // The active ConsumeAsync().Batch(n) stream. While it is set, delivered records are tracked here
    // instead of as the record in doubt, because reading on to fill a batch proves nothing.
    private BufferedBatch? _bufferedBatch;

    // Next offsets of returned batches whose stream ended without requesting another batch. Only an
    // explicit CommitAsync vouches for them, as in the real consumer; auto-commit and close never do.
    private readonly Dictionary<TopicPartition, long> _abandonedBatchOffsets = [];

    private async IAsyncEnumerable<IReadOnlyList<ConsumeResult<TKey, TValue>>> ConsumeBufferedBatchesAsync(
        int batchSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffered = new BufferedBatch();
        lock (_gate)
        {
            if (_bufferedBatch is not null)
            {
                throw new InvalidOperationException("Only one buffered batch stream can be active on a consumer.");
            }

            _bufferedBatch = buffered;
        }

        try
        {
            var batch = new List<ConsumeResult<TKey, TValue>>(batchSize);
            await foreach (ConsumeResult<TKey, TValue> record in ConsumeCoreAsync(cancellationToken).ConfigureAwait(false))
            {
                batch.Add(record);
                if (batch.Count < batchSize)
                {
                    continue;
                }

                MarkBufferedBatchReturned(buffered);
                yield return batch;
                await ProveBufferedBatchAsync(buffered).ConfigureAwait(false);
                batch = new List<ConsumeResult<TKey, TValue>>(batchSize);
            }

            if (batch.Count > 0)
            {
                MarkBufferedBatchReturned(buffered);
                yield return batch;
                await ProveBufferedBatchAsync(buffered).ConfigureAwait(false);
            }
        }
        finally
        {
            EndBufferedBatch(buffered);
        }
    }

    private void MarkBufferedBatchReturned(BufferedBatch buffered)
    {
        lock (_gate)
        {
            buffered.Returned = true;
        }
    }

    /// <summary>
    /// Stages the returned batch, and commits it under Auto mode. The caller asked for the next batch,
    /// so the offsets stay staged if an injected commit fault fails, as in the real consumer.
    /// </summary>
    private async ValueTask ProveBufferedBatchAsync(BufferedBatch buffered)
    {
        CapturedCommitOffsets capturedCommit;
        ValueTask commitFaultApplication;
        lock (_gate)
        {
            // The handler can close the consumer; the record stream reports that when it resumes.
            if (_disposed)
            {
                return;
            }

            // Drops the records of partitions that were revoked while the batch was processed.
            _ = GetCurrentAssignmentUnderLock();
            StoreReturnedBatchUnderLock(buffered);
            buffered.Returned = false;
            capturedCommit = CaptureStoredAutoCommitOffsetsUnderLock(
                CancellationToken.None,
                out commitFaultApplication);
        }

        await commitFaultApplication.ConfigureAwait(false);
        lock (_gate)
        {
            ThrowIfDisposed();
            CommitCapturedOffsetsUnderLock(in capturedCommit);
        }
    }

    private void EndBufferedBatch(BufferedBatch buffered)
    {
        lock (_gate)
        {
            _bufferedBatch = null;
            if (_disposed)
            {
                return;
            }

            foreach ((TopicPartition partition, BufferedBatchRange range) in buffered.Ranges)
            {
                if (buffered.Returned)
                {
                    _abandonedBatchOffsets[partition] = range.NextOffset;
                }
                else if (_positions.TryGetValue(partition, out long position) && position > range.FirstOffset)
                {
                    // The application never received these records, so neither an explicit commit
                    // nor a later read may pass them.
                    _positions[partition] = range.FirstOffset;
                    InvalidateFetchedRecordsUnderLock(partition);
                }
            }
        }

        _cluster.SignalRecordsChanged();
    }

    /// <summary>
    /// Explicit commit staging: the caller vouches for every returned batch, including those of
    /// streams it left, but not for records of a batch that is still being filled.
    /// </summary>
    private void StageBufferedBatchesUnderLock()
    {
        if (_abandonedBatchOffsets.Count != 0)
        {
            KeyValuePair<TopicPartition, long>[] abandoned = [.. _abandonedBatchOffsets];
            _abandonedBatchOffsets.Clear();
            if (_options.EnableAutoOffsetStore)
            {
                foreach ((TopicPartition partition, long nextOffset) in abandoned)
                {
                    StoreOffsetUnderLock(partition, nextOffset);
                }
            }
        }

        if (_bufferedBatch is { Returned: true } buffered)
        {
            StoreReturnedBatchUnderLock(buffered);
        }
    }

    private void StoreReturnedBatchUnderLock(BufferedBatch buffered)
    {
        if (_options.EnableAutoOffsetStore)
        {
            foreach ((TopicPartition partition, BufferedBatchRange range) in buffered.Ranges)
            {
                StoreOffsetUnderLock(partition, range.NextOffset);
            }
        }

        buffered.Ranges.Clear();
    }

    /// <summary>
    /// Stores an offset reached by skipping unreadable records, such as transaction markers. It must
    /// not pass a batch of the partition that is not proven processed, so it extends that batch instead.
    /// </summary>
    private void StoreSkippedOffsetUnderLock(TopicPartition partition, long nextOffset)
    {
        if (_bufferedBatch is { } buffered && buffered.Ranges.TryGetValue(partition, out BufferedBatchRange range))
        {
            buffered.Ranges[partition] = range with
            {
                NextOffset = nextOffset
            };
        }
        else if (_abandonedBatchOffsets.ContainsKey(partition))
        {
            _abandonedBatchOffsets[partition] = nextOffset;
        }
        else
        {
            StoreOffsetUnderLock(partition, nextOffset);
        }
    }

    /// <summary>
    /// The returned batch progress an explicit commit would vouch for on a partition that is being
    /// revoked, as <see cref="StageBufferedBatchesUnderLock"/> does.
    /// </summary>
    private bool TryGetReturnedBatchOffsetUnderLock(TopicPartition partition, out long nextOffset)
    {
        if (_bufferedBatch is { Returned: true } buffered &&
            buffered.Ranges.TryGetValue(partition, out BufferedBatchRange range))
        {
            nextOffset = range.NextOffset;
            return true;
        }

        return _abandonedBatchOffsets.TryGetValue(partition, out nextOffset);
    }

    /// <summary>A later stored offset covers an abandoned batch, which must not replace it.</summary>
    private void DropCoveredBatchOffsetUnderLock(TopicPartition partition, long storedOffset)
    {
        if (_abandonedBatchOffsets.TryGetValue(partition, out long nextOffset) && nextOffset <= storedOffset)
        {
            _abandonedBatchOffsets.Remove(partition);
        }
    }

    private void DiscardBufferedBatchUnderLock(TopicPartition partition)
    {
        _bufferedBatch?.Ranges.Remove(partition);
        _abandonedBatchOffsets.Remove(partition);
    }

    private void DiscardBufferedBatchesUnderLock()
    {
        _bufferedBatch?.Ranges.Clear();
        _abandonedBatchOffsets.Clear();
    }

    private void ThrowIfBufferedBatchActive()
    {
        lock (_gate)
        {
            if (_bufferedBatch is not null)
            {
                throw new InvalidOperationException("Cannot consume records while a buffered batch stream is active.");
            }
        }
    }

    private readonly record struct BufferedBatchRange(long FirstOffset, long NextOffset);

    private sealed class BufferedBatch
    {
        // False while the batch is being filled, true while the application has it.
        public bool Returned;

        public readonly Dictionary<TopicPartition, BufferedBatchRange> Ranges = [];

        public void Add(TopicPartition partition, long nextOffset)
        {
            long firstOffset = Ranges.TryGetValue(partition, out BufferedBatchRange range)
                ? range.FirstOffset
                : nextOffset - 1;
            Ranges[partition] = new BufferedBatchRange(firstOffset, nextOffset);
        }
    }
}
