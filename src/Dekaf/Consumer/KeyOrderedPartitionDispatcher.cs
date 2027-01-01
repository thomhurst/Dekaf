using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Dekaf.Internal;

namespace Dekaf.Consumer;

// Only RunAsync owns queues, key membership and commit progress. Handler callbacks
// publish completed workers to an intrusive stack and wake that single coordinator.
internal sealed partial class KeyOrderedPartitionDispatcher<TKey, TValue>
{
    private readonly PartitionProcessorContext<TKey, TValue> _context;
    private readonly Func<IReadOnlyList<ConsumeResult<TKey, TValue>>, CancellationToken, ValueTask> _processor;
    private PendingRecord[] _records;
    private readonly int _maxBufferedRecords;
    private readonly object _lanes;
    private readonly bool _hasBinaryKeyComparer;
    private object? _freeLanes;
    private readonly Queue<KeyLane> _readyLanes;
    private readonly Stack<Worker> _freeWorkers;
    private readonly int _maxWorkers;
    private readonly int _batchSize;
    private readonly BatchWaitQueue? _waiting;
    private readonly bool _automaticCompletion;
    private readonly bool _singleLane;
    private readonly bool _replayOnFailure;
    // Completion callbacks hold no dispatcher lock and may resume its sole reader
    // inline, avoiding another thread-pool hop after an asynchronous user handler.
    private readonly AsyncAutoResetSignal _signal = new(inlineContinuations: true);
    private readonly Action _inputReadyCallback;
    private ConfiguredValueTaskAwaitable<bool>.ConfiguredValueTaskAwaiter _inputAwaiter;
    private Worker? _completedWorkers;
    // Active workers whose batch handler marked records since the coordinator last looked.
    private Worker? _markedWorkers;
    private AutomaticPartitionProgress? _progress;
    private KeyOrderedReplay? _replay;
    // Consumer-wide limits. Records stay counted in the buffer budget until a worker takes them.
    private PartitionedBufferBudget? _budget;
    private HandlerSlotLimiter? _slots;
    private SlotWaiter? _slotWaiter;
    private CancellationToken _processingToken;
    private ExceptionDispatchInfo? _failure;
    private int _inputReady;
    private bool _inputPending;
    private bool _inputCompleted;
    private int _head = -1;
    private int _tail = -1;
    private int _freeRecord;
    private long _lastReadOffset = -1;
    private int _lastReadEpoch = -1;
    // Records read from the lane, excluding partition EOF markers.
    private long _readRecords;
    // Records whose handler succeeded, excluding partition EOF markers, in any order.
    private long _completedRecordTotal;
    private int _used;
    private int _activeWorkers;
    private int _laneCount;

    internal KeyOrderedPartitionDispatcher(
        PartitionProcessorContext<TKey, TValue> context,
        int maxBatchSize,
        int maxConcurrentHandlers,
        int maxBufferedRecords,
        Func<IReadOnlyList<ConsumeResult<TKey, TValue>>, CancellationToken, ValueTask> processor,
        IEqualityComparer<TKey>? keyComparer = null,
        bool automaticCompletion = false,
        TimeSpan maxBatchWait = default,
        bool partitionOrdered = false,
        bool replayOnFailure = false)
    {
        _context = context;
        _processor = processor;
        _maxBufferedRecords = maxBufferedRecords;
        int initialCapacity = Math.Min(maxBufferedRecords, 128);
        _records = new PendingRecord[initialCapacity];
        for (int index = 0; index < _records.Length; index++)
        {
            _records[index].Next = index + 1;
        }

        _records[_records.Length - 1].Next = -1;
        _maxWorkers = Math.Min(maxConcurrentHandlers, maxBufferedRecords);
        // A batch size is an upper bound. Divide reusable storage across workers so
        // multiplying the two user limits cannot allocate quadratic record storage.
        _batchSize = Math.Min(maxBatchSize, Math.Max(1, maxBufferedRecords / _maxWorkers));
        _singleLane = partitionOrdered || (_maxWorkers == 1 && _batchSize == 1);
        if (_batchSize > 1 && maxBatchWait > TimeSpan.Zero)
        {
            _waiting = new BatchWaitQueue(maxBatchWait);
        }

        if (UseCompactKeys)
        {
            CustomUncachedPartitionMessageKeyComparer<TKey>? comparer = keyComparer is not null && !_singleLane
                ? new CustomUncachedPartitionMessageKeyComparer<TKey>(keyComparer) : null;
            _lanes = new Dictionary<PartitionMessageKey<TKey>.Uncached, KeyLane>(initialCapacity, comparer);
        }
        else
        {
            IEqualityComparer<PartitionMessageKey<TKey>>? comparer = null;
            if (!_singleLane)
            {
                comparer = keyComparer is null
                    ? PartitionMessageKeyComparer<TKey>.Default
                    : new CustomPartitionMessageKeyComparer<TKey>(keyComparer);
            }

            _hasBinaryKeyComparer = comparer is BinaryPartitionMessageKeyComparer<TKey>;
            _lanes = new Dictionary<PartitionMessageKey<TKey>, KeyLane>(initialCapacity, comparer);
            _freeLanes = new Stack<KeyLane>(initialCapacity);
        }

        _readyLanes = new Queue<KeyLane>(initialCapacity);
        _freeWorkers = new Stack<Worker>(Math.Min(_maxWorkers, initialCapacity));
        _automaticCompletion = automaticCompletion;
        _replayOnFailure = replayOnFailure;
        _inputReadyCallback = InputReady;
    }

