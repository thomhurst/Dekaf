namespace Dekaf.Consumer;

/// <summary>
/// The records of one active batch that its handler marked as processed before returning.
/// Reused for every batch of a worker. The coordinator opens it before it calls the handler and closes
/// it when the handler completes; handler threads mark records in between, so a mark that arrives
/// too late never touches the next batch's reused storage.
/// </summary>
/// <remarks>
/// Lock this instance for every access to the marks while it is open. After <see cref="Close"/> only the
/// coordinator uses them. The first mark claims the batch atomically, so a batch whose handler marks
/// nothing opens and closes without the lock, and nothing here runs per record.
/// </remarks>
internal sealed class PartitionBatchMarks<TKey, TValue>(
    TopicPartition partition,
    PartitionRecordBatch<TKey, TValue> batch,
    AutomaticPartitionProgress progress)
{
    private const int Closed = 0;
    private const int Opened = 1;
    // A handler thread claimed the batch for marking, so closing it must take the lock.
    private const int Marking = 2;

    private readonly IPartitionBatchDelivery? _delivery = batch.Delivery;
    private bool[] _marked = [];
    // Marked records the coordinator has not unlinked yet, so it never scans the batch for them.
    private int[] _pending = [];
    private int _pendingCount;
    private int _state;
    // The first record this batch has not published as contiguous progress.
    private int _next;
    private long _recordsBefore;

    /// <summary>How many records of the batch the handler marked.</summary>
    internal int Count
    {
        get; private set;
    }

    /// <summary>Accepts marks for a filled batch.</summary>
    /// <param name="recordsBefore">
    /// How many records the lane delivered before this batch. Ignored when the batch has a delivery source.
    /// </param>
    internal void Open(long recordsBefore = 0)
    {
        _recordsBefore = recordsBefore;
        Volatile.Write(ref _state, Opened);
    }

    /// <summary>Stops accepting marks. Returns whether the handler marked any record.</summary>
    internal bool Close()
    {
        // Only a handler thread changes an open batch, and only to claim it for marking.
        if (Interlocked.CompareExchange(ref _state, Closed, Opened) != Marking)
        {
            return false;
        }

        lock (this)
        {
            Volatile.Write(ref _state, Closed);
            return Count != 0;
        }
    }

    /// <summary>Whether the handler marked this record. Call only after <see cref="Close"/>.</summary>
    internal bool IsMarked(int index)
    {
        return _marked[index];
    }

    /// <summary>Forgets a closed batch's marks.</summary>
    internal void Reset()
    {
        _next = 0;
        _pendingCount = 0;
        if (Count != 0)
        {
            Array.Clear(_marked, 0, _marked.Length);
            Count = 0;
        }
    }

    /// <summary>Takes the records marked since the last call. Hold the lock while using the result.</summary>
    internal ReadOnlySpan<int> TakePending()
    {
        int count = _pendingCount;
        _pendingCount = 0;
        return _pending.AsSpan(0, count);
    }

    internal void MarkProcessed(in ConsumeResult<TKey, TValue> message)
    {
        if (message.Partition != partition.Partition || message.Topic != partition.Topic)
        {
            throw new InvalidOperationException("Cannot mark a message from another partition or processing epoch as processed.");
        }

        if (message.IsPartitionEof)
        {
            return;
        }

        lock (this)
        {
            // The handler already returned, which completed the record or gave it up.
            if (Volatile.Read(ref _state) != Marking
                && Interlocked.CompareExchange(ref _state, Marking, Opened) != Opened)
            {
                return;
            }

            int index = Find(message.Offset);
            if (index < 0)
            {
                return;
            }

            if (batch.At(index).FetchGeneration != message.FetchGeneration)
            {
                throw new InvalidOperationException("Cannot mark a message from another partition or processing epoch as processed.");
            }

            if (_marked.Length < batch.Count)
            {
                Array.Resize(ref _marked, batch.Count);
            }

            if (_marked[index])
            {
                return;
            }

            _marked[index] = true;
            Count++;
            progress.RecordMarked(message.Offset);
            PublishContiguous();

            if (_delivery is { TracksMarks: true })
            {
                if (_pending.Length < batch.Count)
                {
                    Array.Resize(ref _pending, batch.Count);
                }

                _pending[_pendingCount++] = index;
                _delivery.OnMarked();
            }
        }
    }

    // Publishes on the caller's thread, so a commit requested right after the mark covers it.
    private void PublishContiguous()
    {
        long completed = progress.CompletedOffset;
        long frontier = -1;
        int epoch = -1;
        for (; _next < batch.Count; _next++)
        {
            ref readonly ConsumeResult<TKey, TValue> record = ref batch.At(_next);
            if (record.IsPartitionEof)
            {
                continue;
            }

            if (!_marked[_next])
            {
                break;
            }

            if (_delivery is not null)
            {
                _delivery.GetPosition(_next, out long previousOffset, out long recordsBefore);
                // Another key's record between this one and the frontier is unfinished, or finished
                // without publishing yet. The coordinator publishes past it.
                if (previousOffset >= 0 && Math.Max(completed, frontier) <= previousOffset)
                {
                    break;
                }

                _recordsBefore = recordsBefore;
            }

            _recordsBefore++;
            frontier = record.Offset + 1;
            epoch = record.LeaderEpoch ?? -1;
        }

        if (frontier >= 0)
        {
            progress.Publish(frontier, epoch, _recordsBefore);
        }
    }

    private int Find(long offset)
    {
        // Handlers usually mark in order, so try the first record not yet published.
        if (_next < batch.Count && batch.At(_next).Offset == offset && !batch.At(_next).IsPartitionEof)
        {
            return _next;
        }

        // Offsets ascend. A partition EOF marker carries the offset of the next record, which follows
        // it, so the last entry at or below the offset is the record when the batch has it.
        int low = 0;
        int high = batch.Count;
        while (low < high)
        {
            int middle = (int)((uint)(low + high) >> 1);
            if (batch.At(middle).Offset <= offset)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        int found = low - 1;
        return found >= 0 && batch.At(found).Offset == offset && !batch.At(found).IsPartitionEof ? found : -1;
    }
}

/// <summary>
/// Describes where a batch's records sit in the partition's delivery order when other records can be
/// delivered between them. A batch without one directly follows every record completed before it.
/// </summary>
internal interface IPartitionBatchDelivery
{
    /// <summary>Whether the coordinator needs marks before the handler returns.</summary>
    bool TracksMarks
    {
        get;
    }

    /// <summary>
    /// Gets the offset of the record delivered before this one, or -1, and how many records were.
    /// Callable from any thread while the batch's handler is active.
    /// </summary>
    void GetPosition(int index, out long previousOffset, out long recordsBefore);

    /// <summary>Called with the batch's marks locked after a record was marked.</summary>
    void OnMarked();
}