    internal int LaneCount => Volatile.Read(ref _laneCount);

    public async ValueTask RunAsync(CancellationToken cancellationToken)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _processingToken = stopping.Token;
        using CancellationTokenRegistration registration = _processingToken.UnsafeRegister(
            static state => ((AsyncAutoResetSignal)state!).Signal(), _signal);
        if (_automaticCompletion)
        {
            _progress = _context.EnableAutomaticCompletion();
            _replay = _context.Replay;
        }

        _budget = _context.DeferBufferRelease();
        _slots = _context.HandlerSlots;
        // A seek can mark the lane while this loop waits for a handler slot with no pending read.
        _context.RegisterDispatcher(_signal);
        bool flushWakeRegistered = false;

        try
        {
            while (true)
            {
                DrainCompletions();
                if (Volatile.Read(ref _markedWorkers) is not null)
                {
                    DrainMarks();
                }

                _failure?.Throw();
                _processingToken.ThrowIfCancellationRequested();
                FinishInputWait();

                if (!_inputPending && !_inputCompleted && _used < _maxBufferedRecords)
                {
                    while (_used < _maxBufferedRecords && _context.TryReadMessage(out ConsumeResult<TKey, TValue> record))
                    {
                        if (_replay is null)
                        {
                            Enqueue(in record);
                        }
                        else
                        {
                            ReadReplay(record);
                        }

                        // A continuously replenished input must not starve completed
                        // handlers or delay observing their failures until it empties.
                        if (Volatile.Read(ref _completedWorkers) is not null)
                        {
                            DrainCompletions();
                            _failure?.Throw();
                        }

                        // Nor may it hold back commits past records an active handler marked.
                        if (Volatile.Read(ref _markedWorkers) is not null)
                        {
                            DrainMarks();
                        }

                        _processingToken.ThrowIfCancellationRequested();
                        // A busy dispatcher cannot start another batch. Check deadlines
                        // after the next completion or before waiting for input.
                        if (_activeWorkers < _maxWorkers)
                        {
                            DispatchReadyLanes();
                            _failure?.Throw();
                        }
                    }

                    if (_used < _maxBufferedRecords)
                    {
                        BeginInputWait();
                        if (!_inputPending)
                        {
                            continue;
                        }
                    }
                }

                DispatchReadyLanes();
                _failure?.Throw();
                if (_inputCompleted && _used == 0)
                {
                    return;
                }

                // A seek stopped the lane: let in-flight handlers finish, dispatch nothing new.
                // The finally block releases the records still buffered here.
                if (_activeWorkers == 0 && !_inputPending && _context.IsDiscardingQueuedRecords)
                {
                    // Only forget an undispatched suffix. A later key may already have
                    // produced output above the first gap, which must still force an abort.
                    if (_head >= 0 && _records[_head].PreviousRecords == _completedRecordTotal)
                    {
                        _context.DiscardUndispatchedReads(_records[_head].PreviousOffset);
                    }

                    return;
                }

                // A deadline or slot grant can run a synchronous handler at capacity.
                // No channel read was armed, so resume input before sleeping again.
                if (!_inputPending && !_inputCompleted && _used < _maxBufferedRecords)
                {
                    continue;
                }

                int timeout = _waiting?.RemainingMilliseconds ?? Timeout.Infinite;
                if (timeout != Timeout.Infinite && !flushWakeRegistered)
                {
                    // Full batches need only input and worker wakes. Publish before
                    // rechecking so a concurrent drain or barrier cannot miss us.
                    _context.RegisterBatchFlushWake(_signal);
                    flushWakeRegistered = true;
                    if (_context.ShouldFlushBatches)
                    {
                        continue;
                    }
                }

                await _signal.WaitAsync(timeout).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            _failure ??= ExceptionDispatchInfo.Capture(exception);
        }
        finally
        {
            // The lane reports this failure only after every handler exits, so handlers
            // parked on StopRequestedToken must see it now. Not awaited: a callback may wait
            // for a handler that exits only on the cancellation below. The lane's StopAsync
            // awaits the same task within StopTimeout and observes a throwing callback.
            if (_failure is not null && _activeWorkers != 0)
            {
                _ = _context.RequestStopAsync();
            }

            try
            {
                if (_activeWorkers != 0 || _inputPending)
                {
                    await stopping.CancelAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                _failure ??= ExceptionDispatchInfo.Capture(exception);
            }
            // A cancelled handler still owns its batch until its actual completion.
            // Observe every registered callback before disposing the wake signal.
            while (_activeWorkers != 0 || _inputPending)
            {
                DrainCompletions();
                try
                {
                    FinishInputWait();
                }
                catch (Exception exception)
                {
                    _failure ??= ExceptionDispatchInfo.Capture(exception);
                }

                if (_activeWorkers != 0 || _inputPending)
                {
                    await _signal.WaitAsync(Timeout.Infinite).ConfigureAwait(false);
                }
            }

            // Every worker has finished, so a record still owned here never reached a handler.
            // Failed workers remain linked but no longer own storage. Find the first
            // undelivered record in read order before the lane drains its channel.
            if (_singleLane && _failure is not null)
            {
                for (int index = _head; index >= 0; index = _records[index].NextPending)
                {
                    if (_records[index].OwnsStorage && !_records[index].Record.IsPartitionEof)
                    {
                        _context.RecordUndelivered(in _records[index].Record);
                        break;
                    }
                }
            }
            else if (_failure is not null && _replayOnFailure)
            {
                CaptureReplay();
            }

            int undispatched = 0;
            for (int index = 0; _used != 0 && index < _records.Length; index++)
            {
                if (_records[index].OwnsStorage)
                {
                    undispatched++;
                    _records[index].Record.ReleaseStorage();
                    _records[index] = default;
                }
            }

            _budget?.Release(undispatched);
            if (_slotWaiter is not null && _slotWaiter.Cancel())
            {
                _slots!.Release();
            }

            ReleaseLanes();
            if (_hasBinaryKeyComparer)
            {
                Unsafe.As<BinaryPartitionMessageKeyComparer<TKey>>(StandardLanes.Comparer).ReleaseCollisionState();
            }

            if (_failure is not null)
            {
                // Failed removal or rebuilding can displace lanes. Their retained
                // keys remain owned until every in-flight worker has finished.
                ReleaseFailureLaneKeys();
            }

            Volatile.Write(ref _laneCount, 0);
            // Every worker has finished: hand over completions above the frontier too.
            _progress?.SetCompletedRecordTotal(_completedRecordTotal);
            registration.Dispose();
            _signal.Dispose();
        }

        _failure?.Throw();
    }

    // Walk backwards in delivery order, independent of storage slot reuse. Differences
    // between prefix counts give the number of successes between unfinished records.
    // Attach those successes to the gap ahead of them so an earlier commit cannot
    // count them. Failed handlers were already called and never count as successes.
    private void CaptureReplay()
    {
        long through = _lastReadOffset;
        int epoch = _lastReadEpoch;
        long records = _readRecords;
        long successes = 0;
        for (int index = _tail; index >= 0; index = _records[index].PreviousPending)
        {
            ref PendingRecord pending = ref _records[index];
            if (pending.Record.IsPartitionEof)
            {
                continue;
            }

            successes += records - pending.PreviousRecords - 1;
            records = pending.PreviousRecords;
            if (!pending.OwnsStorage)
            {
                continue;
            }

            _replay ??= new KeyOrderedReplay(_lastReadOffset);
            var start = new TopicPartitionOffset(_context.TopicPartition.Topic, _context.TopicPartition.Partition,
                pending.Record.Offset, pending.Record.LeaderEpoch ?? -1);
            _replay.Gaps.Push(new(start, through, epoch, successes));
            _completedRecordTotal -= successes;
            successes = 0;
            through = pending.PreviousOffset;
            epoch = pending.PreviousEpoch;
        }

        _context.Replay = _replay;
    }

    private void ReadReplay(ConsumeResult<TKey, TValue> record)
    {
        KeyOrderedReplay replay = _replay!;
        while (replay.Gaps.Count != 0 && record.Offset >= replay.Gaps.Peek().Start.Offset && !record.IsPartitionEof)
        {
            KeyOrderedReplay.Gap gap = replay.Gaps.Peek();
            if (record.Offset == gap.Start.Offset)
            {
                int before = _used;
                try
                {
                    Enqueue(in record);
                }
                finally
                {
                    // A comparer may throw after the record joins the pending list.
                    // CaptureReplay will recreate that gap from the list exactly once.
                    if (_used > before)
                    {
                        RestoreProgress(replay.Gaps.Pop());
                    }
                }

                return;
            }

            // Compaction removed the missing record since the seek.
            RestoreProgress(replay.Gaps.Pop());
            PublishCommit();
        }

        if (record.Offset <= replay.Through || replay.Gaps.Count != 0)
        {
            record.ReleaseStorage();
            _budget?.Release(1);
            return;
        }

        _context.Replay = null;
        _replay = null;
        Enqueue(in record);
    }

    private void RestoreProgress(KeyOrderedReplay.Gap gap)
    {
        _lastReadOffset = gap.Through;
        _lastReadEpoch = gap.Epoch;
        _readRecords += gap.Successes;
        _completedRecordTotal += gap.Successes;
    }

    private void Enqueue(in ConsumeResult<TKey, TValue> record)
    {
        if (_freeRecord < 0)
        {
            // Grow only when the active working set needs it. Large configured
            // limits must not eagerly reserve arrays for records never dispatched.
            int previousLength = _records.Length;
            try
            {
                Array.Resize(ref _records, (int)Math.Min((long)previousLength * 2, _maxBufferedRecords));
            }
            catch
            {
                record.ReleaseStorage();
                throw;
            }

            for (int slot = previousLength; slot < _records.Length; slot++)
            {
                _records[slot].Next = slot + 1;
            }

            _records[_records.Length - 1].Next = -1;
            _freeRecord = previousLength;
        }
        // Ownership transfers from the partition queue immediately, including if
        // a user key comparer throws while obtaining dictionary membership.
        int index = _freeRecord;
        ref PendingRecord pending = ref _records[index];
        _freeRecord = pending.Next;
        _used++;
        pending.Record = record;
        pending.OwnsStorage = true;
        pending.Next = -1;
        pending.PreviousPending = _tail;
        pending.NextPending = -1;
        pending.PreviousOffset = _lastReadOffset;
        pending.PreviousEpoch = _lastReadEpoch;
        pending.PreviousRecords = _readRecords;
        if (_tail >= 0)
        {
            _records[_tail].NextPending = index;
        }
        else
        {
            _head = index;
        }

        _tail = index;
        if (!record.IsPartitionEof)
        {
            _lastReadOffset = record.Offset;
            _lastReadEpoch = record.LeaderEpoch ?? -1;
            _readRecords++;
        }
        // Partition batches and a single sequential record handler ignore keys.
        PartitionMessageKey<TKey> key = _singleLane
            ? default
            : PartitionMessageKey<TKey>.From(record.Key, record.IsKeyNull);
        BinaryPartitionMessageKeyComparer<TKey>? binaryKeyComparer = _hasBinaryKeyComparer
            ? Unsafe.As<BinaryPartitionMessageKeyComparer<TKey>>(StandardLanes.Comparer) : null;
        KeyLane? lane = null;
        bool sampledHash = false;
        if (binaryKeyComparer is not null)
        {
            // An existing sampled lane already determines the key's membership.
            // Only unmatched keys need the full hash after collision promotion.
            if (binaryKeyComparer.TryGetSampledKey(key, out PartitionMessageKey<TKey> sampledKey))
            {
                StandardLanes.TryGetValue(sampledKey, out lane);
            }

            if (lane is null && key.HasValue)
            {
                key = key.WithBinaryHashCode(binaryKeyComparer.ComputeHashCode(key, out sampledHash));
            }
        }
#if NETSTANDARD2_0
        if (lane is null && !TryGetLane(key, out lane))
        {
            lane = RentLane();
            lane.Key = key;
            lane.SampledHash = sampledHash;
            if (sampledHash)
            {
                binaryKeyComparer!.AddSampledLane();
            }

            lane.StorageOrNext = record.RetainStorage();
            try
            {
                AddLane(key, lane);
            }
            catch
            {
                lane.ReleaseKey();
                throw;
            }

            Volatile.Write(ref _laneCount, StorageCount);
        }
#else
        // The coordinator owns membership. Publish the lane before retaining its
        // storage, so shutdown owns cleanup even if initialization fails.
        if (lane is null)
        {
            ref KeyLane? entry = ref GetLaneEntry(key);
            lane = entry;
            if (lane is null)
            {
                lane = RentLane();
                entry = lane;
                lane.Key = key;
                lane.SampledHash = sampledHash;
                if (sampledHash)
                {
                    binaryKeyComparer!.AddSampledLane();
                }

                lane.StorageOrNext = record.RetainStorage();
                Volatile.Write(ref _laneCount, StorageCount);
            }
        }
#endif

        if (lane.Head < 0)
        {
            lane.Head = index;
        }
        else
        {
            _records[lane.Tail].Next = index;
        }

        lane.Tail = index;
        if (_waiting is not null)
        {
            _waiting.Append((TimedLane)lane, _batchSize, _readyLanes);
        }
        else if (!lane.Scheduled)
        {
            lane.Scheduled = true;
            _readyLanes.Enqueue(lane);
        }

        if (binaryKeyComparer is { NeedsFullHashing: true })
        {
            StrengthenBinaryHashing(binaryKeyComparer, lane);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void StrengthenBinaryHashing(BinaryPartitionMessageKeyComparer<TKey> comparer, KeyLane triggeringLane)
    {
        // Strengthen at most the eight compared keys and the triggering lane.
        // Unrelated lanes stay in the same table under their cached sample hashes.
        Dictionary<PartitionMessageKey<TKey>, KeyLane> dictionary = StandardLanes;
        PartitionMessageKey<TKey>[] keys = comparer.TakeCollisionKeys(out int count);
        comparer.EnableFullHashing();
        try
        {
            for (int index = 0; index < count; index++)
            {
                if (dictionary.TryGetValue(keys[index], out KeyLane? lane) && lane.SampledHash)
                {
                    StrengthenLane(lane, comparer);
                }
            }

            if (triggeringLane.SampledHash)
            {
                StrengthenLane(triggeringLane, comparer);
            }
        }
        finally
        {
            Array.Clear(keys, 0, count);
        }
    }

    private void StrengthenLane(KeyLane lane, BinaryPartitionMessageKeyComparer<TKey> comparer)
    {
        Dictionary<PartitionMessageKey<TKey>, KeyLane> dictionary = StandardLanes;
        // Preserve ownership before removing a key; hashing or reinsertion can fail
        // for invalidated backing memory or a mutated key. Failure cleanup joins workers.
        PartitionMessageKey<TKey> key = lane.Key.WithBinaryHashCode(comparer.ComputeHashCode(lane.Key));
#if NETSTANDARD2_0
        if (!dictionary.TryGetValue(lane.Key, out KeyLane found) || !ReferenceEquals(found, lane) || !dictionary.Remove(lane.Key))
        {
            throw new InvalidOperationException("A partition key changed its hash code or equality while being processed.");
        }
#else
        if (!dictionary.Remove(lane.Key, out KeyLane? removed) || !ReferenceEquals(removed, lane))
        {
            // Mutation can displace another active lane. Retain its storage until
            // shutdown has observed every worker, just as completion removal does.
            if (removed is not null)
            {
                ReturnLane(removed);
            }

            throw new InvalidOperationException("A partition key changed its hash code or equality while being processed.");
        }
#endif
        lane.Key = key;
        lane.SampledHash = false;
        comparer.RemoveSampledLane();
        try
        {
            dictionary.Add(key, lane);
        }
        catch (Exception error)
        {
            ReturnLane(lane);
            if (error is ArgumentException)
            {
                throw new InvalidOperationException(
                    "A partition key changed its hash code or equality while being processed.", error);
            }

            throw;
        }
    }

    private void DispatchReadyLanes()
    {
        _waiting?.ReleaseDue(_readyLanes, _inputCompleted || _context.ShouldFlushBatches);
        while (_failure is null
            && _activeWorkers < _maxWorkers
            && !_context.IsDiscardingQueuedRecords
            && _readyLanes.Count != 0
            && (_waiting is null || !_context.IsCancelling))
        {
            _processingToken.ThrowIfCancellationRequested();
            if (_slots is not null && !TryTakeHandlerSlot(_slots))
            {
                return;
            }

            KeyLane lane = _readyLanes.Dequeue();
            Worker worker = _freeWorkers.Count != 0
                ? _freeWorkers.Pop()
                : new Worker(this, _batchSize);
            worker.Lane = lane;
            while (worker.Batch.Count < _batchSize && lane.Head >= 0)
            {
                int index = lane.Head;
                lane.Head = _records[index].Next;
                worker.Add(in _records[index].Record, index);
            }

            if (_waiting is not null)
            {
                ((TimedLane)lane).Queued -= worker.Batch.Count;
            }

            _budget?.Release(worker.Batch.Count);
            _activeWorkers++;
            bool completed;
            try
            {
                ValueTask processing = _processor(worker.Batch, _processingToken);
                worker.Awaiter = processing.ConfigureAwait(false).GetAwaiter();
                completed = worker.Awaiter.IsCompleted;
            }
            catch (Exception exception)
            {
                _failure ??= ExceptionDispatchInfo.Capture(exception);
                // A synchronous throw never registered a completion callback.
                ReleaseWorker(worker, succeeded: false);
                continue;
            }

            if (completed)
            {
                CompleteWorker(worker);
            }
            else
            {
                worker.Register();
            }
        }
    }

    private void CompleteWorker(Worker worker)
    {
        bool succeeded = false;
        try
        {
            worker.Awaiter.GetResult();
            succeeded = true;
        }
        catch (Exception exception)
        {
            _failure ??= ExceptionDispatchInfo.Capture(exception);
        }

        try
        {
            ReleaseWorker(worker, succeeded);
        }
        catch (Exception exception)
        {
            // A key comparer can throw during lane removal. Retain the failure
            // without losing other workers in the detached completion chain.
            _failure ??= ExceptionDispatchInfo.Capture(exception);
        }
    }

    private void ReleaseWorker(Worker worker, bool succeeded)
    {
        bool frontierChanged = false;
        // Null for record handlers. Closing it first keeps a late mark off the reused storage.
        PartitionBatchMarks<TKey, TValue>? marks = worker.Batch.Context?.Marks;
        bool anyMarked = marks is not null && marks.Close();
        for (int index = 0; index < worker.Batch.Count; index++)
        {
            int slot = worker.Indices[index];
            ref PendingRecord pending = ref _records[slot];
            ConsumeResult<TKey, TValue> record = pending.Record;
            // On failure keep the EOF flag until CaptureReplay walks the unfinished list.
            pending.OwnsStorage = false;
            record.ReleaseStorage();
            // A failed handler still completed the records it marked. An EOF marker in such a
            // batch must not hold back the records marked around it.
            if (!succeeded && !(anyMarked && (marks!.IsMarked(index) || record.IsPartitionEof)))
            {
                continue;
            }

            if (pending.Unlinked)
            {
                pending.Unlinked = false;
            }
            else
            {
                frontierChanged |= CompletePending(ref pending);
            }

            // Enqueue overwrites all other metadata.
            pending.Record = default;
            pending.Next = _freeRecord;
            _freeRecord = slot;
            _used--;
        }

        marks?.Reset();
        worker.Batch.Clear();
        worker.Awaiter = default;
        _activeWorkers--;
        _slots?.Release();
        _freeWorkers.Push(worker);
        KeyLane lane = worker.Lane!;
        worker.Lane = null;
        if (lane.Head >= 0)
        {
            if (_waiting is not null && ((TimedLane)lane).StillWaiting(_batchSize))
            {
                lane.Scheduled = false;
            }
            else
            {
                _readyLanes.Enqueue(lane);
            }
        }
        else
        {
            // A mutable user key can make its dictionary entry unreachable.
            // Keep the lane owned until shutdown instead of pooling an alias.
#if NETSTANDARD2_0
            if (!TryGetLane(lane.Key, out KeyLane found) || !ReferenceEquals(found, lane) || !RemoveLane(lane.Key))
            {
                throw new InvalidOperationException("A partition key changed its hash code or equality while being processed.");
            }
#else
            if (!RemoveLane(lane.Key, out KeyLane? removed) || !ReferenceEquals(removed, lane))
            {
                // A mutated key may remove a different active lane. Keep its storage
                // owned until every handler finishes, even though membership is gone.
                if (removed is not null)
                {
                    if (UseCompactKeys)
                    {
                        worker.Lane = removed;
                    }
                    else
                    {
                        ReturnLane(removed);
                    }
                }

                throw new InvalidOperationException("A partition key changed its hash code or equality while being processed.");
            }
#endif
            if (lane.SampledHash)
            {
                Unsafe.As<BinaryPartitionMessageKeyComparer<TKey>>(StandardLanes.Comparer).RemoveSampledLane();
            }

            lane.ReleaseKey();
            lane.Scheduled = false;
            lane.Tail = -1;
            ReturnLane(lane);
            Volatile.Write(ref _laneCount, StorageCount);
        }

        if (frontierChanged)
        {
            PublishCommit();
        }
    }

    /// <summary>Counts a completed record and unlinks it. Returns whether it was the oldest unfinished one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CompletePending(ref PendingRecord pending)
    {
        if (!pending.Record.IsPartitionEof)
        {
            _progress?.MarkProcessed(pending.Record.Offset);
            _completedRecordTotal++;
        }

        // Unlink a completed record in constant time. The next unfinished
        // record remembers its delivered predecessor, including compacted
        // offset gaps. Completed payloads never occupy the pending budget.
        bool oldest = pending.PreviousPending < 0;
        if (oldest)
        {
            _head = pending.NextPending;
        }
        else
        {
            _records[pending.PreviousPending].NextPending = pending.NextPending;
        }

        if (pending.NextPending >= 0)
        {
            _records[pending.NextPending].PreviousPending = pending.PreviousPending;
        }
        else
        {
            _tail = pending.PreviousPending;
        }

        return oldest;
    }

    /// <summary>
    /// Completes the records that active batch handlers marked, so the commit offset passes them
    /// while the handlers still run. Their storage slots stay in use until the handlers finish.
    /// </summary>
    private void DrainMarks()
    {
        bool frontierChanged = false;
        Worker? worker = Interlocked.Exchange(ref _markedWorkers, null);
        while (worker is not null)
        {
            Worker? next = worker.NextMarked;
            PartitionBatchMarks<TKey, TValue> marks = worker.Batch.Context!.Marks;
            lock (marks)
            {
                worker.NextMarked = null;
                worker.MarkQueued = false;
                // Empty when the handler finished first: releasing its worker completed the records.
                foreach (int index in marks.TakePending())
                {
                    ref PendingRecord pending = ref _records[worker.Indices[index]];
                    frontierChanged |= CompletePending(ref pending);
                    pending.Unlinked = true;
                }
            }

            worker = next;
        }

        if (frontierChanged)
        {
            PublishCommit();
        }
    }

    /// <summary>
    /// Takes a consumer-wide handler slot, or queues this partition's single waiter. A granted
    /// waiter wakes the coordinator, which takes the slot on its next dispatch.
    /// </summary>
    private bool TryTakeHandlerSlot(HandlerSlotLimiter slots)
    {
        SlotWaiter waiter = _slotWaiter ??= new SlotWaiter(_signal);
        switch (Volatile.Read(ref waiter.State))
        {
            case HandlerSlotWaiter.Granted:
                Volatile.Write(ref waiter.State, HandlerSlotWaiter.Idle);
                return true;
            case HandlerSlotWaiter.Waiting:
            case HandlerSlotWaiter.Cancelled:
                return false;
        }

        return slots.TryAcquire() || slots.AcquireOrEnqueue(waiter);
    }

    private void PublishCommit()
    {
        long offset = _head >= 0 ? _records[_head].PreviousOffset : _lastReadOffset;
        int epoch = _head >= 0 ? _records[_head].PreviousEpoch : _lastReadEpoch;
        long completedRecords = _head >= 0 ? _records[_head].PreviousRecords : _readRecords;
        if (offset >= 0)
        {
            _progress?.Publish(offset + 1, epoch, completedRecords);
        }
    }

    private void BeginInputWait()
    {
        _inputAwaiter = _context.WaitToReadMessageAsync(_processingToken).ConfigureAwait(false).GetAwaiter();
        if (_inputAwaiter.IsCompleted)
        {
            _inputCompleted = !_inputAwaiter.GetResult();
            _inputAwaiter = default;
            return;
        }

        Volatile.Write(ref _inputReady, 0);
        _inputPending = true;
        _inputAwaiter.UnsafeOnCompleted(_inputReadyCallback);
    }

    private void InputReady()
    {
        Volatile.Write(ref _inputReady, 1);
        _signal.Signal();
    }

    private void FinishInputWait()
    {
        if (!_inputPending || Volatile.Read(ref _inputReady) == 0)
        {
            return;
        }

        _inputPending = false;
        try
        {
            _inputCompleted = !_inputAwaiter.GetResult();
        }
        finally
        {
            _inputAwaiter = default;
        }
    }

    private void PublishCompletion(Worker worker)
    {
        Worker? head;
        do
        {
            head = Volatile.Read(ref _completedWorkers);
            worker.NextCompleted = head;
        } while (Interlocked.CompareExchange(ref _completedWorkers, worker, head) != head);
        _signal.Signal();
    }

    private void DrainCompletions()
    {
        Worker? worker = Interlocked.Exchange(ref _completedWorkers, null);
        while (worker is not null)
        {
            Worker? next = worker.NextCompleted;
            worker.NextCompleted = null;
            CompleteWorker(worker);
            worker = next;
        }
    }

    // The coordinator's signal resumes it inline. A grant comes from another partition's handler
    // completion, so wake this coordinator on the thread pool instead of inside that completion.
    private sealed class SlotWaiter(AsyncAutoResetSignal signal) : HandlerSlotWaiter
#if NET
        , IThreadPoolWorkItem
#endif
    {
#if NET
        internal override void OnGranted()
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }

        void IThreadPoolWorkItem.Execute()
        {
            signal.Signal();
        }
#else
        private static readonly WaitCallback s_signalCallback = static state => ((AsyncAutoResetSignal)state!).Signal();

        internal override void OnGranted()
        {
            ThreadPool.UnsafeQueueUserWorkItem(s_signalCallback, signal);
        }
#endif
    }

    private struct PendingRecord
    {
        internal ConsumeResult<TKey, TValue> Record;
        internal long PreviousOffset;
        internal int PreviousEpoch;
        internal long PreviousRecords;
        internal int Next;
        internal int PreviousPending;
        internal int NextPending;
        internal bool OwnsStorage;
        // A handler marked this record before returning. It left the pending list but still owns its slot.
        internal bool Unlinked;
    }

    private class KeyLane
    {
        internal PartitionMessageKey<TKey> Key;
        // Active lanes retain PendingFetchData. A released compact lane reuses
        // this reference for its free-pool link, without enlarging every lane.
        internal object? StorageOrNext;
        internal int Head = -1;
        internal int Tail = -1;
        internal bool Scheduled;
        internal bool SampledHash;

        internal void ReleaseKey()
        {
            Unsafe.As<PendingFetchData>(StorageOrNext)?.ReleaseAfterProcessing();
            StorageOrNext = null;
            Key = default;
            SampledHash = false;
        }
    }

    private sealed class Worker : IPartitionBatchDelivery
#if NET
        , IThreadPoolWorkItem
#endif
    {
#if !NET
        private static readonly WaitCallback s_signalCallback = static state => ((AsyncAutoResetSignal)state!).Signal();
#endif
        private readonly KeyOrderedPartitionDispatcher<TKey, TValue> _dispatcher;
        internal readonly PartitionRecordBatch<TKey, TValue> Batch;
        internal int[] Indices;
        private readonly Action _callback;
        internal ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter Awaiter;
        internal KeyLane? Lane;
        internal Worker? NextCompleted;
        // Both are guarded by the batch's marks. A queued worker links only once.
        internal Worker? NextMarked;
        internal bool MarkQueued;

        internal Worker(KeyOrderedPartitionDispatcher<TKey, TValue> dispatcher, int batchSize)
        {
            _dispatcher = dispatcher;
            Batch = new PartitionRecordBatch<TKey, TValue>(batchSize)
            {
                Delivery = this
            };
            Indices = new int[Math.Min(batchSize, 16)];
            _callback = Complete;
        }

        // A single lane completes in delivery order, so its batch publishes its own marks exactly.
        public bool TracksMarks => !_dispatcher._singleLane;

        public void GetPosition(int index, out long previousOffset, out long recordsBefore)
        {
            // These fields never change while the handler owns the record. Growing the
            // storage copies them, so an older array read here holds the same values.
            ref PendingRecord pending = ref _dispatcher._records[Indices[index]];
            previousOffset = pending.PreviousOffset;
            recordsBefore = pending.PreviousRecords;
        }

        public void OnMarked()
        {
            if (MarkQueued)
            {
                return;
            }

            MarkQueued = true;
            Worker? head;
            do
            {
                head = Volatile.Read(ref _dispatcher._markedWorkers);
                NextMarked = head;
            } while (Interlocked.CompareExchange(ref _dispatcher._markedWorkers, this, head) != head);

            // The signal resumes the coordinator inline, which can start other handlers.
            // Never run those inside this handler's call.
#if NET
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
#else
            ThreadPool.UnsafeQueueUserWorkItem(s_signalCallback, _dispatcher._signal);
#endif
        }

#if NET
        void IThreadPoolWorkItem.Execute()
        {
            _dispatcher._signal.Signal();
        }
#endif

        internal void Register()
        {
            // Self marks a registered worker whose callback has not claimed it.
            // Publication replaces this sentinel with the normal completion link.
            Volatile.Write(ref NextCompleted, this);
            try
            {
                Awaiter.UnsafeOnCompleted(_callback);
            }
            catch (Exception exception)
            {
                _dispatcher._failure ??= ExceptionDispatchInfo.Capture(exception);
                // Registration may invoke its callback and then throw. Observe an
                // already-published completion once; otherwise suppress late callbacks
                // and release the worker whose awaiter could not be registered.
                if (Interlocked.CompareExchange(ref NextCompleted, null, this) == this)
                {
                    _dispatcher.ReleaseWorker(this, succeeded: false);
                }
            }
        }

        private void Complete()
        {
            if (Interlocked.CompareExchange(ref NextCompleted, null, this) == this)
            {
                _dispatcher.PublishCompletion(this);
            }
        }

        internal void Add(in ConsumeResult<TKey, TValue> record, int index)
        {
            if (Batch.Count == Indices.Length)
            {
                Array.Resize(ref Indices, (int)Math.Min((long)Indices.Length * 2, _dispatcher._batchSize));
            }

            Indices[Batch.Count] = index;
            Batch.Add(in record);
        }
    }
}

// Only allocated on failure. Success runs can be arbitrarily long, but there is
// at most one entry per undispatched record. No payload survives the restart.
internal sealed class KeyOrderedReplay(long through)
{
    internal readonly record struct Gap(TopicPartitionOffset Start, long Through, int Epoch, long Successes);
    internal Stack<Gap> Gaps
    {
        get;
    } = [];
    internal long Through => through;
}
