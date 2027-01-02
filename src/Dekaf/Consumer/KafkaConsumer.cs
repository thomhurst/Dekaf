using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using Dekaf.Errors;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Dekaf.Compression;
using Dekaf.Diagnostics;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Retry;
using Dekaf.Serialization;
using Dekaf.Telemetry;
using Microsoft.Extensions.Logging;
using CancellationTokenSourcePool = Reservoir.CancellationTokenSourcePool;
#if !NET9_0_OR_GREATER
using StringSet = System.Collections.Generic.IReadOnlyCollection<string>;
using TopicPartitionSet = System.Collections.Generic.IReadOnlyCollection<Dekaf.TopicPartition>;
#else
using StringSet = System.Collections.Generic.IReadOnlySet<string>;
using TopicPartitionSet = System.Collections.Generic.IReadOnlySet<Dekaf.TopicPartition>;
#endif

namespace Dekaf.Consumer;

/// <summary>
/// Holds pending fetch data for lazy record iteration.
/// Records are only parsed and deserialized when accessed.
/// </summary>
/// <remarks>
/// Implements IDisposable to release pooled memory from the network buffer.
/// When using zero-copy parsing, all RecordBatches share a reference to the pooled network buffer.
/// The memory owner is stored here and disposed after all records have been consumed.
/// </remarks>
internal sealed class PendingFetchData : IDisposable
{
    // Pool for reusing PendingFetchData instances to eliminate per-partition-per-fetch allocation.
    private const int DefaultMaxPoolSize = 128;
    // baseOffset(8) + batchLength(4), which RecordBatch.BatchLength does not include.
    internal const int RecordBatchLengthPrefix = 12;
    // Slabs outlive an individual PendingFetchData use, but not the pooled object itself.
    // Bound retention per size bucket so deep prefetch cannot pin one large slab per item;
    // PoolSizing ratchets the depth for high-partition workloads.
    private const int DefaultMaxParsedRecordSlabsPerBucket = 16;
    private static int s_maxPoolSize = DefaultMaxPoolSize;
    private static PendingFetchDataPoolState s_poolState = CreatePool(DefaultMaxPoolSize);
    private static Reservoir.ObjectPool<PendingFetchData, PendingFetchDataPolicy> s_pool =
        s_poolState.Pool;
    private static PendingFetchDataPoolState? s_retiredPool;
    private static int s_maxParsedRecordSlabsPerBucket = DefaultMaxParsedRecordSlabsPerBucket;
    private static ArrayPool<Record> s_parsedRecordSlabPool = ArrayPool<Record>.Create(
        RecordBatch.MaxReasonableLazyRecordCount,
        DefaultMaxParsedRecordSlabsPerBucket);
    private static readonly Lock s_resizeLock = new();

    internal static int MaxPoolSizeValue => Volatile.Read(ref s_maxPoolSize);
    internal static int MaxParsedRecordSlabsPerBucketValue =>
        Volatile.Read(ref s_maxParsedRecordSlabsPerBucket);

    internal static void RatchetPoolSize(int newSize)
    {
        RatchetPoolSize(newSize, PoolSizing.ForConsumerParsedRecordSlabs(newSize));
    }

    internal static void RatchetPoolSize(int newSize, int desiredSlabDepth)
    {
        InterlockedHelper.RatchetUp(ref s_maxPoolSize, newSize);

        Reservoir.ObjectPool<PendingFetchData, PendingFetchDataPolicy> currentPool = Volatile.Read(ref s_pool);
        if (currentPool.MaximumRetained < newSize ||
            Volatile.Read(ref s_maxParsedRecordSlabsPerBucket) < desiredSlabDepth)
        {
            lock (s_resizeLock)
            {
                currentPool = Volatile.Read(ref s_pool);
                if (currentPool.MaximumRetained < newSize)
                {
                    PendingFetchDataPoolState currentState = s_poolState;
                    PendingFetchDataPoolState replacementState = CreatePool(newSize);
                    Volatile.Write(ref currentState.MigrationTarget, replacementState);
                    s_poolState = replacementState;
                    Volatile.Write(ref s_pool, replacementState.Pool);

                    if (s_retiredPool is { } retiredPool)
                    {
                        retiredPool.Pool.Clear();
                        retiredPool.Pool.Dispose();
                    }

                    currentPool.Clear();
                    // Keep one old generation reachable for returns that captured it before
                    // publication; the next ratchet forwards them and releases its storage.
                    s_retiredPool = currentState;
                }

                if (Volatile.Read(ref s_maxParsedRecordSlabsPerBucket) < desiredSlabDepth)
                {
                    var newSlabPool = ArrayPool<Record>.Create(
                        RecordBatch.MaxReasonableLazyRecordCount,
                        desiredSlabDepth);
                    Volatile.Write(ref s_parsedRecordSlabPool, newSlabPool);
                    Volatile.Write(ref s_maxParsedRecordSlabsPerBucket, desiredSlabDepth);
                }
            }
        }
    }

    private IReadOnlyList<RecordBatch> _batches = null!;
    private Dictionary<long, Queue<long>>? _abortedProducers;
    private IPooledMemory? _memoryOwner;
    private Record[]? _parsedRecordSlab;
    private ArrayPool<Record>? _parsedRecordSlabOwner;
    private int _parsedRecordSlabLength;
    private int _batchIndex = -1;
    private int _recordIndex = -1;
    private int _disposed;
    private int _referenceCount = 1;
    private int _headerGeneration;
    private object? _checkpointOwner;
    private bool _eagerParsed;
    private bool _hasBufferedCurrent;
    private Exception? _undecodableBatchError;
    private long _undecodableBatchOffset = -1;

    // Only CreateError assigns this; instances carrying an error never parse, so
    // EagerParseAll may check _eagerParsed before draining it. A second writer would
    // break that ordering — keep the invariant if one is ever added.
    private KafkaException? _error;

    public string Topic
    {
        get; private set;
    } = null!;
    public int PartitionIndex
    {
        get; private set;
    }

    /// <summary>
    /// Cached activity name for tracing. Lazily created so no-listener consume paths avoid
    /// the per-fetch string allocation.
    /// </summary>
    private string? _activityName;

    internal string ActivityName
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            string? activityName = _activityName;
            return activityName ?? CreateActivityName();
        }
    }

    /// <summary>
    /// Cached TopicPartition to avoid per-message allocation in consume loop.
    /// </summary>
    public TopicPartition TopicPartition
    {
        get; private set;
    }

    /// <summary>
    /// Tracks the last offset yielded for batch position updates.
    /// Updated as records are consumed, used for final position update when fetch is exhausted.
    /// Inspired by librdkafka's batch-level position tracking.
    /// </summary>
    /// <remarks>
    /// Written only by the read that owns this fetch. Another thread can read it meanwhile
    /// (see <see cref="IsStillInUse"/>), so a 32-bit process must not tear it. The JIT removes the
    /// size check: a 64-bit process uses a plain load and store.
    /// </remarks>
    public long LastYieldedOffset
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            return IntPtr.Size == 8 ? _lastYieldedOffset : Interlocked.Read(ref _lastYieldedOffset);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private set
        {
            if (IntPtr.Size == 8)
            {
                _lastYieldedOffset = value;
            }
            else
            {
                Interlocked.Exchange(ref _lastYieldedOffset, value);
            }
        }
    }

    private long _lastYieldedOffset = -1;

    public int LastYieldedLeaderEpoch
    {
        get; private set;
    } = -1;

    /// <summary>
    /// The active-consumed-position version under which this fetch last published its partition
    /// and <see cref="PublishedActiveConsumedLeaderEpoch"/>; -1 (odd, never a stable version) when
    /// it has not published. While the version is unchanged, the consumer publishes the next
    /// record's position with one store and one version check.
    /// </summary>
    internal int PublishedActiveConsumedPositionVersion = -1;

    internal int PublishedActiveConsumedLeaderEpoch = -1;

    /// <summary>
    /// The consumer's stored-offset slot for this fetch's partition, found by its first offset
    /// store, and the consumer's slot-removal count read before that lookup. While the count is
    /// unchanged, later stores from this fetch skip the lookup. Typed as object because the
    /// slot type belongs to the generic consumer.
    /// </summary>
    internal object? CachedStoredOffsetSlot;

    internal int CachedStoredOffsetSlotRemovals;

    // Stopwatch timestamp of the first delivery attempt from this fetch, for adaptive fetch sizing.
    private long _adaptiveProcessingStarted;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void MarkAdaptiveProcessingStarted()
    {
        if (_adaptiveProcessingStarted == 0)
        {
            _adaptiveProcessingStarted = Stopwatch.GetTimestamp();
        }
    }

    internal TimeSpan GetAdaptiveProcessingDuration()
    {
        return _adaptiveProcessingStarted == 0
            ? TimeSpan.Zero
            : Stopwatch.GetElapsedTime(_adaptiveProcessingStarted);
    }

    /// <summary>
    /// Highest yielded offset the application has demonstrably moved past — set when the
    /// caller requests the next record/batch after a yield. Offsets at or below this value
    /// are safe to stage for auto-commit (at-least-once); the gap between
    /// <see cref="ProvenOffset"/> and <see cref="LastYieldedOffset"/> is the in-doubt record
    /// whose processing may have failed, and must not be staged on unwind.
    /// </summary>
    public long ProvenOffset
    {
        get; private set;
    } = -1;
    public int ProvenLeaderEpoch
    {
        get; private set;
    } = -1;

    internal long CheckpointInitialMessageCount
    {
        get; private set;
    }
    internal long CheckpointStartOffset => _skipRecordsBelowOffset;

    internal void BeginCheckpointWindow(object owner)
    {
        CheckpointInitialMessageCount = MessageCount;
        // The batch already exists. Its identity cannot wrap or match a stale window.
        Volatile.Write(ref _checkpointOwner, owner);
    }

    internal bool IsCheckpointWindowActive(object owner)
    {
        return Volatile.Read(ref _disposed) == 0 && ReferenceEquals(Volatile.Read(ref _checkpointOwner), owner);
    }

    internal void EndCheckpointWindow(object? owner)
    {
        // A suspended iterator can outlive this pooled instance's original rental.
        // End only its own window, even if a newer owner begins between checks.
        if (owner is not null)
        {
            Interlocked.CompareExchange(ref _checkpointOwner, null, owner);
        }
    }

    /// <summary>
    /// Marks everything yielded so far as processed. Called on the consume paths at the
    /// point the application requests more data (next MoveNextAsync/ConsumeOne call),
    /// which proves the previously yielded record or batch was handled.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void MarkYieldedProcessed()
    {
        ProvenOffset = LastYieldedOffset;
        ProvenLeaderEpoch = LastYieldedLeaderEpoch;
    }

    /// <summary>
    /// Tracks total bytes consumed in this pending fetch.
    /// </summary>
    public long TotalBytesConsumed
    {
        get; private set;
    }

    /// <summary>
    /// Tracks the number of messages yielded from this pending fetch.
    /// Using long to prevent overflow in long-running scenarios with large fetches.
    /// </summary>
    public long MessageCount
    {
        get; private set;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetMaximumRecordCount(int limit)
    {
        return Math.Min(limit, _maximumRecordCount);
    }

    internal bool IsExhausted
    {
        get; private set;
    }

    // Iteration cursor captured when this fetch is yielded as a batch. Kept on the pooled
    // instance so the batch iterators' state machines carry no extra per-stream state.
    private int _yieldBatchIndex;
    private int _yieldRecordIndex;
    private bool _yieldBuffered;
    private bool _yieldExhausted;

    /// <summary>
    /// Captures where record iteration stands just before the fetch is yielded as a batch.
    /// Once per batch, never per record.
    /// </summary>
    internal void CaptureYieldCursor()
    {
        _yieldBatchIndex = _batchIndex;
        _yieldRecordIndex = _recordIndex;
        _yieldBuffered = _hasBufferedCurrent;
        _yieldExhausted = IsExhausted;
    }

    /// <summary>
    /// Whether no record has been read since <see cref="CaptureYieldCursor"/>: the caller
    /// skipped the batch. Creating an enumerator without calling MoveNext does not move it.
    /// </summary>
    internal bool IsAtYieldCursor =>
        _batchIndex == _yieldBatchIndex
        && _recordIndex == _yieldRecordIndex
        && _hasBufferedCurrent == _yieldBuffered
        && IsExhausted == _yieldExhausted;
    internal long FetchEndOffsetExclusive
    {
        get
        {
            return _fetchEndOffsetExclusive;
        }
        private set
        {
            _fetchEndOffsetExclusive = value;
        }
    }
    internal int FetchEndLeaderEpoch
    {
        get
        {
            return _fetchEndLeaderEpoch;
        }
        private set
        {
            _fetchEndLeaderEpoch = value;
        }
    }
    internal bool ReachedSnapshotEnd
    {
        get
        {
            return _reachedSnapshotEnd;
        }
        private set
        {
            _reachedSnapshotEnd = value;
        }
    }
    internal long SnapshotEndOffset
    {
        get
        {
            return _snapshotEndOffset;
        }
        private set
        {
            _snapshotEndOffset = value;
        }
    }
    internal bool IsSnapshotEnd => SnapshotEndOffset >= 0;
    internal bool IsError => Volatile.Read(ref _error) is not null;

    /// <summary>
    /// The error is one the partition backs off for, so prefetch publishes one per fetch
    /// position. A record-parse error has no backoff, and its repeats stay throttled by the
    /// bounded buffer instead, except for a batch over the decompression limit, which holds its
    /// partition (<see cref="HoldsPartitionFetch"/>).
    /// </summary>
    internal bool ClaimsFetchPosition
    {
        get; set;
    }

    /// <summary>
    /// This error holds its partition's fetch while it is queued: refetching an oversized batch would
    /// decompress it again only to repeat the error. When the error leaves the queues the partition's
    /// hold becomes <c>RetryBackoffMs</c> from then, unless another backoff has replaced it.
    /// </summary>
    internal bool HoldsPartitionFetch
    {
        get; set;
    }

    /// <summary>No fetch position was claimed for this item's error.</summary>
    internal const long NoErrorClaim = long.MinValue;

    /// <summary>
    /// The fetch position prefetch claimed for this item's error at publication, so its delivery
    /// releases that claim and no later one. <see cref="NoErrorClaim"/> otherwise.
    /// </summary>
    internal long ClaimedErrorPosition
    {
        get; set;
    } = NoErrorClaim;

    internal bool IsPartitionEof => _partitionEofOffset >= 0;
    internal long? PartitionEofOffset => IsPartitionEof ? _partitionEofOffset : null;

    private long _emittedMessageCount;
    private long _emittedBytesConsumed;

    /// <summary>
    /// Records with offsets below this value are skipped when iteration starts.
    /// The broker returns whole record batches, so a fetch positioned mid-batch
    /// (e.g. resuming from a committed offset that falls inside a batch) receives
    /// leading records below the requested offset; yielding them would re-deliver
    /// records the application already consumed. -1 disables skipping.
    /// </summary>
    private long _skipRecordsBelowOffset = -1;

    /// <summary>
    /// The first offset this fetch can deliver: its publication floor (the fetch position it was
    /// requested or published at), else its first batch. -1 when it carries no records, even when
    /// publication raised its floor: a recordless error never advanced the fetch position.
    /// </summary>
    internal long FirstDeliverableOffset => _batches.Count == 0
        ? -1
        : _skipRecordsBelowOffset >= 0 ? _skipRecordsBelowOffset : _batches[0].BaseOffset;

    /// <summary>Raises the publication floor and suppresses progress from fully covered responses.</summary>
    internal void RaiseStartOffset(long offset)
    {
        Debug.Assert(_batchIndex < 0, "The delivery floor must be set before publication.");
        _skipRecordsBelowOffset = Math.Max(_skipRecordsBelowOffset, offset);
        if (FetchEndOffsetExclusive >= 0 && FetchEndOffsetExclusive <= _skipRecordsBelowOffset)
        {
            // A fully covered response has no new records or position/snapshot progress.
            // Keep it queued so shared memory is released in publication order.
            IsExhausted = true;
            FetchEndOffsetExclusive = -1;
            FetchEndLeaderEpoch = -1;
            ReachedSnapshotEnd = false;
        }
    }

    private PendingFetchData()
    {
    }

    /// <summary>
    /// Rents a PendingFetchData from the pool and initializes it with the given parameters.
    /// </summary>
    public static PendingFetchData Create(string topic, int partitionIndex, IReadOnlyList<RecordBatch> batches,
        IReadOnlyList<AbortedTransaction>? abortedTransactions = null,
        IPooledMemory? memoryOwner = null,
        string? activityName = null,
        long skipRecordsBelowOffset = -1,
        long stopAtOffsetExclusive = -1,
        long ownershipStart = 0,
        PartitionFetchState? fetchState = null)
    {
        PendingFetchData instance = Rent();
        WriteGeneration(ref instance._ownershipStart, ownershipStart);
        // Fetches of records take ordered generations, so a record's generation (which its
        // ConsumeResult already carries) also tells whether it was fetched before an ownership
        // of its partition began. Once per fetched partition batch.
        long fetchGeneration = NextFetchGeneration();
        WriteGeneration(ref instance._fetchGeneration, fetchGeneration);
        Volatile.Write(ref instance._headerGeneration, (int)fetchGeneration);
        instance.Topic = topic;
        instance.PartitionIndex = partitionIndex;
        instance._activityName = activityName;
        instance.TopicPartition = new TopicPartition(topic, partitionIndex);
        instance._batches = batches;
        instance._memoryOwner = memoryOwner;
        instance._skipRecordsBelowOffset = skipRecordsBelowOffset;
        instance._stopAtOffsetExclusive = stopAtOffsetExclusive;
        instance.SetFetchEnd();

        // Reuse the owner-attachment traversal. Poll-batch construction and eager
        // parsing must not add another scan over all record batches.
        long maximumRecordCount = 0;
        long encodedBytes = 0;
        for (int i = 0; i < batches.Count; i++)
        {
            RecordBatch batch = batches[i];
            batch.AttachConsumerPoolOwner(instance, instance.HeaderGeneration);
            maximumRecordCount += batch.RecordCountUpperBound;
            encodedBytes += batch.BatchLength + RecordBatchLengthPrefix;
        }

        instance._maximumRecordCount = (int)Math.Clamp(maximumRecordCount, 1, int.MaxValue);
        // Also the prefetch accounting size (PrefetchedBytes), with or without a fetch state.
        instance._bufferedBytes = encodedBytes;
        if (fetchState is not null)
        {
            instance._fetchState = fetchState;
            instance._bufferedRecords = maximumRecordCount;
            fetchState.AddBuffered(maximumRecordCount, encodedBytes);
        }

        if (abortedTransactions is { Count: > 0 })
        {
            instance._abortedProducers ??= new Dictionary<long, Queue<long>>();
            // AbortedTransactions is sorted by FirstOffset per the Kafka protocol
            for (int i = 0; i < abortedTransactions.Count; i++)
            {
                AbortedTransaction at = abortedTransactions[i];
                if (!instance._abortedProducers.TryGetValue(at.ProducerId, out Queue<long>? queue))
                {
                    queue = new Queue<long>();
                    instance._abortedProducers[at.ProducerId] = queue;
                }

                queue.Enqueue(at.FirstOffset);
            }
        }

        return instance;
    }

    private void SetFetchEnd()
    {
        IReadOnlyList<RecordBatch> batches = _batches;
        if (batches.Count == 0)
        {
            ReachedSnapshotEnd = false;
            FetchEndOffsetExclusive = -1;
            FetchEndLeaderEpoch = -1;
            return;
        }

        RecordBatch lastBatch = batches[^1];
        long actualEndOffset = lastBatch.BaseOffset + lastBatch.LastOffsetDelta + 1;
        ReachedSnapshotEnd = _stopAtOffsetExclusive >= 0 && actualEndOffset >= _stopAtOffsetExclusive;
        FetchEndOffsetExclusive = _stopAtOffsetExclusive >= 0
            ? Math.Min(actualEndOffset, _stopAtOffsetExclusive)
            : actualEndOffset;
        FetchEndLeaderEpoch = FindFetchEndLeaderEpoch(batches, FetchEndOffsetExclusive, lastBatch, actualEndOffset);
    }

    /// <summary>
    /// The error of the batch that <see cref="EagerParseAll"/> could not decompress, or null. The fetch then
    /// ends before that batch: the consumer delivers the batches before it, and rewinds the partition's
    /// fetch to <see cref="UndecodableBatchOffset"/> so the error comes at the batch's own offset.
    /// </summary>
    internal Exception? UndecodableBatchError => _undecodableBatchError;

    /// <summary>The offset the partition is fetched from again after <see cref="UndecodableBatchError"/>.</summary>
    internal long UndecodableBatchOffset => _undecodableBatchOffset;

    internal void ClearUndecodableBatchError()
    {
        _undecodableBatchError = null;
        _undecodableBatchOffset = -1;
    }

    /// <summary>
    /// Drops the batch at <paramref name="index"/>, which cannot be decompressed, and every batch after it.
    /// Records are read in offset order, so only the batches before it are delivered. Error path only.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TruncateAtUndecodableBatch(int index, Exception error)
    {
        IReadOnlyList<RecordBatch> batches = _batches;
        _undecodableBatchError = error;
        _undecodableBatchOffset = index == 0
            ? FirstDeliverableOffset
            : Math.Max(batches[index].BaseOffset, _skipRecordsBelowOffset);

        for (int i = index; i < batches.Count; i++)
        {
            batches[i].DisposeAndReturnConsumerBatch(this, HeaderGeneration);
        }

        if (batches is List<RecordBatch> list)
        {
            list.RemoveRange(index, list.Count - index);
        }
        else
        {
            var kept = new RecordBatch[index];
            for (int i = 0; i < index; i++)
            {
                kept[i] = batches[i];
            }

            _batches = kept;
        }

        SetFetchEnd();
    }

    private static int FindFetchEndLeaderEpoch(
        IReadOnlyList<RecordBatch> batches,
        long fetchEndOffsetExclusive,
        RecordBatch lastBatch,
        long actualEndOffset)
    {
        if (fetchEndOffsetExclusive == actualEndOffset)
        {
            return lastBatch.PartitionLeaderEpoch;
        }

        // Find the last batch beginning before the exclusive boundary. Fetch responses are
        // offset-ordered; binary search avoids adding a second O(n) pass to fetch processing.
        int low = 0;
        int high = batches.Count - 1;
        int leaderEpoch = -1;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            RecordBatch batch = batches[middle];
            if (batch.BaseOffset < fetchEndOffsetExclusive)
            {
                leaderEpoch = batch.PartitionLeaderEpoch;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return leaderEpoch;
    }

    public static PendingFetchData CreateSnapshotEnd(
        string topic,
        int partitionIndex,
        long endOffset,
        SnapshotConsumeState? snapshot = null)
    {
        PendingFetchData instance = Rent();
        instance.Topic = topic;
        instance.PartitionIndex = partitionIndex;
        instance.TopicPartition = new TopicPartition(topic, partitionIndex);
        instance._batches = Array.Empty<RecordBatch>();
        instance.SnapshotEndOffset = endOffset;
        instance._snapshotMarkerState = snapshot;
        return instance;
    }

    public static PendingFetchData CreatePartitionEof(
        string topic,
        int partitionIndex,
        long endOffset)
    {
        PendingFetchData instance = Rent();
        instance.Topic = topic;
        instance.PartitionIndex = partitionIndex;
        instance.TopicPartition = new TopicPartition(topic, partitionIndex);
        instance._batches = Array.Empty<RecordBatch>();
        instance._partitionEofOffset = endOffset;
        return instance;
    }

    private void AttachParsedRecordSlab(IReadOnlyList<RecordBatch> batches, int batchCount)
    {
        int totalRecordCount = 0;

        for (int i = 0; i < batchCount; i++)
        {
            int recordCount = batches[i].UnparsedLazyRecordCount;
            if (recordCount < 0 || recordCount > RecordBatch.MaxReasonableLazyRecordCount - totalRecordCount)
            {
                return;
            }

            totalRecordCount += recordCount;
        }

        if (totalRecordCount == 0)
        {
            return;
        }

        ArrayPool<Record> slabPool = Volatile.Read(ref s_parsedRecordSlabPool);
        // No rent-side clear: ReleaseReference scrubs the used range before every return.
        Record[] slab = slabPool.Rent(totalRecordCount);
        _parsedRecordSlab = slab;
        _parsedRecordSlabOwner = slabPool;
        _parsedRecordSlabLength = totalRecordCount;
        int offset = 0;
        for (int i = 0; i < batchCount; i++)
        {
            RecordBatch batch = batches[i];
            int recordCount = batch.UnparsedLazyRecordCount;
            batch.UseParsedRecordSlab(slab, offset);
            offset += recordCount;
        }

        Debug.Assert(offset == totalRecordCount, "Slab slices must exactly cover the range ReleaseReference clears.");
    }

    public static PendingFetchData CreateError(string topic, int partitionIndex, KafkaException error)
    {
        PendingFetchData instance = Rent();
        instance.Topic = topic;
        instance.PartitionIndex = partitionIndex;
        instance.TopicPartition = new TopicPartition(topic, partitionIndex);
        instance._batches = Array.Empty<RecordBatch>();
        instance._error = error;
        return instance;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static PendingFetchData Rent()
    {
        PendingFetchData instance = Volatile.Read(ref s_pool).Rent();
        Volatile.Write(ref instance._referenceCount, 1);
        Volatile.Write(ref instance._disposed, 0);
        return instance;
    }

    internal RetentionLease RetainForIteration()
    {
        Debug.Assert(
            Volatile.Read(ref _disposed) == 0,
            "RetainForIteration called after Dispose.");
        Interlocked.Increment(ref _referenceCount);
        return new RetentionLease(this);
    }

    internal readonly struct RetentionLease(PendingFetchData owner) : IDisposable
    {
        public void Dispose()
        {
            owner.ReleaseReference();
        }
    }

    internal void RetainForProcessing()
    {
        Debug.Assert(Volatile.Read(ref _referenceCount) > 0);
        Interlocked.Increment(ref _referenceCount);
    }

    internal void ReleaseAfterProcessing()
    {
        ReleaseReference();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private string CreateActivityName()
    {
        string activityName = Diagnostics.DekafDiagnostics.ProcessSpanName(Topic);
        _activityName = activityName;
        return activityName;
    }

    /// <summary>
    /// Attaches a memory owner to this instance, avoiding the need to create a new PendingFetchData.
    /// </summary>
    public void SetMemoryOwner(IPooledMemory memoryOwner)
    {
        Debug.Assert(_memoryOwner is null, "SetMemoryOwner called when a memory owner is already set. This indicates a bug — the previous owner would be silently overwritten and leaked.");
        _memoryOwner = memoryOwner;
    }

    public RecordBatch CurrentBatch => _batches[_batchIndex];

    internal int HeaderGeneration => Volatile.Read(ref _headerGeneration);

    // Process-wide and 64-bit, so it never wraps. A result keeps only the low 32 bits (its
    // header generation, which keeps ConsumeResult's size); while its fetch is not reused the full
    // value is read from the fetch (TryGetFetchGeneration), otherwise ExpandFetchGeneration
    // restores it from the counter.
    private static long s_fetchGeneration;

    // This use's full generation; its low 32 bits are the header generation it started with.
    private long _fetchGeneration;

    // The ownership start (S) of the partition when this fetch was created: offsets stored for
    // its records are tagged with it, so they only commit under that ownership.
    private long _ownershipStart;

    /// <summary>
    /// The ownership start this fetch was created under, while the fetch is still in the use the
    /// header generation identifies. False once it was disposed or reused.
    /// </summary>
    internal long OwnershipStart => ReadGeneration(ref _ownershipStart);

    internal bool TryGetOwnershipStart(int headerGeneration, out long ownershipStart)
    {
        ownershipStart = ReadGeneration(ref _ownershipStart);
        return (int)ReadGeneration(ref _fetchGeneration) == headerGeneration
               && Volatile.Read(ref _headerGeneration) == headerGeneration;
    }

    /// <summary>
    /// The full generation of a result built from this fetch, while the fetch is still in that
    /// use: its header generation still matches. False once the fetch was disposed or reused.
    /// </summary>
    internal bool TryGetFetchGeneration(int headerGeneration, out long fetchGeneration)
    {
        fetchGeneration = ReadGeneration(ref _fetchGeneration);
        return (int)fetchGeneration == headerGeneration
               && Volatile.Read(ref _headerGeneration) == headerGeneration;
    }

    /// <summary>The full generation and the ownership start, with one check of the fetch's use.</summary>
    internal bool TryGetFetchGeneration(int headerGeneration, out long fetchGeneration, out long ownershipStart)
    {
        fetchGeneration = ReadGeneration(ref _fetchGeneration);
        ownershipStart = ReadGeneration(ref _ownershipStart);
        return (int)fetchGeneration == headerGeneration
               && Volatile.Read(ref _headerGeneration) == headerGeneration;
    }

    /// <summary>
    /// Whether values read from this fetch on another thread since <paramref name="headerGeneration"/>
    /// was read belong to that use: it was not disposed, and so not reset or reused, meanwhile.
    /// </summary>
    internal bool IsStillInUse(int headerGeneration)
    {
        Interlocked.MemoryBarrier();
        return Volatile.Read(ref _disposed) == 0 && HeaderGeneration == headerGeneration;
    }

    private static void WriteGeneration(ref long field, long value)
    {
        if (IntPtr.Size == 8)
        {
            Volatile.Write(ref field, value);
        }
        else
        {
            Interlocked.Exchange(ref field, value);
        }
    }

    /// <summary>
    /// The latest generation taken: by a record-bearing fetch, a coordinator revocation, or an
    /// ownership start. Later ones are larger.
    /// </summary>
    internal static long CurrentFetchGeneration => ReadGeneration(ref s_fetchGeneration);

    /// <summary>A new, larger generation whose low 32 bits are never 0 (0 marks results without a fetch).</summary>
    internal static long NextFetchGeneration()
    {
        while (true)
        {
            long generation = Interlocked.Increment(ref s_fetchGeneration);
            if ((int)generation != 0)
            {
                return generation;
            }
        }
    }

    /// <summary>
    /// The full generation of a delivered record from the low 32 bits its result carries: the
    /// latest generation with those bits not after the current one. Exact for any record fetched
    /// within the last 2^32 generations; a result retained longer reads as newer.
    /// </summary>
    internal static long ExpandFetchGeneration(int lowBits)
    {
        long current = CurrentFetchGeneration;
        return current - unchecked((uint)((int)current - lowBits));
    }

    /// <summary>Atomic on 32-bit processes too; a plain volatile read on 64-bit ones.</summary>
    internal static long ReadGeneration(ref long field)
    {
        return IntPtr.Size == 8 ? Volatile.Read(ref field) : Interlocked.Read(ref field);
    }

    /// <summary>Moves the generation counter forward to <paramref name="generation"/> (tests only).</summary>
    internal static void AdvanceFetchGenerationForTest(long generation)
    {
        long current = CurrentFetchGeneration;
        while (current < generation)
        {
            long observed = Interlocked.CompareExchange(ref s_fetchGeneration, generation, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }

    internal bool IsHeaderGenerationActive(int generation)
    {
        return Volatile.Read(ref _referenceCount) > 0 && Volatile.Read(ref _headerGeneration) == generation;
    }

    /// <summary>
    /// Gets the current record via direct array access, bypassing lazy record-list
    /// indexer overhead (Volatile.Read + disposed check + EnsureParsedUpTo per access).
    /// Safe because EagerParseAll() is called before iteration begins.
    /// Returns by readonly reference so consume loops avoid copying the ~80-byte
    /// Record struct per message; the reference is only valid until the next
    /// MoveNext/Dispose call.
    /// </summary>
    public ref readonly Record CurrentRecord
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            Record[]? array = _currentRecordsArray;
            if (array is not null)
            {
                return ref array[_currentRecordsArrayOffset + _recordIndex];
            }

            _fallbackCurrentRecord = _currentRecords![_recordIndex];
            return ref _fallbackCurrentRecord;
        }
    }

    // Staging slot for non-array record lists. Kept as a lazy per-access path on purpose:
    // fault-modelling lists (and any list that throws from its indexer) must fail at the
    // faulted record so the good prefix is still yielded — an eager per-batch copy would
    // move the throw ahead of those yields and break mid-batch fault recovery.
    private Record _fallbackCurrentRecord;

    // Cached batch state updated only on batch transitions, amortizing per-record cost.
    // _currentRecordsArray bypasses IReadOnlyList<Record> virtual dispatch + lazy parsing
    // indexer overhead by caching the underlying Record[] directly.
    private Record[]? _currentRecordsArray;
    private int _currentRecordsArrayOffset;
    private IReadOnlyList<Record>? _currentRecords;
    private int _currentRecordsCount;

    /// <summary>
    /// Cached batch properties for the current batch.
    /// Updated only on batch transitions to avoid per-message property access overhead.
    /// </summary>
    internal long CurrentBaseOffset
    {
        get; private set;
    }
    internal int CurrentPartitionLeaderEpoch
    {
        get; private set;
    } = -1;
    /// <summary>
    /// Cached timestamp base for the current batch: the batch's base timestamp for CreateTime
    /// batches, or its max timestamp for LogAppendTime batches. Use <see cref="GetRecordTimestamp"/>.
    /// </summary>
    internal long CurrentBaseTimestamp
    {
        get; private set;
    }

    // All bits set for CreateTime batches, zero for LogAppendTime batches: KIP-32 gives every
    // record of a LogAppendTime batch the batch's max timestamp, ignoring the record delta.
    private long _currentTimestampDeltaMask = -1;

    /// <summary>
    /// Gets the timestamp of a record of the current batch from its timestamp delta.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long GetRecordTimestamp(long timestampDelta)
    {
        return CurrentBaseTimestamp + (timestampDelta & _currentTimestampDeltaMask);
    }
    /// <summary>
    /// Cached timestamp type for the current batch.
    /// Computed once per batch transition instead of per-message.
    /// </summary>
    internal TimestampType CurrentTimestampType
    {
        get; private set;
    }

    /// <summary>
    /// Updates tracking for batch-level position.
    /// Called after yielding each record.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void TrackConsumed(long offset, int messageBytes)
    {
        LastYieldedOffset = offset;
        LastYieldedLeaderEpoch = CurrentPartitionLeaderEpoch;
        TotalBytesConsumed += messageBytes;
        MessageCount++;
    }

    public bool TryConsumeMetricDelta(out long messageCount, out long bytesConsumed)
    {
        messageCount = MessageCount - _emittedMessageCount;
        if (messageCount <= 0)
        {
            bytesConsumed = 0;
            return false;
        }

        bytesConsumed = TotalBytesConsumed - _emittedBytesConsumed;
        _emittedMessageCount = MessageCount;
        _emittedBytesConsumed = TotalBytesConsumed;
        return true;
    }

    /// <summary>
    /// Gets all batches for memory estimation.
    /// </summary>
    public IReadOnlyList<RecordBatch> GetBatches()
    {
        return _batches;
    }

    /// <summary>
    /// Eagerly parses all records in consumable batches at once. Snapshot batches wholly at
    /// or beyond the captured end remain unparsed because they can never produce a record.
    /// Call before sequential consumption to avoid per-record lazy parse overhead
    /// (disposed check + bounds check + EnsureParsedUpTo call per indexer access).
    /// This is a per-batch cost amortized over all records in the batch.
    /// </summary>
    public void EagerParseAll(RecordHeaderRoutingPlan? headerRoutingPlan = null)
    {
        // Check _eagerParsed first: it is only set after a successful parse, and _error
        // is only set on instances that never parse (CreateError), so the order swap is
        // safe and spares the already-parsed steady state a full-fence Interlocked per poll.
        if (_eagerParsed)
        {
            if (headerRoutingPlan is not null)
            {
                ConfigureHeaderRouting(headerRoutingPlan);
            }

            return;
        }

        if (Interlocked.Exchange(ref _error, null) is { } error)
        {
            throw error;
        }

        int batchCount = _batches.Count;
        if (_stopAtOffsetExclusive >= 0)
        {
            for (int i = 0; i < batchCount; i++)
            {
                if (_batches[i].BaseOffset < _stopAtOffsetExclusive)
                {
                    continue;
                }

                batchCount = i;
                break;
            }
        }

        // Compressed batches stay compressed in the response buffer until here, so only the fetch being
        // delivered holds decompressed data. A batch that cannot be decompressed ends the fetch.
        for (int i = 0; i < batchCount; i++)
        {
            if (_batches[i].HasDeferredRecordData && !TryDecompressRecordData(i))
            {
                batchCount = i;
                break;
            }
        }

        AttachParsedRecordSlab(_batches, batchCount);

        try
        {
            for (int i = 0; i < batchCount; i++)
            {
                RecordBatch batch = _batches[i];
                batch.ConfigureHeaderRouting(headerRoutingPlan);
                batch.EnsureAllRecordsParsed();
                if (batch.Records is Protocol.Records.LazyRecordList lazyList)
                {
                    lazyList.EnsureAllParsed();
                }

                // A batch frame is complete here (ReadCore rejects partial frames), so fewer
                // records than declared is corruption. The fetch end covers the missing
                // offsets; delivering the prefix would let commits skip them (#4027).
                if (batch.HasTruncatedRecordTail)
                {
                    ThrowTruncatedRecordTail(batch);
                }
            }
        }
        catch (Exception ex) when (ex is InsufficientDataException or MalformedProtocolDataException)
        {
            throw new ConsumeException($"Failed to parse record batch for {Topic}-{PartitionIndex}.", ex);
        }

        _eagerParsed = true;
    }

    // Per compressed batch, once per fetch.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryDecompressRecordData(int index)
    {
        try
        {
            _batches[index].EnsureRecordDataDecompressed();
            return true;
        }
        catch (Exception ex) when (ex is DecompressedBatchTooLargeException or MalformedProtocolDataException)
        {
            TruncateAtUndecodableBatch(index, ex);
            return false;
        }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowTruncatedRecordTail(RecordBatch batch)
    {
        throw new MalformedProtocolDataException(
            $"Record batch at base offset {batch.BaseOffset} ended after {batch.Records.Count} records; its header declares more.");
    }

    internal void ConfigureHeaderRouting(RecordHeaderRoutingPlan headerRoutingPlan)
    {
        for (int index = 0; index < _batches.Count; index++)
        {
            _batches[index].ConfigureHeaderRouting(headerRoutingPlan);
        }
    }

    /// <summary>
    /// Caches batch-level state (Records array, BaseOffset, BaseTimestamp, TimestampType)
    /// so per-message access avoids repeated property indirection through RecordBatch.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CacheCurrentBatchState()
    {
        RecordBatch batch = _batches[_batchIndex];
        IReadOnlyList<Record> records = batch.Records;
        _currentRecords = records;
        _currentRecordsCount = records.Count;

        // Cache raw array for direct indexing (bypasses lazy-list indexer overhead).
        // Lists that resolve to no array (fault-modelling doubles) stay on the lazy
        // per-access indexer via _fallbackCurrentRecord.
        _currentRecordsArray = batch.GetParsedRecordsArray()
            ?? records as Record[]
            ?? (records is Protocol.Records.LazyRecordList lazyList ? lazyList.GetParsedArray() : null);
        _currentRecordsArrayOffset = batch.GetParsedRecordsOffset();

        CurrentBaseOffset = batch.BaseOffset;
        if (_stopAtOffsetExclusive >= 0
            && CurrentBaseOffset + batch.LastOffsetDelta >= _stopAtOffsetExclusive)
        {
            _currentRecordsCount = FindSnapshotRecordCount(records);
        }

        CurrentPartitionLeaderEpoch = batch.PartitionLeaderEpoch;
        if ((batch.Attributes & RecordBatchAttributes.TimestampTypeLogAppendTime) != 0)
        {
            CurrentBaseTimestamp = batch.MaxTimestamp;
            _currentTimestampDeltaMask = 0;
            CurrentTimestampType = TimestampType.LogAppendTime;
        }
        else
        {
            CurrentBaseTimestamp = batch.BaseTimestamp;
            _currentTimestampDeltaMask = -1;
            CurrentTimestampType = TimestampType.CreateTime;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int FindSnapshotRecordCount(IReadOnlyList<Record> records)
    {
        if (CurrentBaseOffset >= _stopAtOffsetExclusive)
        {
            return 0;
        }

        int low = 0;
        int high = _currentRecordsCount;
        // Offset deltas are monotonic within a Kafka record batch, so a lower-bound
        // search avoids walking every record in the excluded suffix.
        while (low < high)
        {
            int middle = low + ((high - low) >> 1);
            int offsetDelta = _currentRecordsArray is { } recordsArray
                ? recordsArray[_currentRecordsArrayOffset + middle].OffsetDelta
                : records[middle].OffsetDelta;
            if (CurrentBaseOffset + offsetDelta < _stopAtOffsetExclusive)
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

    /// <summary>
    /// Advances to the next record across all batches.
    /// Returns false when no more records are available.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        Debug.Assert(Volatile.Read(ref _disposed) == 0, "MoveNext() called after Dispose()");

        if (IsExhausted)
        {
            return false;
        }

        if (_hasBufferedCurrent)
        {
            _hasBufferedCurrent = false;
            return true;
        }

        // First call - start at first batch, first record
        if (_batchIndex < 0)
        {
            _batchIndex = 0;
            _recordIndex = 0;
            if (!HasCurrentRecordOrMarkExhausted())
            {
                return false;
            }

            return _skipRecordsBelowOffset < 0 || SkipRecordsBelowStartOffset();
        }

        // Try next record in current batch (uses cached count to avoid Records property access)
        _recordIndex++;
        if (_recordIndex < _currentRecordsCount)
        {
            return true;
        }

        // Move to next batch
        _batchIndex++;
        _recordIndex = 0;
        return HasCurrentRecordOrMarkExhausted();
    }

    /// <summary>
    /// Advances to the next record and makes the following <see cref="MoveNext"/> return it.
    /// Used when a bounded batch reaches its record limit and must distinguish
    /// "more records remain" from "fetch exhausted" without dropping the next record.
    /// </summary>
    internal bool TryBufferNext()
    {
        if (IsExhausted)
        {
            return false;
        }

        if (_hasBufferedCurrent)
        {
            return true;
        }

        if (!MoveNext())
        {
            return false;
        }

        _hasBufferedCurrent = true;
        return true;
    }

    /// <summary>
    /// Makes the next <see cref="MoveNext"/> replay the current record. Used when a
    /// concurrent control-plane change suppresses delivery after the record was read.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void BufferCurrentForRedelivery()
    {
        Debug.Assert(!_hasBufferedCurrent, "Current record is already buffered.");
        _hasBufferedCurrent = true;
    }

    private bool HasCurrentRecordOrMarkExhausted()
    {
        if (HasCurrentRecord())
        {
            return true;
        }

        IsExhausted = true;
        return false;
    }

    /// <summary>
    /// Advances past leading records below the delivery floor. This can span multiple
    /// batches when a response overlaps previously published data. It runs only when
    /// iteration starts and adds no per-record check to steady-state iteration.
    /// Parsed arrays use lower-bound search; other lists retain sequential fault timing.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool SkipRecordsBelowStartOffset()
    {
        while (CurrentBaseOffset + CurrentRecord.OffsetDelta < _skipRecordsBelowOffset)
        {
            if (_currentRecordsArray is { } records)
            {
                // Kafka offset deltas are ordered but may have gaps after compaction.
                // Search the parsed batch slice instead of visiting every excluded record.
                int low = _recordIndex + 1;
                int high = _currentRecordsCount;
                while (low < high)
                {
                    int middle = low + ((high - low) >> 1);
                    if (CurrentBaseOffset + records[_currentRecordsArrayOffset + middle].OffsetDelta < _skipRecordsBelowOffset)
                    {
                        low = middle + 1;
                    }
                    else
                    {
                        high = middle;
                    }
                }

                _recordIndex = low;
            }
            else
            {
                // Non-array lists retain sequential fault timing: looking ahead could
                // throw before a valid included record has been delivered.
                _recordIndex++;
            }

            if (_recordIndex < _currentRecordsCount)
            {
                continue;
            }

            _batchIndex++;
            _recordIndex = 0;
            if (!HasCurrentRecordOrMarkExhausted())
            {
                return false;
            }
        }

        return true;
    }

    private bool HasCurrentRecord()
    {
        while (_batchIndex < _batches.Count)
        {
            // Skip aborted transaction data batches and control batches (commit/abort markers).
            // Control batches also advance the aborted transaction tracking state.
            if (ShouldSkipBatch(_batches[_batchIndex]))
            {
                _batchIndex++;
                _recordIndex = 0;
                continue;
            }

            // Cache batch-level state once per batch transition to avoid
            // per-message property indirection through RecordBatch.Records.
            CacheCurrentBatchState();

            if (_recordIndex < _currentRecordsCount)
            {
                return true;
            }
            // Empty batch, try next
            _batchIndex++;
            _recordIndex = 0;
        }

        return false;
    }

    /// <summary>
    /// Determines whether a batch should be skipped based on aborted transaction state.
    /// Control batches (commit/abort markers) are always skipped.
    /// Transactional data batches from aborted producers are skipped.
    /// </summary>
    private bool ShouldSkipBatch(RecordBatch batch)
    {
        RecordBatchAttributes attrs = batch.Attributes;

        // Control batches (commit/abort markers): never yield to consumer.
        // When encountering an abort control batch for an aborted producer,
        // advance the tracking state so subsequent committed batches from the
        // same producer are correctly included. Only dequeue when the control
        // batch offset is at or past the tracked first offset — this ensures
        // commit markers (which precede the aborted range) don't prematurely
        // consume queue entries.
        if ((attrs & RecordBatchAttributes.IsControlBatch) != 0)
        {
            if (_abortedProducers is not null &&
                _abortedProducers.TryGetValue(batch.ProducerId, out Queue<long>? queue) &&
                queue.Count > 0 &&
                batch.BaseOffset >= queue.Peek())
            {
                queue.Dequeue();
                if (queue.Count == 0)
                {
                    _abortedProducers.Remove(batch.ProducerId);
                }
            }

            return true;
        }

        // Transactional data batches: skip if from an aborted transaction.
        if ((attrs & RecordBatchAttributes.IsTransactional) != 0 &&
            _abortedProducers is not null &&
            _abortedProducers.TryGetValue(batch.ProducerId, out Queue<long>? q) &&
            q.Count > 0 &&
            batch.BaseOffset >= q.Peek())
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Disposes all record batches, releases the pooled network buffer memory,
    /// and returns this instance to the pool for reuse.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Delivery is finished with these records, even while a retained reference keeps their
        // storage. This instance can be pooled again as soon as the reference below is released.
        if (_fetchState is { } fetchState)
        {
            _fetchState = null;
            fetchState.RemoveBuffered(_bufferedRecords, _bufferedBytes);
        }

        ReleaseReference();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReleaseReference()
    {
        int remaining = Interlocked.Decrement(ref _referenceCount);
        Debug.Assert(remaining >= 0, "PendingFetchData reference count underflow.");
        if (remaining == 0)
        {
            ReleaseStorage();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReleaseStorage()
    {
        // Dispose all batches to mark them as disposed.
        // Indexing avoids boxing/enumerator allocation from the IReadOnlyList<T> interface.
        // The decompressed-memory charges of all batches go back to the fetch budget in one
        // release (one atomic and at most one waiter wake) rather than one per compressed batch.
        IReadOnlyList<RecordBatch> batches = _batches;
        var budgetRelease = default(DecompressedBudgetRelease);
        try
        {
            int headerGeneration = HeaderGeneration;
            for (int i = 0; i < batches.Count; i++)
            {
                batches[i].DisposeAndReturnConsumerBatch(this, headerGeneration, ref budgetRelease);
            }
        }
        finally
        {
            budgetRelease.Flush();
        }

        Record[]? parsedRecordSlab = _parsedRecordSlab;
        ArrayPool<Record>? parsedRecordSlabOwner = _parsedRecordSlabOwner;
        int parsedRecordSlabLength = _parsedRecordSlabLength;
        _parsedRecordSlab = null;
        _parsedRecordSlabOwner = null;
        _parsedRecordSlabLength = 0;
        if (parsedRecordSlab is not null)
        {
            // Records reference pooled Header[] arrays and frame slices, so clear exactly the used
            // range before the slab re-enters its pool (the batches above have already returned
            // their header arrays); the pool's own clearArray would memset the whole rounded-up bucket.
            parsedRecordSlab.AsSpan(0, parsedRecordSlabLength).Clear();
            // The owner is recorded in the same step that rents the slab (EagerParseAll), so a
            // non-null slab always has one.
            parsedRecordSlabOwner!.Return(parsedRecordSlab, clearArray: false);
        }

        // Return the batch list to the pool for reuse
        if (_batches is List<RecordBatch> batchList)
        {
            FetchResponsePartition.ReturnRecordBatchList(batchList);
        }

        // Release the pooled network buffer
        _memoryOwner?.Dispose();

        // Reset state for reuse
        _snapshotMarkerState?.ReleaseEndMarker(TopicPartition);
        _snapshotMarkerState = null;
        _batches = null!;
        _memoryOwner = null;
        _batchIndex = -1;
        _recordIndex = -1;
        _currentRecordsArray = null;
        _currentRecordsArrayOffset = 0;
        _currentRecords = null;
        _currentRecordsCount = 0;
        _fallbackCurrentRecord = default;
        _eagerParsed = false;
        _hasBufferedCurrent = false;
        _undecodableBatchError = null;
        _undecodableBatchOffset = -1;
        _yieldBatchIndex = -1;
        _yieldRecordIndex = -1;
        _yieldBuffered = false;
        _yieldExhausted = false;
        _error = null;
        ClaimsFetchPosition = false;
        HoldsPartitionFetch = false;
        ClaimedErrorPosition = NoErrorClaim;
        unchecked
        {
            _headerGeneration++;
            if (_headerGeneration == 0)
            {
                _headerGeneration = 1;
            }
        }

        CurrentBaseOffset = 0;
        CurrentPartitionLeaderEpoch = -1;
        CurrentBaseTimestamp = 0;
        _currentTimestampDeltaMask = -1;
        CurrentTimestampType = default;
        _checkpointOwner = null;
        LastYieldedOffset = -1;
        LastYieldedLeaderEpoch = -1;
        PublishedActiveConsumedPositionVersion = -1;
        PublishedActiveConsumedLeaderEpoch = -1;
        CachedStoredOffsetSlot = null;
        _adaptiveProcessingStarted = 0;
        ProvenOffset = -1;
        ProvenLeaderEpoch = -1;
        TotalBytesConsumed = 0;
        MessageCount = 0;
        IsExhausted = false;
        FetchEndOffsetExclusive = -1;
        FetchEndLeaderEpoch = -1;
        ReachedSnapshotEnd = false;
        SnapshotEndOffset = -1;
        _partitionEofOffset = -1;
        _emittedMessageCount = 0;
        _emittedBytesConsumed = 0;
        _skipRecordsBelowOffset = -1;
        _stopAtOffsetExclusive = -1;
        _bufferedBytes = 0;
        PartitionIndex = 0;
        TopicPartition = default;
        Topic = null!;
        _activityName = null;
        _abortedProducers?.Clear();

        Volatile.Read(ref s_pool).Return(this);
    }

    private static PendingFetchDataPoolState CreatePool(int capacity)
    {
        var state = new PendingFetchDataPoolState();
        state.Pool = new Reservoir.ObjectPool<PendingFetchData, PendingFetchDataPolicy>(
            new PendingFetchDataPolicy(state),
            capacity);
        return state;
    }

    // Snapshot and filtered-fetch state stays at the cold tail so adding bounded-consume
    // support does not move the cache-hot record iteration fields in this pooled object.
    private long _fetchEndOffsetExclusive = -1;
    private long _snapshotEndOffset = -1;
    private long _partitionEofOffset = -1;
    private long _stopAtOffsetExclusive = -1;
    private int _fetchEndLeaderEpoch = -1;
    private bool _reachedSnapshotEnd;
    private SnapshotConsumeState? _snapshotMarkerState;
    private int _maximumRecordCount = 1;

    /// <summary>
    /// Kafka FetchResponse partition header bytes (API version 11+): partition index (4), error code (2),
    /// high watermark (8), last stable offset (8), log start offset (8), aborted transactions count (4)
    /// and record set size (4), about 38 bytes.
    /// </summary>
    internal const int PerPartitionResponseOverhead = 38;

    /// <summary>
    /// The estimated response bytes this fetch holds in the consumer's prefetch accounting: the
    /// partition header plus each batch with its length prefix. Summed once in <see cref="Create"/>,
    /// so publish and release read the same value without scanning the batches again.
    /// </summary>
    internal long PrefetchedBytes => PerPartitionResponseOverhead + _bufferedBytes;

    // The partition state these records are counted in until Dispose. Once per fetched batch.
    private PartitionFetchState? _fetchState;
    private long _bufferedRecords;
    private long _bufferedBytes;

    private sealed class PendingFetchDataPoolState
    {
        public Reservoir.ObjectPool<PendingFetchData, PendingFetchDataPolicy> Pool = null!;
        public PendingFetchDataPoolState? MigrationTarget;
    }

    private readonly struct PendingFetchDataPolicy(PendingFetchDataPoolState state)
        : Reservoir.IPooledObjectDestroyPolicy<PendingFetchData>,
          Reservoir.INonThrowingResetPolicy
    {
        public PendingFetchData Create()
        {
            return new();
        }

        public bool TryReset(PendingFetchData item)
        {
            return true;
        }

        public void Destroy(PendingFetchData item)
        {
            PendingFetchDataPoolState? target = Volatile.Read(ref state.MigrationTarget);
            if (target is null)
            {
                return;
            }

            while (Volatile.Read(ref target.MigrationTarget) is { } next)
            {
                target = next;
            }

            target.Pool.Return(item);
        }
    }
}

internal sealed class SnapshotConsumeState
{
    private readonly object _gate = new();
    private readonly Dictionary<TopicPartition, long> _endOffsets;
    private readonly Dictionary<TopicPartition, long> _startOffsets;
    private readonly TopicPartitionSet _assignment;
    private readonly TopicPartitionSet _paused;
    private readonly HashSet<TopicPartition> _completed = [];
    private readonly HashSet<TopicPartition> _queuedEndMarkers = [];
    private int _remaining;
    private int _consumerStateInvalidated;

    public SnapshotConsumeState(
        Dictionary<TopicPartition, long> endOffsets,
        TopicPartitionSet? assignment = null,
        TopicPartitionSet? paused = null,
        Dictionary<TopicPartition, long>? startOffsets = null)
    {
        _endOffsets = endOffsets;
        _startOffsets = startOffsets ?? [];
        _assignment = assignment ?? new HashSet<TopicPartition>(endOffsets.Keys);
        _paused = paused ?? new HashSet<TopicPartition>();
        _remaining = endOffsets.Count;
    }

    public bool IsComplete => Volatile.Read(ref _remaining) == 0;
    public TopicPartitionSet Assignment => _assignment;
    public Dictionary<TopicPartition, long> StartOffsets => _startOffsets;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetEndOffset(TopicPartition partition, out long endOffset)
    {
        return _endOffsets.TryGetValue(partition, out endOffset);
    }

    public bool IsPartitionComplete(TopicPartition partition)
    {
        lock (_gate)
        {
            return _completed.Contains(partition);
        }
    }

    public bool Complete(TopicPartition partition)
    {
        lock (_gate)
        {
            if (!_endOffsets.ContainsKey(partition) || !_completed.Add(partition))
            {
                return false;
            }

            Volatile.Write(ref _remaining, _remaining - 1);
            return true;
        }
    }

    public bool TryQueueEndMarker(TopicPartition partition, long visibleEndOffset, out long endOffset)
    {
        if (!_endOffsets.TryGetValue(partition, out endOffset) || visibleEndOffset < endOffset)
        {
            return false;
        }

        lock (_gate)
        {
            return !_completed.Contains(partition) && _queuedEndMarkers.Add(partition);
        }
    }

    public void ReleaseEndMarker(TopicPartition partition)
    {
        lock (_gate)
        {
            _queuedEndMarkers.Remove(partition);
        }
    }

    public void InvalidateConsumerState()
    {
        Volatile.Write(ref _consumerStateInvalidated, 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasConsumerStateChanged(
        TopicPartitionSet assignment,
        TopicPartitionSet paused)
    {
        return Volatile.Read(ref _consumerStateInvalidated) != 0
            || !ReferenceEquals(_assignment, assignment)
            || !ReferenceEquals(_paused, paused);
    }
}

internal sealed class SnapshotStateChangedException()
    : InvalidOperationException(
        "The consumer assignment or pause state changed while a snapshot enumeration was active.");

internal static class ConsumerFetchPools
{
    private static readonly PendingFetchDataListPool s_pendingFetchDataLists = new();
    private static readonly FetchRequestTopicListPool s_fetchRequestTopicLists = new();
    private static readonly FetchRequestPartitionListPool s_fetchRequestPartitionLists = new();

    internal static List<PendingFetchData> RentPendingFetchDataList()
    {
        List<PendingFetchData> list = s_pendingFetchDataLists.Rent();
        return list;
    }

    internal static void ReturnPendingFetchDataList(List<PendingFetchData> list)
    {
        s_pendingFetchDataLists.Return(list);
    }

    internal static List<FetchRequestTopic> RentFetchRequestTopicList(int capacity)
    {
        List<FetchRequestTopic> list = s_fetchRequestTopicLists.Rent();
        list.EnsureCapacity(capacity);
        return list;
    }

    internal static List<FetchRequestPartition> RentFetchRequestPartitionList(int capacity)
    {
        List<FetchRequestPartition> list = s_fetchRequestPartitionLists.Rent();
        list.EnsureCapacity(capacity);
        return list;
    }

    /// <summary>
    /// Appends a topic entry to a rented topic list, reusing the entry the list held at that
    /// index the last time it was returned.
    /// </summary>
    internal static void AddFetchRequestTopic(
        List<FetchRequestTopic> list,
        string topic,
        Guid topicId,
        List<FetchRequestPartition> partitions)
    {
        if (list is RecyclingList<FetchRequestTopic> recycling
            && recycling.TryTakeRecycled() is { } recycled)
        {
            recycled.Reinitialize(topic, topicId, partitions);
            list.Add(recycled);
            return;
        }

        list.Add(new FetchRequestTopic
        {
            Topic = topic,
            TopicId = topicId,
            Partitions = partitions
        });
    }

    /// <summary>
    /// Appends a partition entry to a rented partition list, reusing the entry the list held at
    /// that index the last time it was returned.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void AddFetchRequestPartition(
        List<FetchRequestPartition> list,
        int partition,
        long fetchOffset,
        int currentLeaderEpoch,
        int lastFetchedEpoch,
        long logStartOffset,
        int partitionMaxBytes)
    {
        if (list is RecyclingList<FetchRequestPartition> recycling
            && recycling.TryTakeRecycled() is { } recycled)
        {
            recycled.Reinitialize(
                partition,
                fetchOffset,
                currentLeaderEpoch,
                lastFetchedEpoch,
                logStartOffset,
                partitionMaxBytes);
            list.Add(recycled);
            return;
        }

        list.Add(new FetchRequestPartition
        {
            Partition = partition,
            FetchOffset = fetchOffset,
            CurrentLeaderEpoch = currentLeaderEpoch,
            LastFetchedEpoch = lastFetchedEpoch,
            LogStartOffset = logStartOffset,
            PartitionMaxBytes = partitionMaxBytes
        });
    }

    internal static void ReturnFetchRequestPartitionList(List<FetchRequestPartition> list)
    {
        s_fetchRequestPartitionLists.Return(list);
    }

    internal static void ReturnFetchRequestTopics(List<FetchRequestTopic> topics)
    {
        for (int i = 0; i < topics.Count; i++)
        {
            if (topics[i].Partitions is List<FetchRequestPartition> partitions)
            {
                s_fetchRequestPartitionLists.Return(partitions);
            }
        }

        s_fetchRequestTopicLists.Return(topics);
    }

    private sealed class PendingFetchDataListPool() : ObjectPool<List<PendingFetchData>>(maxPoolSize: 64)
    {
        protected override List<PendingFetchData> Create()
        {
            return [];
        }

        protected override void Reset(List<PendingFetchData> item)
        {
            item.Clear();
        }
    }

    private sealed class FetchRequestTopicListPool() : ObjectPool<List<FetchRequestTopic>>(maxPoolSize: 64)
    {
        protected override List<FetchRequestTopic> Create()
        {
            return new RecyclingList<FetchRequestTopic>();
        }

        protected override void Reset(List<FetchRequestTopic> item)
        {
            RecyclingList<FetchRequestTopic>.Recycle(item);
        }
    }

    private sealed class FetchRequestPartitionListPool() : ObjectPool<List<FetchRequestPartition>>(maxPoolSize: 128)
    {
        protected override List<FetchRequestPartition> Create()
        {
            return new RecyclingList<FetchRequestPartition>();
        }

        protected override void Reset(List<FetchRequestPartition> item)
        {
            RecyclingList<FetchRequestPartition>.Recycle(item);
        }
    }

    /// <summary>
    /// A pooled request list that keeps the entries it held when returned, so the next request
    /// built in it reinitializes them instead of allocating new ones. A list is returned only
    /// after its request has been written, and the entries belong to the list alone: the fetch
    /// session handler keeps references to them only until its next build.
    /// Add entries to a rented list only through <see cref="AddFetchRequestTopic"/> or
    /// <see cref="AddFetchRequestPartition"/>: a plain <c>Add</c> of another object would leave the
    /// recycled entry for that index to be reinitialized while another request still uses it.
    /// </summary>
    internal sealed class RecyclingList<T> : List<T>
        where T : class
    {
        private T[] _recycled = [];
        private int _recycledCount;

        internal static void Recycle(List<T> list)
        {
            if (list is RecyclingList<T> recycling)
            {
                recycling.KeepEntries();
            }

            list.Clear();
        }

        /// <summary>The entry the list held at the next index, if it had one.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal T? TryTakeRecycled()
        {
            int index = Count;
            return index < _recycledCount ? _recycled[index] : null;
        }

        private void KeepEntries()
        {
            int count = Count;
            if (count <= _recycledCount)
            {
                // The first entries reused the recycled ones, so the list already holds them.
                return;
            }

            if (_recycled.Length < count)
            {
                Array.Resize(ref _recycled, count);
            }

            for (int i = _recycledCount; i < count; i++)
            {
                _recycled[i] = this[i];
            }

            _recycledCount = count;
        }
    }
}

/// <summary>
/// Kafka consumer implementation.
/// </summary>
/// <remarks>
/// <para><b>Thread-safety:</b> One read at a time. Methods that use the fetched records
/// (<see cref="ConsumeAsync"/>, <see cref="Subscribe(string[])"/>, <see cref="Assign(TopicPartition[])"/>,
/// <see cref="Seek"/>, <see cref="CommitAsync(CancellationToken)"/>, etc.) are NOT thread-safe and must
/// not run while a read is pending. <see cref="IKafkaConsumer{TKey,TValue}"/>,
/// <see cref="IConsumerPartitions"/> and <see cref="IConsumerPositions"/> list the calls that can.
/// For parallel consumption, use multiple consumers in a consumer group.</para>
/// <para>However, internal background tasks run concurrently with the user thread:</para>
/// <list type="bullet">
///   <item><description><b>Prefetch loop</b> (<see cref="PrefetchLoopAsync"/>): Runs on a background
///     thread when <c>QueuedMinMessages &gt; 1</c>, fetching records ahead of the consume loop.
///     Coordinates with the user thread via the bounded <see cref="_prefetchBuffer"/> and
///     lock-free <see cref="_eofEmitted"/> for EOF state.</description></item>
///   <item><description><b>Heartbeat</b> (managed by <see cref="ConsumerCoordinator"/>): Sends
///     periodic heartbeats to the group coordinator on a background thread to keep the consumer
///     alive in the group.</description></item>
///   <item><description><b>Auto-commit</b> (<see cref="AutoCommitLoopAsync"/>): Periodically
///     commits consumed offsets on a background thread when <c>OffsetCommitMode.Auto</c> is
///     enabled.</description></item>
/// </list>
/// <para>Thread-safe data structures (<see cref="ConcurrentDictionary{TKey,TValue}"/>,
/// <see cref="ConcurrentQueue{T}"/>, <see cref="System.Threading.Channels.Channel{T}"/>)
/// and locks (<see cref="_assignmentLock"/>) are used to coordinate
/// between the user thread and these background tasks.</para>
/// </remarks>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
public sealed partial class KafkaConsumer<TKey, TValue> :
    IKafkaConsumer<TKey, TValue>,
    IKafkaClientInstanceIdentity,
    IKafkaClientStatusProvider,
    IBoundedKafkaConsumer<TKey, TValue>,
    IConsumerGroupLiveness,
    IConsumerPositions,
    IConsumerCommittedOffsets,
    IConsumerLag,
    IRequestWriteSequenceSource,
    IClientTelemetrySource,
    IConsumerPartitions,
    IConsumerOffsets,
    IConsumerRebalanceEventSource,
    IConsumerRecordOwnership<TKey, TValue>,
    IConsumerFetchControl,
    IConsumerLoggerFactorySource,
    IConsumerOffsetStoreTimingConfiguration,
    IConsumerConfigurationInfo,
    IConsumerBatchOffsetStore,
    IProcessingRetryPolicySource,
    DeadLetter.IRawRecordAccessor,
    IBudgetedInstance
{
    internal ValueTask CloseConnectionsForTestingAsync()
    {
        return _connectionPool.CloseAllAsync();
    }

    /// <summary>
    /// Delay in milliseconds when all assigned partitions are paused, to prevent
    /// a tight spin loop that would starve CPU while still allowing responsive
    /// cancellation and timeout handling (~10 checks per second).
    /// </summary>
    private const int AllPartitionsPausedDelayMs = 100;

    /// <summary>
    /// How many streamed records the buffered drain yields between cancellation/refresh
    /// checks. Internal so benchmarks can keep their seeded record totals off this
    /// boundary instead of hard-coding a copy that drifts.
    /// </summary>
    internal const int PollRefreshRecordInterval = 32;

    private const int MaxConsecutivePrefetchErrors = 50;
    private const int MaxConsecutiveEmptyParsedFetches = 3;
    private const int MaxRepeatedDeterministicPrefetchFailures = 3;
    private const int MaxDeserializerPreparationAttemptsPerComponent = 2;
    private const long FilterRefreshIntervalMilliseconds = 30_000;
    private readonly ConsumerOptions _options;

    /// <summary>
    /// The effective options this consumer was built with. Exposed for tests that
    /// verify builder/preset-to-options mapping.
    /// </summary>
    internal ConsumerOptions Options => _options;

    // Current budget limit in bytes (mutated live by DekafMemoryBudget rebalancing).
    private long _currentQueuedMaxBytes;

    internal ulong CurrentQueuedMaxBytes => (ulong)Volatile.Read(ref _currentQueuedMaxBytes);

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();

        private NoopDisposable()
        {
        }

        public void Dispose()
        {
        }
    }

    private readonly struct ApiTimeoutScope : IDisposable
    {
        private readonly CancellationTokenSource _timeoutSource;
        private readonly CancellationToken _callerToken;
        private readonly long _startedAt;
        private readonly int _timeoutMs;

        public ApiTimeoutScope(
            int timeoutMs,
            CancellationToken callerToken,
            Action<CancellationTokenSource, int>? scheduleTimeout = null)
        {
            _timeoutMs = timeoutMs;
            _callerToken = callerToken;
            _startedAt = Stopwatch.GetTimestamp();
            _timeoutSource = callerToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(callerToken)
                : new CancellationTokenSource();
            if (scheduleTimeout is null)
            {
                _timeoutSource.CancelAfter(timeoutMs);
            }
            else
            {
                scheduleTimeout(_timeoutSource, timeoutMs);
            }
        }

        public CancellationToken Token => _timeoutSource.Token;

        public bool DefaultTimeoutExpired =>
            !_callerToken.IsCancellationRequested && _timeoutSource.IsCancellationRequested;

        public KafkaTimeoutException CreateTimeoutException(string operation, Exception innerException)
        {
            // A retried operation reports the failure it was still hitting as the cancellation's
            // cause (RetryHelper deadline mode); that failure is what the caller needs to see.
            if (innerException is OperationCanceledException { InnerException: { } cause })
            {
                innerException = cause;
            }

            var configured = TimeSpan.FromMilliseconds(_timeoutMs);
            return new KafkaTimeoutException(
                TimeoutKind.Api,
                Stopwatch.GetElapsedTime(_startedAt),
                configured,
                $"Consumer API operation '{operation}' did not complete within default API timeout ({_timeoutMs}ms)",
                innerException);
        }

        public void Dispose()
        {
            _timeoutSource.Dispose();
        }
    }

    void IBudgetedInstance.OnBudgetChanged(ulong newLimit)
    {
        Interlocked.Exchange(ref _currentQueuedMaxBytes, (long)newLimit);
        RatchetRecordWrapperPools(_assignmentSnapshot.Count);
    }

    private readonly IDeserializer<TKey> _keyDeserializer;
    private readonly IDeserializer<TValue> _valueDeserializer;
    private readonly bool _hasRecordHeaderDeserializers;
    // Both deserializers are shared built-ins that ignore SerializationContext, so the per-record
    // paths decode inline instead of populating the thread-static context and dispatching.
    private readonly bool _usesBuiltInDeserializers;
    private readonly RecordHeaderRoutingPlan? _recordHeaderRoutingPlan;
    private readonly Headers? _recordHeaderDeserializationHeaders;
    // Non-null when the user configured an IAsyncDeserializer for that component (issue #2309:
    // deserializers that perform per-record I/O, e.g. envelope decryption with short-lived keys).
    // When either is set, ConsumeAsync/ConsumeOneAsync await deserialization per record before
    // constructing the ConsumeResult; the corresponding sync slot holds a throwing
    // AsyncOnlyDeserializerPlaceholder and ConsumeBatchAsync (synchronous iteration) throws.
    private readonly IAsyncDeserializer<TKey>? _asyncKeyDeserializer;
    private readonly IAsyncDeserializer<TValue>? _asyncValueDeserializer;
    private readonly bool _asyncKeyUsesRecordHeaders;
    private readonly bool _asyncValueUsesRecordHeaders;
    private readonly bool _hasAsyncDeserializers;
    private readonly Headers? _asyncDeserializationHeaders;
    private readonly IAsyncDeserializerPreparer<TKey>? _keyDeserializerPreparer;
    private readonly IAsyncDeserializerPreparer<TValue>? _valueDeserializerPreparer;
    private readonly bool _hasDeserializerPreparers;
    private readonly IConnectionPool _connectionPool;
    private readonly ClientStateNotifier? _clientStateNotifier;
    private readonly MetadataManager _metadataManager;
    private readonly ClientTelemetryMetricCollector _telemetryMetricCollector;
    private readonly ClientTelemetryManager _telemetryManager;
    private readonly FetchBufferMemoryPool _fetchBufferMemoryPool;
    private readonly Diagnostics.ConsumerFetchBufferStateSource _fetchBufferMetricSource;
    private readonly IDekafMemoryBudget _memoryBudget;
    private readonly bool _ownsInfrastructure;
    private readonly IDisposable? _sharedTopicRegistration;
    private readonly ConsumerCoordinator? _coordinator;
    private readonly Func<bool> _tryRecordPollFast;
    // Cached once: an instance method group allocates a new delegate per conversion,
    // and every yielded batch builds a BatchIterationGuard.
    private readonly BatchIterationContinuation _getBatchIterationStatus;
    private readonly CompressionCodecRegistry _compressionCodecs;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly ILogger _logger;

    // _subscription is the authoritative store; _subscriptionSnapshot (below) is its
    // lock-free read side, republished after every mutation. Hot paths must read the
    // snapshot: ConcurrentDictionary.Count/IsEmpty acquire every stripe lock (issue
    // #2211). The _paused/_pausedSnapshot pair follows the same split.
    private readonly ConcurrentDictionary<string, byte> _subscription = new();
    private readonly HashSet<TopicPartition> _assignment = [];
    private volatile HashSet<TopicPartition> _assignmentSnapshot = [];

    // ConsumeOneAsync's cached head-fetch assignment check (consumer thread only); see
    // IsHeadFetchAssignedForConsumeOne.
    private HashSet<TopicPartition>? _consumeOneAssignedSnapshot;
    private PendingFetchData? _consumeOneAssignedFetch;
    private int _consumeOneAssignedFetchGeneration;
    private readonly ConcurrentDictionary<TopicPartition, byte> _paused = new();
    private volatile StringSet _subscriptionSnapshot = new HashSet<string>();
    // The partitions that are not delivered: the application's pauses (_paused) and
    // _unsubscribedPartitions. The application sees only its own pauses (_applicationPausedSnapshot).
    private volatile TopicPartitionSet _pausedSnapshot = new HashSet<TopicPartition>();
    private volatile TopicPartitionSet _applicationPausedSnapshot = new HashSet<TopicPartition>();
    // Assigned partitions whose topic a later Subscribe removed. The group owns them until it
    // revokes them, so they keep their position and stored offset for the revocation's commit, but
    // like paused partitions they are neither fetched nor delivered. Replaced, never mutated, with
    // each assignment snapshot.
    private static readonly HashSet<TopicPartition> s_noUnsubscribedPartitions = [];
    private volatile HashSet<TopicPartition> _unsubscribedPartitions = s_noUnsubscribedPartitions;
    private int _pausedSnapshotVersion;

    // Pattern subscription support
    private volatile Func<string, bool>? _topicFilter;
    private volatile string? _topicPattern;
    private long _lastFilterRefreshTicks;

    private bool IsGroupSubscribed
        => _topicFilter is not null || _topicPattern is not null || _subscriptionSnapshot.Count != 0;

    // Thread-safety notes:
    // - _positions and _fetchPositions use ConcurrentDictionary for thread-safe reads/writes
    // - Individual operations (e.g., dict[key] = value) are atomic, but sequences like:
    //     _positions[tp] = offset;
    //     _fetchPositions[tp] = offset;
    //   are NOT atomic across both dictionaries. This is a benign race - the worst case is
    //   a single fetch using a stale position before being updated by the next operation.
    //   Adding locks would defeat the purpose of lock-free consumption.
    private readonly ConcurrentDictionary<TopicPartition, long> _positions = new();      // Consumed position (what app has seen)
    // The stored offset of each partition with the ownership it was stored under (the partition's
    // ownership start S for a group-managed consumer, 0 otherwise) and its leader epoch, in one
    // slot per partition updated in place. A commit takes a dirty slot only when its ownership is
    // the partition's current one, so a store validated under an ended ownership never commits.
    private readonly ConcurrentDictionary<TopicPartition, StoredOffsetSlot> _storedOffsetSlots = new();
    private static readonly Func<TopicPartition, StoredOffsetSlot> s_createStoredOffsetSlot = static _ => new StoredOffsetSlot();
    // Bumped by every RemoveStoredOffset, so a slot a fetch cached before a removal is looked up again.
    private int _storedOffsetSlotRemovals;
    // Group-managed (subscribed) consumer; republished with the subscription snapshot.
    private volatile bool _isGroupManaged;
    private readonly ConcurrentDictionary<TopicPartition, long> _fetchPositions = new(); // Fetch position (what to fetch next)
    // Seeks and pauses an OnPartitionsAssigned callback makes for a partition it announced belong to
    // the ownership that callback starts, which assignment sync has not initialized yet.
    //
    // Three assignments are in play and must not be confused:
    //   published     the coordinator's current assignment and version (callbacks announce it)
    //   synchronized  _assignment/_assignmentSnapshot: what a sync pass has applied, possibly a pass
    //                 later cancelled, failed or superseded before its acknowledgement
    //   acknowledged  _acknowledgedCoordinatorAssignment: the last pass the coordinator confirmed
    //                 was still the published version (AcknowledgeAssignmentSync returned true).
    //                 It names partitions; ownership identity is the coordinator's monotonic
    //                 revocation sequence: P's acknowledged ownership has ended when P's latest
    //                 revocation sequence is newer than the ones acknowledged passes covered
    // Callback state is completed only by an acknowledged pass, and abandon decides which pauses
    // survive from the acknowledged assignment, never from a merely synchronized one.
    //
    // Per partition P, the state and every transition (tested by RebalanceCallbackStateTransitions):
    //
    //   _pendingRebalanceSeeks[P]      seek staged by such a callback (either listener kind)
    //   _rebalancePausedPartitions[P]  the callback paused P: true while that ownership is current,
    //                                  false once P is revoked or lost after the callback
    //   _unacknowledgedAppliedRebalanceSeeks[P]  the staged seek a sync pass applied, not yet acked
    //
    //   callback Seek      -> staged, unless P was revoked since the callback's notification
    //                         (StageRebalanceSeek); applied at once if P is already synchronized
    //   callback Pause     -> _paused[P] and marker true, one step under _pauseStateLock and the
    //                         revocation lock
    //   stale callback     -> P revoked or lost since the callback's notification (even if the
    //                         callback since synchronized a newer ownership): its Pause, Resume and
    //                         Seek of P are no-ops, decided before anything changes
    //   revoke / lost      -> staged seek dropped; marker true -> false (the pause stays in _paused
    //                         until cleanup, which knows whether P was ever synchronized)
    //   Resume             -> _paused[P] and marker removed together, under _pauseStateLock
    //                         (not from a stale callback)
    //   sync cleanup       -> P revoked and not reassigned: all of it removed (RemovePartitionState).
    //                         P reassigned: previous ownership's pause and position cleared; marker
    //                         true restores the pause and stays (a retried pass restores it again);
    //                         marker false is removed; the staged seek stays
    //   sync position init -> staged seek applied but kept staged; recorded as applied (latest per P)
    //   sync retry         -> (cancelled, failed, superseded) revocations restored; the next pass
    //                         repeats cleanup and initialization with the same marker and seek
    //   sync ack           -> only when the coordinator confirms the pass's version is still the
    //                         published one: applied seeks removed if unchanged, the acknowledged
    //                         assignment recorded. A pass superseded between its version check and
    //                         the ack (classification-only or real change) completes nothing.
    //                         Markers left are inert (the next revocation flips them false, cleanup
    //                         or Resume removes them)
    //   reclassified       -> (newly expanded, reinitialized) staged seek and marker kept: same
    //                         ownership
    //   queued callback    -> stages only if the heartbeat whose response published its assignment
    //                         was stamped with the current subscription generation: any abandon
    //                         after that request was built (before or after publication, or during
    //                         the callback) ends its staging. The membership and heartbeat loop
    //                         outlive an abandon; their responses answer the abandoned subscription
    //                         until the consumer ensures the group with a newer one
    //   abandon            -> Unsubscribe, Subscribe (topics, filter or pattern; replacing another
    //                         subscription keeps the synchronized partitions), Assign, Unassign,
    //                         IncrementalAssign before sync: every staged seek and marker dropped,
    //                         the pause of a marked partition removed unless the marker is current
    //                         and P is in the acknowledged assignment and not revoked since (the
    //                         pause was made under the acknowledged ownership), the acknowledged
    //                         assignment reset, and a running assigned
    //                         callback's staging ended (its later seeks, pauses and position reads
    //                         act on the consumer directly)
    //   close              -> as abandon, after the synchronized partitions are removed
    //   abandon also drops the revocation-sequence bookkeeping (pruned on the coordinator too):
    //                         manual assignment never acknowledges a group sync
    private readonly ConcurrentDictionary<TopicPartition, TopicPartitionOffset> _pendingRebalanceSeeks = new();
    private readonly ConcurrentDictionary<TopicPartition, bool> _rebalancePausedPartitions = new();
    // Guarded by _assignmentLock. At most one entry per partition, so retries do not accumulate.
    private readonly Dictionary<TopicPartition, TopicPartitionOffset> _unacknowledgedAppliedRebalanceSeeks = [];
    // The group assignment of the last sync pass the coordinator confirmed as current (see the
    // states above); empty after an abandon. Replaced, never mutated. Written under _assignmentLock.
    private volatile HashSet<TopicPartition> _acknowledgedCoordinatorAssignment = [];
    // Revocation sequences (the coordinator's, monotonic) by partition: drained by sync passes
    // since the last acknowledged one, and covered by acknowledged passes. A partition was revoked
    // since its acknowledged ownership when the coordinator's latest revocation sequence for it is
    // newer than the acknowledged one. A superseded pass's drained sequences are covered by the
    // next acknowledged pass, whichever path acknowledges it. Entries covered with no newer
    // revocation are pruned on both sides at acknowledgement. Guarded by _assignmentLock.
    private readonly Dictionary<TopicPartition, long> _drainedRevocationSequences = [];
    private readonly Dictionary<TopicPartition, long> _acknowledgedRevocationSequences = [];
    // Serializes each Pause/Resume with assignment cleanup's clear-then-restore of a partition's
    // pause, so neither interleaves inside the other's check-then-act. Taken before
    // _coordinatorRevokedPartitionsPendingFetchClearLock, never while holding it. Not per message.
    private readonly object _pauseStateLock = new();
    // Last consumed record-batch leader epoch. Sent as FetchRequest.LastFetchedEpoch while the
    // fetch position is the consumed position (no prefetch, or just after a seek/reset).
    private readonly ConcurrentDictionary<TopicPartition, int> _lastConsumedLeaderEpochs = new();
    // Leader epoch of the batch that ended at the prefetch position, which runs ahead of the
    // consumed one. Kept with that position (see FetchedLeaderEpoch) so an epoch recorded for
    // another position is never paired with the current one.
    private readonly ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch> _lastFetchedLeaderEpochs = new();
    // Position initialization leaves a partition without a position while its committed offset
    // cannot be read yet (a pending transaction's offsets, or a lookup that kept failing for a
    // retriable reason). Monotonic time at which a poll retries it (0 = nothing deferred), and how many
    // passes in a row deferred partitions, for the backoff.
    private long _deferredPositionRetryDueMs;
    private int _deferredPositionAttempts;
    private readonly ConcurrentDictionary<TopicPartition, WatermarkCacheEntry> _watermarks = new(); // Cached watermark offsets from fetch responses
    private readonly ConcurrentDictionary<TopicPartition, int> _watermarkAssignmentVersions = new();
    // Fetch generation at which each assigned partition's current ownership began, and the latest
    // ownership start or end: a record fetched after it, with no coordinator change since the last
    // sync, belongs to a current ownership without further lookups.
    // Record ownership invariants. One process-wide 64-bit counter (PendingFetchData's fetch
    // generation) orders three kinds of events; each takes a new, larger value:
    //   F  a record-bearing fetch is created (the value its records carry, low 32 bits);
    //   R  the coordinator publishes a revocation or loss of partitions (NotifyRevoking, before
    //      any revocation callback runs, before the revocation is enqueued for sync);
    //   S  assignment sync publishes a partition's ownership start (new or assigned again).
    // State, per partition:
    //   _ownershipStartGenerations[p] = S of the current ownership; absent iff p is unassigned.
    //   _pendingRevocations[p] = latest R not yet applied by a sync. An immutable map, replaced
    //      under _pendingRevocationsLock and published with one volatile write, so an R becomes
    //      visible for all its partitions at once (that write is its linearization point). Raised
    //      only by the R hook (never lowered); an entry is removed only by the sync publication
    //      that drained exactly that R or a later one (ForgetDrainedRevocations compares with the
    //      drained entry's own generation, never with the counter, so an R taken but not yet
    //      enqueued during a drain survives it). The sync forgets it last, under _snapshotStateGate,
    //      after it cleared the old ownership's stored offsets and positions; a stored-offset
    //      commit decides ownership under that gate too, so it never sees stale state as owned.
    //   _latestOwnershipChangeFetchGeneration = max over every R and S (only raised; an R raises
    //      it before its map is published).
    // Stored offsets carry the ownership they were stored under (one StoredOffsetSlot per
    //   partition: S of the record's fetch, or of the partition at an explicit store/seek; 0 when
    //   not group-managed). A slot never takes a store of an earlier ownership than it holds
    //   (starts only grow). A commit takes a slot only if its ownership is the partition's current
    //   S, so a store validated under an ownership that ended before the write landed never
    //   commits; such a slot is marked clean by the commit path.
    // Rewinds the hosted service makes (pause and seek) are decided and applied in one step under
    //   _snapshotStateGate (RewindIfOwned), so an ownership change cannot fall between them.
    // Member epoch: the coordinator publishes a heartbeat's new member epoch only after it has
    //   recorded that heartbeat's revocations (R). A stored-offset commit reads the epoch first
    //   and decides ownership after, so with the new epoch it also sees the revocation pending;
    //   with the old one the broker rejects it (StaleMemberEpoch) once the revocation completed.
    // f is the full 64-bit generation: read from the record's fetch while that fetch is in the
    //   same use, else expanded from the 32 bits the result keeps (exact within 2^32 generations).
    // Classification of a record of p with fetch generation f (f = 0: not from a fetch, unknown):
    //   Ended             p unassigned, or f < S(p) (fetched under an earlier ownership);
    //   RevocationPending an unapplied R exists for p;
    //   Owned             otherwise.
    // Fast path: no pending R at all, f > latest change, and the coordinator's assignment version
    //   equals the last synced one implies Owned (no S or R since the fetch, nothing unapplied).
    //   An R disables it with the same volatile write that makes the R visible to the slow path.
    // Every writer below goes through StartOwnership, EndOwnership, RecordCoordinatorRevocation
    // or ForgetDrainedRevocations; every reader through GetRecordOwnership, IsRevocationPending or
    // IsFetchedUnderCurrentSynchronizedOwnership.
    private readonly ConcurrentDictionary<TopicPartition, long> _ownershipStartGenerations = new();
    private readonly object _pendingRevocationsLock = new();
    // Empty: the sentinel itself, so the fast path checks it with one reference comparison.
    private static readonly Dictionary<TopicPartition, long> s_noPendingRevocations = [];
    private volatile Dictionary<TopicPartition, long> _pendingRevocations = s_noPendingRevocations;
    private long _latestOwnershipChangeFetchGeneration;
    // Deterministic test seam: runs in RecordCoordinatorRevocation after the new map is built and
    // before it is published.
    internal static Action<object>? BeforePendingRevocationsPublishedForTest;

    // Partition EOF tracking
    private readonly ConcurrentDictionary<TopicPartition, byte> _eofEmitted = new(); // Partitions where EOF has been emitted (lock-free)
    private readonly ConcurrentQueue<(TopicPartition Partition, long Offset)> _pendingEofEvents = new(); // Pending EOF events to yield (thread-safe for prefetch thread)

    // Per partition: the fetch position of a published fetch error not yet delivered. Prefetch
    // queues no second error for the same position, so a partition that keeps failing holds at
    // most one error in the buffer.
    // The claim rule: only the queued item that took a claim releases it, as it leaves the
    // queues. A claim (P, v) exists only while an item for P whose
    // PendingFetchData.ClaimedErrorPosition is v waits in the prefetch buffer or a consumer
    // queue. That item takes it at publication, under the invalidation lock, and gives it back
    // if the write fails; once written, it releases it through ReleaseFetchErrorClaim, delivered
    // or dropped: DisposeQueuedFetch, ClearFetchBuffer's drain and
    // DrainPrefetchBufferForPartitionsCore. A release removes only its own value, so a later
    // position's claim stays. Unlike a backoff, a claim has no expiry: a leaked one would hide
    // the partition's errors at that position, with no data either, until a seek.
    private readonly ConcurrentDictionary<TopicPartition, long> _queuedFetchErrorPositions = new();

    // Pending fetch responses for lazy record iteration
    private readonly Queue<PendingFetchData> _pendingFetches = new();
    // Foreground-owned holding queue for already-fetched paused partitions. Moving a fetch
    // here preserves its iterator, pooled storage, offsets, and per-partition order.
    private readonly Queue<PendingFetchData> _pausedPendingFetches = new();
    private readonly Queue<PendingFetchData> _pendingFetchScratch = new();
    // The head of _pendingFetches, for another thread that reads a position while the application
    // reads. Written by the queue's owner when the head changes, never per record, and always
    // before a removed head is disposed: a pooled fetch can be reused at once.
    private PendingFetchData? _headFetch;
    // Reused by the consume loop to rewind a skipped batch without allocating a set.
    private readonly HashSet<TopicPartition> _skippedBatchPartitions = [];
    // Partitions whose skipped batch could not be released. Their fetches wait in
    // _heldSkippedFetches during a batch loop and are offered again after a bounded wait.
    private readonly HashSet<TopicPartition> _heldSkippedPartitions = [];
    private readonly Queue<PendingFetchData> _heldSkippedFetches = new();
    // Partitions with a queued fetch, built only when an EOF drain starts with fetches queued.
    private readonly HashSet<TopicPartition> _eofHoldPartitions = [];
    // Batch-loop state kept on the consumer, not hoisted into the async iterators, so the
    // per-stream iterator allocation does not grow. Only the consume loop touches them.
    private int _eofDrainRemaining;
    // Per partition: queued EOFs below this offset were superseded by records published after
    // them. Written under the invalidation lock (or on the consumer thread for direct fetches).
    private readonly ConcurrentDictionary<TopicPartition, long> _eofSupersededBelow = new();
    // Set after a bound is written to _eofSupersededBelow, cleared before a full clear. The EOF
    // drain reads it instead of ConcurrentDictionary.IsEmpty, which takes every bucket lock when
    // the dictionary is empty: the normal path's case, and it ran once per delivered EOF.
    private volatile bool _hasEofSupersededBounds;
    // Set by CompleteBatchPoll and reset by BeginBatchStream. Safe as a consumer field only
    // because the batch APIs are single-consumer: one stream enumerates at a time.
    private bool _batchLoopExitRequested;
    private int _observedPausedSnapshotVersion;
    // Incremented after publishing state that the consume loop must act on without new data:
    // a queued EOF, a pending fetch clear or a fetch stop. Only the consume loop writes the observed value.
    private int _foregroundWakeVersion;
    private int _observedForegroundWakeVersion;
    private int _recordIterationEpochSeed;
    private int _pendingFetchDepth;
    // ConsumeOne callbacks run on the documented single application thread. If one
    // reentrantly clears the queue, defer this fetch's disposal until all borrowed
    // record memory is out of user code. Plain references avoid per-message atomics.
    private PendingFetchData? _activeConsumeOneFetch;
    private PendingFetchData? _deferredConsumeOneFetchDisposal;
    // Auto-commit reads this snapshot from its background task instead of touching _pendingFetches.
    private string? _activeConsumedTopic;
    private int _activeConsumedPartition;
    private long _activeConsumedPosition;
    private int _activeConsumedLeaderEpoch = -1;
    // The ownership start of the fetch the active position came from, written with the partition
    // (the per-record fast path rewrites only the position; every ownership change clears the
    // snapshot first). Lets a commit flush store the position under the ownership it was
    // consumed in, after the fetch itself left the queue.
    private long _activeConsumedOwnership;
    private int _activeConsumedPositionVersion;

    // Incremented whenever queued fetch data is disposed (Seek/Assign clear the buffer).
    // ConsumeAsync iterates the front of _pendingFetches while it is still queued, and
    // user code at the yield point can trigger such a clear; the version check lets the
    // iterator detect that its current fetch was disposed underneath it.
    // Coarse-grained by design: unrelated partition clears may restart the current
    // iteration, avoiding per-partition tracking on the per-message hot path.
    private int _pendingFetchesVersion;
    // Generates fetch epochs. Full clears advance the global minimum; partition clears advance
    // only that partition's minimum so an unrelated broker response can still be consumed.
    private int _fetchBufferEpoch;
    private int _minimumFetchBufferEpoch;
    private readonly ConcurrentDictionary<TopicPartition, int> _minimumFetchBufferEpochsByPartition = new();
    // Fetch-clear publications share this partition set because they must stop record iteration
    // before the poll loop clears stale data. Version and source let topic recovery claim one exact
    // old-identity marker without consuming an explicit position change. The flags avoid dictionary
    // work on the normal path.
    private readonly object _coordinatorRevokedPartitionsPendingFetchClearLock = new();
    private readonly ConcurrentDictionary<TopicPartition, long> _coordinatorRevokedPartitionsPendingFetchClear = new();
    private readonly Dictionary<TopicPartition, PendingFetchClearMarkerSource> _pendingFetchClearMarkerSources = [];
    // Keep newer marker evidence until an in-flight topic-identity reset validates it.
    private readonly HashSet<TopicPartition> _topicIdentityResetPartitions = [];
    private readonly ConcurrentDictionary<TopicPartition, (long EndOffset, int Epoch)> _pendingDivergingEpochResets = new();
    // Seeks made while another flow may own the fetch queues (from a rebalance callback, or by
    // assignment sync on the prefetch loop). The position changes at once; the owner of the queues
    // discards the old records at its next fetch clear and sets the position again, because it may
    // have written the old records' progress meanwhile. Same lifetime as a diverging epoch reset:
    // a later clear of the partition (seek, revocation, assignment change) drops it. Changed under
    // _coordinatorRevokedPartitionsPendingFetchClearLock.
    private readonly ConcurrentDictionary<TopicPartition, TopicPartitionOffset> _pendingCallbackSeeks = new();
    private long _pendingFetchClearVersion;
    private int _stagedDivergingEpochResetBatches;
    private int _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent;
    private int _coordinatorRevokedPartitionsPendingFetchClearPending;
    private readonly BatchIterationEpoch _batchIterationEpoch = new();

    private enum PendingFetchClearMarkerSource : byte
    {
        PositionChange,
        CoordinatorRevocation,
        DivergingEpoch
    }

    // Background prefetch support
    private readonly MpscFetchBuffer _prefetchBuffer;
    private readonly object _prefetchStartLock = new();
    private CancellationTokenSource? _prefetchCts;
    private Task? _prefetchTask;
    private readonly AsyncAutoResetSignal _prefetchResumed = new();

    internal Func<int>? PrefetchIdleTimeoutForTest
    {
        get; set;
    }

    private long _prefetchedBytes;
    // Initial count 1: at startup, memory IS available (_prefetchedBytes = 0). Starting at 0
    // causes a deadlock if the prefetch loop fills memory before the consumer reads anything —
    // the loop waits for a Release() that never comes because the consumer has no data yet.
    // Max count 1: the semaphore is an edge-triggered memory-available signal, not a permit
    // counter. Extra releases while nobody is waiting must not accumulate and later spin the
    // prefetch loop through stale permits.
    private readonly SemaphoreSlim _prefetchMemoryAvailable = new(1, 1);

    // Per-fetch reusable lists for collecting pending items during prefetch (avoids per-cycle allocation)
    // Keyed by (brokerId, connectionIndex) since PrefetchFromBrokerAsync runs concurrently
    // for multiple brokers AND multiple connections to the same broker.
    // Stale entries from scaled-down connections are pruned lazily before dispatching broker prefetches.
    private readonly ConcurrentDictionary<(int BrokerId, int ConnectionIndex), List<PendingFetchData>> _prefetchPendingItemsByBroker = new();
    private readonly BrokerPrefetchScheduler _brokerPrefetchScheduler = new();
    // Scratch for DispatchReadyBrokerPrefetchesAsync; only the prefetch loop uses them.
    private readonly List<KeyValuePair<(int BrokerId, int ConnectionIndex), FetchSessionHandler>> _prefetchFetchSessionSnapshot = [];
    private readonly HashSet<(int BrokerId, int ConnectionIndex)> _prefetchScheduledFetchSessions = [];
    private readonly ConcurrentDictionary<(int BrokerId, int ConnectionIndex), FetchSessionHandler> _fetchSessions = new();
    // KIP-74 request-order cursor. KIP-227 rotates incremental-session responses on the broker;
    // this cursor orders full requests, including session creation and reset, per connection.
    private readonly ConcurrentDictionary<(int BrokerId, int ConnectionIndex), FetchPartitionOrderState>
        _fetchPartitionOrderStates = new();
    private readonly StuckFetchPositionTracker _stuckFetchPositionTracker = new(MaxConsecutiveEmptyParsedFetches);
    private readonly PrefetchFailureTracker _prefetchFailureTracker;
    // Failures per broker since its last completed direct (non-prefetch) fetch; selects the log level.
    // Null until the first failure, so a healthy fetch only reads the field.
    private ConcurrentDictionary<int, int>? _directFetchFailures;

    // Lock ordering (always acquire in this order to prevent deadlocks):
    //   1. _initLock          — guards one-time initialization; never held while acquiring other locks
    //   2. _assignmentLock    — serializes assignment changes between the consume loop and prefetch loop
    //   3. _snapshotStateGate — publishes assignment/snapshot state; may also be acquired independently,
    //      but never acquire _assignmentLock while holding it
    //   4. _autoCommitStartLock / _prefetchStartLock — guard background loop start/stop snapshots;
    //      never held while awaiting. When both are needed, acquire auto-commit before prefetch.
    //   5. Offset reset acquires _coordinatorRevokedPartitionsPendingFetchClearLock, then
    //      ClusterMetadata.UpdateLock, then (when invalidating routing) _partitionCacheLock.
    //      Metadata writers never acquire consumer locks; preserve this direction.
    //   6. _partitionCacheLock / _fetchCacheLock — guard per-broker partition cache and fetch request
    //      cache respectively; acquired under _assignmentLock (via InvalidatePartitionCache /
    //      InvalidateFetchRequestCache) and independently; never nested with each other
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _assignmentLock = new(1, 1);

    private readonly ConcurrentDictionary<CancellationTokenSource, byte> _activeConsumeCancellationSources = new();
    private CancellationTokenSource? _pausedDirectFetchCancellationSource;
    private readonly CancellationTokenSource _leaderRefreshCts = new();
    private readonly object _autoCommitStartLock = new();
    private CancellationTokenSource? _autoCommitCts;
    private Task? _autoCommitTask;
    private readonly ConsumerConnectionScaler? _connectionScaler;
    private int _appliedConnectionCount;
    private Task? _connectionRoutingTransitionTask;
    private readonly ConcurrentDictionary<Task, byte> _retiredConnectionDisposalTasks = new();
    private readonly AdaptiveFetchSizer? _adaptiveFetchSizer;
    private int _adaptiveFetchMemoryPressureSignals;

    // Dead letter queue raw byte tracking (zero overhead when not enabled)
    private bool _rawRecordTrackingEnabled;
    private ReadOnlyMemory<byte> _currentRawKey;
    private ReadOnlyMemory<byte> _currentRawValue;

    private int _consumerDisposed;
    private int _closed;
    // Set once close has finished, unlike _closed, which is set when it starts: the stop listener and
    // rebalance callbacks that close runs can still commit.
    private int _closeCompleted;
    private volatile bool _initialized;
    private volatile bool _prefetchEnabled;
    // Set by StopFetching, cleared when a streaming consume call starts. Read per fetch, not per record.
    private int _fetchingStopped;

    // CancellationTokenSource pool to avoid allocations in hot paths
    private readonly CancellationTokenSourcePool _ctsPool;
    private readonly Action<PendingFetchData, long, int>? _storeOffsetOnDelivery;
    private readonly Action<PendingFetchData, long> _rewindBatchAfterDeliveryFailure;

    // One-element link array reused by traced records on this thread; see StartConsumeActivity.
    [ThreadStatic]
    private static System.Diagnostics.ActivityLink[]? s_consumeActivityLink;

    private const long EarliestOffsetTimestamp = -2;
    private const long LatestOffsetTimestamp = -1;
    private const long NoPendingFetchClearVersion = 0;

    // Cached activity names per topic to avoid repeated string interpolation in fetch paths
    // Instance-level to avoid unbounded growth with dynamic topic names across consumer instances
    private readonly ConcurrentDictionary<string, string> _activityNameCache = new();
    private readonly ConcurrentDictionary<string, string> _pollActivityNameCache = new();

    // Interceptors - stored as typed array for zero-allocation iteration
    private readonly IConsumerInterceptor<TKey, TValue>[]? _interceptors;
    private readonly ConsumeResultTransform<TKey, TValue>? _onBatchConsume;

    // Incremental fetch responses can omit unchanged empty partitions; EOF mode needs those
    // empty partition responses to emit partition EOF events.
    private bool ShouldUseFetchSessions => _options.EnableFetchSessions && !_options.EnablePartitionEof;

    // Cached partition grouping by broker to avoid allocations on every fetch.
    // Rebuilt when assignment, preferred replicas, or metadata freshness make it stale;
    // pause/resume updates it incrementally when the cache is already populated.
    // Access to _cachedPartitionsByBroker must be synchronized via _partitionCacheLock
    private PartitionBrokerCacheEntry? _cachedPartitionsByBroker;
    private readonly object _partitionCacheLock = new();
    // Partitions whose last fetch returned a partition error without a dedicated recovery path,
    // retriable or queued for the application (CreateFetchPartitionError), mapped to the
    // Stopwatch timestamp until which they are left out of fetch requests. Guarded by
    // _partitionCacheLock; written on the error path and read only when the broker grouping is
    // rebuilt, so the cached fetch path never touches it.
    // The backoff rule: a backoff is a timer that no queued item owns. It ends at its expiry, or
    // early when the application replaces the partition's position (ClearFetchBackoffs, under
    // the invalidation lock). A backoff that outlives the error it was installed for, such as
    // one whose error a clear dropped undelivered, delays the partition by at most
    // RetryBackoffMs; the partition then refetches and either delivers data or raises the error
    // again, as after a retriable error.
    private readonly Dictionary<TopicPartition, long> _partitionFetchBackoffs = [];

    // Each partition's oversized-batch hold (CreateOversizedBatchError), under _partitionCacheLock. A
    // partition's backoff that still equals HeldUntil is a hold, whichever error item wrote it; any other
    // value is a backoff the hold must not end. Deliveries counts the errors delivered for the batch at
    // BatchOffset, and doubles the wait after each one. ClearFetchBackoffs, which runs whenever fetch
    // buffers are cleared (seeks, rebalances, assignment changes), removes the entry and so restarts the
    // count; so does a hold for another batch. RewindToUndecodableBatch, which returns to the batch that
    // failed, keeps that batch's count.
    private readonly Dictionary<TopicPartition, OversizedBatchHold> _oversizedBatchHolds = [];

    private struct OversizedBatchHold
    {
        internal long HeldUntil;
        internal long BatchOffset;
        internal int Deliveries;
    }
    private int _assignmentVersion;

    // Fetch request cache - reduces allocations when partition assignment is stable.
    // Keyed by partition subrange so adaptive multi-connection fetches can reuse templates.
    // Cache is invalidated when assignment or paused partitions change.
    private readonly object _fetchCacheLock = new();
    private readonly Dictionary<FetchRequestCacheKey, FetchRequestTemplateCacheEntry> _fetchRequestTemplateCache = [];
    private readonly ConcurrentDictionary<TopicPartition, PreferredReadReplicaState> _preferredReadReplicas = new();
    private readonly object _leaderRefreshTasksLock = new();
    private readonly ConcurrentDictionary<string, Task> _pendingLeaderRefreshTasks = new();
    // Topic identity checks run once per immutable metadata snapshot, never per message.
    // The semaphore serializes the consume and prefetch loops when a new snapshot arrives.
    private readonly SemaphoreSlim _topicIdentityLock = new(1, 1);
    private readonly Dictionary<string, Guid> _observedTopicIds = [];
    // A metadata snapshot means observation is current. An assignment snapshot is an invalidation token.
    private object? _observedTopicIdentityMarker;
    private int _assignmentEnsureVersion;
    private int _lastManualAssignmentEnsureVersion = -1;
    private int _lastCoordinatorAssignmentVersion = -1;
    // Commit state of the partitions the consumer held when it last ended its group membership
    // (Unsubscribe or a switch to manual assignment), which cleared them. Consumed per partition
    // by the revocations of that membership and by CommitAsync; inert once the membership has
    // changed. Control plane.
    private LeaveCommitSnapshot? _departingOffsets;
    // The capture EndGroupMembership started, completed by the clear that follows it in the same
    // call (ClearFetchBuffer adds the fetches it discards); null otherwise.
    private LeaveCommitSnapshot? _leaveFetchCapture;
    // Deterministic test seam for assignment/revocation snapshot races.
    internal Action? BeforeCoordinatorAssignmentSnapshotForTest
    {
        get; set;
    }

    // Runs after a sync pass's last version check, just before it acknowledges the sync.
    internal Action? BeforeAssignmentSyncAcknowledgedForTest
    {
        get; set;
    }

    // Runs after EnsureAssignmentAsync captured the subscription, before it ensures group membership.
    internal Action? BeforeEnsureActiveGroupForTest
    {
        get; set;
    }

    // Runs once the coordinator confirmed a sync pass, before the consumer completes it.
    internal Action? AfterAssignmentSyncAcknowledgedForTest
    {
        get; set;
    }
    // Deterministic test seam: runs in assignment sync after the partitions assigned again are
    // identified and before revoked-partition state is cleaned up. It receives the consumer, so
    // a static keeps the instance layout unchanged and parallel tests can filter by it.
    internal static Action<object>? BeforeRevokedPartitionStateCleanupForTest;
    // Test hooks inside the pause state transitions: after assignment cleanup removes a partition's
    // pause, and after Pause adds one. They receive the consumer and the partition.
    internal static Action<object, TopicPartition>? AfterPartitionPauseClearedForTest;
    internal static Action<object, TopicPartition>? AfterPartitionPausedForTest;

    internal int UnacknowledgedAppliedRebalanceSeekCountForTest => _unacknowledgedAppliedRebalanceSeeks.Count;

    internal int PendingRebalanceSeekCountForTest => _pendingRebalanceSeeks.Count;

    internal int RebalancePausedPartitionCountForTest => _rebalancePausedPartitions.Count;

    internal int RevocationSequenceTrackingCountForTest =>
        _acknowledgedRevocationSequences.Count + _drainedRevocationSequences.Count;

    internal bool IsRevokedSinceAcknowledgedForTest(TopicPartition partition)
    {
        return IsRevokedSinceAcknowledged(partition);
    }

    /// <summary>
    /// Whether the partition was revoked or lost after the revocations the acknowledged passes
    /// covered: the acknowledged assignment then names an ownership that has ended. Caller holds
    /// <c>_assignmentLock</c>.
    /// </summary>
    private bool IsRevokedSinceAcknowledged(TopicPartition partition)
    {
        return _coordinator is { } coordinator
        && coordinator.GetLastRevocationSequence(partition)
            > (_acknowledgedRevocationSequences.TryGetValue(partition, out long acknowledged) ? acknowledged : 0);
    }

    // Deterministic test seam: runs on the commit path after each stored offset's ownership is
    // evaluated, so a test can change ownership the way a concurrent assignment sync would.
    internal static Action<object>? AfterStoredOffsetOwnershipEvaluatedForTest;
    // Deterministic test seam: runs in a commit's flush after the active consumed position is
    // read and before it is stored, so a test can revoke and reassign the partition in between.
    internal static Action<object>? AfterActiveConsumedPositionReadForTest;
    // Deterministic test seam: runs in assignment sync right after it publishes the assignment,
    // under the snapshot gate, before the old ownership's state is cleaned up.
    internal static Action<object>? AfterAssignmentSyncPublishedForTest;
    // Deterministic test seam: runs in StoreOffset(ConsumeResult) after the record's ownership was
    // checked and before the offset is written.
    internal static Action<object>? AfterStoreOffsetOwnershipCheckedForTest;
    // Thread-local storage keeps the production consumer's instance layout unchanged.
    [ThreadStatic]
    internal static Action? BeforeOffsetResetCommitForTest;
    // Deterministic test seam for watermark creation/assignment races. Thread-local static
    // storage avoids changing the production consumer's instance layout.
    [ThreadStatic]
    private static Action? s_beforeWatermarkCacheEntryCreationForTest;
    internal static Action? BeforeWatermarkCacheEntryCreationForTest
    {
        get
        {
            return s_beforeWatermarkCacheEntryCreationForTest;
        }
        set
        {
            s_beforeWatermarkCacheEntryCreationForTest = value;
        }
    }
    // Foreground-applied pause state. Keep at the cold field tail so the normal consume layout
    // remains stable; only queue admission/reconciliation reads or writes it.
    private TopicPartitionSet _deliveryPausedSnapshot = new HashSet<TopicPartition>();
    // Prevent Resume from cancelling a pooled CTS after it has been returned and re-rented.
    private readonly object _pausedDirectFetchCancellationSourceLock = new();
    // Cold capability state stays at the tail so normal consume field layout remains stable.
    private SnapshotConsumeState? _activeSnapshot;
    private int _snapshotOperationActive;
    private readonly object _snapshotStateGate = new();
    // Captured before each fetch/ListOffsets request so delayed responses cannot regress the cache.
    private long _watermarkUpdateSequence;
    // Cold-path FIFO for bounding snapshots retained after unassignment or direct queries.
    private Queue<RetainedWatermarkSnapshot>? _retainedWatermarkSnapshots;

    private static readonly long s_preferredReadReplicaMaxAgeTimestampDelta =
        (long)(TimeSpan.FromMinutes(5).TotalSeconds * Stopwatch.Frequency);
    private const long NoExpiry = long.MaxValue;
    private const int MaxRetainedUnassignedWatermarkSnapshots = 256;

    // ExpiresAtTimestamp is the earliest preferred read replica expiry or fetch backoff
    // expiry in the grouping, so the cached grouping expires by itself when either ends.
    private readonly record struct PartitionBrokerCacheEntry(
        Dictionary<int, List<TopicPartition>> PartitionsByBroker,
        long ExpiresAtTimestamp,
        DateTimeOffset MetadataLastRefreshed);

    private readonly record struct PartitionFetchBrokerResolution(
        TopicPartition Partition,
        BrokerNode? Broker,
        long PreferredReplicaExpiresAtTimestamp);

    private readonly record struct PreferredReadReplicaState(
        int ReplicaId,
        DateTimeOffset MetadataLastRefreshed,
        long ExpiresAtTimestamp);

    public KafkaConsumer(
        ConsumerOptions options,
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        ILoggerFactory? loggerFactory = null,
        MetadataOptions? metadataOptions = null,
        IAsyncDeserializer<TKey>? asyncKeyDeserializer = null,
        IAsyncDeserializer<TValue>? asyncValueDeserializer = null)
        : this(options, keyDeserializer, valueDeserializer,
            CreateInfrastructure(options, loggerFactory, metadataOptions),
            loggerFactory,
            ownsInfrastructure: true,
            DekafMemoryBudget.Global,
            asyncKeyDeserializer,
            asyncValueDeserializer)
    {
    }

    /// <summary>
    /// Internal constructor for unit testing — accepts pre-built infrastructure dependencies
    /// so tests can inject mock <see cref="IConnectionPool"/> and <see cref="MetadataManager"/>.
    /// </summary>
    internal KafkaConsumer(
        ConsumerOptions options,
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        IConnectionPool connectionPool,
        MetadataManager metadataManager,
        ILoggerFactory? loggerFactory = null)
        : this(options, keyDeserializer, valueDeserializer,
            (
                connectionPool,
                metadataManager,
                new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Consumer),
                new FetchBufferMemoryPool(options.FetchBufferMemoryBytes)),
            loggerFactory,
            ownsInfrastructure: true,
            DekafMemoryBudget.Global)
    {
    }

    internal KafkaConsumer(
        ConsumerOptions options,
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        IConnectionPool connectionPool,
        MetadataManager metadataManager,
        IDekafMemoryBudget memoryBudget,
        ILoggerFactory? loggerFactory = null,
        IAsyncDeserializer<TKey>? asyncKeyDeserializer = null,
        IAsyncDeserializer<TValue>? asyncValueDeserializer = null)
        : this(options, keyDeserializer, valueDeserializer,
            (
                connectionPool,
                metadataManager,
                new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Consumer),
                new FetchBufferMemoryPool(options.FetchBufferMemoryBytes)),
            loggerFactory,
            ownsInfrastructure: false,
            memoryBudget,
            asyncKeyDeserializer,
            asyncValueDeserializer)
    {
    }

    private static (IConnectionPool, MetadataManager, ClientTelemetryMetricCollector, FetchBufferMemoryPool) CreateInfrastructure(
        ConsumerOptions options, ILoggerFactory? loggerFactory, MetadataOptions? metadataOptions)
    {
        int reconnectBackoffMaxMs = ReconnectBackoffValidation.ResolveMaximumMilliseconds(
            options.ReconnectBackoffMs,
            options.ReconnectBackoffMaxMs,
            options.IsReconnectBackoffMsConfigured,
            options.IsReconnectBackoffMaxMsConfigured);
        ValidateFetchBufferMemory(options);
        ValidateDefaultApiTimeout(options);
        TimeSpan metadataMaxAge = ConnectionOptionValidation.MetadataMaxAgeFromMilliseconds(
            options.MetadataMaxAgeMs,
            nameof(options.MetadataMaxAgeMs));
        metadataOptions?.ValidateRefreshInterval();
        var telemetryMetricCollector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Consumer);
        var fetchBufferMemoryPool = new FetchBufferMemoryPool(options.FetchBufferMemoryBytes);
        var connectionPool = new ConnectionPool(
            options.ClientId,
            new ConnectionOptions
            {
                UseTls = options.UseTls,
                TlsConfig = options.TlsConfig,
                RemoteCertificateValidationCallback = options.RemoteCertificateValidationCallback,
                ConnectionTimeout = options.ConnectionTimeout,
                ConnectionTimeoutMax = options.ConnectionTimeoutMax,
                EnableTcpKeepAlive = options.EnableTcpKeepAlive,
                TcpKeepAliveTime = options.TcpKeepAliveTime,
                TcpKeepAliveInterval = options.TcpKeepAliveInterval,
                TcpKeepAliveRetryCount = options.TcpKeepAliveRetryCount,
                RequestTimeout = TimeSpan.FromMilliseconds(options.RequestTimeoutMs),
                ReconnectBackoff = TimeSpan.FromMilliseconds(options.ReconnectBackoffMs),
                ReconnectBackoffMax = TimeSpan.FromMilliseconds(reconnectBackoffMaxMs),
                ConnectionsMaxIdleMs = options.ConnectionsMaxIdleMs,
                SaslMechanism = options.SaslMechanism,
                SaslUsername = options.SaslUsername,
                SaslPassword = options.SaslPassword,
                SaslCredentialProvider = options.SaslCredentialProvider,
                SaslScramTokenAuth = options.SaslScramTokenAuth,
                SaslScramMaxIterations = options.SaslScramMaxIterations,
                GssapiConfig = options.GssapiConfig,
                OAuthBearerConfig = options.OAuthBearerConfig,
                OAuthBearerTokenProvider = options.OAuthBearerTokenProvider,
                AwsMskIamConfig = options.AwsMskIamConfig,
                SendBufferSize = options.SocketSendBufferBytes,
                ReceiveBufferSize = options.SocketReceiveBufferBytes,
                ClientDnsLookup = options.ClientDnsLookup,
                Proxy = options.Proxy,
                DnsResolver = options.DnsResolver
            },
            loggerFactory,
            connectionsPerBroker: options.ConnectionsPerBroker,
            CreateResponseBufferPool(options),
            telemetryMetricCollector: telemetryMetricCollector,
            responseMemoryAdmissionsEnabled: true);

        metadataOptions ??= new MetadataOptions
        {
            MetadataRefreshInterval = metadataMaxAge,
            MetadataRecoveryStrategy = options.MetadataRecoveryStrategy,
            MetadataClusterCheckEnabled = options.MetadataClusterCheckEnabled,
            AllowAutoTopicCreation = options.AllowAutoCreateTopics,
            RetryBackoffMs = options.RetryBackoffMs,
            RetryBackoffMaxMs = options.RetryBackoffMaxMs,
            MetadataRecoveryRebootstrapTriggerMs = options.MetadataRecoveryRebootstrapTriggerMs,
            ClientDnsLookup = options.ClientDnsLookup,
            ResolveDnsThroughProxy = options.Proxy is not null,
            BootstrapResolveTimeoutMs = options.BootstrapResolveTimeoutMs,
            DnsResolver = options.DnsResolver
        };
        metadataOptions = metadataOptions.WithProxyDnsResolution(options.Proxy is not null);
        var metadataManager = new MetadataManager(
            connectionPool,
            options.BootstrapServers,
            options: metadataOptions,
            logger: loggerFactory?.CreateLogger<MetadataManager>());

        return (connectionPool, metadataManager, telemetryMetricCollector, fetchBufferMemoryPool);
    }

    private static ResponseBufferPool CreateResponseBufferPool(ConsumerOptions options)
    {
        int responseBufferWorkingSet = PoolSizing.ForConsumerResponseBuffers(
            options.BootstrapServers.Count,
            options.PrefetchPipelineDepth,
            options.MaxConnectionsPerBroker);
        return ResponseBufferPool.Create(
            CalculateMaximumFetchResponsePayloadBytes(options),
            managedArraysPerBucket: responseBufferWorkingSet,
            maxRetainedNativeBuffers: responseBufferWorkingSet);
    }

    internal static int CalculateMaximumFetchResponsePayloadBytes(ConsumerOptions options)
    {
        int maximumFetchBytes = options.FetchMaxBytes;
        int maximumPartitionFetchBytes = options.MaxPartitionFetchBytes;

        if (options.EnableAdaptiveFetchSizing)
        {
            AdaptiveFetchSizingOptions adaptiveOptions = ResolveAdaptiveFetchSizingOptions(options);
            maximumFetchBytes = Math.Max(maximumFetchBytes, adaptiveOptions.MaxFetchMaxBytes);
            maximumPartitionFetchBytes = Math.Max(
                maximumPartitionFetchBytes,
                adaptiveOptions.MaxPartitionFetchBytes);
        }

        // KIP-74 makes FetchRequest.MaxBytes a soft cap: the first record batch from the
        // first non-empty partition is returned even when it crosses the total limit.
        // Reserve one maximum partition batch beyond the total response maximum.
        return (int)Math.Min(
            (long)maximumFetchBytes + maximumPartitionFetchBytes,
            int.MaxValue);
    }

    internal static AdaptiveFetchSizingOptions ResolveAdaptiveFetchSizingOptions(ConsumerOptions options)
    {
        if (options.AdaptiveFetchSizingOptions is { } configured)
        {
            return configured;
        }

        // The configured fetch sizes are the starting point, so the default limits widen to include them.
        var defaults = new AdaptiveFetchSizingOptions();
        return new AdaptiveFetchSizingOptions
        {
            MinPartitionFetchBytes = Math.Min(defaults.MinPartitionFetchBytes, options.MaxPartitionFetchBytes),
            InitialPartitionFetchBytes = options.MaxPartitionFetchBytes,
            MaxPartitionFetchBytes = Math.Max(defaults.MaxPartitionFetchBytes, options.MaxPartitionFetchBytes),
            MinFetchMaxBytes = Math.Min(defaults.MinFetchMaxBytes, options.FetchMaxBytes),
            InitialFetchMaxBytes = options.FetchMaxBytes,
            MaxFetchMaxBytes = Math.Max(defaults.MaxFetchMaxBytes, options.FetchMaxBytes)
        };
    }

    internal static void ValidateFetchBufferMemory(ConsumerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.FetchBufferMemoryBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxDecompressedBatchBytes, 1);

        if (options.FetchBufferMemoryBytes < options.FetchMaxBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.FetchBufferMemoryBytes,
                $"Fetch buffer memory must be at least FetchMaxBytes ({options.FetchMaxBytes})");
        }
    }

    internal static void ValidateDefaultApiTimeout(ConsumerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.DefaultApiTimeoutMs, 1);
    }

    internal static void ValidatePartitionStopTimeout(ConsumerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.PartitionStopTimeout < TimeSpan.FromMilliseconds(1)
            || options.PartitionStopTimeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.PartitionStopTimeout,
                "Partition stop timeout must be between one millisecond and Int32.MaxValue milliseconds");
        }
    }

    private KafkaConsumer(
        ConsumerOptions options,
        IDeserializer<TKey> keyDeserializer,
        IDeserializer<TValue> valueDeserializer,
        (IConnectionPool Pool, MetadataManager Metadata, ClientTelemetryMetricCollector TelemetryMetricCollector, FetchBufferMemoryPool FetchBufferMemoryPool) infrastructure,
        ILoggerFactory? loggerFactory,
        bool ownsInfrastructure,
        IDekafMemoryBudget memoryBudget,
        IAsyncDeserializer<TKey>? asyncKeyDeserializer = null,
        IAsyncDeserializer<TValue>? asyncValueDeserializer = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ConnectionsPerBroker, 1);
        if (options.EnableAdaptiveConnections)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ConnectionsPerBroker, options.MaxConnectionsPerBroker);
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPollRecords, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPollIntervalMs, 1);
        ValidateFetchBufferMemory(options);
        ValidateDefaultApiTimeout(options);
        ValidatePartitionStopTimeout(options);
        AutoOffsetResetStrategy.ValidateOptions(options);

        _options = options;
        _fetchBufferMemoryPool = infrastructure.FetchBufferMemoryPool;
        _fetchBufferMetricSource = new Diagnostics.ConsumerFetchBufferStateSource(
            _fetchBufferMemoryPool,
            options.ClientId,
            options.GroupId);
        ExponentialRetryBackoff.Validate(options.RetryBackoffMs, options.RetryBackoffMaxMs);
        _prefetchFailureTracker = new PrefetchFailureTracker(
            MaxRepeatedDeterministicPrefetchFailures,
            options.RetryBackoffMs,
            options.RetryBackoffMaxMs);
        _currentQueuedMaxBytes = (long)((ulong)options.QueuedMaxMessagesKbytes * 1024UL);
        // When an async deserializer is configured for a component, its sync slot is forced to
        // the throwing placeholder here — by construction, not by builder convention — so a
        // direct constructor caller can never pair an async deserializer with a live sync one.
        _keyDeserializer = asyncKeyDeserializer is null
            ? RecordHeaderDeserializer.WrapIfNeeded(keyDeserializer)
            : AsyncOnlyDeserializerPlaceholder<TKey>.Instance;
        _valueDeserializer = asyncValueDeserializer is null
            ? RecordHeaderDeserializer.WrapIfNeeded(valueDeserializer)
            : AsyncOnlyDeserializerPlaceholder<TValue>.Instance;
        _recordHeaderRoutingPlan = RecordHeaderRoutingPlan.Create(
            _keyDeserializer,
            _valueDeserializer);
        _recordHeaderDeserializationHeaders = _recordHeaderRoutingPlan?.NeedsMaterializedHeaders is true
            ? new Headers(2)
            : null;
        _asyncKeyDeserializer = asyncKeyDeserializer;
        _asyncValueDeserializer = asyncValueDeserializer;
        _asyncKeyUsesRecordHeaders = asyncKeyDeserializer is
            IRecordHeaderDeserializer { ConsumesRecordHeaders: true };
        _asyncValueUsesRecordHeaders = asyncValueDeserializer is
            IRecordHeaderDeserializer { ConsumesRecordHeaders: true };
        _hasRecordHeaderDeserializers = _recordHeaderRoutingPlan is not null
                                        || _asyncKeyUsesRecordHeaders
                                        || _asyncValueUsesRecordHeaders;
        _hasAsyncDeserializers = asyncKeyDeserializer is not null || asyncValueDeserializer is not null;
        _usesBuiltInDeserializers = !_hasAsyncDeserializers
                                    && BuiltInDeserializerFastPath.IsBuiltIn(_keyDeserializer)
                                    && BuiltInDeserializerFastPath.IsBuiltIn(_valueDeserializer);
        _asyncDeserializationHeaders = _hasAsyncDeserializers && _hasRecordHeaderDeserializers
            ? new Headers(2)
            : null;
        _keyDeserializerPreparer = _keyDeserializer is IAsyncDeserializerPreparer<TKey> keyDeserializerPreparer &&
            _keyDeserializer is not IAsyncDeserializerPreparationRequirement { RequiresPreparation: false }
                ? keyDeserializerPreparer
                : null;
        _valueDeserializerPreparer = _valueDeserializer is IAsyncDeserializerPreparer<TValue> valueDeserializerPreparer &&
            _valueDeserializer is not IAsyncDeserializerPreparationRequirement { RequiresPreparation: false }
                ? valueDeserializerPreparer
                : null;
        _hasDeserializerPreparers = _keyDeserializerPreparer is not null || _valueDeserializerPreparer is not null;

        // Derive consumer pool sizes from configuration
        // Use 64 as default partition count estimate — covers most workloads.
        // PendingFetchData uses a ratchet, so this only increases over time.
        PoolSizing.ConsumerPoolSizes consumerSizes = PoolSizing.ForConsumer(maxPartitionCount: 64);
        PendingFetchData.RatchetPoolSize(
            consumerSizes.FetchDataPool,
            consumerSizes.ParsedRecordSlabsPerBucket);
        RatchetRecordWrapperPools(partitionCount: 64);
        _ctsPool = new CancellationTokenSourcePool(consumerSizes.CancellationTokenSources);
        _storeOffsetOnDelivery = options.EnableAutoOffsetStore
                                 && options.OffsetStoreTiming == OffsetStoreTiming.OnDelivery
            ? StoreOffsetCore
            : null;
        _rewindBatchAfterDeliveryFailure = RewindAfterDeliveryFailure;
        _logger = loggerFactory?.CreateLogger<KafkaConsumer<TKey, TValue>>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<KafkaConsumer<TKey, TValue>>.Instance;

        // Initialize interceptors from options
        if (options.Interceptors is { Count: > 0 })
        {
            var interceptors = new IConsumerInterceptor<TKey, TValue>[options.Interceptors.Count];
            for (int i = 0; i < options.Interceptors.Count; i++)
            {
                interceptors[i] = (IConsumerInterceptor<TKey, TValue>)options.Interceptors[i];
            }

            _interceptors = interceptors;
            _onBatchConsume = ApplyOnConsumeInterceptorsSlow;
        }

        _connectionPool = infrastructure.Pool;
        _metadataManager = infrastructure.Metadata;
        _ownsInfrastructure = ownsInfrastructure;
        if (ownsInfrastructure)
        {
            _metadataManager.SetConsumerTopicProvider(GetMetadataTopics);
        }

        // Builders reject a listener on a consumer that shares a KafkaClient's connections.
        if (options.ClientStateListener is { } clientStateListener && _connectionPool is ConnectionPool pool)
        {
            _clientStateNotifier = pool.AttachClientStateListener(clientStateListener);
        }

        _memoryBudget = memoryBudget;
        _telemetryMetricCollector = infrastructure.TelemetryMetricCollector;
        if (!ownsInfrastructure && _connectionPool is ConnectionPool sharedPool)
        {
            _telemetryMetricCollector.ConnectionCreationTotalProvider = sharedPool.GetConnectionCreationTotal;
        }

        _telemetryMetricCollector.RegisterMetricsForSubscription(options.ApplicationMetrics);
        _telemetryMetricCollector.ResourceAttributesProvider = CaptureTelemetryResourceAttributes;
        if (_telemetryMetricCollector.StandardMetrics is { } standardMetrics)
        {
            standardMetrics.AssignedPartitionCountProvider = () => _assignmentSnapshot.Count;
        }

        _loggerFactory = loggerFactory;
        _telemetryManager = new ClientTelemetryManager(
            _connectionPool,
            _metadataManager,
            loggerFactory?.CreateLogger<ClientTelemetryManager>(),
            _telemetryMetricCollector,
            enabled: options.EnableMetricsPush);

        _compressionCodecs = CompressionCodecRegistry.Default;
        _appliedConnectionCount = options.ConnectionsPerBroker;

        // Initialize adaptive connection scaler if configured (before coordinator, which needs the connection count)
        if (options.EnableAdaptiveConnections && options.MaxConnectionsPerBroker > options.ConnectionsPerBroker)
        {
            // Shared consumers may narrow local fetch routing, but cannot retire sockets
            // that sibling clients still use from the shared connection pool.
            _connectionScaler = new ConsumerConnectionScaler(
                initialConnectionCount: options.ConnectionsPerBroker,
                maxConnectionCount: options.MaxConnectionsPerBroker,
                scaleUpAsync: ct => BeginConnectionRoutingTransitionAsync(scaleDown: false, ct),
                scaleDownAsync: ct => BeginConnectionRoutingTransitionAsync(scaleDown: true, ct),
                logError: ex => _logger.LogWarning(ex, "Adaptive connection scaling operation failed"));
        }

        // Initialize adaptive fetch sizer if configured
        if (options.EnableAdaptiveFetchSizing)
        {
            _adaptiveFetchSizer = new AdaptiveFetchSizer(ResolveAdaptiveFetchSizingOptions(options));
            RatchetRecordWrapperPools(partitionCount: 64);
        }

        if (!string.IsNullOrEmpty(options.GroupId))
        {
            _coordinator = new ConsumerCoordinator(
                options,
                _connectionPool,
                _metadataManager,
                loggerFactory?.CreateLogger<ConsumerCoordinator>(),
                getConnectionCount: _connectionScaler is not null
                    ? () => Volatile.Read(ref _appliedConnectionCount)
                    : null,
                onPartitionsRevoked: null,
                onPartitionsRevoking: QueueCoordinatorRevokedPartitionsForFetchClear,
                onPartitionsRevokedAsync: CommitRevokedOffsetsAsync,
                // One scope and seek delegate per rebalance callback, never per message.
                // The view's seek and position go through Seek and GetPosition, which consult the
                // running callback's context: staged while it is live, direct once the callback's
                // assignment was abandoned, ignored once its ownership has ended.
                createRebalanceConsumerScope: (assignment, newlyAssigned, _) =>
                    new RebalanceConsumerScope<TKey, TValue>(
                        this,
                        assignment,
                        newlyAssigned),
                onPartitionsRevokingAt: RecordCoordinatorRevocation)
            {
                TelemetryMetricCollector = _telemetryMetricCollector,
                SynchronizesAssignment = true,
                // The heartbeat queues callbacks for the read to deliver; wake a waiting read.
                RebalanceCallbacksQueued = WakeForeground
            };
        }

        _tryRecordPollFast = _coordinator is { } coordinator
            ? coordinator.TryRecordPollFast
            : static () => true;
        _getBatchIterationStatus = GetBatchIterationStatus;

        _prefetchBuffer = new MpscFetchBuffer(CalculatePrefetchBufferCapacity(options));

        // Register this instance's lag callback with the shared static gauge.
        // The callback is invoked only during metric collection (~every 5-60s), not on the hot path.
        Diagnostics.DekafMetrics.RegisterConsumerLagCallback(ObserveConsumerLag);
        Diagnostics.DekafMetrics.RegisterConsumerPartitionCallback(ObservePartitionFetchStates);

        if (_coordinator is not null)
        {
            Diagnostics.DekafMetrics.RegisterConsumerGroupCallback(ObserveGroup);
        }

        Diagnostics.DekafMetrics.RegisterConsumerFetchBufferState(_fetchBufferMetricSource);
        _sharedTopicRegistration = _metadataManager.SharedTopics?.Register(GetMetadataTopics);
    }

    private ValueTask BeginConnectionRoutingTransitionAsync(
        bool scaleDown,
        CancellationToken cancellationToken)
    {
        int targetCount = _connectionScaler!.CurrentConnectionCount;
        Task transition = ApplyConnectionRoutingTransitionAsync(
            targetCount,
            scaleDown,
            cancellationToken);
        Volatile.Write(ref _connectionRoutingTransitionTask, transition);
        return new ValueTask(transition);
    }

    private async Task ApplyConnectionRoutingTransitionAsync(
        int targetCount,
        bool scaleDown,
        CancellationToken cancellationToken)
    {
        // Routing width changes remap partitions across fetch connections. Drain every
        // request issued with the old mapping before publishing the new width, otherwise
        // old and new connections can fetch overlapping offsets for the same partition.
        Exception? drainError = await _brokerPrefetchScheduler
            .DrainAllSafelyAsync(LogPrefetchLoopFailure, IsFatalPrefetchError)
            .ConfigureAwait(false);
        if (drainError is not null)
        {
            ExceptionDispatchInfo.Capture(drainError).Throw();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (scaleDown)
        {
            // The narrower mapping is valid against both the old and target pool sizes.
            // Publish it before physical shrink so a partial broker failure cannot leave
            // routing pointed at a connection index another broker already retired.
            Volatile.Write(ref _appliedConnectionCount, targetCount);
            if (_ownsInfrastructure)
            {
                await ScaleDownOwnedConnectionGroupsAsync(targetCount, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            try
            {
                foreach (BrokerNode broker in _metadataManager.Metadata.GetBrokers())
                {
                    await _connectionPool.ScaleConnectionGroupAsync(
                        broker.NodeId,
                        targetCount,
                        cancellationToken).ConfigureAwait(false);
                }

                Volatile.Write(ref _appliedConnectionCount, targetCount);
            }
            catch
            {
                // The new routing width was never published. Roll scaler bookkeeping
                // back so sustained saturation can retry, including failures at max.
                _connectionScaler!.RollbackFailedScaleUp(targetCount);
                throw;
            }
        }
    }

    private async ValueTask ScaleDownOwnedConnectionGroupsAsync(
        int targetCount,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
        var scaleDownTasks = new Task[brokers.Count];
        for (int i = 0; i < brokers.Count; i++)
        {
            scaleDownTasks[i] = ScaleDownOwnedConnectionGroupAsync(
                brokers[i].NodeId,
                targetCount,
                cancellationToken).AsTask();
        }

        await Task.WhenAll(scaleDownTasks).ConfigureAwait(false);
    }

    private async ValueTask ScaleDownOwnedConnectionGroupAsync(
        int brokerId,
        int newCount,
        CancellationToken cancellationToken)
    {
        IKafkaConnection? removedConnection = await _connectionPool.ShrinkConnectionGroupAsync(
            brokerId,
            newCount,
            cancellationToken).ConfigureAwait(false);
        if (removedConnection is null)
        {
            return;
        }

        // Pool detachment completes the routing transition. Drain leases and operations in
        // the background so a slow retired socket cannot pause all consumer prefetch.
        StartRetiredConnectionDisposal(removedConnection);
    }

    private void StartRetiredConnectionDisposal(IKafkaConnection connection)
    {
        Task disposalTask = RetiredConnectionDisposer.DrainAndDisposeAsync(
            connection,
            CancellationToken.None).AsTask();
        _retiredConnectionDisposalTasks.TryAdd(disposalTask, 0);
        _ = disposalTask.ContinueWith(
            static (task, state) =>
                ((KafkaConsumer<TKey, TValue>)state!).ObserveRetiredConnectionDisposal(task),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void ObserveRetiredConnectionDisposal(Task task)
    {
        _retiredConnectionDisposalTasks.TryRemove(task, out _);
        _ = task.Exception;
    }

    public StringSet Subscription => _subscriptionSnapshot;
    public string? SubscriptionPattern => _topicPattern;
    public TopicPartitionSet Assignment => _assignmentSnapshot;

    internal ConsumerDiagnosticSnapshot CaptureDiagnosticSnapshot()
    {
        ConsumerTopicPartitionDiagnostic[] assignment = _assignmentSnapshot
            .OrderBy(partition => partition.Topic, StringComparer.Ordinal)
            .ThenBy(partition => partition.Partition)
            .Select(partition => new ConsumerTopicPartitionDiagnostic(partition.Topic, partition.Partition))
            .ToArray();
        ConsumerPartitionOffsetDiagnostic[] fetchPositions = _fetchPositions
            .OrderBy(entry => entry.Key.Topic, StringComparer.Ordinal)
            .ThenBy(entry => entry.Key.Partition)
            .Select(entry => new ConsumerPartitionOffsetDiagnostic(
                entry.Key.Topic,
                entry.Key.Partition,
                entry.Value))
            .ToArray();
        ConsumerTopicPartitionDiagnostic[] pendingRevocations = _coordinatorRevokedPartitionsPendingFetchClear.Keys
            .OrderBy(partition => partition.Topic, StringComparer.Ordinal)
            .ThenBy(partition => partition.Partition)
            .Select(partition => new ConsumerTopicPartitionDiagnostic(partition.Topic, partition.Partition))
            .ToArray();
        ConsumerPartitionEpochDiagnostic[] minimumEpochs = _minimumFetchBufferEpochsByPartition
            .OrderBy(entry => entry.Key.Topic, StringComparer.Ordinal)
            .ThenBy(entry => entry.Key.Partition)
            .Select(entry => new ConsumerPartitionEpochDiagnostic(
                entry.Key.Topic,
                entry.Key.Partition,
                entry.Value))
            .ToArray();
        ConsumerDivergingEpochResetDiagnostic[] divergingEpochResets = _pendingDivergingEpochResets
            .OrderBy(entry => entry.Key.Topic, StringComparer.Ordinal)
            .ThenBy(entry => entry.Key.Partition)
            .Select(entry => new ConsumerDivergingEpochResetDiagnostic(
                entry.Key.Topic,
                entry.Key.Partition,
                entry.Value.EndOffset,
                entry.Value.Epoch))
            .ToArray();
        int pendingFetchDepth = Volatile.Read(ref _pendingFetchDepth);
        int prefetchBufferDepth = _prefetchBuffer.Count;

        return new ConsumerDiagnosticSnapshot
        {
            CapturedAtUtc = DateTimeOffset.UtcNow,
            FetchPositions = fetchPositions,
            Assignment = assignment,
            PrefetchedBytes = Interlocked.Read(ref _prefetchedBytes),
            PendingFetchDepth = pendingFetchDepth,
            PrefetchBufferDepth = prefetchBufferDepth,
            PrefetchDepth = pendingFetchDepth + prefetchBufferDepth,
            PendingRevocations = pendingRevocations,
            PendingRevocationMarkerPresent =
                Volatile.Read(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent) != 0,
            PendingRevocationClearPending =
                Volatile.Read(ref _coordinatorRevokedPartitionsPendingFetchClearPending) != 0,
            PendingDivergingEpochResets = divergingEpochResets,
            FetchBufferEpoch = Volatile.Read(ref _fetchBufferEpoch),
            MinimumFetchBufferEpoch = Volatile.Read(ref _minimumFetchBufferEpoch),
            MinimumFetchBufferEpochsByPartition = minimumEpochs,
            AdaptivePartitionFetchBytes = _adaptiveFetchSizer?.CurrentPartitionFetchBytes,
            AdaptiveFetchMaxBytes = _adaptiveFetchSizer?.CurrentFetchMaxBytes,
            ConnectionReapEvents = _connectionPool is IConnectionPoolDiagnostics diagnostics
                ? [.. diagnostics.GetConnectionReapDiagnosticsSnapshot()]
                : []
        };
    }

    public string? MemberId => _coordinator?.MemberId;

    /// <inheritdoc />
    public string? ClusterId => _metadataManager.ClusterId;

    private ClientTelemetryResourceAttributes CaptureTelemetryResourceAttributes()
    {
        return new(
            ClientRack: _options.ClientRack,
            GroupId: _options.GroupId,
            GroupInstanceId: string.IsNullOrEmpty(_options.GroupId) ? null : _options.GroupInstanceId,
            GroupMemberId: _coordinator?.CaptureTelemetryMemberId());
    }

    /// <inheritdoc />
    public Guid? ClientInstanceId => _telemetryManager.ClientInstanceId;

    // Mirror GetStatus without copying the assignment or sampling heartbeat timing.
    private Measurement<long> ObserveGroup(bool coordinatorId)
    {
        ConsumerCoordinator? coordinator = IsGroupSubscribed ? _coordinator : null;
        long value = coordinatorId
            ? coordinator?.CoordinatorId ?? -1
            : (long)(coordinator?.State ?? CoordinatorState.Unjoined);
        return new Measurement<long>(value,
            new KeyValuePair<string, object?>(Diagnostics.DekafDiagnostics.MessagingClientId, _options.ClientId ?? ConsumerOptions.DefaultClientId),
            new KeyValuePair<string, object?>(Diagnostics.DekafDiagnostics.MessagingConsumerGroupName, _options.GroupId));
    }

    /// <inheritdoc />
    public KafkaClientStatus GetStatus()
    {
        bool stopped = Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _consumerDisposed) != 0;
        ConsumerGroupStatus? consumerGroup = IsGroupSubscribed
            ? _coordinator?.CaptureGroupStatus()
            : null;
        if (consumerGroup is null)
        {
            HashSet<TopicPartition> assignment = _assignmentSnapshot;
            consumerGroup = new ConsumerGroupStatus
            {
                HasConsumerGroup = false,
                State = CoordinatorState.Unjoined,
                CoordinatorId = -1,
                GenerationOrMemberEpoch = -1,
                HeartbeatInterval = TimeSpan.Zero,
                Assignment = KafkaClientStatusFactory.CopyAssignment(assignment, assignment.Count)
            };
        }

        return KafkaClientStatusFactory.Capture(
            KafkaClientRole.Consumer,
            _connectionPool,
            _metadataManager,
            stopped,
            clientInstanceId: ClientInstanceId,
            consumerGroup: consumerGroup);
    }

    public TopicPartitionSet Paused => _applicationPausedSnapshot;
    public IConsumerPositions Positions => this;
    public IConsumerPartitions Partitions => this;
    public IConsumerOffsets Offsets => this;

    ConsumerGroupLiveness IConsumerGroupLiveness.GroupLiveness => _coordinator is null
        ? new ConsumerGroupLiveness(
            HasConsumerGroup: false,
            IsJoined: false,
            IsStopped: Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _consumerDisposed) != 0,
            TimeSinceLastHeartbeat: null,
            HeartbeatInterval: TimeSpan.Zero,
            LastHeartbeatFailure: null)
        : _coordinator.CaptureGroupLiveness(
            Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _consumerDisposed) != 0,
            IsGroupSubscribed);

    IDisposable IConsumerRebalanceEventSource.RegisterRuntimeRebalanceListener(IRebalanceListener listener)
    {
        return _coordinator?.RegisterRuntimeRebalanceListener(listener) ?? NoopDisposable.Instance;
    }

    bool IConsumerRebalanceEventSource.IsLeavingGroup => _coordinator?.IsLeaveInProgress ?? false;

    ILoggerFactory? IConsumerLoggerFactorySource.LoggerFactory => _loggerFactory;

    IRetryPolicy? IProcessingRetryPolicySource.RetryPolicy => _options.RetryPolicy;

    OffsetCommitMode IConsumerCommitConfiguration.OffsetCommitMode => _options.OffsetCommitMode;

    bool IConsumerCommitConfiguration.EnableAutoOffsetStore => _options.EnableAutoOffsetStore;

    bool IConsumerCommitConfiguration.HasConsumerGroup => !string.IsNullOrEmpty(_options.GroupId);

    IReadOnlyList<string> IConsumerConfigurationInfo.BootstrapServers => _options.BootstrapServers;

    // A consumer from a shared KafkaClient sends the root client's id on the shared connections.
    string? IConsumerConfigurationInfo.ClientId => _connectionPool is ConnectionPool pool ? pool.ClientId : _options.ClientId;

    string? IConsumerConfigurationInfo.GroupId => string.IsNullOrEmpty(_options.GroupId) ? null : _options.GroupId;

    bool IConsumerConfigurationInfo.HasInterceptors => _options.Interceptors is { Count: > 0 };

    bool IConsumerConfigurationInfo.HasRecordFilter => _options.RecordFilter is not null;

    bool IConsumerOffsetStoreTimingConfiguration.StoresOffsetsOnDelivery =>
        _options.EnableAutoOffsetStore &&
        _options.OffsetStoreTiming == OffsetStoreTiming.OnDelivery;

    /// <inheritdoc />
    public void RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
    {
        if (Volatile.Read(ref _consumerDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }

        _telemetryMetricCollector.RegisterMetricForSubscription(metric);
    }

    /// <inheritdoc />
    public void UnregisterMetricFromSubscription(string name)
    {
        if (Volatile.Read(ref _consumerDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }

        _telemetryMetricCollector.UnregisterMetricFromSubscription(name);
    }

    /// <summary>
    /// Forces the coordinator to rejoin the group on the next <see cref="EnsureAssignmentAsync(CancellationToken)"/> call.
    /// No-op when the consumer has no group coordinator (manual assignment mode).
    /// </summary>
    internal void RequestRejoin()
    {
        _coordinator?.RequestRejoin();
    }

    /// <summary>
    /// Gets the consumer group metadata for use with transactional producers.
    /// Returns null if not part of a consumer group or if the group has not yet been joined.
    /// </summary>
    public ConsumerGroupMetadata? ConsumerGroupMetadata
    {
        get
        {
            // Return null if not part of a consumer group
            string? groupId = _options.GroupId;
            if (_coordinator is null || string.IsNullOrEmpty(groupId))
            {
                return null;
            }

            // Return null if not yet joined (no member ID assigned)
            string? memberId = _coordinator.MemberId;
            if (string.IsNullOrEmpty(memberId))
            {
                return null;
            }

            // Return null if generation ID is invalid (not yet in a stable group)
            if (_coordinator.GenerationId < 0)
            {
                return null;
            }

            return new ConsumerGroupMetadata
            {
                GroupId = groupId!,
                GenerationId = _coordinator.GenerationId,
                MemberId = memberId!,
                GroupInstanceId = _options.GroupInstanceId
            };
        }
    }

    public void Subscribe(params string[] topics)
    {
        ThrowIfClosed();
        SubscriptionGroupValidator.ThrowIfNoGroup(_options.GroupId);

        bool wasSubscribed = IsGroupSubscribed;
        _coordinator?.ResumeGroupMembership();
        _topicFilter = null;
        _topicPattern = null;
        _subscription.Clear();
        foreach (string topic in topics)
        {
            _subscription.TryAdd(topic, 0);
        }

        PublishSubscription(wasSubscribed, invalidatePartitionCache: false);
    }

    public void Subscribe(Func<string, bool> topicFilter)
    {
        ThrowIfClosed();
        ArgumentNullException.ThrowIfNull(topicFilter);
        SubscriptionGroupValidator.ThrowIfNoGroup(_options.GroupId);

        bool wasSubscribed = IsGroupSubscribed;
        _coordinator?.ResumeGroupMembership();
        _topicFilter = topicFilter;
        _topicPattern = null;
        _subscription.Clear();
        _lastFilterRefreshTicks = 0; // Force immediate refresh on next EnsureAssignment
        PublishSubscription(wasSubscribed, invalidatePartitionCache: true);
    }

    public void SubscribePattern(string pattern)
    {
        ThrowIfClosed();
        ArgumentNullException.ThrowIfNull(pattern);
        if (string.IsNullOrWhiteSpace(pattern))
        {
            throw new ArgumentException("Subscription pattern must be specified.", nameof(pattern));
        }

        if (string.IsNullOrWhiteSpace(_options.GroupId))
        {
            throw new InvalidOperationException("Server-side regex subscriptions require a consumer group ID.");
        }

        bool wasSubscribed = IsGroupSubscribed;
        _coordinator?.ResumeGroupMembership();
        _topicFilter = null;
        _topicPattern = pattern;
        _subscription.Clear();

        PublishSubscription(wasSubscribed, invalidatePartitionCache: true);
    }

    public void Unsubscribe()
    {
        ThrowIfClosed();
        // Before the subscription is cleared, so a poll that read it earlier cannot rejoin. The
        // coordinator revokes the owned partitions and leaves the group in the background.
        EndGroupMembership();
        try
        {
            UnsubscribeCore();
        }
        finally
        {
            CompleteGroupMembershipEnd();
        }
    }

    private void UnsubscribeCore()
    {
        _topicFilter = null;
        _topicPattern = null;
        _subscription.Clear();
        PublishSubscriptionAndClearAssignment(invalidatePartitionCache: true);
    }

    /// <summary>
    /// Asks the coordinator to leave the group, then drops every seek an OnPartitionsAssigned
    /// callback staged: all of them belong to the membership that is ending, including ones for
    /// partitions not yet synchronized. The coordinator records the leave first, so a callback
    /// still queued or running cannot stage another one (WasRevokedSince, checked under the same
    /// lock). Control plane; runs once per Unsubscribe or manual assignment call.
    /// </summary>
    private void EndGroupMembership()
    {
        if (_coordinator is not { } coordinator)
        {
            return;
        }

        bool groupSubscribed = IsGroupSubscribed;

        // First: whatever follows, the member leaves. The leave delivers no revocation until the
        // caller releases it (ReleaseLeaveRequest, in its finally) once the capture is complete.
        coordinator.RequestLeaveGroup(holdUntilReleased: groupSubscribed);

        // Unsubscribe clears the departing partitions' positions and stored offsets right after
        // this, before the revocations still to be delivered for them run: the leave's, and any a
        // heartbeat published earlier whose callback has not run yet (the coordinator no longer
        // lists those partitions, but the consumer still holds them). What their commits would
        // have sent is captured for every partition the consumer holds, and they take it per
        // partition (see CommitAsync and CommitRevokedOffsetsAsync). Read here: the stored offsets
        // and the published consumed position, both safe from any thread. The fetches the consume
        // loop owns are read before the clear that follows (CaptureDepartingFetchPositions). A later
        // switch covered by the same membership's leave keeps the first capture: it holds only
        // manual partitions.
        if (groupSubscribed)
        {
            int membershipVersion = coordinator.MembershipVersion;
            LeaveCommitSnapshot? existing = Volatile.Read(ref _departingOffsets);
            if (existing is null || existing.MembershipVersion != membershipVersion)
            {
                var held = new HashSet<TopicPartition>(_assignmentSnapshot);
                held.UnionWith(coordinator.Assignment);
                LeaveCommitSnapshot capture = CaptureLeaveCommitSnapshot(held, membershipVersion);
                Volatile.Write(ref _departingOffsets, capture);
                Volatile.Write(ref _leaveFetchCapture, capture);
            }
        }

        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            _pendingRebalanceSeeks.Clear();
        }
    }

    /// <summary>
    /// Ends the capture <see cref="EndGroupMembership"/> started and lets the leave deliver its
    /// revocations. Called in a finally by every caller of EndGroupMembership.
    /// </summary>
    private void CompleteGroupMembershipEnd()
    {
        Volatile.Write(ref _leaveFetchCapture, null);
        _coordinator?.ReleaseLeaveRequest();
    }

    /// <summary>
    /// The offsets the leave's revocation commits for the departing partitions: <see cref="Proven"/>,
    /// the stored offsets of processed records (the automatic revoked-offset commit), and
    /// <see cref="Explicit"/>, which also vouches for the last yielded record, as a parameterless
    /// <see cref="CommitAsync(CancellationToken)"/> does.
    /// </summary>
    private sealed class LeaveCommitSnapshot(
        int membershipVersion,
        HashSet<TopicPartition> held,
        ConcurrentDictionary<TopicPartition, TopicPartitionOffset> proven,
        ConcurrentDictionary<TopicPartition, TopicPartitionOffset> vouched,
        Dictionary<TopicPartition, long>? storedRecordCounts)
    {
        /// <summary>The membership the offsets belong to; they are never sent under another.</summary>
        public int MembershipVersion
        {
            get;
        } = membershipVersion;

        /// <summary>The partitions the consumer held when it ended its membership. Read-only.</summary>
        public HashSet<TopicPartition> Held
        {
            get;
        } = held;

        /// <summary>
        /// Serializes reading, committing and removing these offsets, so a commit never sends an
        /// offset lower than one another commit of them already sent.
        /// </summary>
        public SemaphoreSlim CommitLock
        {
            get;
        } = new(1, 1);

        public ConcurrentDictionary<TopicPartition, TopicPartitionOffset> Proven
        {
            get;
        } = proven;

        public ConcurrentDictionary<TopicPartition, TopicPartitionOffset> Explicit
        {
            get;
        } = vouched;

        /// <summary>
        /// For the commit observer: how many offsets the application stored for each partition
        /// since its last commit, or null with automatic offset storage. Read and changed only
        /// under <see cref="CommitLock"/>; a partition's count leaves once a commit covered it.
        /// </summary>
        public Dictionary<TopicPartition, long>? StoredRecordCounts
        {
            get;
        } = storedRecordCounts;
    }

    /// <remarks>
    /// Reads only: the vouched offsets are computed from the consumed positions, never staged in
    /// the shared stored-offset map, where a concurrent auto-commit could send an offset past a
    /// record the application is still processing. Touches no fetch the consume loop owns; those
    /// are added by <see cref="CaptureDepartingFetchPositions()"/> before the clear.
    /// </remarks>
    private LeaveCommitSnapshot CaptureLeaveCommitSnapshot(HashSet<TopicPartition> held, int membershipVersion)
    {
        var proven = new ConcurrentDictionary<TopicPartition, TopicPartitionOffset>();
        Dictionary<TopicPartition, long>? storedRecordCounts = ReportsStoredRecordCount ? new Dictionary<TopicPartition, long>() : null;
        foreach (TopicPartitionOffset offset in SnapshotStoredOffsets(held, storedRecordCounts))
        {
            proven[new TopicPartition(offset.Topic, offset.Partition)] = offset;
        }

        var vouched = new ConcurrentDictionary<TopicPartition, TopicPartitionOffset>(proven);

        // What a parameterless CommitAsync would stage for the record being processed: the
        // auto-commit consumed-position snapshot is published for readers on any thread.
        if (_options.EnableAutoOffsetStore
            && _options.OffsetCommitMode == OffsetCommitMode.Auto
            && TryReadActiveConsumedPosition(out TopicPartition partition, out long position, out int leaderEpoch, out _)
            && held.Contains(partition))
        {
            AddDepartingPosition(vouched, partition, position, leaderEpoch);
        }

        return new LeaveCommitSnapshot(membershipVersion, held, proven, vouched, storedRecordCounts);
    }

    /// <summary>
    /// While this call ends a group membership, adds what the queued fetches hold for the departing
    /// partitions to its capture, before any of them is disposed.
    /// </summary>
    private void CaptureDepartingFetchPositions()
    {
        if (Volatile.Read(ref _leaveFetchCapture) is not { } capture)
        {
            return;
        }

        foreach (PendingFetchData pending in _pendingFetches)
        {
            CaptureDepartingFetchPositions(capture, pending);
        }

        foreach (PendingFetchData pending in _pausedPendingFetches)
        {
            CaptureDepartingFetchPositions(capture, pending);
        }
    }

    /// <summary>
    /// Adds what a queued fetch holds for a departing partition: the processed
    /// records not staged yet (stored offsets advance at fetch boundaries; the close commit
    /// flushes the head fetch for the same reason), and everything yielded for a vouching commit.
    /// </summary>
    private void CaptureDepartingFetchPositions(LeaveCommitSnapshot capture, PendingFetchData pending)
    {
        if (!_options.EnableAutoOffsetStore || !capture.Held.Contains(pending.TopicPartition))
        {
            return;
        }

        if (pending.ProvenOffset >= 0)
        {
            AddDepartingPosition(capture.Proven, pending.TopicPartition, pending.ProvenOffset + 1, pending.ProvenLeaderEpoch);
            AddDepartingPosition(capture.Explicit, pending.TopicPartition, pending.ProvenOffset + 1, pending.ProvenLeaderEpoch);
        }

        if (TryGetConsumedPosition(pending, out TopicPartition partition, out long position, out int leaderEpoch, includeFilteredProgress: false))
        {
            AddDepartingPosition(capture.Explicit, partition, position, leaderEpoch);
        }
    }

    private static void AddDepartingPosition(
        ConcurrentDictionary<TopicPartition, TopicPartitionOffset> offsets,
        TopicPartition partition,
        long position,
        int leaderEpoch)
    {
        var offset = new TopicPartitionOffset(partition.Topic, partition.Partition, position, leaderEpoch);
        while (true)
        {
            if (!offsets.TryGetValue(partition, out TopicPartitionOffset existing))
            {
                if (offsets.TryAdd(partition, offset))
                {
                    return;
                }

                continue;
            }

            if (existing.Offset >= position || offsets.TryUpdate(partition, offset, existing))
            {
                return;
            }
        }
    }

    /// <summary>
    /// The departing offsets of the membership that is current, if any; a capture of an earlier
    /// membership is dropped.
    /// </summary>
    private LeaveCommitSnapshot? GetCurrentDepartingOffsets()
    {
        LeaveCommitSnapshot? state = Volatile.Read(ref _departingOffsets);
        if (state is null || _coordinator is not { } coordinator)
        {
            return null;
        }

        if (state.MembershipVersion == coordinator.MembershipVersion)
        {
            return state;
        }

        Interlocked.CompareExchange(ref _departingOffsets, null, state);
        return null;
    }

    /// <summary>
    /// Copies the departing offsets of <paramref name="partitions"/> (all when null): the
    /// processed ones, or with <paramref name="vouched"/> the ones a parameterless commit vouches
    /// for. Entries leave the capture only once a commit of them has succeeded.
    /// </summary>
    private static TopicPartitionOffset[]? PeekDepartingOffsets(
        LeaveCommitSnapshot state,
        bool vouched,
        IReadOnlyList<TopicPartition>? partitions)
    {
        ConcurrentDictionary<TopicPartition, TopicPartitionOffset> source = vouched ? state.Explicit : state.Proven;
        List<TopicPartitionOffset>? offsets = null;
        if (partitions is null)
        {
            foreach (KeyValuePair<TopicPartition, TopicPartitionOffset> entry in source)
            {
                (offsets ??= []).Add(entry.Value);
            }
        }
        else
        {
            for (int i = 0; i < partitions.Count; i++)
            {
                if (source.TryGetValue(partitions[i], out TopicPartitionOffset offset))
                {
                    (offsets ??= []).Add(offset);
                }
            }
        }

        return offsets?.ToArray();
    }

    /// <summary>
    /// Removes committed departing offsets, each only if unchanged since it was read. A vouched
    /// offset also covers the processed one at or below it.
    /// </summary>
    private static void RemoveCommittedDepartingOffsets(
        LeaveCommitSnapshot state,
        TopicPartitionOffset[] offsets,
        bool vouched)
    {
        ConcurrentDictionary<TopicPartition, TopicPartitionOffset> source = vouched ? state.Explicit : state.Proven;
        foreach (TopicPartitionOffset offset in offsets)
        {
            var partition = new TopicPartition(offset.Topic, offset.Partition);
            ((ICollection<KeyValuePair<TopicPartition, TopicPartitionOffset>>)source)
                .Remove(new KeyValuePair<TopicPartition, TopicPartitionOffset>(partition, offset));

            if (vouched
                && state.Proven.TryGetValue(partition, out TopicPartitionOffset proven)
                && proven.Offset <= offset.Offset)
            {
                ((ICollection<KeyValuePair<TopicPartition, TopicPartitionOffset>>)state.Proven)
                    .Remove(new KeyValuePair<TopicPartition, TopicPartitionOffset>(partition, proven));
            }
        }
    }

    /// <param name="storedRecordCounts">
    /// When not null, receives for each returned partition the stores no commit has covered yet.
    /// </param>
    private TopicPartitionOffset[] SnapshotStoredOffsets(
        TopicPartitionSet partitions,
        Dictionary<TopicPartition, long>? storedRecordCounts)
    {
        // Only offsets stored under the partition's current ownership: one stored under an ended
        // ownership never commits (see SnapshotCommittableStoredOffsets).
        List<TopicPartitionOffset>? offsets = null;
        foreach ((TopicPartition partition, StoredOffsetSlot? slot) in _storedOffsetSlots)
        {
            if (partitions.Contains(partition)
                && slot.TryReadDirty(out long ownership, out long offset, out int leaderEpoch, out _, out long unsettledStoreCount)
                && ownership == GetCurrentStoreOwnership(partition))
            {
                (offsets ??= []).Add(new TopicPartitionOffset(partition.Topic, partition.Partition, offset, leaderEpoch));
                if (storedRecordCounts is not null)
                {
                    storedRecordCounts[partition] = unsettledStoreCount;
                }
            }
        }

        return offsets?.ToArray() ?? [];
    }

    /// <summary>
    /// Commits the departing offsets of <paramref name="partitions"/> (all when null) under the
    /// membership they belong to, and removes them once committed; a cancelled or failed attempt
    /// leaves them for the retry. Reading, committing and removing run under the capture's commit
    /// lock, so concurrent commits of them (the revoked-offset commit and an explicit
    /// CommitAsync) never send an offset lower than one already sent. Never waits for the leave:
    /// the departing member's identity is the one that must commit them.
    /// </summary>
    private async ValueTask<bool> CommitDepartingOffsetsAsync(
        bool vouched,
        IReadOnlyList<TopicPartition>? partitions,
        bool retryUntilApiTimeout,
        CancellationToken cancellationToken,
        OffsetCommitReason? observedReason = null)
    {
        // The membership lost its partitions before the application ended it: its offsets are
        // dropped, and must not fail a commit of the manual assignment that follows. A rebalance
        // callback's commit is for the lost partitions, so it is still rejected. Checked before
        // the capture is read: a leave that clears this has already made the capture stale.
        if (_coordinator is { IsMembershipLost: true, IsInsideRebalanceCallback: false })
        {
            return false;
        }

        if (GetCurrentDepartingOffsets() is not { } state)
        {
            return false;
        }

        await state.CommitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(GetCurrentDepartingOffsets(), state)
                || PeekDepartingOffsets(state, vouched, partitions) is not { } offsets)
            {
                return false;
            }

            long storedRecordCount = 0;
            if (state.StoredRecordCounts is { } storedRecordCounts)
            {
                foreach (TopicPartitionOffset offset in offsets)
                {
                    storedRecordCount += storedRecordCounts.GetValueOrDefault(new TopicPartition(offset.Topic, offset.Partition));
                }
            }

            await CommitObservedOffsetsAsync(
                    GetCommitCoordinator(),
                    offsets,
                    observedReason,
                    storedRecordCount,
                    retryUntilApiTimeout,
                    state.MembershipVersion,
                    cancellationToken)
                .ConfigureAwait(false);

            // Only the gauge: a manual assignment may have kept these partitions, and their live
            // stored offsets are its own.
            foreach (TopicPartitionOffset offset in offsets)
            {
                RecordPartitionCommit(new TopicPartition(offset.Topic, offset.Partition), offset.Offset);
            }

            RemoveCommittedDepartingOffsets(state, offsets, vouched);
            if (state.StoredRecordCounts is { } committedRecordCounts)
            {
                foreach (TopicPartitionOffset offset in offsets)
                {
                    committedRecordCounts.Remove(new TopicPartition(offset.Topic, offset.Partition));
                }
            }

            InvokeOnCommitInterceptors(offsets);
            return true;
        }
        finally
        {
            state.CommitLock.Release();
        }
    }

    /// <param name="wasSubscribed">Whether the call that made this change replaced another subscription.</param>
    /// <param name="invalidatePartitionCache">Passed to <see cref="PublishSubscriptionAndClearAssignment"/>.</param>
    private void PublishSubscription(bool wasSubscribed, bool invalidatePartitionCache)
    {
        // Subscribe without a topic leaves nothing to keep.
        if (wasSubscribed && IsGroupSubscribedAfterChange())
        {
            PublishSubscriptionAndKeepAssignment();
        }
        else
        {
            PublishSubscriptionAndClearAssignment(invalidatePartitionCache);
        }
    }

    // Reads the authoritative store: the snapshot is not republished yet.
    private bool IsGroupSubscribedAfterChange()
    {
        return _topicFilter is not null || _topicPattern is not null || !_subscription.IsEmpty;
    }

    /// <summary>
    /// A subscribed consumer changed its subscription. The member keeps its partitions until the
    /// group revokes them, so their positions, stored offsets and fetched records stay. Those of
    /// topics that are no longer subscribed are withheld (see <see cref="_unsubscribedPartitions"/>).
    /// Control plane.
    /// </summary>
    private void PublishSubscriptionAndKeepAssignment()
    {
        PublishSubscriptionSnapshot();
        SemaphoreHelper.AcquireOrThrowDisposed(_assignmentLock, nameof(KafkaConsumer<TKey, TValue>));
        try
        {
            lock (_snapshotStateGate)
            {
                // Also makes the next poll synchronize with the coordinator again.
                PublishAssignmentSnapshot();
                if (DiscardUnsynchronizedRebalanceState(_acknowledgedCoordinatorAssignment))
                {
                    PublishPausedSnapshot();
                }
            }
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_assignmentLock);
        }

        // The revocation can come before the next read, which stores the processed records of a
        // fetch it sets aside. A rebalance callback does not own the queue.
        if (_coordinator is not { IsInsideRebalanceCallback: true }
            && _pendingFetches.TryPeek(out PendingFetchData? head)
            && _unsubscribedPartitions.Contains(head.TopicPartition))
        {
            FlushConsumedPositions(head);
        }

        InvalidatePartitionCache();
        InvalidateFetchRequestCache();

        // A topic that is subscribed again may have records set aside, as after Resume.
        WakePausedDirectFetch();
        _prefetchBuffer.SignalReader();
    }

    private void PublishSubscriptionAndClearAssignment(bool invalidatePartitionCache)
    {
        PublishSubscriptionSnapshot();
        bool hadPaused = false;
        SemaphoreHelper.AcquireOrThrowDisposed(_assignmentLock, nameof(KafkaConsumer<TKey, TValue>));
        try
        {
            HashSet<TopicPartition> previousAssignment = _assignmentSnapshot;
            lock (_snapshotStateGate)
            {
                _assignment.Clear();
                PublishAssignmentSnapshot();
                hadPaused = RemovePartitionState(previousAssignment);
                hadPaused |= DiscardUnsynchronizedRebalanceState(_acknowledgedCoordinatorAssignment);
            }
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_assignmentLock);
        }

        // Clear stale fetched data (same rationale as Assign).
        // NOTE: This runs after releasing _assignmentLock, so there is a small race window
        // where the prefetch worker could write new valid items into _prefetchBuffer between
        // lock release and this call. Those items get discarded here. Correctness is maintained
        // because the worker will re-fetch them on the next iteration, but there is a small
        // one-time latency cost for the discarded prefetch.
        ClearFetchBuffer();

        if (hadPaused)
        {
            PublishPausedSnapshot();
        }

        if (invalidatePartitionCache)
        {
            InvalidatePartitionCache();
        }

        InvalidateFetchRequestCache();
    }

    public void Assign(params TopicPartition[] partitions)
    {
        ThrowIfClosed();
        ThrowIfNewPartitionResetUsesManualAssignment();
        // Manual assignment ends group membership, as Unsubscribe does.
        EndGroupMembership();
        try
        {
            AssignCore(partitions);
        }
        finally
        {
            CompleteGroupMembershipEnd();
        }
    }

    private void AssignCore(TopicPartition[] partitions)
    {
        _topicFilter = null;
        _topicPattern = null;
        _subscription.Clear();
        PublishSubscriptionSnapshot();
        bool hadPaused = false;
        HashSet<TopicPartition>? removedPartitions = null;
        SemaphoreHelper.AcquireOrThrowDisposed(_assignmentLock, nameof(KafkaConsumer<TKey, TValue>));
        try
        {
            HashSet<TopicPartition> previousAssignment = _assignmentSnapshot;
            lock (_snapshotStateGate)
            {
                _assignment.Clear();
                foreach (TopicPartition partition in partitions)
                {
                    _assignment.Add(partition);
                }

                foreach (TopicPartition partition in previousAssignment)
                {
                    if (!_assignment.Contains(partition))
                    {
                        (removedPartitions ??= []).Add(partition);
                    }
                }

                PublishAssignmentSnapshot();
                if (removedPartitions is not null)
                {
                    hadPaused = RemovePartitionState(removedPartitions);
                }

                hadPaused |= DiscardUnsynchronizedRebalanceState(_acknowledgedCoordinatorAssignment);
            }
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_assignmentLock);
        }

        // Before the clear, which sets paused fetches aside and stores their consumed position: that
        // would bring back the state just removed.
        if (hadPaused)
        {
            PublishPausedSnapshot();
        }

        CaptureDepartingFetchPositions();

        // Clear the fetched data of the removed partitions. Without this, it would be yielded by
        // the next ConsumeAsync call as if it belonged to the new assignment. Partitions that stay
        // assigned keep theirs: their fetch position is already after those records.
        if (removedPartitions is not null)
        {
            foreach (TopicPartition partition in removedPartitions)
            {
                MarkBufferedBatchPositionReplaced(partition);
            }

            ClearFetchBufferForPartitions(removedPartitions, stagePendingClear: true);
        }

        RewindRevokedPartitionsKeptByManualAssignment();

        InvalidatePartitionCache();
        InvalidateFetchRequestCache();
    }

    /// <summary>
    /// The coordinator revoked a partition, and manual assignment keeps it before a sync applied the
    /// revocation. The revocation still discards the partition's fetched records, so the partition
    /// is fetched again from the record after the last one returned. Control plane.
    /// </summary>
    private void RewindRevokedPartitionsKeptByManualAssignment()
    {
        if (Volatile.Read(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent) == 0)
        {
            return;
        }

        // Nothing is published for a marked partition, so its position stays until the clear.
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            HashSet<TopicPartition>? kept = null;
            foreach ((TopicPartition partition, PendingFetchClearMarkerSource source) in _pendingFetchClearMarkerSources)
            {
                if (source == PendingFetchClearMarkerSource.CoordinatorRevocation && IsCurrentlyAssigned(partition))
                {
                    (kept ??= []).Add(partition);
                }
            }

            if (kept is null)
            {
                return;
            }

            FlushDeliveredPositions(_pendingFetches, kept);
            FlushDeliveredPositions(_pausedPendingFetches, kept);
            ClearFetchBufferForRewindLocked(kept);
            foreach (TopicPartition partition in kept)
            {
                if (_positions.TryGetValue(partition, out long position))
                {
                    SetFetchPosition(partition, position);
                }
                else
                {
                    _fetchPositions.TryRemove(partition, out _);
                }

                _eofEmitted.TryRemove(partition, out _);
            }
        }
    }

    public void Unassign()
    {
        ThrowIfClosed();
        if (IsGroupSubscribed)
        {
            throw new InvalidOperationException(
                $"{nameof(Unassign)} applies only to manually assigned partitions and cannot be used " +
                "while the consumer is subscribed. Call Unsubscribe to leave the group.");
        }

        bool hadPaused = false;
        SemaphoreHelper.AcquireOrThrowDisposed(_assignmentLock, nameof(KafkaConsumer<TKey, TValue>));
        try
        {
            HashSet<TopicPartition> previousAssignment = _assignmentSnapshot;
            lock (_snapshotStateGate)
            {
                _assignment.Clear();
                PublishAssignmentSnapshot();
                hadPaused = RemovePartitionState(previousAssignment);
                hadPaused |= DiscardUnsynchronizedRebalanceState(_acknowledgedCoordinatorAssignment);
            }
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_assignmentLock);
        }

        // Clear stale fetched data (same rationale as Assign).
        ClearFetchBuffer();

        if (hadPaused)
        {
            PublishPausedSnapshot();
        }

        InvalidatePartitionCache();
        InvalidateFetchRequestCache();
    }

    public void IncrementalAssign(IEnumerable<TopicPartitionOffset> partitions)
    {
        ThrowIfClosed();
        ThrowIfNewPartitionResetUsesManualAssignment();
        // Clear subscription since we're doing manual assignment; that ends group membership.
        EndGroupMembership();
        try
        {
            IncrementalAssignCore(partitions);
        }
        finally
        {
            CompleteGroupMembershipEnd();
        }
    }

    private void IncrementalAssignCore(IEnumerable<TopicPartitionOffset> partitions)
    {
        _topicFilter = null;
        _topicPattern = null;
        _subscription.Clear();
        PublishSubscriptionSnapshot();

        bool hadPaused = false;
        SemaphoreHelper.AcquireOrThrowDisposed(_assignmentLock, nameof(KafkaConsumer<TKey, TValue>));
        try
        {
            lock (_snapshotStateGate)
            {
                hadPaused = DiscardUnsynchronizedRebalanceState(_acknowledgedCoordinatorAssignment);
                Dictionary<TopicPartition, TopicPartitionOffset>? repositions = null;

                foreach (TopicPartitionOffset tpo in partitions)
                {
                    var tp = new TopicPartition(tpo.Topic, tpo.Partition);
                    _assignment.Add(tp);

                    // A newly added partition is drained too: one dropped by assignment sync after
                    // a revocation or loss can still have queued records of the old ownership,
                    // which would be delivered, and flushed over this position, before the
                    // consume loop discards them.
                    if (tpo.Offset >= 0)
                    {
                        (repositions ??= [])[tp] = tpo;
                    }
                }

                if (repositions is not null)
                {
                    // Drain once for all repositioned partitions. As with Seek, exclude prefetch
                    // publication until both the buffered data and its positions are replaced.
                    lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
                    {
                        ClearFetchBufferForPartitions(repositions.Keys, stagePendingClear: true);

                        foreach ((TopicPartition partition, TopicPartitionOffset offset) in repositions)
                        {
                            SetExplicitPosition(partition, offset, dirty: false);
                        }
                    }
                }

                PublishAssignmentSnapshot();
            }
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_assignmentLock);
        }

        RewindRevokedPartitionsKeptByManualAssignment();

        if (hadPaused)
        {
            PublishPausedSnapshot();
        }

        InvalidatePartitionCache();
        InvalidateFetchRequestCache();
    }

    private void ThrowIfNewPartitionResetUsesManualAssignment()
    {
        if (_options.AutoOffsetResetNewPartitions is not null)
        {
            throw new InvalidOperationException(
                $"{nameof(ConsumerOptions.AutoOffsetResetNewPartitions)} requires a consumer group subscription " +
                "and cannot be used with manual assignment.");
        }
    }

    public void IncrementalUnassign(IEnumerable<TopicPartition> partitions)
    {
        ThrowIfClosed();
        // The coordinator owns a subscribed consumer's assignment. Dropping partitions locally
        // would leave the coordinator assigning them to this member while nobody consumes them.
        if (IsGroupSubscribed)
        {
            throw new InvalidOperationException(
                $"{nameof(IncrementalUnassign)} applies only to manually assigned partitions and cannot be used " +
                "while the consumer is subscribed. Call Unsubscribe to leave the group.");
        }

        // Materialize once: the enumerable is iterated three times (assignment removal,
        // state cleanup, fetch buffer clear) and a forward-only sequence would silently
        // yield zero items on the second and third passes.
        IReadOnlyList<TopicPartition> partitionList = partitions as IReadOnlyList<TopicPartition> ?? partitions.ToList();

        RemoveAssignedPartitions(partitionList, clearAll: false, stagePendingClear: true);
    }

    private void RemoveAssignedPartitions(
        IReadOnlyCollection<TopicPartition> partitions,
        bool clearAll,
        bool stagePendingClear = false)
    {
        if (partitions.Count == 0)
        {
            return;
        }

        bool hadPaused = false;
        SemaphoreHelper.AcquireOrThrowDisposed(_assignmentLock, nameof(KafkaConsumer<TKey, TValue>));
        try
        {
            if (clearAll)
            {
                _assignment.Clear();
            }
            else
            {
                foreach (TopicPartition partition in partitions)
                {
                    _assignment.Remove(partition);
                }
            }

            lock (_snapshotStateGate)
            {
                PublishAssignmentSnapshot();
                hadPaused = RemovePartitionState(partitions);

                // Close: nothing is synchronized any more, so callback state goes too.
                if (clearAll)
                {
                    hadPaused |= DiscardUnsynchronizedRebalanceState(synchronizedAssignment: []);
                }
            }
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_assignmentLock);
        }

        // Before the clear, as in AssignCore.
        if (hadPaused)
        {
            PublishPausedSnapshot();
        }

        foreach (TopicPartition partition in partitions)
        {
            MarkBufferedBatchPositionReplaced(partition);
        }

        // Clear any pending fetch data for the removed partitions
        ClearFetchBufferForPartitions(
            partitions,
            invalidateAllFetches: clearAll,
            stagePendingClear: stagePendingClear);

        InvalidatePartitionCache();
        InvalidateFetchRequestCache();
    }

    public async IAsyncEnumerable<ConsumeResult<TKey, TValue>> ConsumeSnapshotAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _consumerDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }

        ThrowIfClosed();
        ThrowIfNotInitialized();
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            if (Interlocked.Exchange(ref _snapshotOperationActive, 1) != 0)
            {
                throw new InvalidOperationException(
                    "Only one snapshot enumeration can be active on a consumer.");
            }
        }

        SnapshotConsumeState? snapshot = null;
        try
        {
            await RecordPollAsync(cancellationToken).ConfigureAwait(false);
            await EnsureAssignmentForPollAsync(cancellationToken).ConfigureAwait(false);
            ProvePriorDeliveryForSnapshot();
            snapshot = await CaptureSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot.IsComplete)
            {
                yield break;
            }

            Volatile.Write(ref _activeSnapshot, snapshot);
            ResetFetchBufferForSnapshot(snapshot);
            InvalidatePartitionCache();
            await foreach (ConsumeResult<TKey, TValue> result in ConsumeAsync(cancellationToken).ConfigureAwait(false))
            {
                // ConsumeAsync validates snapshot state and advances the delivered position
                // atomically. Its yield is the delivery linearization point; revalidating here
                // could reject a record whose position has already advanced.
                var partition = new TopicPartition(result.Topic, result.Partition);
                if (!snapshot.TryGetEndOffset(partition, out long endOffset))
                {
                    throw new InvalidOperationException(
                        "The consumer assignment changed while a snapshot enumeration was active.");
                }

                if (result.IsPartitionEof)
                {
                    if (result.Offset >= endOffset)
                    {
                        CompleteSnapshotPartition(
                            snapshot,
                            partition,
                            endOffset,
                            leaderEpoch: -1);
                    }

                    if (snapshot.IsComplete)
                    {
                        yield break;
                    }

                    continue;
                }

                if (result.Offset >= endOffset)
                {
                    CompleteSnapshotPartition(
                        snapshot,
                        partition,
                        endOffset,
                        result.LeaderEpoch ?? -1);
                    if (snapshot.IsComplete)
                    {
                        yield break;
                    }

                    continue;
                }

                yield return result;

                if (result.Offset + 1 >= endOffset)
                {
                    CompleteSnapshotPartition(
                        snapshot,
                        partition,
                        endOffset,
                        result.LeaderEpoch ?? -1);
                    if (snapshot.IsComplete)
                    {
                        yield break;
                    }
                }
            }
        }
        finally
        {
            try
            {
                if (snapshot is not null
                    && ReferenceEquals(
                        Interlocked.CompareExchange(ref _activeSnapshot, null, snapshot),
                        snapshot))
                {
                    if (!snapshot.IsComplete)
                    {
                        ResetFetchBufferAfterAbortedSnapshot(snapshot);
                    }

                    InvalidatePartitionCache();
                }
            }
            finally
            {
                Volatile.Write(ref _snapshotOperationActive, 0);
            }
        }
    }

    public async ValueTask<TopicPartitionOffset> SeekToTailAsync(
        TopicPartition partition,
        int offsetCount,
        CancellationToken cancellationToken = default)
    {
        if (offsetCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offsetCount), "Offset count cannot be negative.");
        }

        WatermarkOffsets watermarks = await QueryWatermarkOffsetsAsync(partition, cancellationToken).ConfigureAwait(false);
        long offset = Math.Max(watermarks.Low, watermarks.High - offsetCount);
        var resolved = new TopicPartitionOffset(partition.Topic, partition.Partition, offset);
        Seek(resolved);
        return resolved;
    }

    private async ValueTask<SnapshotConsumeState> CaptureSnapshotStateAsync(
        CancellationToken cancellationToken)
    {
        HashSet<TopicPartition> assignment = _assignmentSnapshot;
        TopicPartitionSet paused = _pausedSnapshot;
        var partitions = new TopicPartition[assignment.Count];
        int index = 0;
        foreach (TopicPartition partition in assignment)
        {
            if (_unsubscribedPartitions.Contains(partition))
            {
                throw new InvalidOperationException(
                    $"Cannot start a snapshot until the group has revoked partition {partition}, whose topic is no longer subscribed.");
            }

            if (paused.Contains(partition))
            {
                throw new InvalidOperationException(
                    $"Cannot start a snapshot while assigned partition {partition} is paused.");
            }

            partitions[index++] = partition;
        }

        var endOffsets = new Dictionary<TopicPartition, long>(partitions.Length);
        var startOffsets = new Dictionary<TopicPartition, long>(partitions.Length);
        for (int i = 0; i < partitions.Length; i++)
        {
            TopicPartition partition = partitions[i];
            WatermarkOffsets watermarks = await QueryWatermarkOffsetsAsync(partition, cancellationToken)
                .ConfigureAwait(false);
            endOffsets.Add(partition, watermarks.High);
            startOffsets.Add(
                partition,
                GetRawPosition(partition)
                ?? _fetchPositions.GetValueOrDefault(partition, watermarks.Low));
        }

        var snapshot = new SnapshotConsumeState(endOffsets, assignment, paused, startOffsets);
        ThrowIfSnapshotStateChanged(snapshot);

        for (int i = 0; i < partitions.Length; i++)
        {
            TopicPartition partition = partitions[i];
            long endOffset = endOffsets[partition];
            long startOffset = startOffsets[partition];
            if (endOffset == 0
                || startOffset >= endOffset)
            {
                snapshot.Complete(partition);
            }
        }

        return snapshot;
    }

    private void ResetFetchBufferForSnapshot(SnapshotConsumeState snapshot)
    {
        // Capture may overlap an unbounded prefetch that includes records beyond a partition's
        // fixed end. Invalidate those responses and restart from the user-visible positions so
        // excluded records never reach deserializers.
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            ClearFetchBufferForPartitions(snapshot.Assignment, stagePendingClear: true);
            foreach ((TopicPartition partition, long offset) in snapshot.StartOffsets)
            {
                SetFetchPosition(partition, offset);
                _eofEmitted.TryRemove(partition, out _);
            }
        }
    }

    private void ProvePriorDeliveryForSnapshot()
    {
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            if (_pendingFetches.Count == 0)
            {
                return;
            }

            PendingFetchData priorPending = _pendingFetches.Peek();
            priorPending.MarkYieldedProcessed();
            FlushConsumedPositions(priorPending);
        }
    }

    private void ResetFetchBufferAfterAbortedSnapshot(SnapshotConsumeState snapshot)
    {
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            // Assignment changes own their buffer reset and position initialization.
            if (!ReferenceEquals(snapshot.Assignment, _assignmentSnapshot))
            {
                return;
            }

            var resumeOffsets = new Dictionary<TopicPartition, long>(snapshot.StartOffsets.Count);
            foreach ((TopicPartition partition, long startOffset) in snapshot.StartOffsets)
            {
                resumeOffsets[partition] = GetRawPosition(partition) ?? startOffset;
            }

            ClearFetchBufferForPartitions(snapshot.Assignment, stagePendingClear: true);
            foreach ((TopicPartition partition, long offset) in resumeOffsets)
            {
                SetFetchPosition(partition, offset);
                _eofEmitted.TryRemove(partition, out _);
            }
        }
    }

    private void CompleteSnapshotPartition(
        SnapshotConsumeState snapshot,
        TopicPartition partition,
        long endOffset,
        int leaderEpoch)
    {
        lock (_snapshotStateGate)
        {
            ThrowIfSnapshotStateChanged(snapshot);
            if (!snapshot.Complete(partition))
            {
                return;
            }

            LogSeek(partition.Topic, partition.Partition, endOffset);
            lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
            {
                SeekLocked(new TopicPartitionOffset(
                    partition.Topic,
                    partition.Partition,
                    endOffset,
                    leaderEpoch));
            }
        }

        InvalidatePartitionCache();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfSnapshotStateChanged(SnapshotConsumeState snapshot)
    {
        if (HasSnapshotStateChanged(snapshot))
        {
            // Close clears the assignment, so a snapshot read after it ends here.
            ThrowIfClosed();
            throw new SnapshotStateChangedException();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasSnapshotStateChanged(SnapshotConsumeState snapshot)
    {
        if (snapshot.HasConsumerStateChanged(_assignmentSnapshot, _pausedSnapshot))
        {
            return true;
        }

        ConsumerCoordinator? coordinator = _coordinator;
        return coordinator is not null &&
            coordinator.AssignmentVersion != Volatile.Read(ref _lastCoordinatorAssignmentVersion);
    }

#pragma warning disable CS8424 // Preserve shipped metadata; the returned async-iterator core performs token merging.
    public IAsyncEnumerable<ConsumeResult<TKey, TValue>> ConsumeAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
#pragma warning restore CS8424
    {
        return new ConsumeStream(this, cancellationToken);
    }

    private IAsyncEnumerable<ConsumeResult<TKey, TValue>> SelectConsumeCore<TProofMode>(CancellationToken cancellationToken)
        where TProofMode : struct
    {
        if (_options.RecordFilter is null)
        {
            return _hasRecordHeaderDeserializers
                ? new ConsumeAsyncEnumerator<NoRecordFilterMode, RecordHeaderMode, TProofMode>(this, cancellationToken)
                : new ConsumeAsyncEnumerator<NoRecordFilterMode, NoRecordHeaderMode, TProofMode>(this, cancellationToken);
        }

        return _hasRecordHeaderDeserializers
            ? new ConsumeAsyncEnumerator<RecordFilterMode, RecordHeaderMode, TProofMode>(this, cancellationToken)
            : new ConsumeAsyncEnumerator<RecordFilterMode, NoRecordHeaderMode, TProofMode>(this, cancellationToken);
    }

    private async IAsyncEnumerable<ConsumeResult<TKey, TValue>> ConsumeAsyncCore<
        TRecordFilterMode,
        TRecordHeaderMode,
        TProofMode>(
        ConsumeAsyncEnumerator<TRecordFilterMode, TRecordHeaderMode, TProofMode> stream,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where TRecordFilterMode : struct
        where TRecordHeaderMode : struct
        where TProofMode : struct
    {
        if (Volatile.Read(ref _consumerDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }

        ThrowIfClosed();
        ThrowIfNotInitialized();

        // Start auto-commit if enabled (only in Auto mode)
        if (_options.OffsetCommitMode == OffsetCommitMode.Auto && _coordinator is not null)
        {
            await StartAutoCommitAsync(cancellationToken).ConfigureAwait(false);
        }

        // Start background prefetch if enabled (QueuedMinMessages > 1)
        bool prefetchEnabled = _options.QueuedMinMessages > 1;
        _prefetchEnabled = prefetchEnabled;
        Volatile.Write(ref _fetchingStopped, 0);
        if (prefetchEnabled && !cancellationToken.IsCancellationRequested)
        {
            StartPrefetch();
        }

        // Release the buffered fetch lease before callbacks can change the assignment.
    Poll:
        while (!cancellationToken.IsCancellationRequested)
        {
            await RecordPollAsync(cancellationToken).ConfigureAwait(false);

            await EnsureAssignmentForPollAsync(cancellationToken).ConfigureAwait(false);
            RecoverAndClearFetchBufferForPendingCoordinatorRevocations();
            // An odd seed forces slow validation when a marker is published but not yet clearable.
            // A later publication changes the captured epoch and reaches the same slow path.
            int recordIterationEpochSeed = Volatile.Read(ref _batchIterationEpoch.Version);
            if (Volatile.Read(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent) != 0)
            {
                recordIterationEpochSeed |= 1;
            }

            _recordIterationEpochSeed = recordIterationEpochSeed;

            SnapshotConsumeState? activeSnapshot = Volatile.Read(ref _activeSnapshot);
            if (activeSnapshot is not null)
            {
                ThrowIfSnapshotStateChanged(activeSnapshot);
            }

            if (_assignmentSnapshot.Count == 0)
            {
                // Close clears the assignment, so a stream read after it ends here.
                ThrowIfClosed();
                // A fatal failure that stopped the prefetch loop (for example from a topic filter)
                // reaches the caller even while nothing is assigned.
                _prefetchBuffer.ThrowIfCompletedWithError();
                await DelayForForegroundPollAsync(100, cancellationToken).ConfigureAwait(false);
                continue;
            }

            PreparePendingFetchesForDelivery();

            // Get pending data - either from prefetch channel or direct fetch
            if (_pendingFetches.Count == 0)
            {
                if (prefetchEnabled)
                {
                    // Try to read from prefetch buffer, draining available items up to a bound
                    if (!DrainPrefetchBuffer())
                    {
                        // Use a synchronous zero-timeout recheck before async wait so the
                        // idle path does not hold a thread-pool thread indefinitely.
                        cancellationToken.ThrowIfCancellationRequested();

                        try
                        {
                            // WaitToRead throws stored completion errors directly.
                            if (await WaitForPrefetchDataAsync(cancellationToken).ConfigureAwait(false))
                            {
                                _ = DrainPrefetchBuffer();
                            }
                            else if (_prefetchBuffer.IsCompleted)
                            {
                                // Buffer completed without error — prefetch has stopped.
                                // Reached when the broker prefetch loop exits normally
                                // (e.g., cancellation) and calls Complete() in its finally block.
                                break;
                            }
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            // Prefetch not ready - check for EOF events before continuing
                            // (EOF events are queued by prefetch loop when partition is caught up)
                        }
                    }
                }
                else
                {
                    // Direct fetch (no prefetching)
                    await FetchRecordsAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            // Yield records lazily from pending fetches.
            // Hoist invariant boolean checks outside try so they're accessible in finally.
            // These values are stable during a single ConsumeAsync iteration (snapshotted
            // once per call, not per message) and are each a virtual/interface dispatch or
            // volatile read that adds ~2-5ns per message at 100K+ msg/s.
            bool metricsEnabled = Diagnostics.DekafMetrics.MessagesReceived.Enabled
                                 || Diagnostics.DekafMetrics.BytesReceived.Enabled;
            // Per-record state lives in this struct, passed by reference to the synchronous
            // per-record helpers. Their locals stay on the stack instead of being hoisted onto
            // this iterator's heap state machine; only the async-deserializer path below keeps
            // per-record locals across an await. The enumerator owns it so its synchronous fast
            // path reads records with the same state.
            stream.RecordState = new ConsumeAsyncRecordState
            {
                ActiveSnapshot = activeSnapshot,
                RecordFilter = typeof(TRecordFilterMode) == typeof(RecordFilterMode)
                    ? _options.RecordFilter
                    : null,
                CancellationToken = cancellationToken,
            };
            try
            {
                stream.RecordState.HasTraceListeners = Diagnostics.DekafDiagnostics.Source.HasListeners();
                stream.RecordState.HasInterceptors = _interceptors is not null;
                stream.RecordState.RawTrackingEnabled = _rawRecordTrackingEnabled;
                stream.RecordState.HasAsyncDeserializers = _hasAsyncDeserializers;
                bool hasAsyncDeserializers = stream.RecordState.HasAsyncDeserializers;
                bool usesAsyncDeserialization = hasAsyncDeserializers || _hasDeserializerPreparers;
                int recordsUntilPollRefresh = PollRefreshRecordInterval;

                while (_pendingFetches.Count > 0)
                {
                    // Start from the last recovered epoch. A control-plane publication during
                    // a prefetch wait then forces validation before the first record is delivered.
                    stream.RecordState.RecordIterationVersion = _recordIterationEpochSeed;
                    PreparePendingFetchesForDelivery();
                    if (_pendingFetches.Count == 0)
                    {
                        break;
                    }

                    PendingFetchData pending = _pendingFetches.Peek();
                    // Retain once per fetch, not per record. A deserializer can synchronously
                    // Seek/Assign and dispose the queued owner while its record bytes are in use.
                    using PendingFetchData.RetentionLease pendingRetention = pending.RetainForIteration();
                    // A fresh ConsumeAsync stream is another pull and therefore proves any
                    // record retained when a previous stream was disposed at its yield point.
                    if (typeof(TProofMode) == typeof(RecordProofMode))
                    {
                        pending.MarkYieldedProcessed();
                    }

                    stream.RecordState.HasUnprovenBufferedRecords = typeof(TProofMode) == typeof(BufferedBatchProofMode)
                        && BeginBufferedBatchFetch(pending);
                    int pendingFetchesVersion = Volatile.Read(ref _pendingFetchesVersion);
                    stream.RecordState.PausedDuringDelivery = false;
                    long? batchProcessingStarted = _adaptiveFetchSizer is not null
                        ? Stopwatch.GetTimestamp() : null;

                    if (pending.IsSnapshotEnd)
                    {
                        // A snapshot's end marker follows its partition's earlier fetches, so
                        // its EOF is delivered here, in fetch order. The EOF queue's hold waits
                        // for the consumed position, which a recordless tail (a compacted-away
                        // suffix) leaves below the captured end for good. ConsumeSnapshotAsync
                        // validates the snapshot as it completes the partition.
                        TopicPartition snapshotPartition = pending.TopicPartition;
                        long snapshotEndOffset = pending.SnapshotEndOffset;
                        DequeuePendingFetch().Dispose();
                        yield return ConsumeResult<TKey, TValue>.CreatePartitionEof(
                            snapshotPartition.Topic,
                            snapshotPartition.Partition,
                            snapshotEndOffset);
                        await RecordPollAsync(cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    // Eagerly parse all records in this fetch's batches upfront.
                    // This converts per-record lazy parse overhead (disposed check +
                    // bounds check + EnsureParsedUpTo per indexer call) into a single
                    // batch-level cost. Parsing is cache-friendly in a tight loop.
                    EagerParsePendingOrRemove(pending);

                    while (true)
                    {
                        ConsumeAsyncRecordStep step;
                        ConsumeResult<TKey, TValue> nextResult;
                        if (stream.HasHandoff)
                        {
                            // The enumerator's fast path read a filtered or final record.
                            stream.HasHandoff = false;
                            step = stream.HandoffStep;
                            nextResult = default!;
                        }
                        else if (!usesAsyncDeserialization)
                        {
                            step = ConsumeNextRecordSynchronously<TRecordFilterMode, TRecordHeaderMode, TProofMode>(
                                pending,
                                ref stream.RecordState,
                                out nextResult);
                        }
                        else
                        {
                            // Async deserializers and deserializer preparers may suspend, so this
                            // path keeps its per-record fields on the iterator state machine.
                            nextResult = default!;
                            step = ConsumeAsyncRecordStep.Stop;
                            if (ContinueConsumeAsyncRecord(
                                    pending,
                                    ref stream.RecordState,
                                    GetRecordIterationStatus(pending.TopicPartition, ref stream.RecordState.RecordIterationVersion),
                                    bufferCurrent: false))
                            {
                                ConsumeAsyncRecordFields fields = default;
                                try
                                {
                                    step = BeginConsumeAsyncRecord<TRecordFilterMode, TRecordHeaderMode, TProofMode>(
                                        pending,
                                        ref stream.RecordState,
                                        ref fields);
                                    if (step == ConsumeAsyncRecordStep.Deliver)
                                    {
                                        // The record memory referenced by `fields` stays valid across
                                        // the await: no user code other than the deserializer itself
                                        // runs on this consumer until the result is yielded (see
                                        // IAsyncDeserializer memory contract).
                                        if (hasAsyncDeserializers)
                                        {
                                            nextResult = await CreateResultWithAsyncDeserializationAsync(
                                                pending,
                                                fields.Offset,
                                                fields.KeyData,
                                                fields.IsKeyNull,
                                                fields.ValueData,
                                                fields.IsValueNull,
                                                fields.PooledHeaders,
                                                fields.PooledHeaderCount,
                                                fields.HeaderRouting,
                                                fields.TimestampMs,
                                                fields.TimestampType,
                                                pending.CurrentPartitionLeaderEpoch >= 0 ? pending.CurrentPartitionLeaderEpoch : null,
                                                cancellationToken).ConfigureAwait(false);
                                        }
                                        else
                                        {
                                            int? leaderEpoch = pending.CurrentPartitionLeaderEpoch >= 0
                                                ? (int?)pending.CurrentPartitionLeaderEpoch
                                                : null;
                                            PreparedDeserializerKey? preparedKey = null;
                                            if (!TryCreateResultWithPreparedDeserialization<DeserializeKeyMode>(
                                                    pending,
                                                    fields.Offset,
                                                    fields.KeyData,
                                                    fields.IsKeyNull,
                                                    fields.ValueData,
                                                    fields.IsValueNull,
                                                    fields.PooledHeaders,
                                                    fields.PooledHeaderCount,
                                                    in fields.HeaderRouting,
                                                    fields.TimestampMs,
                                                    fields.TimestampType,
                                                    leaderEpoch,
                                                    ref preparedKey,
                                                    out nextResult))
                                            {
                                                int keyPreparationAttempts = 0;
                                                int valuePreparationAttempts = 0;
                                                while (true)
                                                {
                                                    SerializationComponent component = GetRequiredPreparationComponent(
                                                        pending,
                                                        fields.Offset,
                                                        fields.IsKeyNull,
                                                        preparedKey);
                                                    ReserveDeserializerPreparationAttempt(
                                                        component,
                                                        ref keyPreparationAttempts,
                                                        ref valuePreparationAttempts);
                                                    await PrepareRecordDeserializerAsync(
                                                            pending,
                                                            fields.Offset,
                                                            fields.KeyData,
                                                            fields.IsKeyNull,
                                                            fields.ValueData,
                                                            fields.IsValueNull,
                                                            fields.PooledHeaders,
                                                            fields.PooledHeaderCount,
                                                            fields.TimestampMs,
                                                            fields.TimestampType,
                                                            fields.HeaderRouting,
                                                            component,
                                                            cancellationToken)
                                                        .ConfigureAwait(false);
                                                    if (TryCreateResultAfterPreparation(
                                                            pending,
                                                            fields.Offset,
                                                            fields.KeyData,
                                                            fields.IsKeyNull,
                                                            fields.ValueData,
                                                            fields.IsValueNull,
                                                            fields.PooledHeaders,
                                                            fields.PooledHeaderCount,
                                                            in fields.HeaderRouting,
                                                            fields.TimestampMs,
                                                            fields.TimestampType,
                                                            leaderEpoch,
                                                            ref preparedKey,
                                                            out nextResult))
                                                    {
                                                        break;
                                                    }
                                                }
                                            }
                                        }

                                        step = CompleteConsumeAsyncRecord<TProofMode>(
                                            pending,
                                            ref stream.RecordState,
                                            ref fields,
                                            ref nextResult);
                                    }
                                }
                                catch (OperationCanceledException) when (fields.ReadingProtocolData)
                                {
                                    throw;
                                }
                                catch (Exception ex) when (fields.ReadingProtocolData && ProtocolDataErrorClassifier.IsProtocolDataError(ex))
                                {
                                    HandleConsumeAsyncProtocolDataError(pending, ref stream.RecordState, ex);
                                    step = ConsumeAsyncRecordStep.Stop;
                                }
                                catch (SnapshotStateChangedException)
                                {
                                    ThrowIfClosed();
                                    throw;
                                }
                                catch (Exception ex) when (!fields.ReadingProtocolData)
                                {
                                    ThrowAfterDeliveryFailure(
                                        pending, fields.Offset, fields.RunningUserCallback, hasAsyncDeserializers, ex);
                                    throw;
                                }
                            }
                        }

                        if (step == ConsumeAsyncRecordStep.Stop)
                        {
                            break;
                        }

                        if (step == ConsumeAsyncRecordStep.Filtered)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (--recordsUntilPollRefresh == 0)
                            {
                                await RecordPollAsync(cancellationToken).ConfigureAwait(false);
                                recordsUntilPollRefresh = PollRefreshRecordInterval;
                            }

                            continue;
                        }

                        if (!usesAsyncDeserialization)
                        {
                            stream.Arm(pending, pendingFetchesVersion, recordsUntilPollRefresh);
                        }

                        yield return nextResult;

                        // The enumerator may have delivered further records of `pending` without
                        // resuming here; take back its countdown and any step it stopped at. The
                        // asynchronous path never arms it, so it keeps its own countdown.
                        if (!usesAsyncDeserialization)
                        {
                            recordsUntilPollRefresh = stream.Disarm();
                            if (stream.HasHandoff)
                            {
                                continue;
                            }
                        }

                        // User code at the yield point may have called Seek/Assign, which
                        // clears _pendingFetches and disposes `pending` while it is still
                        // being iterated here; touching it again would read disposed
                        // pooled buffers.
                        if (Volatile.Read(ref _pendingFetchesVersion) != pendingFetchesVersion)
                        {
                            break;
                        }

                        // Reaching this line means the caller requested the next record, which
                        // proves the record yielded above was processed. Enumerator disposal
                        // (loop-body exception, break) resumes directly into finally blocks and
                        // never executes this, leaving the in-doubt record unproven.
                        if (typeof(TProofMode) == typeof(RecordProofMode))
                        {
                            pending.MarkYieldedProcessed();
                        }
                        else
                        {
                            stream.RecordState.HasUnprovenBufferedRecords = pending.ProvenOffset != pending.LastYieldedOffset;
                        }

                        // Leave the fetch queued and unwind its retention lease before callbacks
                        // can seek or change the assignment. The outer poll revalidates the queue
                        // and resumes retained partitions at their next unread record.
                        if (ShouldPollForCallbacks())
                        {
                            goto Poll;
                        }

                        if (--recordsUntilPollRefresh == 0)
                        {
                            await RecordPollAsync(cancellationToken).ConfigureAwait(false);
                            recordsUntilPollRefresh = PollRefreshRecordInterval;
                        }
                    }

                    // Dispose last activity from this pending fetch
                    stream.RecordState.PreviousActivity?.Dispose();
                    stream.RecordState.PreviousActivity = null;

                    // `pending` was disposed by a buffer clear (Seek/Assign at a yield
                    // point); skip position/metric flushes that would read it and
                    // re-evaluate the (rebuilt) queue.
                    if (Volatile.Read(ref _pendingFetchesVersion) != pendingFetchesVersion)
                    {
                        break;
                    }

                    // Batch-level position flush. _positions and _fetchPositions are updated
                    // once per partition-fetch (in prefetch mode it is managed by UpdateFetchPositionsFromPrefetch).
                    FlushConsumedPositions(pending);

                    if (pending.ReachedSnapshotEnd)
                    {
                        _pendingEofEvents.Enqueue((
                            pending.TopicPartition,
                            pending.FetchEndOffsetExclusive));
                    }

                    // Record consumer metrics per-fetch instead of per-message.
                    // PendingFetchData already tracks MessageCount and TotalBytesConsumed,
                    // so we batch the Counter<T>.Add calls (virtual dispatch + bucket lookup)
                    // into a single pair per partition-fetch instead of per message.
                    if (metricsEnabled && pending.MessageCount > 0)
                    {
                        EmitFetchMetrics(pending);
                    }

                    // Report batch processing time to the adaptive fetch sizer (per-batch, not per-message)
                    if (batchProcessingStarted.HasValue)
                    {
                        TimeSpan processingDuration = Stopwatch.GetElapsedTime(batchProcessingStarted.Value);
                        ReportAdaptiveProcessingComplete(processingDuration);
                    }

                    if (stream.RecordState.PausedDuringDelivery)
                    {
                        // Preserve the current iterator and any buffered current record.
                        MovePendingFetchToPaused(pending);
                        continue;
                    }

                    // Dequeue and dispose the pending fetch (releases pooled network buffer memory)
                    DequeuePendingFetch().Dispose();
                }
            }
            finally
            {
                // Ensure activity is disposed if caller breaks out of enumeration early
                stream.RecordState.PreviousActivity?.Dispose();

                // Flush positions and metrics for any partially-iterated pending fetch.
                // Only relevant when the caller breaks early or an exception propagates;
                // on normal loop exit _pendingFetches is empty and this is a no-op.
                if (_pendingFetches.Count > 0)
                {
                    PendingFetchData current = _pendingFetches.Peek();
                    FlushConsumedPositions(current);

                    if (metricsEnabled && current.MessageCount > 0)
                    {
                        EmitFetchMetrics(current);
                    }
                }
            }

            // Yield any pending EOF events (thread-safe with ConcurrentQueue)
            int eofDrainRemaining = CountPendingEofs();
            while (TryDequeueCurrentEof(ref eofDrainRemaining, out (TopicPartition Partition, long Offset) eofEvent))
            {
                yield return ConsumeResult<TKey, TValue>.CreatePartitionEof(
                    eofEvent.Partition.Topic,
                    eofEvent.Partition.Partition,
                    eofEvent.Offset);
                await RecordPollAsync(cancellationToken).ConfigureAwait(false);
                if (ShouldPollForCallbacks())
                {
                    break;
                }
            }
        }
    }

    private enum ConsumeAsyncRecordStep : byte
    {
        Deliver,
        Filtered,
        Stop,
    }

    /// <summary>
    /// <see cref="ConsumeAsyncCore{TRecordFilterMode, TRecordHeaderMode, TProofMode}"/> state that
    /// survives a yield. The iterator passes it by reference to the synchronous per-record helpers.
    /// </summary>
    private struct ConsumeAsyncRecordState
    {
        internal System.Diagnostics.Activity? PreviousActivity;
        internal SnapshotConsumeState? ActiveSnapshot;
        internal IConsumerRecordFilter? RecordFilter;
        internal CancellationToken CancellationToken;
        internal int RecordIterationVersion;
        internal bool HasTraceListeners;
        internal bool HasInterceptors;
        internal bool RawTrackingEnabled;
        internal bool HasAsyncDeserializers;
        internal bool HasUnprovenBufferedRecords;
        internal bool PausedDuringDelivery;
    }

    /// <summary>
    /// One record's fields, read before any user code can Seek/Assign and recycle the pooled batch
    /// storage. Stack-allocated on the synchronous path.
    /// </summary>
    private struct ConsumeAsyncRecordFields
    {
        internal RecordHeaderRoutingLookup HeaderRouting;
        internal TopicPartition TopicPartition;
        internal ReadOnlyMemory<byte> KeyData;
        internal ReadOnlyMemory<byte> ValueData;
        internal Header[]? PooledHeaders;
        internal long Offset;
        internal long TimestampMs;
        internal int PooledHeaderCount;
        internal int MessageBytes;
        internal TimestampType TimestampType;
        internal bool IsKeyNull;
        internal bool IsValueNull;
        // Exceptions classify by phase: wire data errors skip the fetch, user errors rewind it.
        internal bool ReadingProtocolData;
        internal bool RunningUserCallback;
    }

    /// <summary>
    /// Delivers the next record of <paramref name="pending"/> with synchronous deserializers. Kept
    /// out of the async iterator so per-record locals are not hoisted onto its heap state machine.
    /// </summary>
    private ConsumeAsyncRecordStep ConsumeNextRecordSynchronously<
        TRecordFilterMode,
        TRecordHeaderMode,
        TProofMode>(
        PendingFetchData pending,
        ref ConsumeAsyncRecordState state,
        out ConsumeResult<TKey, TValue> result)
        where TRecordFilterMode : struct
        where TRecordHeaderMode : struct
        where TProofMode : struct
    {
        result = default!;
        if (!ContinueConsumeAsyncRecord(
                pending,
                ref state,
                GetRecordIterationStatus(pending.TopicPartition, ref state.RecordIterationVersion),
                bufferCurrent: false))
        {
            return ConsumeAsyncRecordStep.Stop;
        }

        ConsumeAsyncRecordFields fields = default;
        try
        {
            ConsumeAsyncRecordStep step = BeginConsumeAsyncRecord<TRecordFilterMode, TRecordHeaderMode, TProofMode>(
                pending,
                ref state,
                ref fields);
            if (step != ConsumeAsyncRecordStep.Deliver)
            {
                return step;
            }

            result = CreateConsumeResult<TRecordHeaderMode>(
                pending,
                fields.Offset,
                fields.KeyData,
                fields.IsKeyNull,
                fields.ValueData,
                fields.IsValueNull,
                fields.PooledHeaders,
                fields.PooledHeaderCount,
                in fields.HeaderRouting,
                fields.TimestampMs,
                fields.TimestampType);
            return CompleteConsumeAsyncRecord<TProofMode>(pending, ref state, ref fields, ref result);
        }
        catch (OperationCanceledException) when (fields.ReadingProtocolData)
        {
            throw;
        }
        catch (Exception ex) when (fields.ReadingProtocolData && ProtocolDataErrorClassifier.IsProtocolDataError(ex))
        {
            // Protocol-layer data errors from corrupted/truncated wire data should not
            // kill the consumer. User-facing exceptions (deserializer errors, etc.)
            // propagate normally to the caller.
            HandleConsumeAsyncProtocolDataError(pending, ref state, ex);
            return ConsumeAsyncRecordStep.Stop;
        }
        catch (SnapshotStateChangedException)
        {
            ThrowIfClosed();
            throw;
        }
        catch (Exception ex) when (!fields.ReadingProtocolData)
        {
            ThrowAfterDeliveryFailure(
                pending, fields.Offset, fields.RunningUserCallback, state.HasAsyncDeserializers, ex);
            throw;
        }
    }

    /// <summary>
    /// Advances to the next record, reads its fields, and runs the record filter and tracing.
    /// Returns <see cref="ConsumeAsyncRecordStep.Deliver"/> when the record should be deserialized.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ConsumeAsyncRecordStep BeginConsumeAsyncRecord<
        TRecordFilterMode,
        TRecordHeaderMode,
        TProofMode>(
        PendingFetchData pending,
        ref ConsumeAsyncRecordState state,
        ref ConsumeAsyncRecordFields fields)
        where TRecordFilterMode : struct
        where TRecordHeaderMode : struct
        where TProofMode : struct
    {
        fields.ReadingProtocolData = true;
        fields.Offset = -1L;
        if (!pending.MoveNext())
        {
            return ConsumeAsyncRecordStep.Stop;
        }

        // Dispose previous message's activity (captures user processing time)
        state.PreviousActivity?.Dispose();
        state.PreviousActivity = null;

        ref readonly Record record = ref pending.CurrentRecord;

        // Use cached batch properties (updated once per batch transition
        // in MoveNext) to avoid per-message property access overhead on
        // RecordBatch (Volatile.Read + disposed check per access).
        fields.Offset = pending.CurrentBaseOffset + record.OffsetDelta;
        fields.TimestampMs = pending.GetRecordTimestamp(record.TimestampDelta);
        fields.TimestampType = pending.CurrentTimestampType;
        fields.TopicPartition = pending.TopicPartition;
        // Hoist every record field before tracing or deserialization can run
        // user code that Seek/Assigns and recycles the pooled batch storage.
        fields.KeyData = record.Key;
        fields.ValueData = record.Value;
        fields.IsKeyNull = record.IsKeyNull;
        fields.IsValueNull = record.IsValueNull;
        fields.PooledHeaders = record.Headers;
        fields.PooledHeaderCount = record.HeaderCount;
        if (typeof(TRecordHeaderMode) == typeof(RecordHeaderMode))
        {
            fields.HeaderRouting = record.CreateHeaderRoutingLookup(_recordHeaderRoutingPlan);
        }

        fields.MessageBytes = (fields.IsKeyNull ? 0 : fields.KeyData.Length) +
                              (fields.IsValueNull ? 0 : fields.ValueData.Length);

        if (typeof(TRecordFilterMode) == typeof(RecordFilterMode) && state.RecordFilter is { } recordFilter)
        {
            fields.ReadingProtocolData = false;
            int? leaderEpoch = pending.CurrentPartitionLeaderEpoch >= 0
                ? (int?)pending.CurrentPartitionLeaderEpoch
                : null;
            var filterContext = new ConsumerRecordFilterContext(
                pending.Topic,
                pending.PartitionIndex,
                fields.Offset,
                fields.TimestampMs,
                fields.TimestampType,
                leaderEpoch,
                fields.KeyData,
                fields.IsKeyNull,
                fields.ValueData,
                fields.IsValueNull,
                fields.PooledHeaders.AsSpan(0, fields.PooledHeaderCount));
            fields.RunningUserCallback = true;
            bool shouldDeserialize = recordFilter.ShouldDeserialize(in filterContext);
            fields.RunningUserCallback = false;
            state.CancellationToken.ThrowIfCancellationRequested();

            if (!ContinueConsumeAsyncRecord(
                    pending,
                    ref state,
                    GetRecordIterationStatus(fields.TopicPartition, ref state.RecordIterationVersion),
                    bufferCurrent: true))
            {
                return ConsumeAsyncRecordStep.Stop;
            }

            if (!shouldDeserialize)
            {
                bool proveRejectedRecord = typeof(TProofMode) == typeof(RecordProofMode)
                    || (!state.HasUnprovenBufferedRecords
                        && pending.ProvenOffset == pending.LastYieldedOffset);
                if (state.ActiveSnapshot is { } activeSnapshot)
                {
                    RecordIterationStatus snapshotStatus = TrackSnapshotConsumedPosition(
                        activeSnapshot,
                        pending,
                        fields.Offset,
                        fields.MessageBytes,
                        ref state.RecordIterationVersion);
                    if (!ContinueConsumeAsyncRecord(pending, ref state, snapshotStatus, bufferCurrent: true))
                    {
                        return ConsumeAsyncRecordStep.Stop;
                    }
                }
                else
                {
                    TrackConsumedPosition(pending, fields.Offset, fields.MessageBytes);
                }

                if (proveRejectedRecord)
                {
                    pending.MarkYieldedProcessed();
                }

                return ConsumeAsyncRecordStep.Filtered;
            }
        }

        // Start consumer tracing activity — skip all tracing work when no listener
        // (~2ns HasListeners() check vs ~200ns Activity creation + tag boxing per message)
        if (state.HasTraceListeners)
        {
            // Read traceparent straight from the pooled headers. The call returns
            // before any await, while this fetch still owns the record bytes.
            state.PreviousActivity = StartConsumeActivity(
                pending,
                fields.PooledHeaders.AsSpan(0, fields.PooledHeaderCount),
                fields.Offset,
                fields.IsValueNull,
                isProcessSpan: true);
        }

        // Exceptions from user deserializers must never be classified as wire corruption.
        fields.ReadingProtocolData = false;
        return ConsumeAsyncRecordStep.Deliver;
    }

    /// <summary>
    /// Revalidates the record after deserialization, applies interceptors, and tracks its position.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ConsumeAsyncRecordStep CompleteConsumeAsyncRecord<TProofMode>(
        PendingFetchData pending,
        ref ConsumeAsyncRecordState state,
        ref ConsumeAsyncRecordFields fields,
        ref ConsumeResult<TKey, TValue> result)
        where TProofMode : struct
    {
        if (!ContinueConsumeAsyncRecord(
                pending,
                ref state,
                GetRecordIterationStatus(fields.TopicPartition, ref state.RecordIterationVersion),
                bufferCurrent: true))
        {
            return ConsumeAsyncRecordStep.Stop;
        }

        // Apply OnConsume interceptors before yielding to user
        if (state.HasInterceptors)
        {
            fields.RunningUserCallback = true;
            result = ApplyOnConsumeInterceptors(in result);
            fields.RunningUserCallback = false;

            // An interceptor can run long enough for background prefetch to
            // publish a divergence reset. Do not mark that stale record consumed.
            if (!ContinueConsumeAsyncRecord(
                    pending,
                    ref state,
                    GetRecordIterationStatus(fields.TopicPartition, ref state.RecordIterationVersion),
                    bufferCurrent: true))
            {
                return ConsumeAsyncRecordStep.Stop;
            }
        }

        if (state.ActiveSnapshot is { } activeSnapshot)
        {
            RecordIterationStatus snapshotStatus = TrackSnapshotConsumedPosition(
                activeSnapshot,
                pending,
                fields.Offset,
                fields.MessageBytes,
                ref state.RecordIterationVersion);
            if (!ContinueConsumeAsyncRecord(pending, ref state, snapshotStatus, bufferCurrent: true))
            {
                return ConsumeAsyncRecordStep.Stop;
            }
        }
        else
        {
            TrackConsumedPosition(pending, fields.Offset, fields.MessageBytes);
        }

        if (typeof(TProofMode) == typeof(BufferedBatchProofMode) && state.HasInterceptors)
        {
            TrackInterceptedFillStart(pending, fields.Offset);
        }

        // Committable state advances only at fetch-boundary flushes; see
        // AutoCommitLoopAsync for the offset-safety contract this preserves.

        // Store raw byte references for DLQ lazy capture (zero-copy — just memory slices)
        if (state.RawTrackingEnabled)
        {
            _currentRawKey = NormalizeRawRecordBytes(fields.KeyData, fields.IsKeyNull);
            _currentRawValue = NormalizeRawRecordBytes(fields.ValueData, fields.IsValueNull);
        }

        return ConsumeAsyncRecordStep.Deliver;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ContinueConsumeAsyncRecord(
        PendingFetchData pending,
        ref ConsumeAsyncRecordState state,
        RecordIterationStatus iterationStatus,
        bool bufferCurrent)
    {
        if (iterationStatus == RecordIterationStatus.Continue)
        {
            return true;
        }

        StopConsumeAsyncRecordIteration(pending, ref state, iterationStatus, bufferCurrent);
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void StopConsumeAsyncRecordIteration(
        PendingFetchData pending,
        ref ConsumeAsyncRecordState state,
        RecordIterationStatus iterationStatus,
        bool bufferCurrent)
    {
        state.PausedDuringDelivery = iterationStatus == RecordIterationStatus.Paused;
        HandleStoppedRecordIteration(pending.TopicPartition, state.PausedDuringDelivery);
        if (bufferCurrent && state.PausedDuringDelivery)
        {
            pending.BufferCurrentForRedelivery();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void HandleConsumeAsyncProtocolDataError(
        PendingFetchData pending,
        ref ConsumeAsyncRecordState state,
        Exception exception)
    {
        state.PreviousActivity?.Dispose();
        state.PreviousActivity = null;
        LogRecordParsingError(exception, pending.Topic, pending.PartitionIndex);
    }

    /// <summary>
    /// Builds a result with the configured synchronous deserializers. Built-in deserializers that
    /// ignore <see cref="SerializationContext"/> decode inline, skipping the context setup and the
    /// interface dispatch; every other deserializer runs through the eager constructor.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ConsumeResult<TKey, TValue> CreateConsumeResult<TRecordHeaderMode>(
        PendingFetchData pending,
        long offset,
        ReadOnlyMemory<byte> keyData,
        bool isKeyNull,
        ReadOnlyMemory<byte> valueData,
        bool isValueNull,
        Header[]? pooledHeaders,
        int pooledHeaderCount,
        in RecordHeaderRoutingLookup headerRouting,
        long timestampMs,
        TimestampType timestampType)
        where TRecordHeaderMode : struct
    {
        int? leaderEpoch = pending.CurrentPartitionLeaderEpoch >= 0 ? pending.CurrentPartitionLeaderEpoch : null;
        if (typeof(TRecordHeaderMode) == typeof(RecordHeaderMode))
        {
            return ConsumeResult<TKey, TValue>.CreateWithHeaderRouting(
                pending.Topic,
                pending.PartitionIndex,
                offset,
                keyData,
                isKeyNull,
                valueData,
                isValueNull,
                pooledHeaders,
                pooledHeaderCount,
                in headerRouting,
                pending,
                timestampMs,
                timestampType,
                leaderEpoch,
                _recordHeaderDeserializationHeaders,
                _keyDeserializer,
                _valueDeserializer);
        }

        if (_usesBuiltInDeserializers
            && BuiltInDeserializerFastPath.TryDeserializeKey(keyData, isKeyNull, out TKey? key)
            && BuiltInDeserializerFastPath.TryDeserialize(
                isValueNull ? ReadOnlyMemory<byte>.Empty : valueData,
                out TValue value))
        {
            return new ConsumeResult<TKey, TValue>(
                pending.Topic,
                pending.PartitionIndex,
                offset,
                key,
                value,
                pooledHeaders,
                pooledHeaderCount,
                pending,
                timestampMs,
                timestampType,
                leaderEpoch,
                isKeyNull);
        }

        return new ConsumeResult<TKey, TValue>(
            topic: pending.Topic,
            partition: pending.PartitionIndex,
            offset: offset,
            keyData: keyData,
            isKeyNull: isKeyNull,
            valueData: valueData,
            isValueNull: isValueNull,
            pooledHeaders: pooledHeaders,
            pooledHeaderCount: pooledHeaderCount,
            headerOwner: pending,
            timestampMs: timestampMs,
            timestampType: timestampType,
            leaderEpoch: leaderEpoch,
            keyDeserializer: _keyDeserializer,
            valueDeserializer: _valueDeserializer);
    }

    public async IAsyncEnumerable<ConsumeBatch<TKey, TValue>> ConsumeBatchAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _consumerDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }

        ThrowIfClosed();

        if (_hasAsyncDeserializers)
        {
            throw new NotSupportedException(
                "ConsumeBatchAsync does not support asynchronous deserializers because batch records " +
                "are deserialized during synchronous iteration. Use ConsumeAsync or ConsumeOneAsync, " +
                "or configure synchronous IDeserializer implementations.");
        }

        ThrowIfNotInitialized();

        // Start auto-commit if enabled (only in Auto mode)
        if (_options.OffsetCommitMode == OffsetCommitMode.Auto && _coordinator is not null)
        {
            await StartAutoCommitAsync(cancellationToken).ConfigureAwait(false);
        }

        BeginBatchStream();

        // Start background prefetch if enabled (QueuedMinMessages > 1)
        bool prefetchEnabled = _options.QueuedMinMessages > 1;
        _prefetchEnabled = prefetchEnabled;
        Volatile.Write(ref _fetchingStopped, 0);
        if (prefetchEnabled && !cancellationToken.IsCancellationRequested)
        {
            StartPrefetch();
        }

        // Resume polling after checkpointing the batch and restoring skipped fetches.
    Poll:
        while (!cancellationToken.IsCancellationRequested)
        {
            await RecordPollAsync(cancellationToken).ConfigureAwait(false);

            await EnsureAssignmentForPollAsync(cancellationToken).ConfigureAwait(false);
            RecoverAndClearFetchBufferForPendingCoordinatorRevocations();

            if (_assignmentSnapshot.Count == 0)
            {
                // Close clears the assignment, so a stream read after it ends here.
                ThrowIfClosed();
                // A fatal failure that stopped the prefetch loop (for example from a topic filter)
                // reaches the caller even while nothing is assigned.
                _prefetchBuffer.ThrowIfCompletedWithError();
                await DelayForForegroundPollAsync(100, cancellationToken).ConfigureAwait(false);
                continue;
            }

            PreparePendingFetchesForDelivery();

            // Get pending data - either from prefetch channel or direct fetch
            if (_heldSkippedPartitions.Count > 0
                && _pendingFetches.Count > 0
                && _heldSkippedPartitions.Contains(_pendingFetches.Peek().TopicPartition))
            {
                // Only skipped fetches that could not be released remain at the head.
                await WaitForSkippedFetchRetryAsync(prefetchEnabled, cancellationToken).ConfigureAwait(false);
            }
            else if (_pendingFetches.Count == 0)
            {
                if (prefetchEnabled)
                {
                    // Try to read from prefetch buffer, draining available items up to a bound
                    if (!DrainPrefetchBuffer())
                    {
                        // Use a synchronous zero-timeout recheck before async wait so the
                        // idle path does not hold a thread-pool thread indefinitely.
                        cancellationToken.ThrowIfCancellationRequested();

                        try
                        {
                            if (await WaitForPrefetchDataAsync(cancellationToken).ConfigureAwait(false))
                            {
                                _ = DrainPrefetchBuffer();
                            }
                            else if (_prefetchBuffer.IsCompleted)
                            {
                                break;
                            }
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            // Prefetch not ready - check for EOF events before continuing
                        }
                    }
                }
                else
                {
                    // Direct fetch (no prefetching)
                    await FetchRecordsAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            // Yield batches from pending fetches
            bool metricsEnabled = Diagnostics.DekafMetrics.MessagesReceived.Enabled
                                  || Diagnostics.DekafMetrics.BytesReceived.Enabled;

            try
            {
                while (_pendingFetches.Count > 0)
                {
                    PreparePendingFetchesForDelivery();
                    if (_pendingFetches.Count == 0)
                    {
                        break;
                    }

                    if (ClearFetchBufferForPendingCoordinatorRevocations())
                    {
                        continue;
                    }

                    if (TryDiscardExhaustedPendingFetch()
                        || TryDiscardReleasedPendingFetch()
                        || TrySetAsideHeldPendingFetch())
                    {
                        continue;
                    }

                    PendingFetchData pending = _pendingFetches.Peek();

                    pending.MarkYieldedProcessed();
                    int pendingFetchesVersion = Volatile.Read(ref _pendingFetchesVersion);
                    bool resumedAfterYield = false;
                    ConsumeBatch<TKey, TValue>? batch = null;
                    long? batchProcessingStarted = _adaptiveFetchSizer is not null
                        ? Stopwatch.GetTimestamp() : null;

                    // User callbacks can seek or revoke this fetch during synchronous batch
                    // iteration. Retain once across the yield, including its final cleanup.
                    using PendingFetchData.RetentionLease? interceptorRetention = _onBatchConsume is null
                        ? (PendingFetchData.RetentionLease?)null
                        : pending.RetainForIteration();
                    try
                    {
                        // Eagerly parse all records upfront for cache-friendly access
                        EagerParsePendingOrRemove(pending);

                        // Yield the batch to the caller for synchronous iteration
                        int batchIterationVersion = Volatile.Read(ref _batchIterationEpoch.Version);
                        batch = new ConsumeBatch<TKey, TValue>(
                            pending,
                            _keyDeserializer,
                            _valueDeserializer,
                            new BatchIterationGuard(
                                _batchIterationEpoch,
                                batchIterationVersion,
                                _getBatchIterationStatus),
                            _storeOffsetOnDelivery,
                            _options.MaxPollRecords,
                            _rewindBatchAfterDeliveryFailure,
                            _options.RecordFilter,
                            _recordHeaderRoutingPlan,
                            _tryRecordPollFast,
                            _onBatchConsume);
                        pending.CaptureYieldCursor();
                        yield return batch;
                        pending.EndCheckpointWindow(batch);
                        // Resumption = the caller requested the next batch, proving this one was
                        // processed. Enumerator disposal skips straight to the finally block.
                        resumedAfterYield = true;
                        await RecordPollAsync(cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (!resumedAfterYield)
                        {
                            pending.EndCheckpointWindow(batch);
                        }

                        _batchLoopExitRequested = CompleteBatchPoll(
                            pending,
                            pendingFetchesVersion,
                            metricsEnabled,
                            batchProcessingStarted,
                            disposePending: batch is null,
                            yieldedBatchProcessed: resumedAfterYield);
                    }

                    // Finish checkpointing and restore skipped fetches before a callback can
                    // seek or change the assignment, even when this fetch has more batches.
                    if (ShouldPollForCallbacks())
                    {
                        goto Poll;
                    }

                    // A skipped batch that could not be released returns to the outer loop, so
                    // pause parking, revocation handling or the held-fetch wait run before any
                    // further delivery instead of spinning on the same queued fetch.
                    if (_batchLoopExitRequested)
                    {
                        break;
                    }
                }
            }
            finally
            {
                ReleaseSkippedPartitions();
                RestoreHeldSkippedFetches();
            }

            PrepareEofDelivery();
            while (TryDequeueDeliverableEof(out (TopicPartition Partition, long Offset) eofEvent))
            {
                using var eofPending = PendingFetchData.CreatePartitionEof(
                    eofEvent.Partition.Topic,
                    eofEvent.Partition.Partition,
                    eofEvent.Offset);
                yield return new ConsumeBatch<TKey, TValue>(
                    eofPending,
                    _keyDeserializer,
                    _valueDeserializer);
                await RecordPollAsync(cancellationToken).ConfigureAwait(false);
                if (ShouldPollForCallbacks())
                {
                    break;
                }
            }
        }
    }

    public async IAsyncEnumerable<ConsumeRawBatch> ConsumeRawBatchAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _consumerDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }

        ThrowIfClosed();
        ThrowIfNotInitialized();

        // Start auto-commit if enabled (only in Auto mode)
        if (_options.OffsetCommitMode == OffsetCommitMode.Auto && _coordinator is not null)
        {
            await StartAutoCommitAsync(cancellationToken).ConfigureAwait(false);
        }

        BeginBatchStream();

        // Start background prefetch if enabled (QueuedMinMessages > 1)
        bool prefetchEnabled = _options.QueuedMinMessages > 1;
        _prefetchEnabled = prefetchEnabled;
        Volatile.Write(ref _fetchingStopped, 0);
        if (prefetchEnabled && !cancellationToken.IsCancellationRequested)
        {
            StartPrefetch();
        }

        // Resume polling after checkpointing the batch and restoring skipped fetches.
    Poll:
        while (!cancellationToken.IsCancellationRequested)
        {
            await RecordPollAsync(cancellationToken).ConfigureAwait(false);

            await EnsureAssignmentForPollAsync(cancellationToken).ConfigureAwait(false);
            RecoverAndClearFetchBufferForPendingCoordinatorRevocations();

            if (_assignmentSnapshot.Count == 0)
            {
                // Close clears the assignment, so a stream read after it ends here.
                ThrowIfClosed();
                // A fatal failure that stopped the prefetch loop (for example from a topic filter)
                // reaches the caller even while nothing is assigned.
                _prefetchBuffer.ThrowIfCompletedWithError();
                await DelayForForegroundPollAsync(100, cancellationToken).ConfigureAwait(false);
                continue;
            }

            PreparePendingFetchesForDelivery();

            // Get pending data - either from prefetch channel or direct fetch
            if (_heldSkippedPartitions.Count > 0
                && _pendingFetches.Count > 0
                && _heldSkippedPartitions.Contains(_pendingFetches.Peek().TopicPartition))
            {
                // Only skipped fetches that could not be released remain at the head.
                await WaitForSkippedFetchRetryAsync(prefetchEnabled, cancellationToken).ConfigureAwait(false);
            }
            else if (_pendingFetches.Count == 0)
            {
                if (prefetchEnabled)
                {
                    // Try to read from prefetch buffer, draining available items up to a bound
                    if (!DrainPrefetchBuffer())
                    {
                        // Use a synchronous zero-timeout recheck before async wait so the
                        // idle path does not hold a thread-pool thread indefinitely.
                        cancellationToken.ThrowIfCancellationRequested();

                        try
                        {
                            if (await WaitForPrefetchDataAsync(cancellationToken).ConfigureAwait(false))
                            {
                                _ = DrainPrefetchBuffer();
                            }
                            else if (_prefetchBuffer.IsCompleted)
                            {
                                break;
                            }
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            // Prefetch not ready - check for EOF events before continuing
                        }
                    }
                }
                else
                {
                    // Direct fetch (no prefetching)
                    await FetchRecordsAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            // Yield raw batches from pending fetches
            bool metricsEnabled = Diagnostics.DekafMetrics.MessagesReceived.Enabled
                                  || Diagnostics.DekafMetrics.BytesReceived.Enabled;

            try
            {
                while (_pendingFetches.Count > 0)
                {
                    PreparePendingFetchesForDelivery();
                    if (_pendingFetches.Count == 0)
                    {
                        break;
                    }

                    if (ClearFetchBufferForPendingCoordinatorRevocations())
                    {
                        continue;
                    }

                    if (TryDiscardExhaustedPendingFetch()
                        || TryDiscardReleasedPendingFetch()
                        || TrySetAsideHeldPendingFetch())
                    {
                        continue;
                    }

                    PendingFetchData pending = _pendingFetches.Peek();

                    pending.MarkYieldedProcessed();
                    int pendingFetchesVersion = Volatile.Read(ref _pendingFetchesVersion);
                    bool resumedAfterYield = false;
                    ConsumeRawBatch? batch = null;
                    long? batchProcessingStarted = _adaptiveFetchSizer is not null
                        ? Stopwatch.GetTimestamp() : null;

                    try
                    {
                        // Eagerly parse all records upfront for cache-friendly access
                        EagerParsePendingOrRemove(pending, headerRoutingPlan: null);

                        // Yield the raw batch to the caller for synchronous iteration
                        int batchIterationVersion = Volatile.Read(ref _batchIterationEpoch.Version);
                        batch = new ConsumeRawBatch(
                            pending,
                            new BatchIterationGuard(
                                _batchIterationEpoch,
                                batchIterationVersion,
                                _getBatchIterationStatus),
                            _storeOffsetOnDelivery,
                            _options.MaxPollRecords);
                        pending.CaptureYieldCursor();
                        yield return batch;
                        pending.EndCheckpointWindow(batch);
                        // Resumption = the caller requested the next batch, proving this one was
                        // processed. Enumerator disposal skips straight to the finally block.
                        resumedAfterYield = true;
                        await RecordPollAsync(cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (!resumedAfterYield)
                        {
                            pending.EndCheckpointWindow(batch);
                        }

                        _batchLoopExitRequested = CompleteBatchPoll(
                            pending,
                            pendingFetchesVersion,
                            metricsEnabled,
                            batchProcessingStarted,
                            disposePending: batch is null,
                            yieldedBatchProcessed: resumedAfterYield);
                    }

                    // Finish checkpointing and restore skipped fetches before a callback can
                    // seek or change the assignment, even when this fetch has more batches.
                    if (ShouldPollForCallbacks())
                    {
                        goto Poll;
                    }

                    // A skipped batch that could not be released returns to the outer loop, so
                    // pause parking, revocation handling or the held-fetch wait run before any
                    // further delivery instead of spinning on the same queued fetch.
                    if (_batchLoopExitRequested)
                    {
                        break;
                    }
                }
            }
            finally
            {
                ReleaseSkippedPartitions();
                RestoreHeldSkippedFetches();
            }

            PrepareEofDelivery();
            while (TryDequeueDeliverableEof(out (TopicPartition Partition, long Offset) eofEvent))
            {
                using var eofPending = PendingFetchData.CreatePartitionEof(
                    eofEvent.Partition.Topic,
                    eofEvent.Partition.Partition,
                    eofEvent.Offset);
                yield return new ConsumeRawBatch(eofPending);
                await RecordPollAsync(cancellationToken).ConfigureAwait(false);
                if (ShouldPollForCallbacks())
                {
                    break;
                }
            }
        }
    }

    /// <returns>
    /// <see langword="true"/> when the caller skipped this batch and it can be neither released
    /// nor held (paused, or owned by a staged seek or revocation). The batch loop must then
    /// return to its outer poll loop before delivering again. A released or held skip returns
    /// false, and the loop keeps delivering other partitions.
    /// </returns>
    private bool CompleteBatchPoll(
        PendingFetchData pending,
        int pendingFetchesVersion,
        bool metricsEnabled,
        long? batchProcessingStarted,
        bool disposePending,
        bool yieldedBatchProcessed)
    {
        // The probe flag is set only when a batch stops on a paused partition. Read before
        // exchanging so the common case does not write the cache line shared with Version.
        bool exhaustionProbePending = Volatile.Read(ref _batchIterationEpoch.BatchExhaustionProbePending) != 0
            && Interlocked.Exchange(ref _batchIterationEpoch.BatchExhaustionProbePending, 0) != 0;

        if (Volatile.Read(ref _pendingFetchesVersion) != pendingFetchesVersion)
        {
            return false;
        }

        if (_pendingFetches.Count == 0 || !ReferenceEquals(_pendingFetches.Peek(), pending))
        {
            return false;
        }

        if (exhaustionProbePending)
        {
            pending.TryBufferNext();
        }

        if (yieldedBatchProcessed)
        {
            pending.MarkYieldedProcessed();
        }

        FlushConsumedPositions(pending);

        if (metricsEnabled && pending.MessageCount > 0)
        {
            EmitFetchMetrics(pending);
        }

        if (batchProcessingStarted.HasValue)
        {
            TimeSpan processingDuration = Stopwatch.GetElapsedTime(batchProcessingStarted.Value);
            ReportAdaptiveProcessingComplete(processingDuration);
        }

        // Keep a fully-enumerated but unproven batch queued when the caller breaks the outer
        // stream. A following explicit CommitAsync can then vouch for that clean handoff.
        if (disposePending
            || (pending.IsExhausted && yieldedBatchProcessed)
            || !IsCurrentlyAssigned(pending.TopicPartition))
        {
            DisposeQueuedFetch(DequeuePendingFetch());
            return false;
        }

        // Checked once per batch. An unmoved iteration cursor means the caller never read a
        // record: it skipped the batch. Iteration the consumer itself stopped after a read
        // (pause during delivery) moved the cursor and keeps its buffered redelivery path.
        if (!yieldedBatchProcessed || !pending.IsAtYieldCursor)
        {
            return false;
        }

        return !TryReleaseSkippedBatch(pending);
    }

    /// <summary>
    /// Releases a batch the caller resumed past without consuming, so its records are
    /// redelivered from the partition position. Re-yielding the queued fetch instead would
    /// spin on it forever, starving the fetches queued behind it and the assignment sync
    /// that only runs between deliveries. The skip proved nothing, so neither the position
    /// nor the stored offset moves.
    /// The skipped fetch is dropped now, and the partition is recorded. Its later queued
    /// fetches are dropped as they reach the queue head, and
    /// <see cref="ReleaseSkippedPartitions"/> sweeps the remaining buffers and rewinds every
    /// recorded partition once when the batch loop exits. Skipping K of N partitions is
    /// therefore O(N + K), not one buffer sweep per skip. Runs only on a skip, never per record.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryReleaseSkippedBatch(PendingFetchData pending)
    {
        TopicPartition partition = pending.TopicPartition;

        // Paused data stays parked for Resume; the next delivery boundary moves it aside.
        if (IsWithheld(partition))
        {
            return false;
        }

        // Snapshot reads own their bounded positions, and Seek rejects changes during them.
        if (pending.IsSnapshotEnd || Volatile.Read(ref _snapshotOperationActive) != 0)
        {
            HoldSkippedFetch();
            return true;
        }

        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            // A staged seek or revocation owns this partition's queued data.
            if (HasPendingFetchClear(partition))
            {
                return false;
            }

            // Prefetch runs ahead of the consumed position. Without a known position the
            // queued data cannot be refetched safely, so it stays queued for redelivery.
            if (_prefetchEnabled
                && (!_positions.TryGetValue(partition, out long position) || position < 0))
            {
                HoldSkippedFetch();
                return true;
            }
        }

        _skippedBatchPartitions.Add(partition);
        DisposeQueuedFetch(DequeuePendingFetch());
        return true;
    }

    /// <summary>
    /// Drops a queued fetch of a partition released earlier in this batch loop. One set lookup
    /// per batch, and only while a release is pending.
    /// </summary>
    private bool TryDiscardReleasedPendingFetch()
    {
        if (_skippedBatchPartitions.Count == 0
            || _pendingFetches.Count == 0
            || !_skippedBatchPartitions.Contains(_pendingFetches.Peek().TopicPartition))
        {
            return false;
        }

        DisposeQueuedFetch(DequeuePendingFetch());
        return true;
    }

    /// <summary>
    /// Completes every skipped-batch release recorded by this batch loop, in one pass. Under
    /// the invalidation lock that Seek and RewindAfterDeliveryFailure use, it invalidates the
    /// partitions' fetch epochs and drops their queued, paused, prefetched and EOF data.
    /// It then rewinds each fetch position to the consumer position. Fetches started before
    /// this point carry an older epoch and are dropped at publication. Runs when the loop exits,
    /// including on disposal or an exception; with no release pending it is one count check.
    /// </summary>
    private void ReleaseSkippedPartitions()
    {
        if (_skippedBatchPartitions.Count == 0)
        {
            return;
        }

        HashSet<TopicPartition> partitions = _skippedBatchPartitions;
        try
        {
            lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
            {
                ClearFetchBufferForPartitions(partitions);

                foreach (TopicPartition partition in partitions)
                {
                    // A seek or revocation staged since the skip owns the replacement position.
                    if (HasPendingFetchClear(partition) || !IsCurrentlyAssigned(partition))
                    {
                        continue;
                    }

                    // Direct fetches already resume from the consumed position.
                    if (_positions.TryGetValue(partition, out long position) && position >= 0)
                    {
                        SetFetchPosition(partition, position);
                    }

                    _eofEmitted.TryRemove(partition, out _);
                }
            }
        }
        finally
        {
            partitions.Clear();
        }
    }

    /// <summary>
    /// Starts one EOF drain and records how many queued events it may check. A skip leaves the
    /// batch loop with fetches still queued, and prefetch reports EOF at its fetch position,
    /// ahead of those records. Only then is the set of partitions with a queued fetch built,
    /// once per drain, so each EOF check is O(1). On the normal path the queue is empty and
    /// this reads two counts.
    /// </summary>
    private void PrepareEofDelivery()
    {
        if (_eofHoldPartitions.Count > 0)
        {
            _eofHoldPartitions.Clear();
        }

        if (_pendingEofEvents.IsEmpty)
        {
            _eofDrainRemaining = 0;
            return;
        }

        if (_pendingFetches.Count > 0)
        {
            foreach (PendingFetchData queued in _pendingFetches)
            {
                _eofHoldPartitions.Add(queued.TopicPartition);
            }
        }

        _eofDrainRemaining = _pendingEofEvents.Count;
    }

    /// <summary>
    /// Per delivered EOF: one lock-free position lookup. The superseded-bound lookup runs only
    /// once records have superseded a queued EOF; before that it is one field read.
    /// </summary>
    private bool IsSupersededEof(TopicPartition partition, long offset)
    {
        return (_hasEofSupersededBounds
            && _eofSupersededBelow.TryGetValue(partition, out long below)
            && offset < below)
        || (_positions.TryGetValue(partition, out long position) && offset < position);
    }

    /// <summary>
    /// Prefetch reports EOF at its fetch position, which runs ahead of the consumer position
    /// while the partition's fetched records wait in the prefetch buffer. Such an EOF is held
    /// until the consumer position reaches it, so it follows the partition's last record.
    /// A fetch that the record loop drops after a protocol-data error moves the position only
    /// past the last record it yielded, so an EOF behind such a skip at a partition's tail
    /// waits for the partition's next records.
    /// Per delivered EOF: one lock-free position lookup.
    /// </summary>
    private bool IsEofAheadOfPosition(TopicPartition partition, long offset)
    {
        return _positions.TryGetValue(partition, out long position)
            && position >= 0
            && position < offset;
    }

    /// <summary>
    /// The number of queued EOF events one record-at-a-time drain may check, read once when the
    /// drain starts, as <see cref="PrepareEofDelivery"/> does for the batch APIs, so a held EOF
    /// is checked once per drain. On the normal path the queue is empty and this is one read.
    /// </summary>
    private int CountPendingEofs()
    {
        return _pendingEofEvents.IsEmpty ? 0 : _pendingEofEvents.Count;
    }

    /// <summary>
    /// Dequeues the next partition EOF for the record-at-a-time APIs, skipping any superseded
    /// while queued and putting back any still ahead of its partition's records. The batch APIs
    /// use <see cref="TryDequeueDeliverableEof"/>, which also holds an EOF behind its
    /// partition's queued fetches.
    /// </summary>
    /// <param name="remaining">
    /// The drain's budget from <see cref="CountPendingEofs"/>, so a held EOF is checked once per drain.
    /// </param>
    /// <param name="eofEvent">The EOF to deliver.</param>
    private bool TryDequeueCurrentEof(ref int remaining, out (TopicPartition Partition, long Offset) eofEvent)
    {
        while (remaining-- > 0 && _pendingEofEvents.TryDequeue(out eofEvent))
        {
            if (IsSupersededEof(eofEvent.Partition, eofEvent.Offset))
            {
                continue;
            }

            if (!IsEofAheadOfPosition(eofEvent.Partition, eofEvent.Offset)
                && !_unsubscribedPartitions.Contains(eofEvent.Partition))
            {
                return true;
            }

            _pendingEofEvents.Enqueue(eofEvent);
        }

        eofEvent = default;
        return false;
    }

    /// <summary>
    /// Dequeues the next partition EOF the batch APIs may deliver. An EOF for a partition that
    /// still had a queued fetch when the drain started, or that is still ahead of the
    /// partition's records, is put back until those records are delivered. Released
    /// partitions already had their EOF dropped and re-derive it after the refetch.
    /// </summary>
    private bool TryDequeueDeliverableEof(out (TopicPartition Partition, long Offset) eofEvent)
    {
        while (_eofDrainRemaining-- > 0 && _pendingEofEvents.TryDequeue(out eofEvent))
        {
            if (_eofHoldPartitions.Count == 0 || !_eofHoldPartitions.Contains(eofEvent.Partition))
            {
                // Superseded while queued: records past this EOF were published or consumed.
                if (IsSupersededEof(eofEvent.Partition, eofEvent.Offset))
                {
                    continue;
                }

                if (!IsEofAheadOfPosition(eofEvent.Partition, eofEvent.Offset)
                    && !_unsubscribedPartitions.Contains(eofEvent.Partition))
                {
                    return true;
                }
            }

            _pendingEofEvents.Enqueue(eofEvent);
        }

        if (_eofHoldPartitions.Count > 0)
        {
            _eofHoldPartitions.Clear();
        }

        eofEvent = default;
        return false;
    }

    /// <summary>
    /// Keeps a skipped fetch at the queue head that cannot be refetched. Its partition is
    /// recorded as held and the fetch is set aside. Later fetches of the partition are set
    /// aside as they reach the head, so other partitions are delivered first. When the batch
    /// loop exits, <see cref="RestoreHeldSkippedFetches"/> queues them again behind everything
    /// else, in order, and the poll loop waits before re-offering them. O(1) per skip.
    /// </summary>
    private void HoldSkippedFetch()
    {
        _heldSkippedPartitions.Add(_pendingFetches.Peek().TopicPartition);
        _heldSkippedFetches.Enqueue(_pendingFetches.Dequeue());
        PublishHeadFetch();
    }

    /// <summary>
    /// Sets aside a queued fetch of a held partition. One count check per batch on the normal
    /// path; one set lookup per batch while a hold is active.
    /// </summary>
    private bool TrySetAsideHeldPendingFetch()
    {
        if (_heldSkippedPartitions.Count == 0
            || _pendingFetches.Count == 0
            || !_heldSkippedPartitions.Contains(_pendingFetches.Peek().TopicPartition))
        {
            return false;
        }

        _heldSkippedFetches.Enqueue(_pendingFetches.Dequeue());
        PublishHeadFetch();
        return true;
    }

    /// <summary>
    /// Queues set-aside held fetches again when the batch loop exits, behind every other queued
    /// fetch. If the loop exited early, later fetches of held partitions may still be queued.
    /// One stable pass moves them behind the set-aside ones so per-partition order holds. Uses
    /// only reused queues. With no held fetch it is one count check.
    /// </summary>
    private void RestoreHeldSkippedFetches()
    {
        if (_heldSkippedFetches.Count == 0)
        {
            return;
        }

        if (_pendingFetches.Count > 0)
        {
            int count = _pendingFetches.Count;
            for (int i = 0; i < count; i++)
            {
                PendingFetchData queued = _pendingFetches.Dequeue();
                if (_heldSkippedPartitions.Contains(queued.TopicPartition))
                {
                    _heldSkippedFetches.Enqueue(queued);
                }
                else
                {
                    _pendingFetches.Enqueue(queued);
                }
            }
        }

        while (_heldSkippedFetches.TryDequeue(out PendingFetchData? held))
        {
            _pendingFetches.Enqueue(held);
        }

        PublishHeadFetch();
    }

    /// <summary>
    /// Runs when only held (skipped, unreleasable) fetches remain at the head: waits a bounded
    /// poll interval instead of re-yielding immediately, pulls in newly prefetched data, then
    /// re-offers the held fetches. Bounds a skip-everything caller to a few batches per second.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async ValueTask WaitForSkippedFetchRetryAsync(bool prefetchEnabled, CancellationToken cancellationToken)
    {
        await DelayForForegroundPollAsync(
            Math.Min(AllPartitionsPausedDelayMs, Math.Max(1, _options.FetchMaxWaitMs)),
            cancellationToken).ConfigureAwait(false);

        // New data for other partitions queues behind the held fetches and is offered first
        // once the held partition is skipped again.
        if (prefetchEnabled)
        {
            _ = DrainPrefetchBuffer();
        }

        _heldSkippedPartitions.Clear();
    }

    /// <summary>
    /// Resets batch-loop state when a batch stream starts. Releases and set-aside held fetches
    /// are always completed by the batch loop's <c>finally</c>, including on break, exception or
    /// cancellation. Only the hold marks outlive a stream, until the next retry wait. A new
    /// stream offers held fetches again immediately instead of inheriting that wait.
    /// </summary>
    private void BeginBatchStream()
    {
        _heldSkippedPartitions.Clear();
        _batchLoopExitRequested = false;
        _eofDrainRemaining = 0;
    }

    private bool TryDiscardExhaustedPendingFetch()
    {
        if (_pendingFetches.Count == 0)
        {
            return false;
        }

        PendingFetchData pending = _pendingFetches.Peek();
        if (!pending.IsExhausted)
        {
            return false;
        }

        pending.MarkYieldedProcessed();
        FlushConsumedPositions(pending);
        DisposeQueuedFetch(DequeuePendingFetch());
        return true;
    }

    private bool IsFetchingStopped => Volatile.Read(ref _fetchingStopped) != 0;

    void IConsumerFetchControl.StopFetching()
    {
        // A full fence between this write and the enumeration below: a broker fetch that starts
        // concurrently either is cancelled here or sees the flag after it registers.
        Interlocked.Exchange(ref _fetchingStopped, 1);

        // Without prefetch, only the caller's own consume call fetches, and its token stops it.
        // A cancelled fetch is safe to drop: the fetch position advances only on publication.
        if (_prefetchEnabled)
        {
            CancelActiveConsumeOperations();
            WakeForeground();
        }
    }

    private void StartPrefetch()
    {
        if (Volatile.Read(ref _consumerDisposed) != 0 || Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        // Prefetch is a lifetime loop. A non-null terminal task represents a stopped
        // consumer path and must not be silently restarted, unlike the auto-commit loop.
        if (HasPrefetchStarted())
        {
            return;
        }

        lock (_prefetchStartLock)
        {
            if (Volatile.Read(ref _consumerDisposed) != 0 || Volatile.Read(ref _closed) != 0)
            {
                return;
            }

            if (HasPrefetchStarted())
            {
                return;
            }

            _prefetchCts = new CancellationTokenSource();
            _prefetchResumed.RegisterShutdownToken(_prefetchCts.Token);
            _prefetchTask = PrefetchLoopAsync(_prefetchCts.Token);
        }
    }

    private bool ShouldPollForCallbacks()
    {
        return _coordinator is { HasCallbacksForPoll: true, IsInsideRebalanceCallback: false }
            && IsSubscribed();
    }

    /// <summary>True while the consumer has a topic subscription (group-managed assignment).</summary>
    private bool IsSubscribed()
    {
        return _subscriptionSnapshot.Count != 0 || _topicPattern is not null;
    }

    // A resume can race the empty dispatch before the loop starts waiting. Keep one
    // pending wake and retain the timeout for other reasons dispatch found no work.
    internal ValueTask<bool> WaitForPrefetchResumeAsync()
    {
        return _prefetchResumed.WaitAsync(PrefetchIdleTimeoutForTest?.Invoke() ?? AllPartitionsPausedDelayMs);
    }

    private async Task PrefetchLoopAsync(CancellationToken cancellationToken)
    {
        int consecutiveErrors = 0;
        Exception? completionError = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    // A join or rebalance callbacks wait for the application's next read, which
                    // delivers the callbacks before it synchronizes the assignment. Stand aside
                    // until it has, as a join in progress would.
                    if (_coordinator is { } coordinator && coordinator.AwaitsRead && IsSubscribed())
                    {
                        await Task.Delay(AllPartitionsPausedDelayMs, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    await EnsureAssignmentAsync(deliverRebalanceCallbacks: false, cancellationToken).ConfigureAwait(false);
                    TryRecoverMissingPendingFetchClearMarkers();
                    if (HasPendingCoordinatorRevocations())
                    {
                        // Only the user consume loop owns _pendingFetches. Let it discard
                        // revoked data before prefetch can advance a reassigned position.
                        await Task.Delay(AllPartitionsPausedDelayMs, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (await WaitForConnectionRoutingTransitionAsync().ConfigureAwait(false))
                    {
                        continue;
                    }

                    int drained = await _brokerPrefetchScheduler.DrainCompletedAsync().ConfigureAwait(false);
                    if (PrefetchLoopControl.ShouldResetConsecutiveErrors(drained))
                    {
                        consecutiveErrors = 0;
                    }

                    if (IsFetchingStopped)
                    {
                        await Task.Delay(AllPartitionsPausedDelayMs, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (_assignmentSnapshot.Count == 0)
                    {
                        Exception? drainError = await _brokerPrefetchScheduler
                            .DrainAllSafelyAsync(LogPrefetchLoopFailure, IsFatalPrefetchError)
                            .ConfigureAwait(false);
                        if (drainError is not null)
                        {
                            ExceptionDispatchInfo.Capture(drainError).Throw();
                        }

                        await Task.Delay(AllPartitionsPausedDelayMs, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    long maxBytes = CalculatePrefetchMaxBytes(CurrentQueuedMaxBytes);
                    long currentPrefetchedBytes = Interlocked.Read(ref _prefetchedBytes);
                    if (PrefetchLoopControl.ShouldWaitForMemory(currentPrefetchedBytes, maxBytes))
                    {
                        Interlocked.Increment(ref _adaptiveFetchMemoryPressureSignals);
                        LogPrefetchMemoryLimitPaused(currentPrefetchedBytes, maxBytes);
                        await _prefetchMemoryAvailable.WaitAsync(cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    (int started, int targetCount) = await DispatchReadyBrokerPrefetchesAsync(cancellationToken)
                        .ConfigureAwait(false);
                    PrefetchLoopDecision decision = PrefetchLoopControl.DecideAfterDispatch(
                        started,
                        targetCount,
                        _brokerPrefetchScheduler.HasInFlight);

                    if (decision.Action == PrefetchLoopAction.WaitForAny)
                    {
                        ReportBrokerPrefetchBacklog(decision.ReportBacklog);
                        if (decision.RecordFetchWait)
                        {
                            _adaptiveFetchSizer?.RecordFetchStart();
                        }

                        await _brokerPrefetchScheduler.WaitForAnyAsync(cancellationToken).ConfigureAwait(false);
                        if (decision.RecordFetchWait)
                        {
                            _adaptiveFetchSizer?.RecordFetchEnd();
                        }

                        ReportBrokerPrefetchBacklog(decision.ReportBacklog);
                    }
                    else if (decision.Action == PrefetchLoopAction.DelayNoWork)
                    {
                        ReportBrokerPrefetchBacklog(isBacklogged: false);
                        await WaitForPrefetchResumeAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        ReportBrokerPrefetchBacklog(isBacklogged: false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Errors.AuthorizationException ex) when (ex.IsRetriable)
                {
                    // The group refused a subscribed topic (#4881). The coordinator already backed
                    // off and retries on the next join; the foreground poll reports it.
                    LogPrefetchLoopError(ex, LogLevel.Debug);
                    await Task.Delay(AllPartitionsPausedDelayMs, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsFatalPrefetchError(ex))
                {
                    LogPrefetchLoopFailure(ex);
                    completionError = ex;
                    break;
                }
                catch (Exception ex)
                {
                    consecutiveErrors = PrefetchLoopControl.RecordConsecutiveError(consecutiveErrors, ex);
                    LogPrefetchLoopFailure(ex);

                    if (PrefetchLoopControl.ShouldBreakOnConsecutiveError(
                        consecutiveErrors,
                        MaxConsecutivePrefetchErrors))
                    {
                        completionError = new KafkaException(
                            ErrorCode.UnknownServerError,
                            $"Prefetch loop failed {consecutiveErrors} consecutive times, last error: {ex.Message}",
                            ex);
                        break;
                    }

                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (completionError is not null)
            {
                _prefetchCts?.Cancel();
            }

            Exception? drainError = await _brokerPrefetchScheduler
                .DrainAllSafelyAsync(LogPrefetchLoopFailure, IsFatalPrefetchError)
                .ConfigureAwait(false);
            if (completionError is null && drainError is not null && IsFatalPrefetchError(drainError))
            {
                completionError = drainError;
            }

            CompletePrefetch(completionError);
        }
    }

    /// <summary>
    /// Ends the prefetch buffer (<see cref="CompletePrefetchBuffer"/>) and reports the error that
    /// stopped the loop, which is now fatal, to the client state listener. Once per consumer.
    /// </summary>
    internal void CompletePrefetch(Exception? completionError)
    {
        CompletePrefetchBuffer(_prefetchBuffer, completionError);
        if (completionError is KafkaException fatalError)
        {
            _clientStateNotifier?.ReportFatal(fatalError);
        }
    }

    /// <summary>
    /// Ends the prefetch buffer when the prefetch loop exits. The loop never restarts
    /// (<see cref="StartPrefetch"/>), so the error it stopped on is rethrown by every later consume
    /// call until the consumer is disposed: it is marked <see cref="KafkaException.IsFatal"/>,
    /// which tells the application to recreate the consumer. Every error that stops the loop is a
    /// <see cref="KafkaException"/> (<see cref="IsFatalPrefetchError"/>, or the consecutive-error
    /// wrapper).
    /// </summary>
    internal static void CompletePrefetchBuffer(MpscFetchBuffer buffer, Exception? completionError)
    {
        if (completionError is KafkaException kafkaException)
        {
            kafkaException.MarkFatal();
        }

        buffer.Complete(completionError);
    }

    private async ValueTask<bool> WaitForConnectionRoutingTransitionAsync()
    {
        Task? transition = Volatile.Read(ref _connectionRoutingTransitionTask);
        if (transition is null)
        {
            return false;
        }

        try
        {
            await transition.ConfigureAwait(false);
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref _connectionRoutingTransitionTask, null, transition);
        }

        return true;
    }

    private async ValueTask<(int Started, int TargetCount)> DispatchReadyBrokerPrefetchesAsync(CancellationToken cancellationToken)
    {
        Dictionary<int, List<TopicPartition>> partitionsByBroker = await GroupPartitionsByBrokerAsync(cancellationToken).ConfigureAwait(false);
        partitionsByBroker = ExcludePartitionsPendingFetchClear(partitionsByBroker);

        // Snapshot the sessions before scheduling: a broker task can add a handler synchronously
        // when it starts, and that handler must not be mistaken for an idle one below. Copy into
        // reused scratch instead of ToArray, which locks every stripe and allocates an array.
        List<KeyValuePair<(int BrokerId, int ConnectionIndex), FetchSessionHandler>> fetchSessionSnapshot = _prefetchFetchSessionSnapshot;
        HashSet<(int BrokerId, int ConnectionIndex)> scheduledFetchSessions = _prefetchScheduledFetchSessions;
        fetchSessionSnapshot.Clear();
        scheduledFetchSessions.Clear();
        if (ShouldUseFetchSessions && !_fetchSessions.IsEmpty)
        {
            foreach (KeyValuePair<(int BrokerId, int ConnectionIndex), FetchSessionHandler> entry in _fetchSessions)
            {
                fetchSessionSnapshot.Add(entry);
            }
        }

        try
        {
            return DispatchReadyBrokerPrefetches(
                partitionsByBroker,
                fetchSessionSnapshot,
                scheduledFetchSessions,
                cancellationToken);
        }
        finally
        {
            fetchSessionSnapshot.Clear();
            scheduledFetchSessions.Clear();
        }
    }

    private (int Started, int TargetCount) DispatchReadyBrokerPrefetches(
        Dictionary<int, List<TopicPartition>> partitionsByBroker,
        List<KeyValuePair<(int BrokerId, int ConnectionIndex), FetchSessionHandler>> fetchSessionSnapshot,
        HashSet<(int BrokerId, int ConnectionIndex)> scheduledFetchSessions,
        CancellationToken cancellationToken)
    {
        int currentConnections = Volatile.Read(ref _appliedConnectionCount);
        int fetchConnectionCount = ConsumerConnectionScaler.GetFetchConnectionCount(currentConnections);

        // Lazily prune stale entries from scaled-down connections.
        // Enumerate entries directly to avoid the allocating .Keys snapshot.
        foreach (KeyValuePair<(int BrokerId, int ConnectionIndex), List<PendingFetchData>> entry in _prefetchPendingItemsByBroker)
        {
            (int BrokerId, int ConnectionIndex) key = entry.Key;
            if (key.ConnectionIndex >= fetchConnectionCount)
            {
                _prefetchPendingItemsByBroker.TryRemove(key, out _);
            }
        }

        int started = 0;
        int targetCount = 0;
        bool trackScheduledFetchSessions = fetchSessionSnapshot.Count > 0;

        // Stack-allocate group ranges — bounded by MaxFetchConnectionsPerBroker
        Span<(int StartIndex, int Count)> groups = stackalloc (int, int)[Math.Min(fetchConnectionCount, ConsumerConnectionScaler.MaxFetchConnectionsPerBroker)];

        foreach ((int brokerId, List<TopicPartition>? partitions) in partitionsByBroker)
        {
            int groupCount = ConsumerConnectionScaler.SplitPartitionsAcrossConnections(
                partitions.Count, fetchConnectionCount, groups);

            for (int g = 0; g < groupCount; g++)
            {
                (int startIndex, int count) = groups[g];
                // Deterministic: group g always maps to connection g, ensuring stable
                // (brokerId, connectionIndex) keys across cycles for pendingItems lists
                int connectionIndex = g % fetchConnectionCount;
                if (trackScheduledFetchSessions)
                {
                    scheduledFetchSessions.Add((brokerId, connectionIndex));
                }

                targetCount++;

                if (TryStartBrokerPrefetch(
                    brokerId,
                    partitions,
                    startIndex,
                    count,
                    connectionIndex,
                    cancellationToken))
                {
                    started++;
                }
            }
        }

        for (int i = 0; i < fetchSessionSnapshot.Count; i++)
        {
            ((int BrokerId, int ConnectionIndex) key, FetchSessionHandler handler) = fetchSessionSnapshot[i];
            bool isScaledDownConnection = key.ConnectionIndex >= fetchConnectionCount;
            bool isScheduled = !isScaledDownConnection
                && scheduledFetchSessions.Contains(key);
            if (!handler.HasActiveSession)
            {
                // A scheduled handler that the broker just rejected keeps its rejection count,
                // so a repeat before the next accepted fetch still escalates to Warning.
                // A handler whose fetch is in flight has no session id until its response is
                // applied; removing it then would orphan the session that response opens.
                if ((!isScheduled || handler.ConsecutiveSessionResets == 0)
                    && !_brokerPrefetchScheduler.IsInFlight(key))
                {
                    _fetchSessions.TryRemove(key, out _);
                }

                continue;
            }

            if (isScheduled)
            {
                continue;
            }

            // Owned consumers physically removed indices beyond the current group, so
            // asking the pool for one would modulo-wrap the close onto a live connection.
            // Shared consumers only narrow local routing and retain those physical slots.
            if (_ownsInfrastructure && key.ConnectionIndex >= currentConnections)
            {
                _fetchSessions.TryRemove(key, out _);
                continue;
            }

            // Shared consumers retain every physical connection. Owned consumers remove the
            // old coordination connection, so the former highest fetch connection also remains
            // open as the new coordination connection. Close either stale session explicitly.
            targetCount++;
            if (TryStartBrokerPrefetch(
                key.BrokerId,
                [],
                0,
                0,
                key.ConnectionIndex,
                cancellationToken))
            {
                started++;
            }
        }

        return (started, targetCount);
    }

    private Dictionary<int, List<TopicPartition>> ExcludePartitionsPendingFetchClear(
        Dictionary<int, List<TopicPartition>> partitionsByBroker)
    {
        TryRecoverMissingPendingFetchClearMarkers();
        if (Volatile.Read(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent) == 0)
        {
            return partitionsByBroker;
        }

        var filtered = new Dictionary<int, List<TopicPartition>>(partitionsByBroker.Count);
        foreach ((int brokerId, List<TopicPartition>? partitions) in partitionsByBroker)
        {
            List<TopicPartition>? retained = null;
            foreach (TopicPartition partition in partitions)
            {
                if (!_coordinatorRevokedPartitionsPendingFetchClear.ContainsKey(partition))
                {
                    (retained ??= []).Add(partition);
                }
            }

            if (retained is { Count: > 0 })
            {
                filtered[brokerId] = retained;
            }
        }

        return filtered;
    }

    private bool TryStartBrokerPrefetch(
        int brokerId,
        List<TopicPartition> partitions,
        int partitionStartIndex,
        int partitionCount,
        int connectionIndex,
        CancellationToken cancellationToken)
    {
        // Check first, so a key whose fetch is still in flight costs no task and no closure.
        (int BrokerId, int ConnectionIndex) key = (brokerId, connectionIndex);
        if (_brokerPrefetchScheduler.IsInFlight(key))
        {
            return false;
        }

        int fetchBufferEpoch = Volatile.Read(ref _fetchBufferEpoch);
        _brokerPrefetchScheduler.Start(
            key,
            RunBrokerPrefetchAsync(
                brokerId,
                partitions,
                partitionStartIndex,
                partitionCount,
                connectionIndex,
                fetchBufferEpoch,
                cancellationToken));
        return true;
    }

    private async Task RunBrokerPrefetchAsync(
        int brokerId,
        List<TopicPartition> partitions,
        int partitionStartIndex,
        int partitionCount,
        int connectionIndex,
        int fetchBufferEpoch,
        CancellationToken cancellationToken)
    {
        // Rent a CTS from the pool for the combined consume cancellation source
        // instead of allocating a LinkedCTS.
        CancellationTokenSource consumeCts = _ctsPool.Rent();
        _activeConsumeCancellationSources.TryAdd(consumeCts, 0);

        try
        {
            using CancellationTokenRegistration reg = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(static s => ((CancellationTokenSource)s!).Cancel(), consumeCts)
                : default;

            if (cancellationToken.IsCancellationRequested || IsFetchingStopped)
            {
                consumeCts.Cancel();
            }

            await PrefetchFromBrokerWithErrorHandlingAsync(
                brokerId,
                partitions,
                partitionStartIndex,
                partitionCount,
                connectionIndex,
                fetchBufferEpoch,
                consumeCts.Token,
                consumeCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _activeConsumeCancellationSources.TryRemove(consumeCts, out _);
            consumeCts.Dispose();
        }
    }

    private void ReportBrokerPrefetchBacklog(bool isBacklogged)
    {
        if (_connectionScaler is null)
        {
            return;
        }

        _connectionScaler.ReportPipelineUtilization(
            isBacklogged ? 1 : 0,
            pipelineDepth: 1);
        _connectionScaler.MaybeScale();
    }

    private async Task PrefetchFromBrokerWithErrorHandlingAsync(
        int brokerId,
        List<TopicPartition> partitions,
        int partitionStartIndex,
        int partitionCount,
        int connectionIndex,
        int fetchBufferEpoch,
        CancellationToken linkedToken,
        CancellationToken consumeCancellationToken)
    {
        var failureKey = new PrefetchFailureKey(brokerId, connectionIndex);

        try
        {
            await PrefetchFromBrokerAsync(
                brokerId,
                partitions,
                partitionStartIndex,
                partitionCount,
                connectionIndex,
                fetchBufferEpoch,
                linkedToken).ConfigureAwait(false);
            _prefetchFailureTracker.Reset(failureKey);
        }
        catch (OperationCanceledException) when (consumeCancellationToken.IsCancellationRequested)
        {
            _prefetchFailureTracker.Reset(failureKey);
            // Consume cancellation requested, exit silently
        }
        catch (Exception ex) when (IsFatalPrefetchError(ex))
        {
            _prefetchFailureTracker.Reset(failureKey);
            RecordPartitionFetchFailures(partitions, partitionStartIndex, partitionCount, fetchBufferEpoch);
            // Non-recoverable errors that should propagate to the broker prefetch loop's
            // consecutive error counter. See IsFatalPrefetchError for classification logic.
            LogFatalPrefetchError(ex, brokerId);
            throw;
        }
        catch (Exception ex)
        {
            RecordPartitionFetchFailures(partitions, partitionStartIndex, partitionCount, fetchBufferEpoch);
            PrefetchPosition[] positions = CapturePrefetchPositions(
                partitions,
                partitionStartIndex,
                partitionCount);
            bool deterministic = ProtocolDataErrorClassifier.IsProtocolDataError(ex);
            PrefetchFailureDecision decision = _prefetchFailureTracker.Observe(
                failureKey,
                positions,
                deterministic);

            ClearPreferredReadReplicasForBroker(brokerId, partitions, partitionStartIndex, partitionCount);
            LogLevel logLevel = GetPrefetchFromBrokerFailureLevel(ex, deterministic, decision);
            LogPrefetchFromBrokerError(ex, brokerId, logLevel);

            if (decision.IsTerminal)
            {
                var terminalError = new Errors.ConsumeException(
                    ErrorCode.CorruptMessage,
                    $"Broker {brokerId} connection {connectionIndex} failed to parse the same fetch positions " +
                    $"{decision.Count} consecutive times: {ex.Message}",
                    isRetriable: false,
                    ex);
                LogFatalPrefetchError(terminalError, brokerId);
                throw terminalError;
            }

            await Task.Delay(decision.DelayMs, linkedToken).ConfigureAwait(false);
        }
    }

    private PrefetchPosition[] CapturePrefetchPositions(
        List<TopicPartition> partitions,
        int partitionStartIndex,
        int partitionCount)
    {
        var positions = new PrefetchPosition[partitionCount];
        int endIndex = partitionStartIndex + partitionCount;
        for (int i = partitionStartIndex; i < endIndex; i++)
        {
            TopicPartition partition = partitions[i];
            long offset = _fetchPositions.GetValueOrDefault(partition, long.MinValue);
            positions[i - partitionStartIndex] = new PrefetchPosition(partition, offset);
        }

        return positions;
    }

    /// <summary>
    /// Determines whether a prefetch error is fatal (should propagate to the pipeline runner)
    /// or transient (should be suppressed and retried).
    /// </summary>
    /// <remarks>
    /// Auth* exceptions are matched explicitly because they may lack an ErrorCode.
    /// Networking-layer KafkaExceptions (connection timeouts, broker unavailable) have no
    /// ErrorCode and are always transient — the ErrorCode guard excludes them.
    /// </remarks>
    /// <summary>
    /// Calculates the exact configured queued-record prefetch budget.
    /// </summary>
    internal static long CalculatePrefetchMaxBytes(ulong configuredBytes)
    {
        return configuredBytes > long.MaxValue ? long.MaxValue : (long)configuredBytes;
    }

    private int CurrentFetchMaxBytes =>
        _adaptiveFetchSizer?.CurrentFetchMaxBytes ?? _options.FetchMaxBytes;

    internal static int CalculatePrefetchBufferCapacity(ConsumerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return PoolSizing.ForConsumerPrefetchBuffer(
            options.QueuedMaxMessagesKbytes,
            options.MaxPartitionFetchBytes,
            options.FetchMaxBytes,
            options.PrefetchPipelineDepth,
            options.ConnectionsPerBroker);
    }

    /// <summary>
    /// Logs a failure the prefetch loop observed. A fatal failure completes the prefetch buffer, so the
    /// consume caller receives it (a failed broker fetch also logged it at Error before rethrowing), so
    /// the loop logs it at Debug instead of reporting the same failure again. Recoverable failures,
    /// which the loop absorbs and retries, stay at Warning.
    /// </summary>
    private void LogPrefetchLoopFailure(Exception exception)
    {
        LogLevel level = GetPrefetchLoopFailureLevel(exception);
        LogPrefetchLoopError(exception, level);
    }

    /// <summary>
    /// The level for one failed broker fetch the prefetch loop retries. A terminal failure is logged
    /// once at Error by the fatal error that wraps it, so the failure itself goes to Debug.
    /// </summary>
    internal static LogLevel GetPrefetchFromBrokerFailureLevel(Exception exception, bool deterministic, PrefetchFailureDecision decision)
    {
        if (decision.IsTerminal)
        {
            return LogLevel.Debug;
        }

        return deterministic
            ? LogLevel.Error
            : GetFetchFromBrokerFailureLevel(exception, decision.ConsecutiveFailures);
    }

    /// <summary>
    /// The level for one failed broker fetch the consumer retries, with or without prefetching. A
    /// lost connection (a reset, or the broker closing it) is routine during broker churn and the
    /// next attempt reconnects, so only a repeat before any successful fetch warns.
    /// </summary>
    internal static LogLevel GetFetchFromBrokerFailureLevel(Exception exception, int consecutiveFailures)
    {
        if (!TransportFailureClassifier.IsConnectionFailure(exception))
        {
            return LogLevel.Error;
        }

        return consecutiveFailures == 1 ? LogLevel.Information : LogLevel.Warning;
    }

    internal static LogLevel GetPrefetchLoopFailureLevel(Exception exception)
    {
        return IsFatalPrefetchError(exception) ? LogLevel.Debug : LogLevel.Warning;
    }

    internal static bool IsFatalPrefetchError(Exception ex)
    {
        return ex is
        Errors.AuthenticationException { IsRetriable: false } or
        Errors.AuthorizationException { IsRetriable: false } or
        KafkaException { ErrorCode: not null, IsRetriable: false };
    }

    /// <summary>
    /// Failures of the best-effort pattern-subscription refresh that repeating it cannot fix.
    /// Everything else (no broker reachable, reset or refused connections, DNS, timeouts) is
    /// logged and retried at the next refresh.
    /// </summary>
    internal static bool IsFatalFilterRefreshError(Exception ex)
    {
        return IsFatalPrefetchError(ex)
        || ex is Errors.BrokerVersionException
            or Errors.BootstrapResolutionException
            or ObjectDisposedException;
    }

    private async ValueTask PrefetchFromBrokerAsync(
        int brokerId,
        List<TopicPartition> partitions,
        int partitionStartIndex,
        int partitionCount,
        int connectionIndex,
        int fetchBufferEpoch,
        CancellationToken cancellationToken)
    {
        using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionByIndexAsync(
            brokerId,
            connectionIndex,
            cancellationToken).ConfigureAwait(false);
        IKafkaConnection connection = connectionLease.Connection;

        short apiVersion = _metadataManager.GetNegotiatedApiVersion(
            connection,
            ApiKey.Fetch,
            FetchRequest.LowestSupportedVersion,
            FetchRequest.HighestSupportedVersion);

        // Resolve any special offset values — pass index range to avoid GetRange allocation
        await ResolveSpecialOffsetsAsync(partitions, partitionStartIndex, partitionCount, cancellationToken).ConfigureAwait(false);

        FetchSessionHandler? fetchSessionHandler = null;
        if (ShouldUseFetchSessions && apiVersion >= 7)
        {
            fetchSessionHandler = _fetchSessions.GetOrAdd((brokerId, connectionIndex), static _ => new FetchSessionHandler());
            await fetchSessionHandler.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            int fetchMaxBytes = CurrentFetchMaxBytes;
            // Build fetch request — pass index range to avoid GetRange allocation
            List<FetchRequestTopic> topicData = BuildFetchRequestTopicsForConnectionWithSnapshot(
                partitions,
                partitionStartIndex,
                partitionCount,
                brokerId,
                connectionIndex,
                out ClusterMetadataSnapshot requestMetadataSnapshot);
            FetchSessionBuildResult? fetchSessionBuild = fetchSessionHandler?.BuildFromSnapshot(
                topicData,
                requestMetadataSnapshot);

            var request = FetchRequest.Rent();
            request.MaxWaitMs = _options.FetchMaxWaitMs;
            request.MinBytes = _options.FetchMinBytes;
            request.MaxBytes = fetchMaxBytes;
            request.CheckCrcs = _options.CheckCrcs;
            request.MaxDecompressedBatchBytes = _options.MaxDecompressedBatchBytes;
            request.ResponseMemoryPool = _fetchBufferMemoryPool;
            request.IsolationLevel = _options.IsolationLevel;
            request.RackId = _options.ClientRack;
            request.Topics = fetchSessionBuild?.Topics ?? topicData;
            request.ForgottenTopicsData = fetchSessionBuild?.ForgottenTopicsData;
            request.SessionId = fetchSessionBuild?.SessionId ?? 0;
            request.SessionEpoch = fetchSessionBuild?.SessionEpoch ?? -1;

            long fetchStarted = StartFetchDuration();
            long watermarkUpdateSequence;

            FetchResponse response;
            try
            {
                response = await SendWithWatermarkWriteSequenceAsync<FetchRequest, FetchResponse>(
                    connection,
                    request,
                    (short)apiVersion,
                    cancellationToken).ConfigureAwait(false);
                watermarkUpdateSequence = ((IRequestWriteSequenceTarget)request).WriteSequence;
            }
            catch
            {
                fetchSessionHandler?.HandleError();
                throw;
            }
            finally
            {
                request.ReturnToPool();
                ConsumerFetchPools.ReturnFetchRequestTopics(topicData);
            }

            RecordFetchDuration(fetchStarted, brokerId);

            // Take ownership of pooled memory from the response (if zero-copy was used)
            IPooledMemory? memoryOwner = response.PooledMemoryOwner;
            response.PooledMemoryOwner = null; // Clear to prevent double-dispose

            if (response.ErrorCode != ErrorCode.None)
            {
                fetchSessionHandler?.HandleResponse(response);
                RecordPartitionFetchFailures(partitions, partitionStartIndex, partitionCount, fetchBufferEpoch);
                ClearPreferredReadReplicasForBroker(brokerId, partitions, partitionStartIndex, partitionCount);
                LogFetchSessionError(brokerId, response.ErrorCode, fetchSessionHandler);
                response.ReturnToPool();
                memoryOwner?.Dispose();
                return;
            }

            fetchSessionHandler?.HandleResponse(response);

            // Collect pending fetch data items - we need to assign memory owner to the last one
            // since FIFO processing means the last one will be disposed last
            // Reuse list per (broker, connection) across prefetch cycles to avoid per-cycle allocation
            // Each (broker, connection) pair gets its own list since PrefetchFromBrokerAsync runs
            // concurrently for different brokers AND different connections to the same broker
            List<PendingFetchData> pendingItems = _prefetchPendingItemsByBroker.GetOrAdd((brokerId, connectionIndex), static _ => []);
            pendingItems.Clear();
            bool queuedDivergingEpochReset = false;
            Dictionary<string, Guid>? topicIdentityRefreshes = null;

            // Write to prefetch channel
            try
            {
                IReadOnlyList<FetchResponseTopic> responseTopics = response.Responses;
                for (int responseTopicIndex = 0; responseTopicIndex < responseTopics.Count; responseTopicIndex++)
                {
                    FetchResponseTopic topicResponse = responseTopics[responseTopicIndex];
                    string topic = ResolveTopicName(
                        topicResponse,
                        requestMetadataSnapshot,
                        fetchSessionHandler);
                    if (string.IsNullOrEmpty(topic))
                    {
                        continue;
                    }

                    string activityName = _activityNameCache.GetOrAdd(topic, static t => Diagnostics.DekafDiagnostics.ProcessSpanName(t));

                    IReadOnlyList<FetchResponsePartition> responsePartitions = topicResponse.Partitions;
                    for (int responsePartitionIndex = 0; responsePartitionIndex < responsePartitions.Count; responsePartitionIndex++)
                    {
                        FetchResponsePartition partitionResponse = responsePartitions[responsePartitionIndex];
                        var tp = new TopicPartition(topic, partitionResponse.PartitionIndex);

                        // Before the stale check: if the partition is reassigned after the lookup, this response
                        // updates the old assignment's state. Once per partition response.
                        _partitionFetchStates.TryGetValue(tp, out PartitionFetchState? fetchState);
                        if (ShouldDropStaleFetchPartition(tp, fetchBufferEpoch))
                        {
                            continue;
                        }

                        // Update watermark cache from fetch response (even on errors, watermarks may be valid)
                        UpdateWatermarksFromFetchResponse(
                            tp,
                            partitionResponse,
                            fetchBufferEpoch,
                            GetLeaderEpoch(requestMetadataSnapshot, tp),
                            watermarkUpdateSequence);
                        UpdatePreferredReadReplica(topic, partitionResponse);

                        if (partitionResponse.RecordParseError is { } parseError)
                        {
                            fetchState?.RecordFailure();
                            AddRecordParseFailure(
                                pendingItems,
                                tp,
                                fetchBufferEpoch,
                                partitionResponse,
                                activityName,
                                fetchState,
                                parseError);
                            continue;
                        }

                        if (partitionResponse.DivergingEpoch is not null)
                        {
                            _stuckFetchPositionTracker.Reset(tp);
                            if (ResetToDivergingEpoch(
                                topic,
                                partitionResponse,
                                fetchBufferEpoch,
                                startsBatch: !queuedDivergingEpochReset))
                            {
                                queuedDivergingEpochReset = true;
                            }

                            continue;
                        }

                        if (partitionResponse.ErrorCode != ErrorCode.None)
                        {
                            fetchState?.RecordFailure();
                            _stuckFetchPositionTracker.Reset(tp);
                            PendingFetchData? partitionError = null;
                            if (partitionResponse.ErrorCode == ErrorCode.OffsetOutOfRange)
                            {
                                try
                                {
                                    await HandleFetchOffsetOutOfRangeAsync(
                                        tp, brokerId, requestMetadataSnapshot, fetchBufferEpoch, cancellationToken).ConfigureAwait(false);
                                }
                                catch (KafkaException ex) when (ex.ErrorCode == ErrorCode.OffsetOutOfRange)
                                {
                                    // auto.offset.reset is 'none': the error is this partition's alone.
                                    partitionError = CreateFetchPartitionError(tp, brokerId, fetchBufferEpoch, ex);
                                }
                            }
                            else if (IsLeaderEpochRefreshError(partitionResponse.ErrorCode))
                            {
                                await HandleLeaderEpochRefreshAsync(
                                    topic,
                                    partitionResponse,
                                    response.NodeEndpoints,
                                    fetchState).ConfigureAwait(false);
                            }
                            else if (IsTopicIdentityRefreshError(partitionResponse.ErrorCode))
                            {
                                QueueTopicIdentityRefresh(
                                    ref topicIdentityRefreshes,
                                    topic,
                                    topicResponse.TopicId,
                                    tp);
                            }
                            else if (IsFatalFetchPartitionError(partitionResponse.ErrorCode))
                            {
                                partitionError = CreateFetchPartitionError(
                                    tp,
                                    brokerId,
                                    fetchBufferEpoch,
                                    CreateFatalFetchPartitionException(tp, partitionResponse.ErrorCode));
                            }
                            else
                            {
                                LogPrefetchError(topic, partitionResponse.PartitionIndex, partitionResponse.ErrorCode);
                                BackOffPartitionFetch(tp, brokerId);
                            }

                            if (partitionError is not null)
                            {
                                pendingItems.Add(partitionError);
                            }

                            continue;
                        }

                        // The visible end: the LSO under read_committed, else the high watermark. EOF
                        // and the lag gauge both measure against it. Once per partition response.
                        long visibleEndOffset = GetVisibleEndOffset(partitionResponse);

                        // Cache Records reference to avoid repeated Volatile.Read from the pool guard
                        IReadOnlyList<RecordBatch>? records = partitionResponse.Records;
                        fetchState?.RecordSuccess(visibleEndOffset, hasRecords: records is { Count: > 0 });

                        if (records is { Count: > 0 })
                        {
                            _stuckFetchPositionTracker.Reset(tp);
                            // EOF is re-armed when these records are published, under the lock
                            // that serializes publication with EOF reporting.

                            var pending = PendingFetchData.Create(
                                topic,
                                partitionResponse.PartitionIndex,
                                records,
                                partitionResponse.AbortedTransactions,
                                activityName: activityName,
                                skipRecordsBelowOffset: _fetchPositions.GetValueOrDefault(tp, -1),
                                stopAtOffsetExclusive: GetSnapshotEndOffset(tp),
                                ownershipStart: _ownershipStartGenerations.GetValueOrDefault(tp),
                                fetchState: fetchState);
                            // Moved: the response must not dispose it when it goes back to its pool.
                            partitionResponse.Records = null;

                            // Collect for later - we'll assign memory owner to the last one
                            pendingItems.Add(pending);
                        }
                        else
                        {
                            ConsumeException? stuckError = HandleEmptyFetchResponse(tp, records, visibleEndOffset, fetchBufferEpoch);
                            if (stuckError is not null)
                            {
                                DisposePendingFetches(pendingItems);
                                throw stuckError;
                            }

                            if (TryCreateSnapshotEndMarker(tp, partitionResponse) is { } marker)
                            {
                                pendingItems.Add(marker);
                            }
                        }
                    }
                }

                if (topicIdentityRefreshes is not null)
                {
                    await HandleTopicIdentityRefreshesAsync(
                        topicIdentityRefreshes,
                        fetchSessionHandler,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                DisposePendingFetches(pendingItems);
                memoryOwner?.Dispose();
                memoryOwner = null;
                throw;
            }
            finally
            {
                if (queuedDivergingEpochReset)
                {
                    CompleteDivergingEpochResets();
                }

                // Return the response and its nested objects to their pools.
                // Data has been transferred to PendingFetchData; the response wrappers are no longer needed.
                response.ReturnToPool();
            }

            // Write all pending items to the channel, with shared memory owner
            if (pendingItems.Count > 0)
            {
                if (memoryOwner is not null)
                {
                    AssignSharedMemoryOwner(pendingItems, memoryOwner);
                    memoryOwner = null; // Transferred
                }

                await WritePrefetchedItemsAsync(pendingItems, fetchBufferEpoch, cancellationToken).ConfigureAwait(false);
            }

            memoryOwner?.Dispose();
        }
        finally
        {
            fetchSessionHandler?.Release();
        }
    }

    /// <summary>
    /// Updates <see cref="_positions"/> and, when not in prefetch mode, <see cref="_fetchPositions"/>
    /// from the given pending fetch data. Called at batch boundaries and in finally blocks.
    /// In prefetch mode, <see cref="_fetchPositions"/> is managed by <see cref="UpdateFetchPositionsFromPrefetch"/>.
    /// </summary>
    private bool FlushConsumedPositions(PendingFetchData pending)
    {
        // A staged reset/revocation invalidates unread protocol progress from this fetch.
        // Preserve only records already delivered; filtered/control offsets from the stale
        // response must not overwrite the replacement position.
        bool includeFilteredProgress = !HasPendingFetchClear(pending.TopicPartition);
        if (!includeFilteredProgress && _pendingCallbackSeeks.ContainsKey(pending.TopicPartition))
        {
            // A callback moved the partition: the old records' progress must not replace its seek.
            return false;
        }

        if (!TryGetConsumedPosition(
                pending,
                out TopicPartition tp,
                out long nextOffset,
                out int leaderEpoch,
                includeFilteredProgress))
        {
            return false;
        }

        // Positions always advance past everything yielded (delivery semantics), but the
        // committable stored offset advances only past records the application has
        // demonstrably processed (ProvenOffset — see MarkYieldedProcessed). On an unwind
        // the in-doubt record between ProvenOffset and LastYieldedOffset is therefore
        // never staged, which is what makes the default at-least-once. In OnDelivery
        // mode every yielded offset was already staged at delivery, so staging the full
        // yielded range here is idempotent.
        _positions[tp] = nextOffset;
        SetLastConsumedLeaderEpoch(tp, leaderEpoch);

        bool deferBatchProof = CaptureBufferedBatchPosition(pending);
        bool fullyTraversed = pending.IsExhausted && pending.FetchEndOffsetExclusive >= 0;
        bool allYieldedRecordsProven = pending.ProvenOffset == pending.LastYieldedOffset;
        bool stagedFullRange = true;
        if (_options.EnableAutoOffsetStore)
        {
            if (EagerOffsetStore || (!deferBatchProof && fullyTraversed && allYieldedRecordsProven))
            {
                StoreOffsetCore(pending, nextOffset, leaderEpoch);
            }
            else
            {
                if (pending.ProvenOffset >= 0)
                {
                    StoreOffsetCore(pending, pending.ProvenOffset + 1, pending.ProvenLeaderEpoch);
                }

                stagedFullRange = pending.ProvenOffset + 1 >= nextOffset;
            }
        }

        if (!_prefetchEnabled)
        {
            // Without prefetch the fetch position is the consumed position, paired with the
            // consumed epoch set above; no prefetch epoch is ever recorded in this mode.
            _fetchPositions[tp] = nextOffset;
        }

        // Keep the active consumed position alive while an in-doubt record remains unstaged so a
        // later explicit CommitAsync can still vouch for it (break → CommitAsync → close).
        if (stagedFullRange)
        {
            ClearActiveConsumedPosition(tp);
        }

        return true;
    }

    private bool EagerOffsetStore => _options.OffsetStoreTiming == OffsetStoreTiming.OnDelivery;

    /// <summary>
    /// Full-staging position apply used by explicit-commit paths (<see cref="CommitAsync(CancellationToken)"/>):
    /// stages everything yielded, including a record the application may still be holding.
    /// An explicit commit is the caller vouching for everything delivered so far.
    /// </summary>
    private void ApplyConsumedPosition(TopicPartition partition, long ownership, long nextOffset, int leaderEpoch)
    {
        _positions[partition] = nextOffset;
        SetLastConsumedLeaderEpoch(partition, leaderEpoch);
        // Stored under the ownership the position was consumed in, not the current one: a
        // revocation and reassignment since the position was read must not make it the new
        // ownership's offset. 0 for a consumer that is not group-managed.
        if (_options.EnableAutoOffsetStore)
        {
            StoreOffsetCore(partition, IsGroupManagedSubscription() ? ownership : 0, nextOffset, leaderEpoch);
        }

        if (!_prefetchEnabled)
        {
            // Paired with the consumed epoch set above, as in FlushConsumedPositions.
            _fetchPositions[partition] = nextOffset;
        }
    }

    private bool FlushActiveConsumedPosition()
    {
        if (_options.OffsetCommitMode == OffsetCommitMode.Auto)
        {
            if (TryReadActiveConsumedPositionWithOwnership(
                    out TopicPartition partition, out long nextOffset, out int leaderEpoch, out long ownership, out int version))
            {
                PendingFetchData? activePending = _pendingFetches.Count > 0
                    ? _pendingFetches.Peek()
                    : null;
                if (activePending is null
                    || (activePending.TopicPartition.Equals(partition)
                        && activePending.LastYieldedOffset + 1 == nextOffset
                        && activePending.LastYieldedLeaderEpoch == leaderEpoch))
                {
                    activePending?.MarkYieldedProcessed();
                    AfterActiveConsumedPositionReadForTest?.Invoke(this);
                    ApplyConsumedPosition(partition, activePending?.OwnershipStart ?? ownership, nextOffset, leaderEpoch);
                    ClearActiveConsumedPosition(partition, nextOffset, version);
                    return true;
                }

                // A batch API may have advanced the same pending fetch without publishing
                // a new record snapshot. Discard the stale snapshot and vouch for the fetch.
                ClearActiveConsumedPosition(partition, nextOffset, version);
            }
        }

        if (_pendingFetches.Count == 0)
        {
            return false;
        }

        // Explicit commit: the caller vouches for everything yielded so far, including a
        // record still being processed. Mark it proven so the flush stages it.
        PendingFetchData pending = _pendingFetches.Peek();
        pending.MarkYieldedProcessed();
        bool flushed = FlushConsumedPositions(pending);

        if (pending.IsExhausted
            && _pendingFetches.Count > 0
            && ReferenceEquals(_pendingFetches.Peek(), pending))
        {
            DisposeQueuedFetch(DequeuePendingFetch());
        }

        return flushed;
    }

    /// <summary>
    /// An explicit commit vouches for delivered records even when pause reconciliation
    /// has moved their fetches out of the active queue. This control path may scan the
    /// paused queue; normal delivery never pays this cost.
    /// </summary>
    private void FlushPausedConsumedPositions()
    {
        foreach (PendingFetchData pending in _pausedPendingFetches)
        {
            pending.MarkYieldedProcessed();
            FlushConsumedPositions(pending);
        }
    }

    private bool TryGetActiveConsumedPosition(
        TopicPartition partition,
        out long position,
        out int leaderEpoch,
        bool includeFilteredProgress = true)
    {
        if (_options.OffsetCommitMode == OffsetCommitMode.Auto)
        {
            if (!TryReadActiveConsumedPosition(out TopicPartition activePartition, out position, out leaderEpoch, out _)
                || !activePartition.Equals(partition))
            {
                position = 0;
                leaderEpoch = -1;
                return false;
            }

            return true;
        }

        if (_pendingFetches.Count == 0)
        {
            position = 0;
            leaderEpoch = -1;
            return false;
        }

        PendingFetchData pending = _pendingFetches.Peek();
        if (!TryGetConsumedPosition(
                pending,
                out TopicPartition tp,
                out position,
                out leaderEpoch,
                includeFilteredProgress)
            || !tp.Equals(partition))
        {
            position = 0;
            leaderEpoch = -1;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Records the yielded record in the pending fetch and, in auto-commit mode, publishes
    /// the next position to the active consumed snapshot. The snapshot is read only by
    /// <see cref="CommitAsync(CancellationToken)"/> and <see cref="GetPosition"/> —
    /// never by the background auto-commit loop — so publishing before the record is
    /// yielded cannot make it committable early. Under <see cref="OffsetStoreTiming.OnDelivery"/>
    /// the offset additionally becomes committable here, by design (at-most-once).
    /// </summary>
    private void TrackConsumedPosition(PendingFetchData pending, long offset, int messageBytes)
    {
        pending.TrackConsumed(offset, messageBytes);

        if (_options.OffsetCommitMode == OffsetCommitMode.Auto)
        {
            PublishActiveConsumedPositionForFetch(pending, offset + 1);
        }

        // OnDelivery (at-most-once) staging: the offset becomes committable the moment the
        // record is handed out, before processing. Opt-in via WithAtMostOnceProcessing —
        // costs per-message dictionary writes that the default fetch-boundary flush avoids.
        if (_options.EnableAutoOffsetStore && EagerOffsetStore)
        {
            StoreOffsetCore(pending, offset + 1, pending.LastYieldedLeaderEpoch);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private RecordIterationStatus TrackSnapshotConsumedPosition(
        SnapshotConsumeState snapshot,
        PendingFetchData pending,
        long offset,
        int messageBytes,
        ref int recordIterationVersion)
    {
        while (true)
        {
            if (_batchIterationEpoch.TryBeginSnapshotDelivery(recordIterationVersion))
            {
                try
                {
                    if (HasSnapshotStateChanged(snapshot))
                    {
                        // The caller checks for a close. An ObjectDisposedException from here would be
                        // handled as a failed delivery.
                        throw new SnapshotStateChangedException();
                    }

                    TrackConsumedPosition(pending, offset, messageBytes);
                    return RecordIterationStatus.Continue;
                }
                finally
                {
                    recordIterationVersion = _batchIterationEpoch.EndSnapshotDelivery(recordIterationVersion);
                }
            }

            RecordIterationStatus status = GetRecordIterationStatus(pending.TopicPartition, ref recordIterationVersion);
            if (status != RecordIterationStatus.Continue)
            {
                return status;
            }
        }
    }

    /// <summary>Publishes a position consumed under the partition's current ownership.</summary>
    private void PublishActiveConsumedPosition(TopicPartition partition, long position, int leaderEpoch)
    {
        PublishActiveConsumedPositionCore(partition, position, leaderEpoch, GetCurrentStoreOwnership(partition));
    }

    /// <summary>
    /// Publishes the position of a record delivered from <paramref name="pending"/>. The partition
    /// is fixed for the fetch and the leader epoch for its batch, so after the first publication the
    /// fetch keeps the version it published under: while that version is unchanged, the slot still
    /// holds this partition and epoch, and one store between two version checks publishes the position.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PublishActiveConsumedPositionForFetch(PendingFetchData pending, long position)
    {
        int leaderEpoch = pending.LastYieldedLeaderEpoch;
        int publishedVersion = pending.PublishedActiveConsumedPositionVersion;
        // Check the version before the store: once another partition has taken the slot (a pause
        // and resume, for example), the cached version is stale but still even, and writing first
        // would let a concurrent reader pair this position with the other partition's identity.
        if ((publishedVersion & 1) == 0
            && pending.PublishedActiveConsumedLeaderEpoch == leaderEpoch
            && Volatile.Read(ref _activeConsumedPositionVersion) == publishedVersion)
        {
            Volatile.Write(ref _activeConsumedPosition, position);

            // A writer that began before this store changed the version; it or the slow path
            // below rewrites the whole slot.
            if (Volatile.Read(ref _activeConsumedPositionVersion) == publishedVersion)
            {
                return;
            }
        }

        pending.PublishedActiveConsumedPositionVersion = PublishActiveConsumedPositionCore(
            pending.TopicPartition, position, leaderEpoch, pending.OwnershipStart);
        pending.PublishedActiveConsumedLeaderEpoch = leaderEpoch;
    }

    /// <summary>
    /// Publishes a position and returns the stable version under which the slot holds
    /// <paramref name="partition"/> and <paramref name="leaderEpoch"/>.
    /// </summary>
    private int PublishActiveConsumedPositionCore(TopicPartition partition, long position, int leaderEpoch, long ownership)
    {
        int observedVersion = Volatile.Read(ref _activeConsumedPositionVersion);
        if ((observedVersion & 1) == 0
            && Volatile.Read(ref _activeConsumedPartition) == partition.Partition
            && Volatile.Read(ref _activeConsumedLeaderEpoch) == leaderEpoch
            && string.Equals(
                Volatile.Read(ref _activeConsumedTopic),
                partition.Topic,
                StringComparison.Ordinal))
        {
            Volatile.Write(ref _activeConsumedPosition, position);

            if (Volatile.Read(ref _activeConsumedPositionVersion) == observedVersion)
            {
                return observedVersion;
            }
        }

        int version = BeginActiveConsumedPositionWrite();
        Volatile.Write(ref _activeConsumedTopic, partition.Topic);
        Volatile.Write(ref _activeConsumedPartition, partition.Partition);
        Volatile.Write(ref _activeConsumedPosition, position);
        Volatile.Write(ref _activeConsumedLeaderEpoch, leaderEpoch);
        Volatile.Write(ref _activeConsumedOwnership, ownership);
        Volatile.Write(ref _activeConsumedPositionVersion, version + 2);
        return version + 2;
    }

    private int BeginActiveConsumedPositionWrite()
    {
        var spin = new SpinWait();
        while (true)
        {
            int version = Volatile.Read(ref _activeConsumedPositionVersion);
            if ((version & 1) != 0)
            {
                spin.SpinOnce();
                continue;
            }

            if (Interlocked.CompareExchange(ref _activeConsumedPositionVersion, version + 1, version) == version)
            {
                return version;
            }

            spin.SpinOnce();
        }
    }

    private bool TryReadActiveConsumedPosition(
        out TopicPartition partition,
        out long position,
        out int leaderEpoch,
        out int version)
    {
        return TryReadActiveConsumedPositionWithOwnership(out partition, out position, out leaderEpoch, out _, out version);
    }

    private bool TryReadActiveConsumedPositionWithOwnership(
        out TopicPartition partition,
        out long position,
        out int leaderEpoch,
        out long ownership,
        out int version)
    {
        ownership = 0;
        var spin = new SpinWait();
        for (int attempt = 0; attempt < 4; attempt++)
        {
            version = Volatile.Read(ref _activeConsumedPositionVersion);
            if ((version & 1) != 0)
            {
                spin.SpinOnce();
                continue;
            }

            string? topic = Volatile.Read(ref _activeConsumedTopic);
            int partitionIndex = Volatile.Read(ref _activeConsumedPartition);
            position = Volatile.Read(ref _activeConsumedPosition);
            leaderEpoch = Volatile.Read(ref _activeConsumedLeaderEpoch);
            ownership = Volatile.Read(ref _activeConsumedOwnership);
            int observedVersion = Volatile.Read(ref _activeConsumedPositionVersion);
            if (version != observedVersion || (observedVersion & 1) != 0)
            {
                spin.SpinOnce();
                continue;
            }

            if (topic is null)
            {
                partition = default;
                position = 0;
                leaderEpoch = -1;
                return false;
            }

            partition = new TopicPartition(topic, partitionIndex);
            return true;
        }

        partition = default;
        position = 0;
        leaderEpoch = -1;
        version = 0;
        return false;
    }

    private void ClearActiveConsumedPosition(TopicPartition partition, long position)
    {
        if (!TryReadActiveConsumedPosition(
                out TopicPartition activePartition,
                out long activePosition,
                out _,
                out int version)
            || !activePartition.Equals(partition)
            || activePosition != position)
        {
            return;
        }

        ClearActiveConsumedPosition(partition, position, version);
    }

    private void ClearActiveConsumedPosition(TopicPartition partition)
    {
        if (!TryReadActiveConsumedPosition(
                out TopicPartition activePartition,
                out long activePosition,
                out _,
                out int version)
            || !activePartition.Equals(partition))
        {
            return;
        }

        ClearActiveConsumedPosition(activePartition, activePosition, version);
    }

    private void ClearActiveConsumedPosition()
    {
        if (TryReadActiveConsumedPosition(
                out TopicPartition partition,
                out long position,
                out _,
                out int version))
        {
            ClearActiveConsumedPosition(partition, position, version);
        }
    }

    private void ClearActiveConsumedPosition(TopicPartition partition, long position, int version)
    {
        if (Interlocked.CompareExchange(ref _activeConsumedPositionVersion, version + 1, version) != version)
        {
            return;
        }

        if (string.Equals(_activeConsumedTopic, partition.Topic, StringComparison.Ordinal)
            && _activeConsumedPartition == partition.Partition
            && _activeConsumedPosition == position)
        {
            Volatile.Write(ref _activeConsumedTopic, null);
            Volatile.Write(ref _activeConsumedPosition, 0);
            Volatile.Write(ref _activeConsumedLeaderEpoch, -1);
        }

        Volatile.Write(ref _activeConsumedPositionVersion, version + 2);
    }

    private static bool TryGetConsumedPosition(
        PendingFetchData pending,
        out TopicPartition partition,
        out long nextOffset,
        out int leaderEpoch,
        bool includeFilteredProgress = true)
    {
        bool fullyTraversed = includeFilteredProgress
                             && pending.IsExhausted
                             && pending.FetchEndOffsetExclusive >= 0;
        if (pending.LastYieldedOffset < 0 && !fullyTraversed)
        {
            partition = default;
            nextOffset = 0;
            leaderEpoch = -1;
            return false;
        }

        partition = pending.TopicPartition;
        if (fullyTraversed && pending.FetchEndOffsetExclusive > pending.LastYieldedOffset + 1)
        {
            nextOffset = pending.FetchEndOffsetExclusive;
            leaderEpoch = pending.FetchEndLeaderEpoch;
        }
        else
        {
            nextOffset = pending.LastYieldedOffset + 1;
            leaderEpoch = pending.LastYieldedLeaderEpoch;
        }

        return true;
    }

    private void SetPosition(TopicPartition partition, long position, bool dirty)
    {
        _positions[partition] = position;
        if (dirty)
        {
            if (!_options.EnableAutoOffsetStore)
            {
                return;
            }

            // A seek to the beginning or end stages a sentinel that the next fetch resolves; it is
            // not an offset to commit, and the earlier store it replaces is not one either.
            if (position >= 0)
            {
                StoreOffsetCore(partition, position, GetLastConsumedLeaderEpoch(partition));
            }
            else
            {
                ClearStoredOffset(partition);
            }
        }
        else
        {
            ClearStoredOffset(partition);
        }
    }

    /// <summary>
    /// Stores under the partition's current ownership (explicit stores, seeks). A group-managed
    /// consumer stores nothing for a partition it does not own: such an offset never commits, and
    /// keeping it would leave a slot behind for a partition no rebalance removes again.
    /// </summary>
    private void StoreOffsetCore(TopicPartition partition, long offset, int leaderEpoch)
    {
        long ownership = 0;
        if (IsGroupManagedSubscription())
        {
            ownership = _ownershipStartGenerations.GetValueOrDefault(partition);
            if (ownership == 0)
            {
                return;
            }
        }

        StoreOffsetCore(partition, ownership, offset, leaderEpoch);
    }

    /// <summary>
    /// Stores a fetched record's progress under the ownership its fetch was created in. The fetch's
    /// partition is fixed, so the slot its first store found serves its later stores without a
    /// lookup until <see cref="RemoveStoredOffset"/> removes a slot; a retired slot refuses the
    /// store and takes the lookup again. A removal racing with a cached store loses the write with
    /// the slot, as a removal racing with a lookup always has.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void StoreOffsetCore(PendingFetchData pending, long offset, int leaderEpoch)
    {
        long ownership = IsGroupManagedSubscription() ? pending.OwnershipStart : 0;
        if (pending.CachedStoredOffsetSlot is StoredOffsetSlot slot
            && pending.CachedStoredOffsetSlotRemovals == Volatile.Read(ref _storedOffsetSlotRemovals)
            && slot.TryStore(ownership, offset, leaderEpoch))
        {
            return;
        }

        StoreOffsetAndCacheSlot(pending, ownership, offset, leaderEpoch);
    }

    /// <summary>The first store of a fetch, or one after a slot removal: per fetch, not per message.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void StoreOffsetAndCacheSlot(PendingFetchData pending, long ownership, long offset, int leaderEpoch)
    {
        // Read before the lookup: a removal after it leaves the cache stale, never a removed slot current.
        int removals = Volatile.Read(ref _storedOffsetSlotRemovals);
        TopicPartition partition = pending.TopicPartition;
        if (!_storedOffsetSlots.TryGetValue(partition, out StoredOffsetSlot? slot) || !slot.TryStore(ownership, offset, leaderEpoch))
        {
            slot = StoreOffsetInAddedSlot(partition, ownership, offset, leaderEpoch);
        }

        pending.CachedStoredOffsetSlot = slot;
        pending.CachedStoredOffsetSlotRemovals = removals;
    }

    /// <summary>
    /// One lookup of the partition's slot (created on the partition's first store) and an
    /// in-place update. A write into a slot <see cref="RemoveStoredOffset"/> removed after this
    /// lookup is lost with the slot: the partition has left the assignment since.
    /// </summary>
    private void StoreOffsetCore(TopicPartition partition, long ownership, long offset, int leaderEpoch)
    {
        if (!_storedOffsetSlots.TryGetValue(partition, out StoredOffsetSlot? slot) || !slot.TryStore(ownership, offset, leaderEpoch))
        {
            StoreOffsetInAddedSlot(partition, ownership, offset, leaderEpoch);
        }
    }

    /// <summary>
    /// The first store of a partition's ownership, or a store that met a retired slot. A store
    /// validated under an ownership that ended before this write can run after assignment sync
    /// removed the partition's slot, and would add one for a partition nothing removes again. So
    /// once written, the ownership is checked again (sync ends it before it removes the slot), and
    /// a slot that still holds only the ended ownership's store is retired and removed, by
    /// instance: a store of a newer ownership either landed first (the slot is kept) or finds the
    /// slot retired and adds a fresh one. Per partition per ownership, not per message.
    /// </summary>
    /// <returns>The slot the offset was stored in; retired when the ownership had ended.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private StoredOffsetSlot StoreOffsetInAddedSlot(TopicPartition partition, long ownership, long offset, int leaderEpoch)
    {
        while (true)
        {
            StoredOffsetSlot slot = _storedOffsetSlots.GetOrAdd(partition, s_createStoredOffsetSlot);
            if (!slot.TryStore(ownership, offset, leaderEpoch))
            {
                // Retired by a store whose ownership had ended: finish its removal and retry.
                _storedOffsetSlots.TryRemove(new KeyValuePair<TopicPartition, StoredOffsetSlot>(partition, slot));
                continue;
            }

            if (ownership != 0
                && _ownershipStartGenerations.GetValueOrDefault(partition) != ownership
                && slot.TryRetire(ownership))
            {
                _storedOffsetSlots.TryRemove(new KeyValuePair<TopicPartition, StoredOffsetSlot>(partition, slot));
            }

            return slot;
        }
    }

    /// <summary>
    /// The ownership tag a store made now belongs to: the partition's ownership start for a
    /// group-managed consumer (0 while unassigned, which never commits), 0 otherwise.
    /// </summary>
    private long GetCurrentStoreOwnership(TopicPartition partition)
    {
        return IsGroupManagedSubscription() ? _ownershipStartGenerations.GetValueOrDefault(partition) : 0;
    }

    private void ClearStoredOffset(TopicPartition partition)
    {
        if (_storedOffsetSlots.TryGetValue(partition, out StoredOffsetSlot? slot))
        {
            slot.Clear();
        }
    }

    /// <summary>
    /// Drops the slot of a partition that left the assignment, so a long-running consumer keeps
    /// slots only for the partitions it holds (a pattern subscription over transient topics would
    /// otherwise keep one for every partition it ever stored). Commits and commit acknowledgements
    /// find slots through the map only, so a store that looked the slot up earlier changes nothing
    /// anyone reads, and the next store of a reassigned partition creates a fresh slot. Per
    /// partition per rebalance.
    /// </summary>
    private void RemoveStoredOffset(TopicPartition partition)
    {
        if (_storedOffsetSlots.TryRemove(partition, out _))
        {
            Interlocked.Increment(ref _storedOffsetSlotRemovals);
        }
    }

    /// <summary>Dirty stored offsets by partition, for tests: those of the current ownership.</summary>
    internal IReadOnlyDictionary<TopicPartition, long> DirtyStoredOffsetsForTest
    {
        get
        {
            var offsets = new Dictionary<TopicPartition, long>();
            foreach ((TopicPartition partition, StoredOffsetSlot? slot) in _storedOffsetSlots)
            {
                if (slot.TryReadDirty(out long ownership, out long offset, out _)
                    && ownership == GetCurrentStoreOwnership(partition))
                {
                    offsets[partition] = offset;
                }
            }

            return offsets;
        }
    }

    /// <summary>
    /// A partition's stored offset, the ownership it was stored under, its leader epoch and whether
    /// it changed since the last successful commit. Writers take the slot with one CAS (a store is
    /// otherwise uncontended: the consume loop or the application) and readers retry while a write
    /// is in progress, so a reader always sees one store's values together. Never allocates.
    /// <para>
    /// The slot also counts its stores, for the commit observer: the stores a commit newly covers
    /// are those since the count the last successful commit (or a discard of the stored offset)
    /// recorded. Both counts only grow, so a failed commit changes neither and its stores are
    /// reported by the next commit.
    /// </para>
    /// </summary>
    private sealed class StoredOffsetSlot
    {
        private int _sequence; // odd while a writer holds the slot
        private long _ownership;
        private long _offset;
        private int _leaderEpoch = -1;
        private bool _dirty;
        private long _storeCount; // every store made in this slot
        private long _settledStoreCount; // the stores a commit covered or a discard dropped
        private bool _retired; // removed (or being removed) from the map: stores go to a new slot

        /// <summary>
        /// Stores, unless the slot already holds a later ownership's offset: ownership starts only
        /// grow, so such a write was validated under an ownership that has ended. 0 (not
        /// group-managed) always stores. False only when the slot is retired; nothing was written.
        /// </summary>
        public bool TryStore(long ownership, long offset, int leaderEpoch)
        {
            int sequence = Enter();
            bool retired = _retired;
            if (!retired && (ownership == 0 || ownership >= _ownership))
            {
                // The stores of an ownership that ended never commit.
                if (ownership != _ownership)
                {
                    _settledStoreCount = _storeCount;
                }

                _storeCount++;
                _ownership = ownership;
                _offset = offset;
                _leaderEpoch = leaderEpoch;
                _dirty = true;
            }

            Exit(sequence);
            return !retired;
        }

        /// <summary>
        /// Retires the slot if it holds the ended <paramref name="ownership"/>'s store and nothing
        /// newer, so no later store can land in it once it leaves the map.
        /// </summary>
        public bool TryRetire(long ownership)
        {
            int sequence = Enter();
            bool retire = _ownership == ownership;
            if (retire)
            {
                _retired = true;
            }

            Exit(sequence);
            return retire;
        }

        public void Clear()
        {
            int sequence = Enter();
            _dirty = false;
            _ownership = 0;
            _settledStoreCount = _storeCount;
            Exit(sequence);
        }

        /// <summary>
        /// Marks the slot clean if it still holds exactly what was committed, and settles the
        /// stores the commit covered: those up to <paramref name="storeCount"/>, a count read from
        /// this slot before the commit was sent, so a store made since stays counted. With -1 the
        /// caller read no count, and settles every store only when the slot still holds what was
        /// committed.
        /// </summary>
        public void ClearIfUnchanged(long ownership, long offset, int leaderEpoch, long storeCount = -1)
        {
            int sequence = Enter();
            if (_dirty && _ownership == ownership && _offset == offset && _leaderEpoch == leaderEpoch)
            {
                _dirty = false;
                if (storeCount < 0)
                {
                    storeCount = _storeCount;
                }
            }

            if (storeCount > _settledStoreCount)
            {
                _settledStoreCount = storeCount;
            }

            Exit(sequence);
        }

        public bool TryReadDirty(out long ownership, out long offset, out int leaderEpoch)
        {
            return TryReadDirty(out ownership, out offset, out leaderEpoch, out _, out _);
        }

        /// <param name="storeCount">Every store made so far; pass it back when the commit succeeds.</param>
        /// <param name="unsettledStoreCount">The stores no commit has covered yet.</param>
        public bool TryReadDirty(
            out long ownership,
            out long offset,
            out int leaderEpoch,
            out long storeCount,
            out long unsettledStoreCount)
        {
            var spinner = new SpinWait();
            while (true)
            {
                int sequence = Volatile.Read(ref _sequence);
                if ((sequence & 1) == 0)
                {
                    bool dirty = _dirty;
                    ownership = _ownership;
                    offset = _offset;
                    leaderEpoch = _leaderEpoch;
                    storeCount = _storeCount;
                    unsettledStoreCount = storeCount - _settledStoreCount;
                    Interlocked.MemoryBarrier();
                    if (Volatile.Read(ref _sequence) == sequence)
                    {
                        return dirty;
                    }
                }

                spinner.SpinOnce();
            }
        }

        private int Enter()
        {
            var spinner = new SpinWait();
            while (true)
            {
                int sequence = Volatile.Read(ref _sequence);
                if ((sequence & 1) == 0 && Interlocked.CompareExchange(ref _sequence, sequence + 1, sequence) == sequence)
                {
                    return sequence + 1;
                }

                spinner.SpinOnce();
            }
        }

        private void Exit(int sequence)
        {
            Volatile.Write(ref _sequence, sequence + 1);
        }
    }

    private void SetLastConsumedLeaderEpoch(TopicPartition partition, int leaderEpoch)
    {
        if (leaderEpoch >= 0)
        {
            _lastConsumedLeaderEpochs[partition] = leaderEpoch;
            return;
        }

        ClearLastConsumedLeaderEpoch(partition);
    }

    private void ClearLastConsumedLeaderEpoch(TopicPartition partition)
    {
        _lastConsumedLeaderEpochs.TryRemove(partition, out _);
    }

    /// <summary>
    /// Replaces the fetch position from outside the prefetch loop (seek, reset, position
    /// initialization, rewind). Such a write puts the fetch position back on the consumed
    /// position, so the epoch recorded for the prefetch position no longer describes it and
    /// the consumed epoch the caller set or cleared applies again.
    /// </summary>
    private void SetFetchPosition(TopicPartition partition, long offset)
    {
        _fetchPositions[partition] = offset;
        if (_lastFetchedLeaderEpochs.TryGetValue(partition, out FetchedLeaderEpoch? fetched))
        {
            fetched.Clear();
        }
    }

    /// <summary>
    /// FetchRequest.LastFetchedEpoch is the leader epoch of the record at FetchOffset - 1. The
    /// prefetch position runs ahead of the consumed position, so pairing it with the consumed
    /// epoch makes the broker answer DivergingEpoch whenever a leader change falls between the
    /// two, although nothing was truncated. The epoch recorded at the prefetch advance is used
    /// when it belongs to this fetch offset; one recorded for another offset (a concurrent
    /// advance or reposition) validates nothing for this request rather than the wrong epoch.
    /// Without a recorded epoch the fetch position is the consumed position.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ResolveLastFetchedEpoch(
        TopicPartition partition,
        long fetchOffset,
        ConcurrentDictionary<TopicPartition, int>? lastConsumedLeaderEpochs,
        ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch>? lastFetchedLeaderEpochs)
    {
        if (lastFetchedLeaderEpochs is not null
            && lastFetchedLeaderEpochs.TryGetValue(partition, out FetchedLeaderEpoch? fetched)
            && fetched.TryResolve(fetchOffset, out int fetchedEpoch))
        {
            return fetchedEpoch;
        }

        return lastConsumedLeaderEpochs?.GetValueOrDefault(partition, -1) ?? -1;
    }

    /// <param name="countedSlot">The slot <paramref name="storeCount"/> was read from, if any.</param>
    /// <param name="storeCount">The stores of <paramref name="countedSlot"/> the commit covered.</param>
    private void MarkOffsetCommitted(
        TopicPartition partition,
        long ownership,
        long committedOffset,
        int leaderEpoch,
        StoredOffsetSlot? countedSlot = null,
        long storeCount = -1)
    {
        RecordPartitionCommit(partition, committedOffset);
        if (_storedOffsetSlots.TryGetValue(partition, out StoredOffsetSlot? slot))
        {
            // A count belongs to the slot it was read from: the partition's slot is replaced when
            // it leaves the assignment and returns, and the new slot counts from zero. A commit
            // that read a count settles nothing in any other slot, since its stores came later.
            slot.ClearIfUnchanged(
                ownership,
                committedOffset,
                leaderEpoch,
                storeCount < 0 || ReferenceEquals(slot, countedSlot) ? storeCount : 0);
        }
    }

    /// <summary>
    /// For a commit of offsets the application names: the slot and store count of each offset
    /// whose partition has nothing stored past it, so the commit covers every store made so far
    /// and ends their count. Any other offset gets no slot and a count of 0, so the commit settles
    /// no store, including one made while it is in flight. Null with automatic offset storage,
    /// which counts nothing. The array
    /// is rented; return it with <see cref="ReturnCoveredStoreCounts"/>. Per commit.
    /// </summary>
    private (StoredOffsetSlot? Slot, long StoreCount)[]? SnapshotCoveredStoreCounts(
        IReadOnlyList<TopicPartitionOffset> offsets)
    {
        if (!ReportsStoredRecordCount)
        {
            return null;
        }

        (StoredOffsetSlot? Slot, long StoreCount)[] covered = ArrayPool<(StoredOffsetSlot? Slot, long StoreCount)>.Shared.Rent(offsets.Count);
        for (int i = 0; i < offsets.Count; i++)
        {
            TopicPartitionOffset offset = offsets[i];
            var partition = new TopicPartition(offset.Topic, offset.Partition);
            covered[i] = _storedOffsetSlots.TryGetValue(partition, out StoredOffsetSlot? slot)
                         && slot.TryReadDirty(out long ownership, out long storedOffset, out _, out long storeCount, out _)
                         && ownership == GetCurrentStoreOwnership(partition)
                         && storedOffset <= offset.Offset
                ? (slot, storeCount)
                : (null, 0);
        }

        return covered;
    }

    private static void ReturnCoveredStoreCounts((StoredOffsetSlot? Slot, long StoreCount)[]? covered)
    {
        if (covered is not null)
        {
            ArrayPool<(StoredOffsetSlot? Slot, long StoreCount)>.Shared.Return(covered, clearArray: true);
        }
    }

    internal void UpdateFetchPositionsFromPrefetch(
        TopicPartition partition,
        long nextOffset,
        int leaderEpoch,
        int fetchBufferEpoch)
    {
        if (nextOffset < 0)
        {
            return;
        }

        // Thread-safe update using ConcurrentDictionary — must use AddOrUpdate (not TryGetValue
        // + indexer) because seek/reset operations on other threads can write to _fetchPositions
        // concurrently, and AddOrUpdate's CAS loop prevents TOCTOU races from overwriting a
        // concurrent seek-forward with a stale prefetch offset.
        // Uses the factoryArgument overload with static lambdas to avoid closure allocation.
        (KafkaConsumer<TKey, TValue> Consumer, int FetchBufferEpoch, long NextOffset) update = (Consumer: this, FetchBufferEpoch: fetchBufferEpoch, NextOffset: nextOffset);
        long fetchPosition = _fetchPositions.AddOrUpdate(
            partition,
            static (_, update) => update.NextOffset,
            static (partition, currentPos, update) =>
                update.Consumer.ShouldDropStaleFetchPartition(partition, update.FetchBufferEpoch)
                    ? currentPos
                    : Math.Max(currentPos, update.NextOffset),
            update);

        // Record the epoch only for the position this response produced. A position that stayed
        // further ahead keeps the epoch of the response that moved it there. Once per published
        // partition response, never per record; the publishing lock keeps records from overlapping.
        if (fetchPosition == nextOffset)
        {
            _lastFetchedLeaderEpochs
                .GetOrAdd(partition, static _ => new FetchedLeaderEpoch())
                .Record(nextOffset, leaderEpoch);
        }
    }

    internal Errors.ConsumeException? HandleEmptyFetchResponse(
        TopicPartition partition,
        IReadOnlyList<RecordBatch>? records,
        long visibleEndOffset,
        int fetchBufferEpoch)
    {
        // FetchResponsePartition creates Records only when record bytes were present.
        // A non-null empty list therefore means parsing produced no complete batches.
        if (records is not { Count: 0 }
            || !_fetchPositions.TryGetValue(partition, out long fetchPosition))
        {
            _stuckFetchPositionTracker.Reset(partition);
            if (!_options.EnablePartitionEof)
            {
                return null;
            }

            fetchPosition = _fetchPositions.GetValueOrDefault(partition, 0);
        }
        else if (_stuckFetchPositionTracker.ObserveEmptyParsedFetch(partition, fetchPosition) is { } stuckError)
        {
            return stuckError;
        }

        if (_options.EnablePartitionEof && fetchPosition >= visibleEndOffset)
        {
            TryQueuePartitionEof(partition, visibleEndOffset, fetchBufferEpoch);
        }

        return null;
    }

    /// <summary>
    /// Re-arms partition EOF because records for the partition are being published. Prefetch
    /// calls it under the invalidation lock, which <see cref="TryQueuePartitionEof"/> also
    /// holds, after the publication's stale-epoch check; direct fetches call it on the consumer
    /// thread after every response of the cycle has been handled. Overlapping responses (replica routing, connection
    /// changes) therefore cannot interleave: an EOF reported before these records loses its
    /// marker here, so the next real EOF is reported; an EOF reported after them sees the
    /// advanced fetch position. A stale response is dropped before reaching this point and can
    /// never clear a current marker. Once per published partition response, never per record;
    /// with EOF disabled it is one field read.
    /// </summary>
    private void RearmPartitionEofForPublishedRecords(
        TopicPartition partition,
        bool hasRecords,
        long publishedEndExclusive)
    {
        // An EOF reported before these records is superseded by them: its offset is at most the
        // publication floor, below the records' end. Record that bound instead of searching the
        // EOF queue; the drain skips queued EOFs below it. O(1), and only when a marker existed.
        // A response fully covered by earlier publications (RaiseStartOffset sets its end to -1)
        // adds no records past the reported EOF, so the marker stays and no duplicate follows.
        if (!hasRecords
            || publishedEndExclusive < 0
            || !_options.EnablePartitionEof
            || !_eofEmitted.TryRemove(partition, out _))
        {
            return;
        }

        if (!_eofSupersededBelow.TryGetValue(partition, out long below) || below < publishedEndExclusive)
        {
            _eofSupersededBelow[partition] = publishedEndExclusive;
        }

        _hasEofSupersededBounds = true;
    }

    /// <summary>
    /// Queues a partition EOF from a fetch response. Seek, revocation and skipped-batch release
    /// invalidate the partition's fetch epoch and drop its queued EOF under this lock. An EOF
    /// from a response that passed its stale check before that invalidation must not be queued
    /// afterwards, ahead of the records the new position refetches. Revalidating here, and
    /// reading the position here, closes that window as prefetched record publication does.
    /// Runs only when a response reaches the visible end (<see cref="GetVisibleEndOffset"/>),
    /// never per record, and takes the lock only until the partition's EOF has been reported.
    /// </summary>
    private void TryQueuePartitionEof(TopicPartition partition, long visibleEndOffset, int fetchBufferEpoch)
    {
        // Lock-free fast path for partitions idling at the visible end: their EOF is already
        // reported, so unrelated fetch handlers never serialize here. A clear (seek, revocation,
        // release) that races this read only defers the EOF to the next empty response, which
        // derives it again; once the marker is gone the locked path below runs.
        if (_eofEmitted.ContainsKey(partition))
        {
            return;
        }

        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            long fetchPosition = _fetchPositions.GetValueOrDefault(partition, 0);
            if (ShouldDropStaleFetchPartition(partition, fetchBufferEpoch)
                || fetchPosition < visibleEndOffset
                || !_eofEmitted.TryAdd(partition, 0))
            {
                return;
            }

            _pendingEofEvents.Enqueue((partition, fetchPosition));
        }

        WakeForeground();
    }

    /// <summary>
    /// The end of the records this consumer can see in a partition: the last stable offset
    /// under read_committed (records past it belong to open transactions), else the high
    /// watermark. A broker that does not report the LSO (-1) falls back to the high watermark.
    /// </summary>
    private long GetVisibleEndOffset(FetchResponsePartition response)
    {
        return _options.IsolationLevel == IsolationLevel.ReadCommitted && response.LastStableOffset >= 0
            ? response.LastStableOffset
            : response.HighWatermark;
    }

    private PendingFetchData? TryCreateSnapshotEndMarker(
        TopicPartition partition,
        FetchResponsePartition response)
    {
        SnapshotConsumeState? snapshot = Volatile.Read(ref _activeSnapshot);
        if (snapshot is null)
        {
            return null;
        }

        return snapshot.TryQueueEndMarker(partition, GetVisibleEndOffset(response), out long endOffset)
            ? PendingFetchData.CreateSnapshotEnd(
                partition.Topic,
                partition.Partition,
                endOffset,
                snapshot)
            : null;
    }

    private long GetSnapshotEndOffset(TopicPartition partition)
    {
        SnapshotConsumeState? snapshot = Volatile.Read(ref _activeSnapshot);
        return snapshot is not null && snapshot.TryGetEndOffset(partition, out long endOffset)
            ? endOffset
            : -1;
    }

    /// <summary>
    /// Moves ready items from the prefetch buffer into <see cref="_pendingFetches"/>, bounded to
    /// avoid starving <see cref="EnsureAssignmentAsync(CancellationToken)"/> (and thus rebalance detection)
    /// when many partitions produce data concurrently
    /// (e.g., N partitions produce N items per FetchResponse).
    /// One buffer fence and one prefetch-accounting update cover the whole drain.
    /// </summary>
    /// <returns><see langword="true"/> when at least one item was moved.</returns>
    private bool DrainPrefetchBuffer()
    {
        // Bound: the first item plus at most the current assignment count, to keep the loop
        // responsive. With N assigned partitions, one FetchResponse produces at most N items,
        // so this drains one full response without unbounded spinning.
        var sink = new PendingFetchDrainSink(this);
        int drained = _prefetchBuffer.TryDrain(_assignmentSnapshot.Count + 1, ref sink);
        ReleasePrefetchedBytes(sink.Bytes);
        return drained > 0;
    }

    /// <summary>Enqueues drained fetches and sums their prefetch accounting.</summary>
    private struct PendingFetchDrainSink(KafkaConsumer<TKey, TValue> consumer) : IFetchBufferDrainSink
    {
        public long Bytes;

        public void Add(PendingFetchData item)
        {
            Bytes += item.PrefetchedBytes;
            consumer.EnqueuePendingFetch(item);
        }
    }

    private async ValueTask<bool> WaitForPrefetchDataAsync(CancellationToken cancellationToken)
    {
        _coordinator?.BeginForegroundPollActivity();
        _telemetryMetricCollector.StandardMetrics?.BeginPollWait();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_prefetchBuffer.HasDataAvailable())
            {
                return true;
            }

            int observedPausedSnapshotVersion = _observedPausedSnapshotVersion;
            ValueTask<bool> wait = _prefetchBuffer.WaitToReadAsync(_options.FetchMaxWaitMs, cancellationToken);
            if (!wait.IsCompleted
                && (Volatile.Read(ref _pausedSnapshotVersion) != observedPausedSnapshotVersion
                    || Volatile.Read(ref _foregroundWakeVersion) != _observedForegroundWakeVersion))
            {
                // Resume or WakeForeground can publish immediately before the buffer installs
                // its waiter. Recheck after registration so that race cannot delay the change.
                _prefetchBuffer.SignalReader();
            }

            return await wait.ConfigureAwait(false);
        }
        finally
        {
            // Read before the caller checks for EOFs and pending clears. A later publication
            // therefore costs at most one extra pass, and an item that stays queued (a held EOF)
            // cannot make the loop spin.
            _observedForegroundWakeVersion = Volatile.Read(ref _foregroundWakeVersion);
            _coordinator?.EndForegroundPollActivity();
            _telemetryMetricCollector.StandardMetrics?.EndPollWait();
        }
    }

    /// <summary>
    /// Wakes a consume loop that waits for prefetched data, so that it acts on state published
    /// before this call instead of after its wait times out (<see cref="ConsumerOptions.FetchMaxWaitMs"/>).
    /// Runs per EOF or revocation, never per record or per empty fetch.
    /// </summary>
    private void WakeForeground()
    {
        Interlocked.Increment(ref _foregroundWakeVersion);
        _prefetchBuffer.SignalReader();
    }

    /// <summary>Returns <paramref name="bytes"/> of prefetch accounting and wakes the prefetch loop.</summary>
    private void ReleasePrefetchedBytes(long bytes)
    {
        if (bytes == 0)
        {
            return;
        }

        Interlocked.Add(ref _prefetchedBytes, -bytes);
        SignalPrefetchMemoryAvailable();
    }

    private void SignalPrefetchMemoryAvailable()
    {
        if (_prefetchMemoryAvailable.CurrentCount != 0)
        {
            return;
        }

        try
        {
            _prefetchMemoryAvailable.Release();
        }
        catch (SemaphoreFullException)
        {
            // Another release won the race after CurrentCount was observed as 0.
        }
    }

    /// <summary>
    /// The prefetch accounting size of <paramref name="pending"/>: the per-partition FetchResponse
    /// header plus each batch and its 12-byte baseOffset and batchLength prefix, which
    /// <see cref="RecordBatch.BatchLength"/> excludes. <see cref="PendingFetchData.Create"/> sums it once.
    /// </summary>
    internal static long EstimatePendingFetchBytes(PendingFetchData pending)
    {
        return pending.PrefetchedBytes;
    }

    public ValueTask<ConsumeResult<TKey, TValue>?> ConsumeOneAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        long timeoutMilliseconds = ValidateConsumeOneTimeout(timeout);

        // Synchronous buffered fast path: no async state machine, so a buffered record
        // costs one ValueTask wrap instead of builder Start/SetResult plus the state
        // machine's struct spills (~35% of the per-poll budget, issue #2211). Exceptions
        // from validation and the buffered drain throw synchronously rather than faulting
        // the returned ValueTask — the standard idiom for a sync-completing ValueTask method.
        bool pollRecorded = false;
        long? bufferedDrainStarted = null;
        // Per-record async deserializers cannot use the buffered fast path. Prepared synchronous
        // deserializers can; only a cold preparation miss routes through ConsumeOneCoreAsync.
        if (!_hasAsyncDeserializers
            && !RequiresRuntimeTimeoutValidation(timeoutMilliseconds)
            && CanUseBufferedConsumeOneFastPath(cancellationToken))
        {
            long pollTimestamp = 0;
            pollRecorded = _coordinator?.TryRecordPollFast(out pollTimestamp) ?? true;
            if (pollRecorded)
            {
                // The drain deadline bounds only a record filter that rejects buffered records.
                // Without a filter the drain runs no user loop, so it skips the clock read; a miss
                // then waits the full timeout from here. Reuse the coordinator's timestamp read
                // when it took one this poll.
                long bufferedDrainDeadline = 0;
                if (pollTimestamp != 0 || _options.RecordFilter is not null)
                {
                    long drainStarted = pollTimestamp != 0 ? pollTimestamp : Stopwatch.GetTimestamp();
                    bufferedDrainStarted = drainStarted;
                    bufferedDrainDeadline = CalculateConsumeOneDeadline(timeoutMilliseconds, drainStarted);
                }

                bool requiresAsyncPreparation = false;
                PreparedDeserializerKey? preparedKey = null;
                bool consumedBufferedRecord = _hasDeserializerPreparers
                    ? TryConsumeOneFromPendingFetchesWithPreparationCancellable(
                        out ConsumeResult<TKey, TValue> bufferedResult,
                        out requiresAsyncPreparation,
                        out preparedKey,
                        bufferedDrainDeadline,
                        cancellationToken)
                    : TryConsumeOneFromPendingFetchesCancellable(
                        out bufferedResult,
                        bufferedDrainDeadline,
                        cancellationToken);
                if (consumedBufferedRecord)
                {
                    return new ValueTask<ConsumeResult<TKey, TValue>?>(bufferedResult);
                }

                if (requiresAsyncPreparation)
                {
                    return ConsumeOneWithTimeoutAfterPreparationMissAsync(
                        timeout,
                        bufferedDrainStarted,
                        pollRecorded,
                        preparedKey,
                        cancellationToken);
                }

                if (TryDequeuePendingEofResult(out ConsumeResult<TKey, TValue> eofResult))
                {
                    return new ValueTask<ConsumeResult<TKey, TValue>?>(eofResult);
                }
            }
        }

        // Close drops the buffered records, so the fast path above needs no check of its own.
        ThrowIfClosed();

        // Preserve non-blocking poll semantics: an immediately buffered accepted record may
        // win above, but a zero-timeout miss must not enter a CancelAfter(0) scheduling race.
        if (IsNonBlockingConsumeOneTimeout(timeout))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (ShouldPollForCallbacks())
            {
                return DeliverZeroTimeoutCallbacksAsync(_coordinator!, cancellationToken);
            }

            return new ValueTask<ConsumeResult<TKey, TValue>?>((ConsumeResult<TKey, TValue>?)null);
        }

        return ConsumeOneWithTimeoutAsync(
            timeout,
            bufferedDrainStarted,
            pollRecorded,
            default,
            cancellationToken);
    }

    // A zero-timeout poll can be the only read the application makes after joining.
    // Deliver a queued loss without rejoining, and synchronize a live assignment so
    // subsequent polls can drain retained records. Never wait for new records here.
    private async ValueTask<ConsumeResult<TKey, TValue>?> DeliverZeroTimeoutCallbacksAsync(
        ConsumerCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        // Check the previous deadline before foreground activity refreshes it.
        await coordinator.RecordPollAsync(cancellationToken).ConfigureAwait(false);
        coordinator.BeginForegroundPollActivity();
        try
        {
            await coordinator.InvokePendingRebalanceCallbacksAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            coordinator.EndForegroundPollActivity();
        }

        if (coordinator.State == CoordinatorState.Stable && IsSubscribed())
        {
            await EnsureAssignmentForPollAsync(cancellationToken).ConfigureAwait(false);
            PrepareConsumeOneDelivery();
        }
        else if (coordinator.IsMembershipLost && IsSubscribed())
        {
            // Apply the empty assignment and discard lost fetches without rejoining.
            await EnsureAssignmentAsync(deliverRebalanceCallbacks: false, cancellationToken).ConfigureAwait(false);
            PrepareConsumeOneDelivery();
        }

        return null;
    }

#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    private async ValueTask<ConsumeResult<TKey, TValue>?> ConsumeOneWithTimeoutAsync(
        TimeSpan timeout,
        long? bufferedDrainStarted,
        bool pollRecorded,
        PreparedDeserializerKey? preparedKey,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutCts = _ctsPool.Rent();
        timeoutCts.CancelAfter(CalculateRemainingConsumeOneTimeout(timeout, bufferedDrainStarted));

        // Fast path: if no external cancellation, use timeout CTS directly (avoids allocation)
        if (!cancellationToken.CanBeCanceled)
        {
            try
            {
                return await ConsumeOneCoreAsync(pollRecorded, preparedKey, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
            {
                // Timeout expired with no messages - return null instead of throwing
            }

            return null;
        }

        // Slow path: need to link external cancellation with timeout
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        ConsumeResult<TKey, TValue>? result;
        try
        {
            result = await ConsumeOneCoreAsync(pollRecorded, preparedKey, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            result = null;
        }

        // The poll loop can observe cancellation between awaits and exit without throwing.
        if (result is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return result;
    }

    private async ValueTask<ConsumeResult<TKey, TValue>?> ConsumeOneWithTimeoutAfterPreparationMissAsync(
        TimeSpan timeout,
        long? bufferedDrainStarted,
        bool pollRecorded,
        PreparedDeserializerKey? preparedKey,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ConsumeOneWithTimeoutAsync(
                    timeout,
                    bufferedDrainStarted,
                    pollRecorded,
                    preparedKey,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            preparedKey?.DisposePreparationActivity();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ValidateConsumeOneTimeout(TimeSpan timeout)
    {
        const long MaxSupportedTimeoutMilliseconds = 0xfffffffe;
        long timeoutMilliseconds = (long)timeout.TotalMilliseconds;
        if (timeoutMilliseconds < -1 || timeoutMilliseconds > MaxSupportedTimeoutMilliseconds)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        return timeoutMilliseconds;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsNonBlockingConsumeOneTimeout(TimeSpan timeout)
    {
        return timeout == TimeSpan.Zero;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool RequiresRuntimeTimeoutValidation(long timeoutMilliseconds)
    {
#if NETSTANDARD2_0
        // Legacy runtimes consuming this asset may cap CancelAfter at Int32.MaxValue.
        // Route ambiguous values through the CTS path so the actual runtime decides.
        return timeoutMilliseconds > int.MaxValue;
#else
        return false;
#endif
    }

    internal static TimeSpan CalculateRemainingConsumeOneTimeout(TimeSpan timeout, long? bufferedDrainStarted)
    {
        if (bufferedDrainStarted is not { } startedAt || timeout < TimeSpan.Zero)
        {
            return timeout;
        }

        TimeSpan remaining = timeout - Stopwatch.GetElapsedTime(startedAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long CalculateConsumeOneDeadline(long timeoutMilliseconds, long startedAt)
    {
        return timeoutMilliseconds < 0
            ? 0
            : startedAt + (timeoutMilliseconds * Stopwatch.Frequency / 1_000);
    }

    private bool CanUseBufferedConsumeOneFastPath(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested
            || Volatile.Read(ref _consumerDisposed) != 0
            || !_initialized
            || _pendingFetches.Count == 0
            || Volatile.Read(ref _batchIterationEpoch.ConsumeOneDeliveryChangesPending) != 0)
        {
            return false;
        }

        if (IsTopicFilterRefreshDue())
        {
            return false;
        }

        if (_options.OffsetCommitMode == OffsetCommitMode.Auto
            && _coordinator is not null
            && !IsAutoCommitRunning())
        {
            return false;
        }

        if (_options.QueuedMinMessages > 1 && !HasPrefetchStarted())
        {
            return false;
        }

        if (!IsHeadFetchAssignedForConsumeOne(_pendingFetches.Peek()))
        {
            return false;
        }

        ConsumerCoordinator? coordinator = _coordinator;
        if ((_subscriptionSnapshot.Count != 0 || _topicPattern is not null) && coordinator is not null)
        {
            return IsCoordinatorAssignmentSyncCurrent(coordinator, out _);
        }

        return IsManualAssignmentEnsureCurrent();
    }

    /// <summary>
    /// Whether the head fetch's partition is in the published assignment. The assignment snapshot
    /// is immutable and republished on every change, and a fetch keeps its partition until it is
    /// recycled (which changes its generation), so one hash lookup per fetch and snapshot suffices.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsHeadFetchAssignedForConsumeOne(PendingFetchData pending)
    {
        HashSet<TopicPartition> assignment = _assignmentSnapshot;
        if (ReferenceEquals(assignment, _consumeOneAssignedSnapshot)
            && ReferenceEquals(pending, _consumeOneAssignedFetch)
            && pending.HeaderGeneration == _consumeOneAssignedFetchGeneration)
        {
            return true;
        }

        return ValidateHeadFetchAssignedForConsumeOne(assignment, pending);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ValidateHeadFetchAssignedForConsumeOne(HashSet<TopicPartition> assignment, PendingFetchData pending)
    {
        int generation = pending.HeaderGeneration;
        if (!assignment.Contains(pending.TopicPartition))
        {
            return false;
        }

        _consumeOneAssignedSnapshot = assignment;
        _consumeOneAssignedFetch = pending;
        _consumeOneAssignedFetchGeneration = generation;
        return true;
    }

    private bool IsTopicFilterRefreshDue()
    {
        return _topicFilter is not null && IsFilterRefreshDue();
    }

    private bool IsFilterRefreshDue()
    {
        long lastRefresh = Volatile.Read(ref _lastFilterRefreshTicks);
        return lastRefresh == 0
               || Dekaf.MonotonicClock.GetMilliseconds() - lastRefresh >= FilterRefreshIntervalMilliseconds;
    }

    private bool HasPrefetchStarted()
    {
        return Volatile.Read(ref _prefetchTask) is not null;
    }

    private bool IsAutoCommitRunning()
    {
        return Volatile.Read(ref _autoCommitTask) is { IsCompleted: false };
    }

    // The polling paths: a due deferred-position retry needs a sync pass too.
    private bool IsCoordinatorAssignmentSyncCurrent(
        ConsumerCoordinator coordinator,
        out int assignmentVersion)
    {
        return IsCoordinatorAssignmentSynchronized(coordinator, out assignmentVersion)
           && !IsDeferredPositionRetryDue();
    }

    // Whether the coordinator's assignment is synchronized, regardless of a due retry. Callback
    // seeks use this: a retry pass initializes only the deferred partitions, so a seek it would
    // leave staged for an initialized partition is never applied.
    private bool IsCoordinatorAssignmentSynchronized(
        ConsumerCoordinator coordinator,
        out int assignmentVersion)
    {
        assignmentVersion = coordinator.AssignmentVersion;
        return Volatile.Read(ref _lastCoordinatorAssignmentVersion) == assignmentVersion
               && coordinator.IsAssignmentSyncCurrent(assignmentVersion);
    }

    // One volatile read per poll while nothing is deferred; the clock is read only while a
    // committed-offset lookup waits for its retry.
    private bool IsDeferredPositionRetryDue()
    {
        long dueMs = Volatile.Read(ref _deferredPositionRetryDueMs);
        return dueMs != 0 && Dekaf.MonotonicClock.GetMilliseconds() >= dueMs;
    }

#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    private async ValueTask<ConsumeResult<TKey, TValue>?> ConsumeOneCoreAsync(
        bool pollRecorded,
        PreparedDeserializerKey? preparedKey,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _consumerDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }

        ThrowIfNotInitialized();

        if (_options.OffsetCommitMode == OffsetCommitMode.Auto && _coordinator is not null)
        {
            await StartAutoCommitAsync(cancellationToken).ConfigureAwait(false);
        }

        bool prefetchEnabled = _options.QueuedMinMessages > 1;
        _prefetchEnabled = prefetchEnabled;
        if (prefetchEnabled && !IsFetchingStopped && !cancellationToken.IsCancellationRequested)
        {
            StartPrefetch();
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            if (pollRecorded)
            {
                pollRecorded = false;
            }
            else
            {
                await RecordPollAsync(cancellationToken).ConfigureAwait(false);
            }

            await EnsureAssignmentForPollAsync(cancellationToken).ConfigureAwait(false);
            PrepareConsumeOneDelivery();

            if (_assignmentSnapshot.Count == 0)
            {
                ThrowIfClosed();
                _prefetchBuffer.ThrowIfCompletedWithError();
                if (IsFetchingStopped)
                {
                    return null;
                }

                await DelayForForegroundPollAsync(100, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (_pendingFetches.Count == 0)
            {
                if (!await FillPendingFetchesForSingleConsumeAsync(prefetchEnabled, cancellationToken)
                    .ConfigureAwait(false))
                {
                    return IsFetchingStopped && TryDequeuePendingEofResult(out ConsumeResult<TKey, TValue> bufferedEof)
                        ? bufferedEof
                        : null;
                }
            }

            if (_hasAsyncDeserializers || _hasDeserializerPreparers)
            {
                ConsumeResult<TKey, TValue>? asyncResult = await ConsumeOneFromPendingFetchesAsync(preparedKey, cancellationToken)
                    .ConfigureAwait(false);
                if (asyncResult is not null)
                {
                    return asyncResult;
                }
            }
            else if (TryConsumeOneFromPendingFetchesCancellable(
                         out ConsumeResult<TKey, TValue> result,
                         timeoutDeadline: 0,
                         cancellationToken))
            {
                return result;
            }

            if (TryDequeuePendingEofResult(out ConsumeResult<TKey, TValue> eofResult))
            {
                return eofResult;
            }
        }

        return null;
    }

    /// <summary>One drain per call: ConsumeOne returns at most one EOF.</summary>
    private bool TryDequeuePendingEofResult(out ConsumeResult<TKey, TValue> result)
    {
        int remaining = CountPendingEofs();
        if (TryDequeueCurrentEof(ref remaining, out (TopicPartition Partition, long Offset) eofEvent))
        {
            result = ConsumeResult<TKey, TValue>.CreatePartitionEof(
                eofEvent.Partition.Topic,
                eofEvent.Partition.Partition,
                eofEvent.Offset);
            return true;
        }

        result = default;
        return false;
    }

    private async ValueTask<bool> FillPendingFetchesForSingleConsumeAsync(bool prefetchEnabled, CancellationToken cancellationToken)
    {
        if (IsFetchingStopped && !_prefetchBuffer.HasDataAvailable())
        {
            return false;
        }

        if (!prefetchEnabled)
        {
            await FetchRecordsAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (DrainPrefetchBuffer())
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (await WaitForPrefetchDataAsync(cancellationToken).ConfigureAwait(false))
            {
                _ = DrainPrefetchBuffer();
            }
            else if (_prefetchBuffer.IsCompleted)
            {
                return false;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Prefetch was not ready before FetchMaxWaitMs. The caller loop will check EOF and retry.
        }

        return true;
    }

    private void EagerParsePendingOrRemove(PendingFetchData pending)
    {
        EagerParsePendingOrRemove(pending, _recordHeaderRoutingPlan);
    }

    /// <summary>
    /// Parses every record of the head fetch before any of them is delivered. On failure the
    /// fetch is removed and the error propagates. A fetch that carried records already advanced
    /// the fetch position past its end and may be followed by later fetches of the partition, so
    /// the partition is rewound to the fetch's first deliverable offset and its buffered and
    /// in-flight fetches are invalidated: catching the error must not skip the unread range.
    /// </summary>
    private void EagerParsePendingOrRemove(PendingFetchData pending, RecordHeaderRoutingPlan? headerRoutingPlan)
    {
        try
        {
            pending.EagerParseAll(headerRoutingPlan);
        }
        catch
        {
            if (_pendingFetches.Count > 0
                && ReferenceEquals(_pendingFetches.Peek(), pending))
            {
                if (pending.FirstDeliverableOffset is var rewindOffset and >= 0)
                {
                    RewindAfterDeliveryFailure(pending, rewindOffset);
                }
                else
                {
                    // A delivered fetch error releases its claim here, so the partition's next
                    // failure at that position can be queued.
                    DisposeQueuedFetch(DequeuePendingFetch());
                }
            }

            throw;
        }

        if (pending.UndecodableBatchError is not null)
        {
            RewindToUndecodableBatch(pending);
        }
    }

    /// <summary>
    /// Follows a fetch that <see cref="PendingFetchData.EagerParseAll"/> ended at a batch it could not
    /// decompress. The partition's fetch position has already moved past the whole response, and later
    /// fetches of it may be queued or in flight: they are dropped, with this fetch kept so the batches
    /// before the failed one are delivered first, and the partition is fetched again from that batch.
    /// The error is queued after them and holds the partition's fetch until it is delivered, so it comes
    /// at the batch's own offset and the batch is not decompressed again before then. Error path only.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RewindToUndecodableBatch(PendingFetchData pending)
    {
        Exception cause = pending.UndecodableBatchError!;
        long batchOffset = pending.UndecodableBatchOffset;
        pending.ClearUndecodableBatchError();
        TopicPartition partition = pending.TopicPartition;
        var error = ConsumeException.ForRecordBatchReadFailure(partition.Topic, partition.Partition, cause);
        HashSet<TopicPartition> partitions = [partition];
        PendingFetchData? errorItem;
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            // Under the seek lock, as in RewindAfterDeliveryFailure: a seek either replaces this position or
            // comes after it. Only the fetches are invalidated: nothing of this fetch has been delivered.
            // The position is set before the epoch moves, as in SeekLocked: prefetch reads the epoch and then
            // the position without this lock, so a fetch that sees the new epoch must see the batch's offset.
            SetFetchPosition(partition, batchOffset);
            int epoch = Interlocked.Increment(ref _fetchBufferEpoch);
            _minimumFetchBufferEpochsByPartition[partition] = epoch;

            // The rewind returns to the batch that failed, so it keeps that batch's delivery count: an
            // application that catches each error and polls on without seeking still waits longer each time.
            lock (_partitionCacheLock)
            {
                bool sameBatch = _oversizedBatchHolds.TryGetValue(partition, out OversizedBatchHold hold)
                    && hold.BatchOffset == batchOffset;
                ClearFetchBackoffs(partitions);
                if (sameBatch)
                {
                    _oversizedBatchHolds[partition] = new OversizedBatchHold
                    {
                        BatchOffset = batchOffset,
                        Deliveries = hold.Deliveries
                    };
                }
            }

            _eofEmitted.TryRemove(partition, out _);
            errorItem = CreateOversizedBatchError(partition, epoch, batchOffset, error);

            // Inside the lock, as the clear in RewindAfterDeliveryFailure: a response published for the new
            // epoch waits for the drain, so the drain cannot dispose it after it moved the fetch position.
            RemoveQueuedFetchesForPartitions(partitions, stagePendingClear: false, keep: pending);
        }

        if (errorItem is not null)
        {
            EnqueuePendingFetch(errorItem);
        }
    }

    private readonly struct SynchronousDeserializerMode;

    private readonly struct PreparedDeserializerMode;

    private readonly struct DeserializeKeyMode;

    private readonly struct RetainedKeyMode;

    private readonly struct NoRecordFilterMode;

    private readonly struct RecordFilterMode;

    private readonly struct NoRecordHeaderMode;

    private readonly struct RecordHeaderMode;

    private sealed class PreparedDeserializerKey
    {
        private readonly PendingFetchData? _pending;
        private readonly long _offset;
        private readonly int _pendingGeneration;
        private System.Diagnostics.Activity? _preparationActivity;

        internal PreparedDeserializerKey(
            PendingFetchData pending,
            long offset,
            System.Diagnostics.Activity preparationActivity)
        {
            _pending = pending;
            _offset = offset;
            _pendingGeneration = pending.HeaderGeneration;
            _preparationActivity = preparationActivity;
        }

        internal PreparedDeserializerKey(PendingFetchData pending, long offset, TKey? value)
        {
            _pending = pending;
            _offset = offset;
            _pendingGeneration = pending.HeaderGeneration;
            Value = value;
        }

        internal TKey? Value
        {
            get;
        }

        internal bool Matches(PendingFetchData pending, long offset)
        {
            return ReferenceEquals(_pending, pending)
            && _offset == offset
            && _pendingGeneration == pending.HeaderGeneration;
        }

        internal void RetainPreparationActivity(System.Diagnostics.Activity activity)
        {
            _preparationActivity = activity;
        }

        internal System.Diagnostics.Activity? TakePreparationActivity(
            PendingFetchData pending,
            long offset)
        {
            if (!Matches(pending, offset))
            {
                DisposePreparationActivity();
                return null;
            }

            Activity? activity = _preparationActivity;
            _preparationActivity = null;
            return activity;
        }

        internal void DisposePreparationActivity()
        {
            _preparationActivity?.Dispose();
            _preparationActivity = null;
        }
    }

    private bool TryConsumeOneFromPendingFetches(out ConsumeResult<TKey, TValue> result)
    {
        return TryConsumeOneFromPendingFetchesCancellable(
            out result,
            timeoutDeadline: 0,
            CancellationToken.None);
    }

    private bool TryConsumeOneFromPendingFetchesCancellable(
        out ConsumeResult<TKey, TValue> result,
        long timeoutDeadline,
        CancellationToken cancellationToken)
    {
        return _options.RecordFilter is null
            ? TryConsumeOneFromPendingFetchesForFilterMode<
                SynchronousDeserializerMode,
                NoRecordFilterMode>(
                out result, out _, out _,
                timeoutDeadline,
                cancellationToken)
            : TryConsumeOneFromPendingFetchesForFilterMode<
                SynchronousDeserializerMode,
                RecordFilterMode>(
                out result, out _, out _,
                timeoutDeadline,
                cancellationToken);
    }

    private bool TryConsumeOneFromPendingFetchesWithPreparation(
        out ConsumeResult<TKey, TValue> result,
        out bool requiresAsyncPreparation,
        out PreparedDeserializerKey? preparedKey)
    {
        return TryConsumeOneFromPendingFetchesWithPreparationCancellable(
            out result,
            out requiresAsyncPreparation,
            out preparedKey,
            timeoutDeadline: 0,
            CancellationToken.None);
    }

    private bool TryConsumeOneFromPendingFetchesWithPreparationCancellable(
        out ConsumeResult<TKey, TValue> result,
        out bool requiresAsyncPreparation,
        out PreparedDeserializerKey? preparedKey,
        long timeoutDeadline,
        CancellationToken cancellationToken)
    {
        return _options.RecordFilter is null
            ? TryConsumeOneFromPendingFetchesForFilterMode<
                PreparedDeserializerMode,
                NoRecordFilterMode>(
                out result,
                out requiresAsyncPreparation,
                out preparedKey,
                timeoutDeadline,
                cancellationToken)
            : TryConsumeOneFromPendingFetchesForFilterMode<
                PreparedDeserializerMode,
                RecordFilterMode>(
                out result,
                out requiresAsyncPreparation,
                out preparedKey,
                timeoutDeadline,
                cancellationToken);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryConsumeOneFromPendingFetchesForFilterMode<
        TDeserializerMode,
        TRecordFilterMode>(
        out ConsumeResult<TKey, TValue> result,
        out bool requiresAsyncPreparation,
        out PreparedDeserializerKey? preparedKey,
        long timeoutDeadline,
        CancellationToken cancellationToken)
        where TDeserializerMode : struct
        where TRecordFilterMode : struct
    {
        return _hasRecordHeaderDeserializers
            ? TryConsumeOneFromPendingFetchesCore<
                TDeserializerMode,
                TRecordFilterMode,
                RecordHeaderMode>(
                out result,
                out requiresAsyncPreparation,
                out preparedKey,
                timeoutDeadline,
                cancellationToken)
            : TryConsumeOneFromPendingFetchesCore<
                TDeserializerMode,
                TRecordFilterMode,
                NoRecordHeaderMode>(
                out result,
                out requiresAsyncPreparation,
                out preparedKey,
                timeoutDeadline,
                cancellationToken);
    }

    private bool TryConsumeOneFromPendingFetchesCore<
        TDeserializerMode,
        TRecordFilterMode,
        TRecordHeaderMode>(
        out ConsumeResult<TKey, TValue> result,
        out bool requiresAsyncPreparation,
        out PreparedDeserializerKey? preparedKey,
        long timeoutDeadline,
        CancellationToken cancellationToken)
        where TDeserializerMode : struct
        where TRecordFilterMode : struct
        where TRecordHeaderMode : struct
    {
        result = default!;
        requiresAsyncPreparation = false;
        preparedKey = null;

        bool metricsEnabled = Diagnostics.DekafMetrics.MessagesReceived.Enabled
                             || Diagnostics.DekafMetrics.BytesReceived.Enabled;
        bool hasTraceListeners = Diagnostics.DekafDiagnostics.Source.HasListeners();
        bool hasInterceptors = _interceptors is not null;
        bool rawTrackingEnabled = _rawRecordTrackingEnabled;
        IConsumerRecordFilter? recordFilter = typeof(TRecordFilterMode) == typeof(RecordFilterMode)
            ? _options.RecordFilter
            : null;
        int recordsUntilPollRefresh = PollRefreshRecordInterval;

        // A new consume call proves the record returned by the previous call was processed
        // (poll contract), so everything yielded from the head fetch becomes committable.
        if (_pendingFetches.Count > 0)
        {
            _pendingFetches.Peek().MarkYieldedProcessed();
        }

        while (_pendingFetches.Count > 0)
        {
            if (ClearFetchBufferForPendingCoordinatorRevocations())
            {
                continue;
            }

            PendingFetchData pending = _pendingFetches.Peek();
            // One timestamp per fetch: each ConsumeOneAsync call delivers one record, so the
            // fetch keeps the start of its processing for the report on exhaustion.
            if (_adaptiveFetchSizer is not null)
            {
                pending.MarkAdaptiveProcessingStarted();
            }

            EagerParsePendingOrRemove(pending);

            System.Diagnostics.Activity? activity = null;
            bool pendingDisposed = false;
            bool pendingRemoved = false;
            try
            {
                while (true)
                {
                    bool readingProtocolData = true;
                    long offset = -1L;
                    bool runningInterceptor = false;
                    bool runningFilter = false;
                    try
                    {
                        if (!pending.MoveNext())
                        {
                            break;
                        }

                        ref readonly Record record = ref pending.CurrentRecord;
                        offset = pending.CurrentBaseOffset + record.OffsetDelta;
                        long timestampMs = pending.GetRecordTimestamp(record.TimestampDelta);
                        TimestampType timestampType = pending.CurrentTimestampType;
                        // Hoist every record field used below: `record` references pooled
                        // batch storage, and everything past this point (activity listeners,
                        // deserializers, interceptors) can run user code that Seeks/Assigns
                        // and recycles that storage.
                        ReadOnlyMemory<byte> keyData = record.Key;
                        ReadOnlyMemory<byte> valueData = record.Value;
                        bool isKeyNull = record.IsKeyNull;
                        bool isValueNull = record.IsValueNull;
                        Header[]? pooledHeaders = record.Headers;
                        int pooledHeaderCount = record.HeaderCount;
                        RecordHeaderRoutingLookup headerRouting = typeof(TRecordHeaderMode) == typeof(RecordHeaderMode)
                            ? record.CreateHeaderRoutingLookup(_recordHeaderRoutingPlan)
                            : default;
                        int messageBytes = (isKeyNull ? 0 : keyData.Length) +
                                           (isValueNull ? 0 : valueData.Length);

                        if (recordFilter is not null)
                        {
                            readingProtocolData = false;
                            var filterContext = new ConsumerRecordFilterContext(
                                pending.Topic,
                                pending.PartitionIndex,
                                offset,
                                timestampMs,
                                timestampType,
                                pending.CurrentPartitionLeaderEpoch >= 0
                                    ? pending.CurrentPartitionLeaderEpoch
                                    : null,
                                keyData,
                                isKeyNull,
                                valueData,
                                isValueNull,
                                pooledHeaders.AsSpan(0, pooledHeaderCount));
                            BeginConsumeOneFetchUse(pending);
                            runningFilter = true;
                            bool shouldDeserialize = recordFilter.ShouldDeserialize(in filterContext);
                            runningFilter = false;
                            pendingDisposed |= EndConsumeOneFetchUse(pending);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (pendingDisposed)
                            {
                                break;
                            }

                            RecordIterationStatus filterIterationStatus = GetConsumeOneDeliveryStatus(pending.TopicPartition);
                            if (filterIterationStatus != RecordIterationStatus.Continue)
                            {
                                bool pausedDuringDelivery = filterIterationStatus == RecordIterationStatus.Paused;
                                pendingRemoved = StopConsumeOneDelivery(pending, pausedDuringDelivery);
                                break;
                            }

                            if (!shouldDeserialize)
                            {
                                TrackConsumedPosition(pending, offset, messageBytes);
                                pending.MarkYieldedProcessed();
                                readingProtocolData = true;
                                if (ShouldYieldAfterFilteredRecord(
                                        timeoutDeadline,
                                        ref recordsUntilPollRefresh,
                                        cancellationToken))
                                {
                                    return false;
                                }

                                continue;
                            }
                        }

                        if (hasTraceListeners)
                        {
                            activity = StartProtectedConsumeOneActivity(
                                pending,
                                pooledHeaders,
                                pooledHeaderCount,
                                offset,
                                isValueNull,
                                out pendingDisposed);

                            if (pendingDisposed)
                            {
                                break;
                            }
                        }

                        // User deserialization begins in this constructor. Its exceptions
                        // must propagate even when their type also occurs in protocol codecs.
                        readingProtocolData = false;
                        BeginConsumeOneFetchUse(pending);
                        if (typeof(TDeserializerMode) == typeof(PreparedDeserializerMode))
                        {
                            if (!TryCreateResultWithPreparedDeserialization<DeserializeKeyMode>(
                                    pending,
                                    offset,
                                    keyData,
                                    isKeyNull,
                                    valueData,
                                    isValueNull,
                                    pooledHeaders,
                                    pooledHeaderCount,
                                    headerRouting,
                                    timestampMs,
                                    timestampType,
                                    pending.CurrentPartitionLeaderEpoch >= 0
                                        ? pending.CurrentPartitionLeaderEpoch
                                        : null,
                                    ref preparedKey,
                                    out result))
                            {
                                pendingDisposed |= EndConsumeOneFetchUse(pending);
                                if (pendingDisposed)
                                {
                                    break;
                                }

                                pending.BufferCurrentForRedelivery();
                                requiresAsyncPreparation = true;
                                if (activity is not null)
                                {
                                    if (preparedKey is null)
                                    {
                                        preparedKey = new PreparedDeserializerKey(pending, offset, activity);
                                    }
                                    else
                                    {
                                        preparedKey.RetainPreparationActivity(activity);
                                    }

                                    activity = null;
                                }

                                return false;
                            }
                        }
                        else
                        {
                            result = CreateConsumeResult<TRecordHeaderMode>(
                                pending,
                                offset,
                                keyData,
                                isKeyNull,
                                valueData,
                                isValueNull,
                                pooledHeaders,
                                pooledHeaderCount,
                                in headerRouting,
                                timestampMs,
                                timestampType);
                        }

                        pendingDisposed |= EndConsumeOneFetchUse(pending);

                        if (pendingDisposed)
                        {
                            break;
                        }

                        RecordIterationStatus iterationStatus = GetConsumeOneDeliveryStatus(pending.TopicPartition);
                        if (iterationStatus != RecordIterationStatus.Continue)
                        {
                            bool pausedDuringDelivery = iterationStatus == RecordIterationStatus.Paused;
                            pendingRemoved = StopConsumeOneDelivery(pending, pausedDuringDelivery);
                            break;
                        }

                        if (hasInterceptors)
                        {
                            BeginConsumeOneFetchUse(pending);
                            runningInterceptor = true;
                            result = ApplyOnConsumeInterceptors(in result);
                            runningInterceptor = false;
                            pendingDisposed |= EndConsumeOneFetchUse(pending);

                            if (pendingDisposed)
                            {
                                break;
                            }

                            iterationStatus = GetConsumeOneDeliveryStatus(pending.TopicPartition);
                            if (iterationStatus != RecordIterationStatus.Continue)
                            {
                                bool pausedDuringDelivery = iterationStatus == RecordIterationStatus.Paused;
                                pendingRemoved = StopConsumeOneDelivery(pending, pausedDuringDelivery);
                                break;
                            }
                        }

                        TrackConsumedPosition(pending, offset, messageBytes);

                        if (rawTrackingEnabled)
                        {
                            _currentRawKey = NormalizeRawRecordBytes(keyData, isKeyNull);
                            _currentRawValue = NormalizeRawRecordBytes(valueData, isValueNull);
                        }

                        return true;
                    }
                    catch (OperationCanceledException) when (readingProtocolData)
                    {
                        throw;
                    }
                    catch (Exception ex) when (readingProtocolData && ProtocolDataErrorClassifier.IsProtocolDataError(ex))
                    {
                        LogRecordParsingError(ex, pending.Topic, pending.PartitionIndex);
                        break;
                    }
                    catch (Exception ex) when (!readingProtocolData)
                    {
                        ThrowAfterDeliveryFailure(
                            pending, offset, runningInterceptor || runningFilter, hasAsyncDeserializers: false, ex);
                        throw;
                    }
                }
            }
            finally
            {
                activity?.Dispose();
            }

            if (pendingDisposed || pendingRemoved)
            {
                continue;
            }

            FlushConsumedPositions(pending);

            if (metricsEnabled && pending.MessageCount > 0)
            {
                EmitFetchMetrics(pending);
            }

            if (_adaptiveFetchSizer is not null)
            {
                ReportAdaptiveProcessingComplete(pending.GetAdaptiveProcessingDuration());
            }

            DequeuePendingFetch().Dispose();
        }

        return false;
    }

    /// <summary>
    /// Asynchronous-deserialization sibling of <see cref="TryConsumeOneFromPendingFetches"/>,
    /// used when an <see cref="IAsyncDeserializer{T}"/> or a cold
    /// <see cref="IAsyncDeserializerPreparer{T}"/> is configured. Keep the drain
    /// bookkeeping (poll contract, fetch-clear checks, rewind, metrics, disposal) in sync with
    /// the synchronous method — the only intended difference is that deserialization is awaited
    /// before the result is constructed, and interceptors therefore run after that await.
    /// Returns null when no record is buffered.
    /// </summary>
    private ValueTask<ConsumeResult<TKey, TValue>?> ConsumeOneFromPendingFetchesAsync(
        PreparedDeserializerKey? preparedKey,
        CancellationToken cancellationToken)
    {
        return _options.RecordFilter is null
            ? ConsumeOneFromPendingFetchesCoreAsync<NoRecordFilterMode>(preparedKey, cancellationToken)
            : ConsumeOneFromPendingFetchesCoreAsync<RecordFilterMode>(preparedKey, cancellationToken);
    }

#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    private async ValueTask<ConsumeResult<TKey, TValue>?> ConsumeOneFromPendingFetchesCoreAsync<TRecordFilterMode>(
        PreparedDeserializerKey? preparedKey,
        CancellationToken cancellationToken)
        where TRecordFilterMode : struct
    {
        bool metricsEnabled = Diagnostics.DekafMetrics.MessagesReceived.Enabled
                             || Diagnostics.DekafMetrics.BytesReceived.Enabled;
        bool hasTraceListeners = Diagnostics.DekafDiagnostics.Source.HasListeners();
        bool hasInterceptors = _interceptors is not null;
        bool rawTrackingEnabled = _rawRecordTrackingEnabled;
        IConsumerRecordFilter? recordFilter = typeof(TRecordFilterMode) == typeof(RecordFilterMode)
            ? _options.RecordFilter
            : null;
        int recordsUntilPollRefresh = PollRefreshRecordInterval;

        // A new consume call proves the record returned by the previous call was processed
        // (poll contract), so everything yielded from the head fetch becomes committable.
        if (_pendingFetches.Count > 0)
        {
            _pendingFetches.Peek().MarkYieldedProcessed();
        }

        while (_pendingFetches.Count > 0)
        {
            if (ClearFetchBufferForPendingCoordinatorRevocations())
            {
                continue;
            }

            PendingFetchData pending = _pendingFetches.Peek();
            // One timestamp per fetch, as in TryConsumeOneFromPendingFetchesCore.
            if (_adaptiveFetchSizer is not null)
            {
                pending.MarkAdaptiveProcessingStarted();
            }

            EagerParsePendingOrRemove(pending);

            // lgtm[cs/missed-using-statement] Activity can be acquired after loop entry and reassigned.
            System.Diagnostics.Activity? activity = null;
            bool pendingDisposed = false;
            bool pendingRemoved = false;
            try
            {
                while (true)
                {
                    bool readingProtocolData = true;
                    long offset = -1L;
                    try
                    {
                        if (!pending.MoveNext())
                        {
                            break;
                        }

                        Record record = pending.CurrentRecord;
                        offset = pending.CurrentBaseOffset + record.OffsetDelta;
                        if (preparedKey is not null && activity is null)
                        {
                            activity = preparedKey.TakePreparationActivity(pending, offset);
                        }

                        long timestampMs = pending.GetRecordTimestamp(record.TimestampDelta);
                        TimestampType timestampType = pending.CurrentTimestampType;
                        // Hoist every record field used below into locals before the await:
                        // `record` references pooled batch storage, and the deserializer or an
                        // interceptor can run user code that Seeks/Assigns and recycles it.
                        ReadOnlyMemory<byte> keyData = record.Key;
                        ReadOnlyMemory<byte> valueData = record.Value;
                        bool isKeyNull = record.IsKeyNull;
                        bool isValueNull = record.IsValueNull;
                        Header[]? pooledHeaders = record.Headers;
                        int pooledHeaderCount = record.HeaderCount;
                        RecordHeaderRoutingLookup headerRouting = record.CreateHeaderRoutingLookup(
                            _recordHeaderRoutingPlan);
                        int messageBytes = (isKeyNull ? 0 : keyData.Length) +
                                           (isValueNull ? 0 : valueData.Length);

                        if (recordFilter is not null)
                        {
                            readingProtocolData = false;
                            var filterContext = new ConsumerRecordFilterContext(
                                pending.Topic,
                                pending.PartitionIndex,
                                offset,
                                timestampMs,
                                timestampType,
                                pending.CurrentPartitionLeaderEpoch >= 0
                                    ? pending.CurrentPartitionLeaderEpoch
                                    : null,
                                keyData,
                                isKeyNull,
                                valueData,
                                isValueNull,
                                pooledHeaders.AsSpan(0, pooledHeaderCount));
                            BeginConsumeOneFetchUse(pending);
                            bool shouldDeserialize = recordFilter.ShouldDeserialize(in filterContext);
                            pendingDisposed |= EndConsumeOneFetchUse(pending);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (pendingDisposed)
                            {
                                break;
                            }

                            RecordIterationStatus filterIterationStatus = GetConsumeOneDeliveryStatus(pending.TopicPartition);
                            if (filterIterationStatus != RecordIterationStatus.Continue)
                            {
                                bool pausedDuringDelivery = filterIterationStatus == RecordIterationStatus.Paused;
                                pendingRemoved = StopConsumeOneDelivery(pending, pausedDuringDelivery);
                                break;
                            }

                            if (!shouldDeserialize)
                            {
                                TrackConsumedPosition(pending, offset, messageBytes);
                                pending.MarkYieldedProcessed();
                                readingProtocolData = true;
                                if (ShouldYieldAfterFilteredRecord(
                                        timeoutDeadline: 0,
                                        ref recordsUntilPollRefresh,
                                        cancellationToken))
                                {
                                    return null;
                                }

                                continue;
                            }
                        }

                        if (hasTraceListeners && activity is null)
                        {
                            activity = StartProtectedConsumeOneActivity(
                                pending,
                                pooledHeaders,
                                pooledHeaderCount,
                                offset,
                                isValueNull,
                                out pendingDisposed);

                            if (pendingDisposed)
                            {
                                break;
                            }
                        }

                        // User deserialization begins in this await. Its exceptions must
                        // propagate even when their type also occurs in protocol codecs.
                        readingProtocolData = false;
                        BeginConsumeOneFetchUse(pending);
                        int? leaderEpoch = pending.CurrentPartitionLeaderEpoch >= 0
                            ? pending.CurrentPartitionLeaderEpoch
                            : null;
                        ConsumeResult<TKey, TValue> result;
                        if (_hasAsyncDeserializers)
                        {
                            result = await CreateResultWithAsyncDeserializationAsync(
                                    pending,
                                    offset,
                                    keyData,
                                    isKeyNull,
                                    valueData,
                                    isValueNull,
                                    pooledHeaders,
                                    pooledHeaderCount,
                                    headerRouting,
                                    timestampMs,
                                    timestampType,
                                    leaderEpoch,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            int keyPreparationAttempts = 0;
                            int valuePreparationAttempts = 0;
                            while (true)
                            {
                                if (TryCreateResultAfterPreparation(
                                        pending,
                                        offset,
                                        keyData,
                                        isKeyNull,
                                        valueData,
                                        isValueNull,
                                        pooledHeaders,
                                        pooledHeaderCount,
                                        in headerRouting,
                                        timestampMs,
                                        timestampType,
                                        leaderEpoch,
                                        ref preparedKey,
                                        out result))
                                {
                                    break;
                                }

                                SerializationComponent component = GetRequiredPreparationComponent(
                                    pending,
                                    offset,
                                    isKeyNull,
                                    preparedKey);
                                ReserveDeserializerPreparationAttempt(
                                    component,
                                    ref keyPreparationAttempts,
                                    ref valuePreparationAttempts);
                                await PrepareRecordDeserializerAsync(
                                        pending,
                                        offset,
                                        keyData,
                                        isKeyNull,
                                        valueData,
                                        isValueNull,
                                        pooledHeaders,
                                        pooledHeaderCount,
                                        timestampMs,
                                        timestampType,
                                        headerRouting,
                                        component,
                                        cancellationToken)
                                    .ConfigureAwait(false);
                            }
                        }

                        pendingDisposed |= EndConsumeOneFetchUse(pending);

                        if (pendingDisposed)
                        {
                            break;
                        }

                        RecordIterationStatus iterationStatus = GetConsumeOneDeliveryStatus(pending.TopicPartition);
                        if (iterationStatus != RecordIterationStatus.Continue)
                        {
                            bool pausedDuringDelivery = iterationStatus == RecordIterationStatus.Paused;
                            pendingRemoved = StopConsumeOneDelivery(pending, pausedDuringDelivery);
                            break;
                        }

                        if (hasInterceptors)
                        {
                            BeginConsumeOneFetchUse(pending);
                            result = ApplyOnConsumeInterceptors(in result);
                            pendingDisposed |= EndConsumeOneFetchUse(pending);

                            if (pendingDisposed)
                            {
                                break;
                            }

                            iterationStatus = GetConsumeOneDeliveryStatus(pending.TopicPartition);
                            if (iterationStatus != RecordIterationStatus.Continue)
                            {
                                bool pausedDuringDelivery = iterationStatus == RecordIterationStatus.Paused;
                                pendingRemoved = StopConsumeOneDelivery(pending, pausedDuringDelivery);
                                break;
                            }
                        }

                        TrackConsumedPosition(pending, offset, messageBytes);

                        if (rawTrackingEnabled)
                        {
                            _currentRawKey = NormalizeRawRecordBytes(keyData, isKeyNull);
                            _currentRawValue = NormalizeRawRecordBytes(valueData, isValueNull);
                        }

                        return result;
                    }
                    catch (OperationCanceledException) when (readingProtocolData)
                    {
                        throw;
                    }
                    catch (Exception ex) when (readingProtocolData && ProtocolDataErrorClassifier.IsProtocolDataError(ex))
                    {
                        LogRecordParsingError(ex, pending.Topic, pending.PartitionIndex);
                        break;
                    }
                    catch (Exception ex) when (!readingProtocolData)
                    {
                        try
                        {
                            SetFetchIdentity(ex, pending);
                            if (!HasPendingFetchClear(pending.TopicPartition))
                            {
                                RewindAfterDeliveryFailure(pending, offset);
                            }
                        }
                        finally
                        {
                            EndConsumeOneFetchUseIfActive(pending);
                        }

                        throw;
                    }
                }
            }
            finally
            {
                activity?.Dispose();
            }

            if (pendingDisposed || pendingRemoved)
            {
                continue;
            }

            FlushConsumedPositions(pending);

            if (metricsEnabled && pending.MessageCount > 0)
            {
                EmitFetchMetrics(pending);
            }

            if (_adaptiveFetchSizer is not null)
            {
                ReportAdaptiveProcessingComplete(pending.GetAdaptiveProcessingDuration());
            }

            DequeuePendingFetch().Dispose();
        }

        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ShouldYieldAfterFilteredRecord(
        long timeoutDeadline,
        ref int recordsUntilPollRefresh,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return (timeoutDeadline != 0 && Stopwatch.GetTimestamp() >= timeoutDeadline)
               || --recordsUntilPollRefresh == 0;
    }

    /// <summary>
    /// Deserializes a record via the configured <see cref="IAsyncDeserializer{T}"/> implementations
    /// (falling back to the synchronous deserializer for a component without one in mixed
    /// configurations) and constructs the result from the pre-deserialized values. Null-ness
    /// semantics mirror the eager ConsumeResult constructor: null keys skip the deserializer,
    /// null values invoke it with empty data and <c>IsNull = true</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowAfterDeliveryFailure(
        PendingFetchData pending,
        long offset,
        bool runningUserCallback,
        bool hasAsyncDeserializers,
        Exception exception)
    {
        try
        {
            if (!runningUserCallback
                && !hasAsyncDeserializers
                && exception is not OperationCanceledException
                && exception is not RecordDeserializationException)
            {
                ref readonly Record record = ref pending.CurrentRecord;
                exception = ConsumeResult<TKey, TValue>.CreateDeserializationException(
                    ConsumeResult<TKey, TValue>.LastDeserializationOrigin,
                    pending.Topic,
                    pending.PartitionIndex,
                    offset,
                    pending.GetRecordTimestamp(record.TimestampDelta),
                    pending.CurrentTimestampType,
                    record.Key,
                    record.IsKeyNull,
                    record.Value,
                    record.IsValueNull,
                    headers: null,
                    record.Headers,
                    record.HeaderCount,
                    exception);
            }

            SetFetchIdentity(exception, pending);
            if (!HasPendingFetchClear(pending.TopicPartition))
            {
                RewindAfterDeliveryFailure(pending, offset);
            }
        }
        finally
        {
            EndConsumeOneFetchUseIfActive(pending);
        }

        ExceptionDispatchInfo.Capture(exception).Throw();
    }

    /// <summary>
    /// Records the fetch a rejected record came from, before the rewind releases that fetch, so the
    /// hosted service can decide whether the member still owns the record.
    /// </summary>
    private static void SetFetchIdentity(Exception exception, PendingFetchData pending)
    {
        if (exception is RecordDeserializationException deserializationException)
        {
            deserializationException.FetchGeneration = pending.HeaderGeneration;
            deserializationException.LeaderEpoch = pending.CurrentPartitionLeaderEpoch >= 0
                ? pending.CurrentPartitionLeaderEpoch
                : null;
        }
    }

    private bool TryCreateResultAfterPreparation(
        PendingFetchData pending,
        long offset,
        ReadOnlyMemory<byte> keyData,
        bool isKeyNull,
        ReadOnlyMemory<byte> valueData,
        bool isValueNull,
        Header[]? pooledHeaders,
        int pooledHeaderCount,
        in RecordHeaderRoutingLookup headerRouting,
        long timestampMs,
        TimestampType timestampType,
        int? leaderEpoch,
        ref PreparedDeserializerKey? preparedKey,
        out ConsumeResult<TKey, TValue> result)
    {
        if (preparedKey?.Matches(pending, offset) == true)
        {
            return TryCreateResultWithPreparedDeserialization<RetainedKeyMode>(
                pending,
                offset,
                keyData,
                isKeyNull,
                valueData,
                isValueNull,
                pooledHeaders,
                pooledHeaderCount,
                in headerRouting,
                timestampMs,
                timestampType,
                leaderEpoch,
                ref preparedKey,
                out result);
        }

        return TryCreateResultWithPreparedDeserialization<DeserializeKeyMode>(
            pending,
            offset,
            keyData,
            isKeyNull,
            valueData,
            isValueNull,
            pooledHeaders,
            pooledHeaderCount,
            in headerRouting,
            timestampMs,
            timestampType,
            leaderEpoch,
            ref preparedKey,
            out result);
    }

    private bool TryCreateResultWithPreparedDeserialization<TPreparedKeyMode>(
        PendingFetchData pending,
        long offset,
        ReadOnlyMemory<byte> keyData,
        bool isKeyNull,
        ReadOnlyMemory<byte> valueData,
        bool isValueNull,
        Header[]? pooledHeaders,
        int pooledHeaderCount,
        in RecordHeaderRoutingLookup headerRouting,
        long timestampMs,
        TimestampType timestampType,
        int? leaderEpoch,
        ref PreparedDeserializerKey? preparedKey,
        out ConsumeResult<TKey, TValue> result)
        where TPreparedKeyMode : struct
    {
        string topic = pending.Topic;
        Headers? materializedHeaders = _recordHeaderDeserializationHeaders;
        if (materializedHeaders is not null)
        {
            headerRouting.CopyTo(materializedHeaders);
        }

        TKey? key = default;
        if (!isKeyNull)
        {
            if (typeof(TPreparedKeyMode) == typeof(RetainedKeyMode))
            {
                key = preparedKey!.Value;
            }
            else
            {
                var keyContext = new SerializationContext
                {
                    Topic = topic,
                    Component = SerializationComponent.Key,
                    Headers = headerRouting.KeyRequiresMaterializedHeaders
                        ? materializedHeaders
                        : null,
                    KeyData = ReadOnlyMemory<byte>.Empty,
                    IsNull = false
                };
                try
                {
                    if (_keyDeserializerPreparer is { } keyPreparer)
                    {
                        if (!TryDeserializePrepared(
                                keyPreparer,
                                keyData,
                                keyContext,
                                in headerRouting,
                                out key))
                        {
                            result = default!;
                            return false;
                        }
                    }
                    else
                    {
                        key = RecordHeaderDeserializer.Deserialize(
                            _keyDeserializer,
                            keyData,
                            keyContext,
                            in headerRouting);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw ConsumeResult<TKey, TValue>.CreateDeserializationException(
                        DeserializationExceptionOrigin.Key,
                        topic,
                        pending.PartitionIndex,
                        offset,
                        timestampMs,
                        timestampType,
                        keyData,
                        isKeyNull,
                        valueData,
                        isValueNull,
                        headers: null,
                        pooledHeaders,
                        pooledHeaderCount,
                        ex);
                }
            }
        }

        var valueContext = new SerializationContext
        {
            Topic = topic,
            Component = SerializationComponent.Value,
            Headers = headerRouting.ValueRequiresMaterializedHeaders
                ? materializedHeaders
                : null,
            KeyData = SerializationContext.NormalizeKeyData(keyData, isKeyNull),
            IsNull = isValueNull
        };
        ReadOnlyMemory<byte> valueBytes = isValueNull ? ReadOnlyMemory<byte>.Empty : valueData;
        TValue value;
        try
        {
            if (_valueDeserializerPreparer is { } valuePreparer)
            {
                if (!TryDeserializePrepared(
                        valuePreparer,
                        valueBytes,
                        valueContext,
                        in headerRouting,
                        out value))
                {
                    if (!isKeyNull && typeof(TPreparedKeyMode) == typeof(DeserializeKeyMode))
                    {
                        preparedKey = new PreparedDeserializerKey(pending, offset, key);
                    }

                    result = default!;
                    return false;
                }
            }
            else
            {
                value = RecordHeaderDeserializer.Deserialize(
                    _valueDeserializer,
                    valueBytes,
                    valueContext,
                    in headerRouting);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ConsumeResult<TKey, TValue>.CreateDeserializationException(
                DeserializationExceptionOrigin.Value,
                topic,
                pending.PartitionIndex,
                offset,
                timestampMs,
                timestampType,
                keyData,
                isKeyNull,
                valueData,
                isValueNull,
                headers: null,
                pooledHeaders,
                pooledHeaderCount,
                ex);
        }

        result = new ConsumeResult<TKey, TValue>(
            topic,
            pending.PartitionIndex,
            offset,
            key,
            value,
            pooledHeaders,
            pooledHeaderCount,
            pending,
            timestampMs,
            timestampType,
            leaderEpoch,
            isKeyNull);
        return true;
    }

    private SerializationComponent GetRequiredPreparationComponent(
        PendingFetchData pending,
        long offset,
        bool isKeyNull,
        PreparedDeserializerKey? preparedKey)
    {
        return preparedKey?.Matches(pending, offset) == true || isKeyNull || _keyDeserializerPreparer is null
            ? SerializationComponent.Value
            : SerializationComponent.Key;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryDeserializePrepared<T>(
        IAsyncDeserializerPreparer<T> preparer,
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        in RecordHeaderRoutingLookup headers,
        out T value)
    {
        return preparer is IRecordHeaderAsyncDeserializerPreparer<T> headerPreparer
            ? headerPreparer.TryDeserialize(data, context, in headers, out value)
            : preparer.TryDeserialize(data, context, out value);
    }

    private static ValueTask PrepareDeserializerAsync<T>(
        IAsyncDeserializerPreparer<T> preparer,
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        RecordHeaderRoutingLookup headers,
        CancellationToken cancellationToken)
    {
        return preparer is IRecordHeaderAsyncDeserializerPreparer<T> headerPreparer
            ? headerPreparer.PrepareAsync(data, context, headers, cancellationToken)
            : preparer.PrepareAsync(data, context, cancellationToken);
    }

    private static void ReserveDeserializerPreparationAttempt(
        SerializationComponent component,
        ref int keyPreparationAttempts,
        ref int valuePreparationAttempts)
    {
        ref int attempts = ref (component == SerializationComponent.Key
            ? ref keyPreparationAttempts
            : ref valuePreparationAttempts);
        if (attempts >= MaxDeserializerPreparationAttemptsPerComponent)
        {
            throw new InvalidOperationException(
                "Deserializer remained unprepared after PrepareAsync completed.");
        }

        attempts++;
    }

    private async ValueTask PrepareRecordDeserializerAsync(
        PendingFetchData pending,
        long offset,
        ReadOnlyMemory<byte> keyData,
        bool isKeyNull,
        ReadOnlyMemory<byte> valueData,
        bool isValueNull,
        Header[]? pooledHeaders,
        int pooledHeaderCount,
        long timestampMs,
        TimestampType timestampType,
        RecordHeaderRoutingLookup headerRouting,
        SerializationComponent component,
        CancellationToken cancellationToken)
    {
        if (component == SerializationComponent.Key)
        {
            IAsyncDeserializerPreparer<TKey> keyPreparer = _keyDeserializerPreparer
                ?? throw new InvalidOperationException("Key deserializer does not support preparation.");
            var keyContext = new SerializationContext
            {
                Topic = pending.Topic,
                Component = SerializationComponent.Key,
                KeyData = ReadOnlyMemory<byte>.Empty,
                IsNull = false
            };
            try
            {
                await PrepareDeserializerAsync(
                        keyPreparer,
                        keyData,
                        keyContext,
                        headerRouting,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw ConsumeResult<TKey, TValue>.CreateDeserializationException(
                    DeserializationExceptionOrigin.Key,
                    pending.Topic,
                    pending.PartitionIndex,
                    offset,
                    timestampMs,
                    timestampType,
                    keyData,
                    isKeyNull,
                    valueData,
                    isValueNull,
                    headers: null,
                    pooledHeaders,
                    pooledHeaderCount,
                    ex);
            }

            return;
        }

        IAsyncDeserializerPreparer<TValue> valuePreparer = _valueDeserializerPreparer
            ?? throw new InvalidOperationException("Value deserializer does not support preparation.");

        var valueContext = new SerializationContext
        {
            Topic = pending.Topic,
            Component = SerializationComponent.Value,
            KeyData = SerializationContext.NormalizeKeyData(keyData, isKeyNull),
            IsNull = isValueNull
        };
        try
        {
            await PrepareDeserializerAsync(
                    valuePreparer,
                    isValueNull ? ReadOnlyMemory<byte>.Empty : valueData,
                    valueContext,
                    headerRouting,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw ConsumeResult<TKey, TValue>.CreateDeserializationException(
                DeserializationExceptionOrigin.Value,
                pending.Topic,
                pending.PartitionIndex,
                offset,
                timestampMs,
                timestampType,
                keyData,
                isKeyNull,
                valueData,
                isValueNull,
                headers: null,
                pooledHeaders,
                pooledHeaderCount,
                ex);
        }
    }

#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    private async ValueTask<ConsumeResult<TKey, TValue>> CreateResultWithAsyncDeserializationAsync(
        PendingFetchData pending,
        long offset,
        ReadOnlyMemory<byte> keyData,
        bool isKeyNull,
        ReadOnlyMemory<byte> valueData,
        bool isValueNull,
        Header[]? pooledHeaders,
        int pooledHeaderCount,
        RecordHeaderRoutingLookup headerRouting,
        long timestampMs,
        TimestampType timestampType,
        int? leaderEpoch,
        CancellationToken cancellationToken)
    {
        string topic = pending.Topic;
        int partition = pending.PartitionIndex;
        bool keyUsesRecordHeaders = _asyncKeyDeserializer is not null
            ? _asyncKeyUsesRecordHeaders
            : headerRouting.KeyRequiresMaterializedHeaders;
        bool valueUsesRecordHeaders = _asyncValueDeserializer is not null
            ? _asyncValueUsesRecordHeaders
            : headerRouting.ValueRequiresMaterializedHeaders;
        Headers? materializedHeaders = keyUsesRecordHeaders || valueUsesRecordHeaders
            ? _asyncDeserializationHeaders!
            : null;
        if (materializedHeaders is not null)
        {
            headerRouting.CopyTo(materializedHeaders);
        }

        TKey? key = default;
        if (!isKeyNull)
        {
            var keyContext = new SerializationContext
            {
                Topic = topic,
                Component = SerializationComponent.Key,
                Headers = keyUsesRecordHeaders ? materializedHeaders : null,
                KeyData = ReadOnlyMemory<byte>.Empty,
                IsNull = false
            };
            try
            {
                if (_asyncKeyDeserializer is not null)
                {
                    key = await _asyncKeyDeserializer.DeserializeAsync(
                            keyData,
                            keyContext,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                else if (_keyDeserializerPreparer is { } keyPreparer)
                {
                    for (int preparationAttempt = 0;
                         !TryDeserializePrepared(
                            keyPreparer,
                            keyData,
                            keyContext,
                            in headerRouting,
                            out key);
                         preparationAttempt++)
                    {
                        if (preparationAttempt >= 2)
                        {
                            throw new InvalidOperationException(
                                "Deserializer remained unprepared after PrepareAsync completed.");
                        }

                        await PrepareDeserializerAsync(
                                keyPreparer,
                                keyData,
                                keyContext,
                                headerRouting,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    key = RecordHeaderDeserializer.Deserialize(
                        _keyDeserializer,
                        keyData,
                        keyContext,
                        in headerRouting);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new RecordDeserializationException(
                    DeserializationExceptionOrigin.Key,
                    new TopicPartition(topic, partition),
                    offset,
                    timestampMs,
                    timestampType,
                    keyData,
                    isKeyNull,
                    valueData,
                    isValueNull,
                    pooledHeaders,
                    pooledHeaderCount,
                    ex);
            }
        }

        var valueContext = new SerializationContext
        {
            Topic = topic,
            Component = SerializationComponent.Value,
            Headers = valueUsesRecordHeaders ? materializedHeaders : null,
            KeyData = SerializationContext.NormalizeKeyData(keyData, isKeyNull),
            IsNull = isValueNull
        };
        ReadOnlyMemory<byte> valueBytes = isValueNull ? ReadOnlyMemory<byte>.Empty : valueData;
        TValue value;
        try
        {
            if (_asyncValueDeserializer is not null)
            {
                value = await _asyncValueDeserializer.DeserializeAsync(
                        valueBytes,
                        valueContext,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (_valueDeserializerPreparer is { } valuePreparer)
            {
                for (int preparationAttempt = 0;
                     !TryDeserializePrepared(
                        valuePreparer,
                        valueBytes,
                        valueContext,
                        in headerRouting,
                        out value);
                     preparationAttempt++)
                {
                    if (preparationAttempt >= 2)
                    {
                        throw new InvalidOperationException(
                            "Deserializer remained unprepared after PrepareAsync completed.");
                    }

                    await PrepareDeserializerAsync(
                            valuePreparer,
                            valueBytes,
                            valueContext,
                            headerRouting,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                value = RecordHeaderDeserializer.Deserialize(
                    _valueDeserializer,
                    valueBytes,
                    valueContext,
                    in headerRouting);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new RecordDeserializationException(
                DeserializationExceptionOrigin.Value,
                new TopicPartition(topic, partition),
                offset,
                timestampMs,
                timestampType,
                keyData,
                isKeyNull,
                valueData,
                isValueNull,
                pooledHeaders,
                pooledHeaderCount,
                ex);
        }

        return new ConsumeResult<TKey, TValue>(
            topic,
            partition,
            offset,
            key,
            value,
            pooledHeaders,
            pooledHeaderCount,
            pending,
            timestampMs,
            timestampType,
            leaderEpoch,
            isKeyNull);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private System.Diagnostics.Activity? StartProtectedConsumeOneActivity(
        PendingFetchData pending,
        Header[]? pooledHeaders,
        int pooledHeaderCount,
        long offset,
        bool isValueNull,
        out bool pendingDisposed)
    {
        BeginConsumeOneFetchUse(pending);
        try
        {
            return StartConsumeActivity(
                pending,
                pooledHeaders.AsSpan(0, pooledHeaderCount),
                offset,
                isValueNull,
                isProcessSpan: false);
        }
        finally
        {
            pendingDisposed = EndConsumeOneFetchUse(pending);
        }
    }

    /// <summary>
    /// Discards records following a deserializer or consume-interceptor failure and resumes
    /// the partition at the failed record. Otherwise a later consume could prove a higher
    /// offset from the same fetch and commit past the record that was never delivered.
    /// </summary>
    private void RewindAfterDeliveryFailure(PendingFetchData pending, long failedOffset)
    {
        TopicPartition partition = pending.TopicPartition;

        // Keep fetch invalidation and the replacement position atomic with background
        // prefetch publication, matching Seek's ordering guarantee.
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            // Preserve the successfully processed prefix before disposing this fetch.
            FlushConsumedPositions(pending);
            // Before the clear moves the epoch, as in SeekLocked.
            SetFetchPosition(partition, failedOffset);
            ClearFetchBufferForRewindLocked([partition]);
            _positions[partition] = failedOffset;
            _eofEmitted.TryRemove(partition, out _);
        }
    }

    public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        ConsumerCoordinator coordinator = GetCommitCoordinator();
        using var apiTimeout = new ApiTimeoutScope(_options.DefaultApiTimeoutMs, cancellationToken);
        try
        {
            // The partitions the consumer gave up when it ended its group membership (cleared at
            // once, e.g. from OnPartitionsRevoked of the leave): commit what they held then,
            // under the membership that is leaving.
            try
            {
                await CommitDepartingOffsetsAsync(
                        vouched: true,
                        partitions: null,
                        retryUntilApiTimeout: true,
                        apiTimeout.Token)
                    .ConfigureAwait(false);
            }
            catch (GroupException ex) when (!coordinator.IsInsideRebalanceCallback
                && ex.ErrorCode is ErrorCode.UnknownMemberId or ErrorCode.FencedMemberEpoch or ErrorCode.StaleMemberEpoch)
            {
                // The leave ended the membership while this commit was in flight. The same as when
                // it ends just before: the departing offsets are dropped, and they must not fail the
                // commit of the manual assignment below.
            }

            // From a revoke callback of the leave: the departing offsets are all it commits. The
            // consumer's live offsets belong to its manual assignment, committed by commits made
            // outside the callback, after the leave, without the departing member's identity.
            if (coordinator.IsInsideLeaveRevocation)
            {
                // The leave stopped waiting for this callback and completed: its offsets were
                // discarded with the membership, whose partitions may have moved on.
                if (!coordinator.IsLeaveInProgress)
                {
                    LogLeaveCallbackCommitAfterLeave(_options.RebalanceTimeoutMs);
                }

                return;
            }

            // The consumer's own offsets are committed after a leave in progress, without the
            // departing member's identity.
            await coordinator.WaitForLeaveBeforeCommitAsync(apiTimeout.Token).ConfigureAwait(false);

            // Read before staging: offsets staged under a membership that a fence and rejoin
            // replace before the send are rejected rather than sent under the new member's identity.
            int membershipVersion = coordinator.MembershipVersion;
            // A callback can run while the application reads or processes a record: it commits what
            // is stored, and neither touches the fetched records nor vouches for the record in
            // process. The partitions it revokes are not committed here either way (IsOwnedForCommit).
            if (!coordinator.IsInsideRebalanceCallback)
            {
                ApplyPendingCallbackSeeks();
                StageExplicitCommitOffsets();
            }

            await CommitStoredOffsetsAsync(
                    partitions: null,
                    apiTimeout.Token,
                    retryUntilApiTimeout: true,
                    membershipVersion)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (apiTimeout.DefaultTimeoutExpired)
        {
            throw apiTimeout.CreateTimeoutException(nameof(CommitAsync), ex);
        }
    }

    /// <summary>
    /// Close-scope commit: stages offsets already proven processed but not yet flushed
    /// (e.g. mid-fetch ConsumeOne usage) without vouching for the in-doubt last yielded
    /// record the way an explicit <see cref="CommitAsync(CancellationToken)"/> does — the
    /// consumer may be closing precisely because that record's processing failed.
    /// The background auto-commit loop uses a third, narrower scope: already-staged
    /// offsets only, via <see cref="CommitStoredOffsetsAsync(OffsetCommitReason, CancellationToken)"/> directly.
    /// </summary>
    private async ValueTask<bool> CommitProvenOffsetsAsync(CancellationToken cancellationToken)
    {
        ApplyPendingCallbackSeeks();
        if (_pendingFetches.Count > 0)
        {
            FlushConsumedPositions(_pendingFetches.Peek());
        }

        return await CommitStoredOffsetsAsync(OffsetCommitReason.Stop, cancellationToken)
            .ConfigureAwait(false);
    }

    private ValueTask<bool> CommitStoredOffsetsAsync(OffsetCommitReason observedReason, CancellationToken cancellationToken)
    {
        return CommitStoredOffsetsAsync(partitions: null, cancellationToken, observedReason: observedReason);
    }

    /// <param name="observedReason">
    /// The reason reported to the configured <see cref="ConsumerOptions.CommitObserver"/>, or
    /// null for a commit the application requested, which is not observed.
    /// </param>
    private async ValueTask<bool> CommitStoredOffsetsAsync(
        TopicPartitionSet? partitions,
        CancellationToken cancellationToken,
        bool retryUntilApiTimeout = false,
        int? membershipVersion = null,
        OffsetCommitReason? observedReason = null)
    {
        if (_coordinator is null)
        {
            return false;
        }

        // Auto-commit and close commits of the consumer's own offsets run after a leave in
        // progress (see WaitForLeaveBeforeCommitAsync); a revocation's commit does not wait.
        if (membershipVersion is null)
        {
            await _coordinator.WaitForLeaveBeforeCommitAsync(cancellationToken).ConfigureAwait(false);
        }

        TopicPartitionOffset[]? offsetsArray = null;
        int offsetCount;

        // Read before the snapshot: offsets taken under a membership that a fence and rejoin
        // replace before the send are rejected rather than sent under the new member's identity.
        int commitMembershipVersion = membershipVersion ?? _coordinator.MembershipVersion;
        bool pinsOwnershipEpoch = partitions is null && IsGroupManagedSubscription();

        for (int attempt = 1; ; attempt++)
        {
            // Read before ownership is decided and sent with the commit: a revocation completed
            // between the decision and the send changes the member epoch, so the broker rejects
            // the commit instead of applying a revoked partition's offset over its new owner's.
            int? ownershipMemberEpoch = pinsOwnershipEpoch ? _coordinator.GenerationId : null;

            // Commit only offsets that changed since the last successful commit.
            // Snapshot the concurrent dictionary to avoid race conditions during enumeration
            List<StoredOffsetSnapshot> dirtyOffsetsSnapshot;
            if (partitions is null && IsGroupManagedSubscription())
            {
                // Snapshot and decide ownership under the gate assignment sync publishes and cleans
                // up under, so the assignment, positions and ownership starts read are consistent.
                // Commit path only.
                lock (_snapshotStateGate)
                {
                    dirtyOffsetsSnapshot = SnapshotCommittableStoredOffsets(partitions);
                }
            }
            else
            {
                dirtyOffsetsSnapshot = SnapshotCommittableStoredOffsets(partitions);
            }

            offsetCount = dirtyOffsetsSnapshot.Count;
            if (offsetCount == 0)
            {
                return false;
            }

            LogCommitStarted(offsetCount);

            // Rent array from pool to avoid List allocation
            offsetsArray = ArrayPool<TopicPartitionOffset>.Shared.Rent(offsetCount);
            try
            {
                int index = 0;
                long storedRecordCount = 0;
                foreach (StoredOffsetSnapshot stored in dirtyOffsetsSnapshot)
                {
                    offsetsArray[index++] = new TopicPartitionOffset(
                        stored.Partition.Topic,
                        stored.Partition.Partition,
                        stored.Offset,
                        stored.LeaderEpoch);
                    storedRecordCount += stored.UnsettledStoreCount;
                }

                // Create array segment to pass only the used portion
                var offsets = new ArraySegment<TopicPartitionOffset>(offsetsArray, 0, offsetCount);

                try
                {
                    await CommitObservedOffsetsAsync(
                            _coordinator,
                            offsets,
                            observedReason,
                            ReportsStoredRecordCount ? storedRecordCount : 0,
                            retryUntilApiTimeout,
                            commitMembershipVersion,
                            cancellationToken,
                            ownershipMemberEpoch)
                        .ConfigureAwait(false);
                }
                catch (Errors.GroupException ex) when (ownershipMemberEpoch is { } staleEpoch
                                                     && ex.ErrorCode == ErrorCode.StaleMemberEpoch)
                {
                    if (attempt >= MaxOwnershipEpochCommitAttempts)
                    {
                        throw new Errors.GroupException(ErrorCode.StaleMemberEpoch, ex.Message, isRetriable: true)
                        {
                            GroupId = ex.GroupId
                        };
                    }

                    // Decide ownership again under the refreshed epoch.
                    await _coordinator.WaitForCommitMemberEpochRefreshAsync(staleEpoch, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                // Update committed offsets tracking
                foreach (StoredOffsetSnapshot stored in dirtyOffsetsSnapshot)
                {
                    MarkOffsetCommitted(
                        stored.Partition, stored.Ownership, stored.Offset, stored.LeaderEpoch, stored.Slot, stored.StoreCount);
                }

                // Invoke OnCommit interceptors - wrap array as ArraySegment to avoid Span→Array copy
                InvokeOnCommitInterceptors(new ArraySegment<TopicPartitionOffset>(offsetsArray, 0, offsetCount));
            }
            finally
            {
                ArrayPool<TopicPartitionOffset>.Shared.Return(offsetsArray);
            }

            return true;
        }
    }

    // A commit rejected because the member's assignment changed after ownership was decided is
    // decided and sent again, at most this many times in all.
    private const int MaxOwnershipEpochCommitAttempts = 3;

    /// <summary>
    /// Sends a commit the consumer decided on (automatic, revoke or close), wrapped in the
    /// configured <see cref="ConsumerOptions.CommitObserver"/>'s callbacks. Observer failures are
    /// logged and never change the commit or its outcome. A null reason is not observed.
    /// </summary>
    /// <param name="storedRecordCount">
    /// The offsets the application stored that this commit newly covers; zero with automatic
    /// offset storage (see <see cref="ReportsStoredRecordCount"/>).
    /// </param>
    private async ValueTask CommitObservedOffsetsAsync(
        ConsumerCoordinator coordinator,
        IReadOnlyList<TopicPartitionOffset> offsets,
        OffsetCommitReason? reason,
        long storedRecordCount,
        bool retryUntilApiTimeout,
        int membershipVersion,
        CancellationToken cancellationToken,
        int? ownershipMemberEpoch = null)
    {
        if (reason is not { } observedReason || _options.CommitObserver is not { } observer)
        {
            await coordinator.CommitOffsetsAsync(
                    offsets,
                    retryUntilApiTimeout,
                    membershipVersion,
                    cancellationToken,
                    ownershipMemberEpoch)
                .ConfigureAwait(false);
            return;
        }

        // A read-only copy, once per commit: the caller's buffer is pooled, and the observer must
        // not be able to change what gets committed.
        var copy = new TopicPartitionOffset[offsets.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            copy[i] = offsets[i];
        }

        var observation = new OffsetCommitObservation(
            observedReason,
            new System.Collections.ObjectModel.ReadOnlyCollection<TopicPartitionOffset>(copy),
            completedRecordCount: storedRecordCount);

        object? state = null;
        try
        {
            state = observer.OnCommitStarting(observation);
        }
        catch (Exception exception)
        {
            LogCommitObserverFailed(exception);
        }

        try
        {
            await coordinator.CommitOffsetsAsync(
                    offsets,
                    retryUntilApiTimeout,
                    membershipVersion,
                    cancellationToken,
                    ownershipMemberEpoch)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            NotifyCommitObserverCompleted(observer, observation, state, exception);
            throw;
        }

        NotifyCommitObserverCompleted(observer, observation, state, null);
    }

    private void NotifyCommitObserverCompleted(
        IOffsetCommitObserver observer,
        OffsetCommitObservation observation,
        object? state,
        Exception? exception)
    {
        try
        {
            observer.OnCommitCompleted(observation, state, exception);
        }
        catch (Exception observerException)
        {
            LogCommitObserverFailed(observerException);
        }
    }

    private bool IsGroupManagedSubscription()
    {
        return _isGroupManaged;
    }

    /// <summary>
    /// A group-managed consumer commits stored offsets only for partitions it owns, as Java's
    /// <c>commitSync()</c> commits only assigned partitions' positions. Seek and StoreOffset do not
    /// check ownership and run concurrently with assignment sync, so an offset stored for a
    /// partition after sync revoked it (or before sync initialized its new ownership) would
    /// otherwise be committed over the progress of the member that owns it now. An owned
    /// partition has an initialized fetch position; position initialization replaces anything
    /// stored before it. Offsets stored for unowned partitions are skipped. Commit path only.
    /// </summary>
    private List<StoredOffsetSnapshot> SnapshotCommittableStoredOffsets(TopicPartitionSet? partitions)
    {
        // One pass, one ownership evaluation per offset: assignment sync changes fetch positions
        // concurrently, so a second evaluation could disagree with the first.
        bool groupManaged = IsGroupManagedSubscription();
        HashSet<TopicPartition> assignment = _assignmentSnapshot;
        var committable = new List<StoredOffsetSnapshot>();
        foreach ((TopicPartition partition, StoredOffsetSlot? slot) in _storedOffsetSlots)
        {
            if (partitions is not null && !partitions.Contains(partition))
            {
                continue;
            }

            if (!slot.TryReadDirty(
                    out long ownership,
                    out long offset,
                    out int leaderEpoch,
                    out long storeCount,
                    out long unsettledStoreCount))
            {
                continue;
            }

            // Stored under an ended ownership (or while unassigned): it never commits, and the slot
            // is marked clean unless a newer store landed meanwhile.
            if (ownership != GetCurrentStoreOwnership(partition))
            {
                LogStoredOffsetOfUnownedPartitionNotCommitted(partition.Topic, partition.Partition, offset);
                slot.ClearIfUnchanged(ownership, offset, leaderEpoch);
                continue;
            }

            // The revocation commit (explicit partitions) runs while the partitions are still owned.
            bool isOwned = partitions is not null || !groupManaged || IsOwnedForCommit(assignment, partition);
            AfterStoredOffsetOwnershipEvaluatedForTest?.Invoke(this);
            if (!isOwned)
            {
                // Pending revocation or position not initialized yet: stays for later.
                LogStoredOffsetOfUnownedPartitionNotCommitted(partition.Topic, partition.Partition, offset);
                continue;
            }

            committable.Add(new StoredOffsetSnapshot(
                partition, ownership, offset, leaderEpoch, slot, storeCount, unsettledStoreCount));
        }

        return committable;
    }

    private readonly record struct StoredOffsetSnapshot(
        TopicPartition Partition,
        long Ownership,
        long Offset,
        int LeaderEpoch,
        StoredOffsetSlot Slot,
        long StoreCount,
        long UnsettledStoreCount);

    /// <summary>
    /// Whether observed commits report how many offsets the application stored. With automatic
    /// offset storage the consumer stores offsets itself, by default per fetch rather than per
    /// record, so its stores count nothing an application could use and the observed count stays zero.
    /// </summary>
    private bool ReportsStoredRecordCount => !_options.EnableAutoOffsetStore;

    // A partition whose revocation awaits sync is committed by the revocation commit only, which
    // passes its partitions explicitly: a later commit could follow it with an offset stored
    // after the revocation, over the progress of the partition's next owner.
    private bool IsOwnedForCommit(HashSet<TopicPartition> assignment, TopicPartition partition)
    {
        return assignment.Contains(partition)
            && _fetchPositions.ContainsKey(partition)
            && !IsRevocationPending(partition);
    }

    private async ValueTask CommitRevokedOffsetsAsync(
        IReadOnlyList<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        if (_options.OffsetCommitMode != OffsetCommitMode.Auto)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.RebalanceTimeoutMs);

        await CommitRevokedOffsetsWithTimeoutAsync(partitions, cancellationToken, timeout.Token)
            .ConfigureAwait(false);
    }

    private async ValueTask CommitRevokedOffsetsWithTimeoutAsync(
        IReadOnlyList<TopicPartition> partitions,
        CancellationToken cancellationToken,
        CancellationToken commitCancellationToken)
    {
        try
        {
            // Partitions the consumer cleared when the application ended its group membership
            // (this is the leave's revocation, or one a heartbeat published before it): commit
            // the processed offsets they held then.
            bool committed = await CommitDepartingOffsetsAsync(
                    vouched: false,
                    partitions,
                    retryUntilApiTimeout: false,
                    commitCancellationToken,
                    OffsetCommitReason.Revoke)
                .ConfigureAwait(false);

            // During a leave the departing offsets are all this membership has to commit: the
            // live stored offsets now belong to the consumer's manual assignment (which may
            // retain these partitions) and must not be sent under the departing member.
            if (GetCommitCoordinator().IsLeaveInProgress)
            {
                if (committed)
                {
                    LogCommittedRevokedOffsets();
                }

                return;
            }

            // The revoked membership's own commit: it never waits for a leave (the version is
            // passed), and is rejected if that membership has ended.
            var revoked = partitions.ToHashSet();
            if (await CommitStoredOffsetsAsync(
                        revoked,
                        commitCancellationToken,
                        membershipVersion: GetCommitCoordinator().MembershipVersion,
                        observedReason: OffsetCommitReason.Revoke)
                    .ConfigureAwait(false)
                || committed)
            {
                LogCommittedRevokedOffsets();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogCommitRevokedOffsetsTimedOut(_options.RebalanceTimeoutMs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogCommitRevokedOffsetsFailed(ex);
        }
    }

    public async ValueTask CommitAsync(IEnumerable<TopicPartitionOffset> offsets, CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        ConsumerCoordinator coordinator = GetCommitCoordinator();
        using var apiTimeout = new ApiTimeoutScope(_options.DefaultApiTimeoutMs, cancellationToken);
        (StoredOffsetSlot? Slot, long StoreCount)[]? coveredStoreCounts = null;
        try
        {
            // From a revoke callback the leave stopped waiting for: the membership these offsets
            // belong to has ended and its partitions may already be another member's.
            if (coordinator.IsInsideLeaveRevocation && !coordinator.IsLeaveInProgress)
            {
                LogLeaveCallbackCommitAfterLeave(_options.RebalanceTimeoutMs);
                return;
            }

            // After a leave in progress (a switch to manual assignment): these offsets are not the
            // departing member's to commit, and its identity is about to be reset.
            await coordinator.WaitForLeaveBeforeCommitAsync(apiTimeout.Token).ConfigureAwait(false);

            // Read before the offsets are enumerated: offsets produced under a membership that a
            // fence and rejoin replace before the send are rejected rather than sent under the new
            // member's identity.
            int membershipVersion = coordinator.MembershipVersion;

            // Materialize to list to allow iteration for both commit tracking and interceptors
            IReadOnlyList<TopicPartitionOffset> offsetsList = offsets as IReadOnlyList<TopicPartitionOffset> ?? offsets.ToArray();
            TopicPartitionOffsetValidator.Validate(offsetsList, nameof(offsets));

            // Read before the send: a store made while the commit is in flight stays counted.
            coveredStoreCounts = SnapshotCoveredStoreCounts(offsetsList);

            await coordinator.CommitOffsetsAsync(offsetsList, retryUntilApiTimeout: true, membershipVersion, apiTimeout.Token)
                .ConfigureAwait(false);

            for (int i = 0; i < offsetsList.Count; i++)
            {
                TopicPartitionOffset offset = offsetsList[i];
                var partition = new TopicPartition(offset.Topic, offset.Partition);
                (StoredOffsetSlot? countedSlot, long storeCount) = coveredStoreCounts is null ? (null, -1) : coveredStoreCounts[i];
                MarkOffsetCommitted(
                    partition,
                    GetCurrentStoreOwnership(partition),
                    offset.Offset,
                    offset.LeaderEpoch,
                    countedSlot,
                    storeCount);
            }

            // Invoke OnCommit interceptors
            InvokeOnCommitInterceptors(offsetsList);
        }
        catch (OperationCanceledException ex) when (apiTimeout.DefaultTimeoutExpired)
        {
            throw apiTimeout.CreateTimeoutException(nameof(CommitAsync), ex);
        }
        finally
        {
            ReturnCoveredStoreCounts(coveredStoreCounts);
        }
    }

    private ConsumerCoordinator GetCommitCoordinator()
    {
        return _coordinator
        ?? throw new InvalidOperationException(
            "Offset commits require a consumer group. Configure one with ConsumerBuilder.WithGroupId(...).");
    }

    /// <summary>
    /// Explicit commit staging: the caller vouches for everything yielded so far, including
    /// a record still being processed.
    /// </summary>
    private void StageExplicitCommitOffsets()
    {
        ProveBufferedBatch(includePreviousStreams: true);
        FlushActiveConsumedPosition();
        FlushPausedConsumedPositions();
    }

    public void StoreOffset(ConsumeResult<TKey, TValue> result)
    {
        if (result.IsPartitionEof)
        {
            return;
        }

        var partition = new TopicPartition(result.Topic, result.Partition);
        long ownership = 0;
        if (IsGroupManagedSubscription() && _coordinator is { } coordinator)
        {
            // The store is tagged with the ownership the check found the record in: if a rebalance
            // ends that ownership before the write lands, it can never be committed.
            long fetchGeneration = result.ResolveFetchGeneration(out long fetchOwnershipStart);
            if (fetchOwnershipStart != 0 && IsFetchedUnderCurrentSynchronizedOwnership(coordinator, fetchGeneration))
            {
                ownership = fetchOwnershipStart;
            }
            else if (!TryGetOwnershipForStore(partition, fetchGeneration, out ownership))
            {
                LogStoredOffsetOfEndedOwnershipIgnored(partition.Topic, partition.Partition, result.Offset);
                return;
            }

            AfterStoreOffsetOwnershipCheckedForTest?.Invoke(this);
        }

        StoreOffsetCore(partition, ownership, checked(result.Offset + 1), result.LeaderEpoch ?? -1);
    }

    /// <summary>
    /// The ownership a record that the fast path could not decide belongs to, when it is Owned:
    /// one lookup of the partition's ownership start.
    /// </summary>
    private bool TryGetOwnershipForStore(TopicPartition partition, long fetchGeneration, out long ownership)
    {
        return _ownershipStartGenerations.TryGetValue(partition, out ownership)
           && (fetchGeneration == 0 || fetchGeneration >= ownership)
           && !IsRevocationPending(partition);
    }

    /// <summary>
    /// Steady-state fast path of the ownership check (four volatile reads): no revocation is
    /// pending, the record was fetched after the latest ownership start, end or revocation, so its
    /// partition is still assigned under the same ownership, and the coordinator has changed
    /// nothing since the last assignment sync.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsFetchedUnderCurrentSynchronizedOwnership(ConsumerCoordinator coordinator, long fetchGeneration)
    {
        return fetchGeneration != 0
            && ReferenceEquals(_pendingRevocations, s_noPendingRevocations)
            && fetchGeneration > PendingFetchData.ReadGeneration(ref _latestOwnershipChangeFetchGeneration)
            && coordinator.AssignmentVersion == Volatile.Read(ref _lastCoordinatorAssignmentVersion);
    }

    RecordOwnership IConsumerRecordOwnership<TKey, TValue>.RewindIfOwned(
        in ConsumeResult<TKey, TValue> result,
        TopicPartitionOffset rewindTo,
        bool whileRevocationPending)
    {
        var partition = new TopicPartition(result.Topic, result.Partition);
        // Decided and applied under the gate assignment sync publishes and cleans up under: an
        // ownership change cannot fall between the check and the pause and seek. Failure paths only.
        lock (_snapshotStateGate)
        {
            RecordOwnership ownership = GetRecordOwnership(partition, result.ResolveFetchGeneration());
            if (ownership == RecordOwnership.Ended
                || ownership == RecordOwnership.RevocationPending && !whileRevocationPending)
            {
                return ownership;
            }

            Pause(partition);
            Seek(rewindTo);
            return ownership;
        }
    }

    RecordOwnership IConsumerRecordOwnership<TKey, TValue>.SkipIfOwned(in ConsumeResult<TKey, TValue> result)
    {
        var partition = new TopicPartition(result.Topic, result.Partition);
        // The same gate as RewindIfOwned: an ownership change cannot fall between check and seek.
        lock (_snapshotStateGate)
        {
            RecordOwnership ownership = GetRecordOwnership(partition, result.ResolveFetchGeneration());
            if (ownership != RecordOwnership.Owned)
            {
                return ownership;
            }

            // The lock Seek takes: a concurrent seek is seen here or applied after this one.
            lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
            {
                // The failed delivery left the position at the record.
                if (_positions.TryGetValue(partition, out long position) && position == result.Offset)
                {
                    var next = new TopicPartitionOffset(
                        result.Topic, result.Partition, checked(result.Offset + 1), result.LeaderEpoch ?? -1);
                    Seek(next);
                    // The seek stages the offset itself unless the application stores every offset.
                    if (!_options.EnableAutoOffsetStore && _coordinator is not null)
                    {
                        StoreOffsetCore(partition, next.Offset, next.LeaderEpoch);
                    }
                }
            }

            return ownership;
        }
    }

    RecordOwnership IConsumerRecordOwnership<TKey, TValue>.GetRecordOwnership(in ConsumeResult<TKey, TValue> result)
    {
        long fetchGeneration = result.ResolveFetchGeneration();
        if (_coordinator is { } coordinator
            && IsFetchedUnderCurrentSynchronizedOwnership(coordinator, fetchGeneration))
        {
            return RecordOwnership.Owned;
        }

        return GetRecordOwnership(new TopicPartition(result.Topic, result.Partition), fetchGeneration);
    }

    /// <summary>
    /// Ownership of a delivered record. <list type="bullet">
    /// <item>Ended: the partition is unassigned, or the record was fetched before the partition's
    /// current ownership began (revoked or lost and assigned again, ABA). A record with fetch
    /// generation 0 was not delivered from a fetch (a constructed result); only the assignment
    /// decides for it.</item>
    /// <item>RevocationPending: the coordinator revoked or lost the partition (published before
    /// any revocation callback runs), and no assignment sync that drained that revocation has
    /// started the partition's next ownership or removed it yet. This holds while the coordinator
    /// already assigned the partition again and its revocation queue was drained.</item>
    /// </list>
    /// </summary>
    private RecordOwnership GetRecordOwnership(TopicPartition partition, long fetchGeneration)
    {
        // Absent when unassigned.
        if (!_ownershipStartGenerations.TryGetValue(partition, out long ownershipStart)
            || fetchGeneration != 0 && fetchGeneration < ownershipStart)
        {
            return RecordOwnership.Ended;
        }

        return IsRevocationPending(partition)
            ? RecordOwnership.RevocationPending
            : RecordOwnership.Owned;
    }

    private bool IsRevocationPending(TopicPartition partition)
    {
        return _pendingRevocations.ContainsKey(partition);
    }

    /// <summary>
    /// R: the coordinator published a revocation or loss of these partitions with
    /// <paramref name="generation"/>, before any revocation callback runs and before it enqueues
    /// the revocation for assignment sync.
    /// </summary>
    private void RecordCoordinatorRevocation(IReadOnlyList<TopicPartition> partitions, long generation)
    {
        // Rebalance path only: one copy of the (small) pending map per revocation.
        lock (_pendingRevocationsLock)
        {
            var pending = new Dictionary<TopicPartition, long>(_pendingRevocations);
            foreach (TopicPartition partition in partitions)
            {
                // Raised, never lowered: a concurrent later revocation wins.
                if (!pending.TryGetValue(partition, out long current) || current < generation)
                {
                    pending[partition] = generation;
                }
            }

            // Before the map: records fetched before this R stop taking the fast path no later.
            WriteLatestOwnershipChange(generation);
            BeforePendingRevocationsPublishedForTest?.Invoke(this);
            _pendingRevocations = pending;
        }
    }

    /// <summary>S: records fetched before <paramref name="generation"/> belong to an earlier ownership.</summary>
    private void StartOwnership(TopicPartition partition, long generation)
    {
        _ownershipStartGenerations[partition] = generation;
        _partitionFetchStates.GetOrAdd(partition, static _ => new PartitionFetchState());
        WriteLatestOwnershipChange(generation);
    }

    private void EndOwnership(TopicPartition partition, long generation)
    {
        _ownershipStartGenerations.TryRemove(partition, out _);
        _partitionFetchStates.TryRemove(partition, out _);
        WriteLatestOwnershipChange(generation);
    }

    /// <summary>
    /// The sync publication applied these drained revocations: forgets each pending revocation
    /// whose generation is not after the drained entry's. A later revocation stays pending.
    /// </summary>
    private void ForgetDrainedRevocations(IReadOnlyDictionary<TopicPartition, long> drained)
    {
        lock (_pendingRevocationsLock)
        {
            Dictionary<TopicPartition, long>? remaining = null;
            foreach ((TopicPartition partition, long drainedGeneration) in drained)
            {
                if (_pendingRevocations.TryGetValue(partition, out long pending) && pending <= drainedGeneration)
                {
                    (remaining ??= new Dictionary<TopicPartition, long>(_pendingRevocations)).Remove(partition);
                }
            }

            if (remaining is not null)
            {
                _pendingRevocations = remaining.Count == 0 ? s_noPendingRevocations : remaining;
            }
        }
    }

    private void WriteLatestOwnershipChange(long generation)
    {
        // Only moves forward: concurrent writers (sync, revocation hook) never lower it.
        long current = PendingFetchData.ReadGeneration(ref _latestOwnershipChangeFetchGeneration);
        while (current < generation)
        {
            long observed = Interlocked.CompareExchange(ref _latestOwnershipChangeFetchGeneration, generation, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }

    public void StoreOffset(TopicPartitionOffset offset)
    {
        TopicPartitionOffsetValidator.Validate(offset, nameof(offset));
        StoreOffsetCore(new TopicPartition(offset.Topic, offset.Partition), offset.Offset, offset.LeaderEpoch);
    }

    public void StoreOffsets<TOffsets>(TOffsets offsets)
        where TOffsets : IReadOnlyList<TopicPartitionOffset>
    {
        if (offsets is null)
        {
            throw new ArgumentNullException(nameof(offsets));
        }

        int count = offsets.Count;
        for (int index = 0; index < count; index++)
        {
            TopicPartitionOffsetValidator.Validate(offsets[index], nameof(offsets));
        }

        for (int index = 0; index < count; index++)
        {
            TopicPartitionOffset offset = offsets[index];
            StoreOffsetCore(new TopicPartition(offset.Topic, offset.Partition), offset.Offset, offset.LeaderEpoch);
        }
    }

    public void StoreOffsets(ReadOnlySpan<TopicPartitionOffset> offsets)
    {
        for (int index = 0; index < offsets.Length; index++)
        {
            TopicPartitionOffsetValidator.Validate(offsets[index], nameof(offsets));
        }

        for (int index = 0; index < offsets.Length; index++)
        {
            ref readonly TopicPartitionOffset offset = ref offsets[index];
            StoreOffsetCore(new TopicPartition(offset.Topic, offset.Partition), offset.Offset, offset.LeaderEpoch);
        }
    }

    public async ValueTask<long?> GetCommittedOffsetAsync(TopicPartition partition, CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        if (_coordinator is null)
        {
            return null;
        }

        using var apiTimeout = new ApiTimeoutScope(
            _options.DefaultApiTimeoutMs, cancellationToken, _options.ScheduleOffsetTimeoutForTest);
        try
        {
            IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> offsets = await _coordinator.FetchOffsetsAsync([partition], apiTimeout.Token).ConfigureAwait(false);
            return offsets.TryGetValue(partition, out TopicPartitionOffset committedOffset) ? committedOffset.Offset : null;
        }
        catch (OperationCanceledException ex) when (apiTimeout.DefaultTimeoutExpired)
        {
            throw apiTimeout.CreateTimeoutException(nameof(GetCommittedOffsetAsync), ex);
        }
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, TopicPartitionOffset>> GetCommittedOffsetsAsync(
        IReadOnlyCollection<TopicPartition> partitions,
        CancellationToken cancellationToken = default)
    {
        ThrowIfClosed();
        ArgumentNullException.ThrowIfNull(partitions);

        if (partitions.Count == 0 || _coordinator is null)
        {
            return new Dictionary<TopicPartition, TopicPartitionOffset>();
        }

        using var apiTimeout = new ApiTimeoutScope(_options.DefaultApiTimeoutMs, cancellationToken);
        try
        {
            return await _coordinator.FetchOffsetsAsync(partitions, apiTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (apiTimeout.DefaultTimeoutExpired)
        {
            throw apiTimeout.CreateTimeoutException(nameof(GetCommittedOffsetsAsync), ex);
        }
    }

    public long? GetPosition(TopicPartition partition)
    {
        return GetRawPosition(partition) is { } position && position >= 0 ? position : null;
    }

    /// <summary>
    /// The position including an unresolved <see cref="TopicPartitionTimestamp.Earliest"/> or
    /// <see cref="TopicPartitionTimestamp.Latest"/> seek sentinel, which internal resumes must preserve.
    /// </summary>
    internal long? GetRawPosition(TopicPartition partition)
    {
        if (_coordinator is { IsDeliveringAssignedCallback: true } coordinator
            && coordinator.TryGetAssignedCallbackRevocationSequence(partition, out _))
        {
            return GetAssignedCallbackPosition(coordinator, partition);
        }

        return ObservePosition(partition);
    }

    /// <summary>
    /// The position, read without changing the consumer or touching the queues that the read owns,
    /// so any thread can call it during a read. Control plane.
    /// </summary>
    private long? ObservePosition(TopicPartition partition)
    {
        if (_pendingCallbackSeeks.TryGetValue(partition, out TopicPartitionOffset seek))
        {
            return seek.Offset;
        }

        // With automatic commits the active position is a snapshot any thread can read. Otherwise
        // it comes from the published head fetch, never from the queue.
        bool active = _options.OffsetCommitMode == OffsetCommitMode.Auto
            ? TryGetActiveConsumedPosition(partition, out long activePosition, out _)
            : TryObserveHeadFetchPosition(partition, out activePosition);
        if (active)
        {
            return activePosition;
        }

        return _positions.TryGetValue(partition, out long position) ? position : null;
    }

    /// <summary>
    /// The consumed position of the head fetch, read without touching the queue that the
    /// application's read owns. False when the head fetch is another partition's or has delivered
    /// nothing: the consumed position is then in <see cref="_positions"/>, where the owner writes it
    /// before it removes a fetch. Control plane.
    /// </summary>
    private bool TryObserveHeadFetchPosition(TopicPartition partition, out long position)
    {
        var spinner = new SpinWait();
        while (Volatile.Read(ref _headFetch) is { } head)
        {
            int generation = head.HeaderGeneration;
            if (ReferenceEquals(Volatile.Read(ref _headFetch), head))
            {
                bool found = TryGetConsumedPosition(head, out TopicPartition headPartition, out position, out _)
                    && headPartition.Equals(partition);
                if (head.IsStillInUse(generation))
                {
                    return found;
                }
            }

            if (spinner.NextSpinWillYield)
            {
                // The owner is discarding the head fetch; it has no position to report.
                break;
            }

            spinner.SpinOnce();
        }

        position = 0;
        return false;
    }

    internal long? GetRebalancePosition(TopicPartition partition)
    {
        return _pendingRebalanceSeeks.TryGetValue(partition, out TopicPartitionOffset pending)
            ? pending.Offset
            : GetRawPosition(partition);
    }

    /// <summary>
    /// The position of a partition an OnPartitionsAssigned callback announced, read from inside that
    /// callback: the seek it staged, otherwise null until assignment sync initializes the position.
    /// A position held before then belongs to the previous ownership of a partition revoked or lost
    /// and assigned again, and the sync replaces it.
    /// </summary>
    private long? GetAssignedCallbackPosition(ConsumerCoordinator coordinator, TopicPartition partition)
    {
        if (_pendingRebalanceSeeks.TryGetValue(partition, out TopicPartitionOffset pending))
        {
            return pending.Offset;
        }

        // A callback that polls synchronizes its own assignment (the poll does not wait for the
        // callback it runs in); the position is then the new ownership's.
        if (!_acknowledgedCoordinatorAssignment.Contains(partition)
            || !IsCoordinatorAssignmentSynchronized(coordinator, out _))
        {
            return null;
        }

        return ObservePosition(partition);
    }

    /// <param name="offset">The seek an OnPartitionsAssigned callback requested.</param>
    /// <param name="revocationSequence">
    /// The coordinator's revocation sequence when the callback's notification was published. A seek
    /// for a partition revoked or lost since then is discarded: that ownership has ended, and a
    /// later assignment of the partition must not start at it.
    /// </param>
    /// <param name="fromAssignedCallback">
    /// Called from an OnPartitionsAssigned callback's own flow: the callback must still be live once
    /// the assignment lock is held. An abandon (which takes that lock) may have ended its staging
    /// while this call waited for it; then nothing is staged and false is returned, so the caller
    /// seeks directly.
    /// </param>
    /// <returns>False only when <paramref name="fromAssignedCallback"/> and the callback is no longer live.</returns>
    internal bool StageRebalanceSeek(
        TopicPartitionOffset offset,
        long revocationSequence = long.MaxValue,
        bool fromAssignedCallback = false)
    {
        var partition = new TopicPartition(offset.Topic, offset.Partition);
        if (fromAssignedCallback)
        {
            BeforeStageRebalanceSeekLockForTest?.Invoke();
        }

        SemaphoreHelper.AcquireOrThrowDisposed(
            _assignmentLock,
            nameof(KafkaConsumer<TKey, TValue>));
        try
        {
            // The revocation hook drops pending seeks under this lock after the coordinator
            // records the revocation, so checking and staging under it cannot keep a stale seek.
            lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
            {
                // Rechecked immediately before the write, under the lock abandon holds.
                if (fromAssignedCallback
                    && _coordinator?.TryGetAssignedCallbackRevocationSequence(partition, out _) != true)
                {
                    return false;
                }

                if (_coordinator?.WasRevokedSince(partition, revocationSequence) == true)
                {
                    LogStaleRebalanceCallbackCallIgnored(nameof(Seek), partition.Topic, partition.Partition);
                    return true;
                }

                _pendingRebalanceSeeks[partition] = offset;
            }

            if (_coordinator is { } coordinator
                && _acknowledgedCoordinatorAssignment.Contains(partition)
                && IsCoordinatorAssignmentSynchronized(coordinator, out _))
            {
                ApplyPendingRebalanceSeek(partition);
            }

            return true;
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_assignmentLock);
        }
    }

    // Runs when a callback's seek is about to wait for the assignment lock.
    internal Action? BeforeStageRebalanceSeekLockForTest
    {
        get; set;
    }

    private static void EmitFetchMetrics(PendingFetchData fetch)
    {
        if (!fetch.TryConsumeMetricDelta(out long messageCount, out long bytesConsumed))
        {
            return;
        }

        // The three-tag overloads keep the tags in an inline struct: no TagList copy, no cache.
        KeyValuePair<string, object?> topicTag = Diagnostics.DekafDiagnostics.DestinationTag(fetch.Topic);
        Diagnostics.DekafMetrics.MessagesReceived.Add(
            messageCount,
            Diagnostics.DekafDiagnostics.MessagingSystemTag,
            Diagnostics.DekafDiagnostics.PollOperationTag,
            topicTag);
        Diagnostics.DekafMetrics.BytesReceived.Add(
            bytesConsumed,
            Diagnostics.DekafDiagnostics.MessagingSystemTag,
            Diagnostics.DekafDiagnostics.PollOperationTag,
            topicTag);
    }

    /// <summary>
    /// Starts a fetch-duration measurement, or returns 0 when no listener records it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long StartFetchDuration()
    {
        return Diagnostics.DekafMetrics.FetchDuration.Enabled ? Stopwatch.GetTimestamp() : 0;
    }

    private static void RecordFetchDuration(long fetchStarted, int brokerId)
    {
        // A listener that subscribed mid-fetch has no start timestamp to measure from.
        if (fetchStarted == 0 || !Diagnostics.DekafMetrics.FetchDuration.Enabled)
        {
            return;
        }

        Diagnostics.DekafMetrics.FetchDuration.Record(
            Stopwatch.GetElapsedTime(fetchStarted).TotalSeconds,
            new KeyValuePair<string, object?>(
                Diagnostics.DekafDiagnostics.DekafBrokerId,
                Diagnostics.BrokerMetrics.BrokerIdTagValue(brokerId)));
    }

    public void Seek(TopicPartitionOffset offset)
    {
        LogSeek(offset.Topic, offset.Partition, offset.Offset);
        if (_coordinator is { IsDeliveringAssignedCallback: true } coordinator
            && coordinator.TryGetAssignedCallbackRevocationSequence(
                new TopicPartition(offset.Topic, offset.Partition),
                out long revocationSequence))
        {
            // Called from OnPartitionsAssigned for a partition it announced: written now, the
            // position would be replaced when assignment sync initializes the partition. Unless the
            // assignment was abandoned meanwhile: then the seek applies directly, below.
            if (StageRebalanceSeek(offset, revocationSequence, fromAssignedCallback: true))
            {
                return;
            }
        }

        // Keep invalidation, buffer drain, and position replacement atomic with prefetch publication.
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            ThrowIfSnapshotOperationActive();
            if (_coordinator is { IsInsideRebalanceCallback: true })
            {
                SeekWithoutQueueOwnershipLocked(offset);
            }
            else
            {
                SeekLocked(offset);
                return;
            }
        }

        _prefetchBuffer.SignalReader();
    }

    /// <summary>
    /// Moves a partition from a flow that does not own the fetch queues: the position changes now,
    /// and the owner discards the partition's queued records before it delivers another one (see
    /// <see cref="_pendingCallbackSeeks"/>). Until then nothing is fetched for the partition. Caller
    /// holds <c>_coordinatorRevokedPartitionsPendingFetchClearLock</c>.
    /// </summary>
    private void SeekWithoutQueueOwnershipLocked(TopicPartitionOffset offset)
    {
        var partition = new TopicPartition(offset.Topic, offset.Partition);
        _pendingDivergingEpochResets.TryRemove(partition, out _);
        _pendingCallbackSeeks[partition] = offset;
        InvalidateFetchesForPartitionsLocked([partition]);
        StagePendingFetchClear(partition);
        ClearActiveConsumedPosition(partition);
        SetExplicitPosition(partition, offset, dirty: true);
    }

    /// <summary>
    /// Applies the seeks callbacks made, for an owner of the fetch queues that is about to use the
    /// queued records' progress outside a read. Control plane.
    /// </summary>
    private void ApplyPendingCallbackSeeks()
    {
        if (Volatile.Read(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent) == 0)
        {
            return;
        }

        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            foreach (KeyValuePair<TopicPartition, TopicPartitionOffset> seek in _pendingCallbackSeeks)
            {
                // Clearing the partition's fetches also removes the entry. The early return above
                // cannot miss one: a callback seek sets the marker under this lock, and the owner
                // clears the marker only after it applied or dropped the seek.
                SeekLocked(seek.Value);
            }
        }
    }

    private void SeekLocked(TopicPartitionOffset offset)
    {
        var partition = new TopicPartition(offset.Topic, offset.Partition);
        // Before the clear bumps the fetch epoch: the prefetch loop reads the epoch and then the
        // position without this lock, so a fetch that sees the new epoch must also see the new
        // position. Otherwise it fetches the old position under a current epoch, and a partition
        // error from there, which has no record offset to filter on, is delivered after the seek.
        SetFetchPosition(partition, offset.Offset);
        ClearFetchBufferForPartitions([partition], stagePendingClear: true);
        SetExplicitPosition(partition, offset, dirty: true);
    }

    private void SetExplicitPosition(TopicPartition partition, TopicPartitionOffset offset, bool dirty)
    {
        if (offset.LeaderEpoch >= 0)
        {
            SetLastConsumedLeaderEpoch(partition, offset.LeaderEpoch);
        }
        else
        {
            ClearLastConsumedLeaderEpoch(partition);
        }

        SetPosition(partition, offset.Offset, dirty);
        SetFetchPosition(partition, offset.Offset);
        _pendingOffsetResetReasons.TryRemove(partition, out _);
        _eofEmitted.TryRemove(partition, out _);
        MarkBufferedBatchPositionReplaced(partition);
    }

    private void ThrowIfSnapshotOperationActive()
    {
        if (Volatile.Read(ref _snapshotOperationActive) != 0)
        {
            throw new InvalidOperationException(
                "Cannot change consumer position while a snapshot enumeration is active.");
        }
    }

    // The log start offset, not offset 0: retention or DeleteRecords may have removed the first
    // records, and a fetch at 0 would then apply AutoOffsetReset instead.
    public void SeekToBeginning(params TopicPartition[] partitions)
    {
        SeekToListOffsetsSentinel(partitions, TopicPartitionTimestamp.Earliest);
    }

    public void SeekToEnd(params TopicPartition[] partitions)
    {
        SeekToListOffsetsSentinel(partitions, TopicPartitionTimestamp.Latest);
    }

    /// <summary>
    /// Positions <paramref name="partitions"/> at a ListOffsets timestamp sentinel that
    /// <see cref="ResolveSpecialOffsetsAsync"/> resolves to an offset before the next fetch. An
    /// empty array means every assigned partition.
    /// </summary>
    private void SeekToListOffsetsSentinel(TopicPartition[] partitions, long sentinel)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        if (partitions.Length == 0)
        {
            partitions = GetAssignedPartitionsForSeek();
        }

        if (!TryStageAssignedCallbackSeeks(ref partitions, sentinel))
        {
            return;
        }

        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            ThrowIfSnapshotOperationActive();
            if (_coordinator is { IsInsideRebalanceCallback: true })
            {
                foreach (TopicPartition partition in partitions)
                {
                    SeekWithoutQueueOwnershipLocked(
                        new TopicPartitionOffset(partition.Topic, partition.Partition, sentinel));
                }
            }
            else
            {
                ClearFetchBufferForPartitions(partitions, stagePendingClear: true);

                foreach (TopicPartition partition in partitions)
                {
                    ClearLastConsumedLeaderEpoch(partition);
                    SetPosition(partition, sentinel, dirty: true);
                    SetFetchPosition(partition, sentinel);
                    _pendingOffsetResetReasons.TryRemove(partition, out _);
                    _eofEmitted.TryRemove(partition, out _);
                    MarkBufferedBatchPositionReplaced(partition);
                }

                return;
            }
        }

        _prefetchBuffer.SignalReader();
    }

    /// <summary>
    /// The current assignment and, inside an OnPartitionsAssigned callback, the partitions it
    /// announced, which assignment sync adds only after the callback. Control plane.
    /// </summary>
    private TopicPartition[] GetAssignedPartitionsForSeek()
    {
        HashSet<TopicPartition> assignment = _assignmentSnapshot;
        if (_coordinator?.GetAssignedCallbackPartitions() is not { } announced)
        {
            return [.. assignment];
        }

        var partitions = new HashSet<TopicPartition>(assignment);
        partitions.UnionWith(announced);
        return [.. partitions];
    }

    /// <summary>
    /// Stages the seeks an OnPartitionsAssigned callback makes for partitions it announced (see
    /// <see cref="Seek"/>) and narrows <paramref name="partitions"/> to the rest. Returns false when
    /// it staged every partition. Allocates only when called from such a callback.
    /// </summary>
    private bool TryStageAssignedCallbackSeeks(ref TopicPartition[] partitions, long offset)
    {
        if (_coordinator is not { IsDeliveringAssignedCallback: true } coordinator)
        {
            return true;
        }

        List<TopicPartition>? remaining = null;
        for (int i = 0; i < partitions.Length; i++)
        {
            TopicPartition partition = partitions[i];
            if (coordinator.TryGetAssignedCallbackRevocationSequence(partition, out long revocationSequence)
                && StageRebalanceSeek(
                    new TopicPartitionOffset(partition.Topic, partition.Partition, offset),
                    revocationSequence,
                    fromAssignedCallback: true))
            {
                if (remaining is null)
                {
                    remaining = new List<TopicPartition>(partitions.Length);
                    for (int j = 0; j < i; j++)
                    {
                        remaining.Add(partitions[j]);
                    }
                }
            }
            else
            {
                remaining?.Add(partition);
            }
        }

        if (remaining is null)
        {
            return true;
        }

        partitions = remaining.ToArray();
        return partitions.Length != 0;
    }

    /// <summary>
    /// Whether <paramref name="partition"/> is one an OnPartitionsAssigned callback running on this
    /// flow announced (<paramref name="isCallbackPartition"/>), and if so whether that ownership has
    /// already been revoked or lost (the return value): a stale callback's Pause, Resume and Seek
    /// for it are no-ops. Caller holds <c>_coordinatorRevokedPartitionsPendingFetchClearLock</c>,
    /// under which the revocation hook runs, so the answer holds until the caller releases it.
    /// </summary>
    private bool IsStaleAssignedCallbackPartitionLocked(TopicPartition partition, out bool isCallbackPartition)
    {
        if (_coordinator is not { IsDeliveringAssignedCallback: true } coordinator
            || !coordinator.TryGetAssignedCallbackRevocationSequence(partition, out long revocationSequence))
        {
            isCallbackPartition = false;
            return false;
        }

        isCallbackPartition = true;
        return coordinator.WasRevokedSince(partition, revocationSequence);
    }

    /// <summary>
    /// Drops what OnPartitionsAssigned callbacks left for an assignment the consumer abandons
    /// (unsubscribe, or a switch to manual assignment) before synchronizing it: every staged seek,
    /// and the pause of each partition such a callback paused that is not in
    /// <paramref name="synchronizedAssignment"/> (whose state the caller handles). A later
    /// subscription assigned the same partitions must not inherit them. Caller holds
    /// <c>_assignmentLock</c>, so no sync runs concurrently. Returns true if the paused set changed.
    /// </summary>
    private bool DiscardUnsynchronizedRebalanceState(HashSet<TopicPartition> synchronizedAssignment)
    {
        // A callback still running (this may be its own call) must not stage anything further.
        _coordinator?.EndAssignedCallbackStaging();
        _acknowledgedCoordinatorAssignment = [];
        bool hadPaused = false;
        lock (_pauseStateLock)
        {
            lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
            {
                _pendingRebalanceSeeks.Clear();
                _unacknowledgedAppliedRebalanceSeeks.Clear();
                foreach (KeyValuePair<TopicPartition, bool> entry in _rebalancePausedPartitions)
                {
                    _rebalancePausedPartitions.TryRemove(entry.Key, out _);

                    // A callback pause survives only when made under the acknowledged ownership:
                    // still current, and the partition not revoked since that acknowledgement.
                    if (!entry.Value
                        || !synchronizedAssignment.Contains(entry.Key)
                        || IsRevokedSinceAcknowledged(entry.Key))
                    {
                        hadPaused |= _paused.TryRemove(entry.Key, out _);
                    }
                }
            }
        }

        // The pause decisions above were the last use of the revocation bookkeeping for the
        // abandoned group assignment; a manual assignment never acknowledges a group sync, so drop
        // it here or it would only grow. Everything a sync drained is covered on both sides.
        ForgetRevocationSequences();

        return hadPaused;
    }

    /// <summary>
    /// Removes per-partition tracking state for the given partitions.
    /// Returns true if any partition was in the paused set.
    /// </summary>
    private bool RemovePartitionState(
        IEnumerable<TopicPartition> partitions,
        HashSet<TopicPartition>? retainSeeks = null)
    {
        bool hadPaused = false;
        foreach (TopicPartition partition in partitions)
        {
            bool reassigned = retainSeeks is not null && retainSeeks.Contains(partition);
            ClearActiveConsumedPosition(partition);
            _positions.TryRemove(partition, out _);
            RemoveStoredOffset(partition);
            _fetchPositions.TryRemove(partition, out _);
            _pendingOffsetResetReasons.TryRemove(partition, out _);
            if (!reassigned)
            {
                _pendingRebalanceSeeks.TryRemove(partition, out _);
            }

            _minimumFetchBufferEpochsByPartition.TryRemove(partition, out _);
            _lastConsumedLeaderEpochs.TryRemove(partition, out _);
            _lastFetchedLeaderEpochs.TryRemove(partition, out _);
            ClearPartitionLogOffsets(partition);
            // IConsumerOffsets exposes the last cached broker watermarks even while
            // unassigned. A later assignment removes them before position reuse.
            _eofEmitted.TryRemove(partition, out _);
            // The previous ownership's pause ends with it; a pause the new assignment's
            // OnPartitionsAssigned made is kept, like its staged seek. Under the pause lock, so a
            // concurrent Resume lands before the clear or after the restore, never between.
            lock (_pauseStateLock)
            {
                hadPaused |= _paused.TryRemove(partition, out _);
                AfterPartitionPauseClearedForTest?.Invoke(this, partition);

                // A reassigned partition keeps a current marker: a sync pass that is retried before
                // it is acknowledged repeats this cleanup and must restore the pause again.
                if (reassigned
                    && _rebalancePausedPartitions.TryGetValue(partition, out bool current)
                    && current)
                {
                    _paused.TryAdd(partition, 0);
                    hadPaused = true;
                }
                else
                {
                    _rebalancePausedPartitions.TryRemove(partition, out _);
                }
            }
        }

        return hadPaused;
    }

    /// <summary>
    /// Releases the fetch-position claim an error item holds, if any, as the item leaves the
    /// queues, delivered or dropped; a later position's claim stays (the claim rule is on
    /// <c>_queuedFetchErrorPositions</c>). The item forgets its claim, so a second release is a
    /// no-op. One field read per fetch.
    /// </summary>
    private void ReleaseFetchErrorClaim(PendingFetchData pending)
    {
        if (pending.ClaimedErrorPosition != PendingFetchData.NoErrorClaim)
        {
            _queuedFetchErrorPositions.TryRemove(
                new KeyValuePair<TopicPartition, long>(pending.TopicPartition, pending.ClaimedErrorPosition));
            pending.ClaimedErrorPosition = PendingFetchData.NoErrorClaim;
        }

        if (pending.HoldsPartitionFetch)
        {
            pending.HoldsPartitionFetch = false;
            EndOversizedBatchHold(pending.TopicPartition);
        }
    }

    /// <summary>
    /// Replaces the partition's oversized-batch hold with a retry wait: <c>RetryBackoffMs</c> after the first
    /// delivered error, doubling with each further one up to the hold's own 30 s, until the position is
    /// replaced. An application that catches the error and polls on without seeking then decompresses the
    /// batch ever more rarely, while one that seeks at once is not slowed. The hold may have been rewritten
    /// by a duplicate error from an overlapping response, which prefetch dropped; it still ends here. A
    /// backoff that is not a hold, written by another error since, is left alone. Error path only.
    /// </summary>
    private void EndOversizedBatchHold(TopicPartition partition)
    {
        long now = Stopwatch.GetTimestamp();
        lock (_partitionCacheLock)
        {
            if (!_oversizedBatchHolds.TryGetValue(partition, out OversizedBatchHold hold) || hold.HeldUntil == 0)
            {
                return;
            }

            long waitMs = Math.Max(
                _options.RetryBackoffMs,
                Math.Min((long)_options.RetryBackoffMs << Math.Min(hold.Deliveries, 20), OversizedBatchFetchHoldMs));
            if (_partitionFetchBackoffs.TryGetValue(partition, out long expiresAt) && expiresAt == hold.HeldUntil)
            {
                Interlocked.Increment(ref _assignmentVersion);
                _partitionFetchBackoffs[partition] = now + waitMs * Stopwatch.Frequency / 1000;
                _cachedPartitionsByBroker = null;
            }

            _oversizedBatchHolds[partition] = new OversizedBatchHold
            {
                BatchOffset = hold.BatchOffset,
                Deliveries = hold.Deliveries + 1
            };
        }
    }

    /// <summary>
    /// Disposes a fetch that was (or may still be) queued in _pendingFetches. Any queued
    /// fetch can be the one an in-flight ConsumeAsync iteration holds (the iterator Peeks
    /// and leaves it queued), so the version bump is what lets the iterator detect the
    /// disposal instead of reading disposed pooled buffers. All disposal of queued fetches
    /// must go through this method.
    /// </summary>
    private void DisposeQueuedFetch(PendingFetchData pending)
    {
        ReleaseFetchErrorClaim(pending);
        Interlocked.Increment(ref _pendingFetchesVersion);
        if (ReferenceEquals(pending, _activeConsumeOneFetch))
        {
            Debug.Assert(
                _deferredConsumeOneFetchDisposal is null
                || ReferenceEquals(_deferredConsumeOneFetchDisposal, pending),
                "A different ConsumeOne fetch already awaits deferred disposal.");
            _deferredConsumeOneFetchDisposal = pending;
            return;
        }

        pending.Dispose();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BeginConsumeOneFetchUse(PendingFetchData pending)
    {
        Debug.Assert(_activeConsumeOneFetch is null, "Nested ConsumeOne fetch use is unsupported.");
        _activeConsumeOneFetch = pending;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool EndConsumeOneFetchUse(PendingFetchData pending)
    {
        Debug.Assert(
            ReferenceEquals(_activeConsumeOneFetch, pending),
            "ConsumeOne fetch-use scope ended out of order.");
        _activeConsumeOneFetch = null;

        if (!ReferenceEquals(_deferredConsumeOneFetchDisposal, pending))
        {
            return false;
        }

        return CompleteDeferredConsumeOneFetchDisposal(pending);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool CompleteDeferredConsumeOneFetchDisposal(PendingFetchData pending)
    {
        _deferredConsumeOneFetchDisposal = null;
        pending.Dispose();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool EndConsumeOneFetchUseIfActive(PendingFetchData pending)
    {
        return ReferenceEquals(_activeConsumeOneFetch, pending)
        && EndConsumeOneFetchUse(pending);
    }

    /// <summary>Publishes the head of the queue after its owner changed it. Per fetch, never per record.</summary>
    private void PublishHeadFetch()
    {
        Volatile.Write(ref _headFetch, _pendingFetches.Count > 0 ? _pendingFetches.Peek() : null);
    }

    private void EnqueuePendingFetch(PendingFetchData pending)
    {
        EnqueuePendingFetchCore(pending);
        if (_pendingFetches.Count == 1)
        {
            PublishHeadFetch();
        }
    }

    private void EnqueuePendingFetchCore(PendingFetchData pending)
    {
        // Route from the foreground-applied snapshot, not the concurrently published one.
        // A publication that splits a multi-item drain is reconciled afterward as one ordered
        // queue transition, preserving per-partition FIFO across the pause boundary.
        if (_deliveryPausedSnapshot.Contains(pending.TopicPartition))
        {
            _pausedPendingFetches.Enqueue(pending);
        }
        else
        {
            _pendingFetches.Enqueue(pending);
        }

        Interlocked.Increment(ref _pendingFetchDepth);
    }

    private PendingFetchData DequeuePendingFetch()
    {
        PendingFetchData pending = DequeuePendingFetchCore();
        PublishHeadFetch();
        return pending;
    }

    private PendingFetchData DequeuePendingFetchCore()
    {
        PendingFetchData pending = _pendingFetches.Dequeue();
        Interlocked.Decrement(ref _pendingFetchDepth);
        return pending;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MovePendingFetchToPaused(PendingFetchData pending)
    {
        Debug.Assert(_pendingFetches.Count > 0 && ReferenceEquals(_pendingFetches.Peek(), pending));

        // The inner batch iterator can discover pause only when probing past its final
        // record. Complete that probe before parking so resume does not expose an empty
        // batch. The outer iterator will observe the queue-version change and return
        // without touching the parked fetch.
        if (Volatile.Read(ref _batchIterationEpoch.BatchExhaustionProbePending) != 0
            && Interlocked.Exchange(ref _batchIterationEpoch.BatchExhaustionProbePending, 0) != 0)
        {
            pending.TryBufferNext();
        }

        FlushConsumedPositions(pending);
        _pausedPendingFetches.Enqueue(_pendingFetches.Dequeue());
        PublishHeadFetch();
    }

    /// <summary>
    /// Applies pause/resume changes on the foreground consumer thread. Queues are scanned
    /// only after a control-plane snapshot change; the steady-state path is one version read.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PreparePendingFetchesForDelivery()
    {
        int pausedSnapshotVersion = Volatile.Read(ref _pausedSnapshotVersion);
        if (pausedSnapshotVersion != _observedPausedSnapshotVersion)
        {
            ApplyPausedSnapshotToPendingFetches(pausedSnapshotVersion);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void PrepareConsumeOneDelivery()
    {
        if (Volatile.Read(ref _batchIterationEpoch.ConsumeOneDeliveryChangesPending) == 0)
        {
            RecoverAndClearFetchBufferForPendingCoordinatorRevocations();
            PreparePendingFetchesForDelivery();
            return;
        }

        // A new ConsumeOne call proves the prior result before pause reconciliation can
        // move its fetch out of the active queue. Generic queue reconciliation must not
        // infer processing for streaming APIs, whose continuation owns that proof.
        if (_pendingFetches.Count > 0)
        {
            _pendingFetches.Peek().MarkYieldedProcessed();
        }

        while (true)
        {
            int expectedVersion = _batchIterationEpoch.CaptureStableVersion();
            RecoverAndClearFetchBufferForPendingCoordinatorRevocations();
            PreparePendingFetchesForDelivery();
            if (_batchIterationEpoch.TryAcknowledgeConsumeOneDeliveryChanges(expectedVersion))
            {
                return;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ApplyPausedSnapshotToPendingFetches(int pausedSnapshotVersion)
    {
        TopicPartitionSet paused = _pausedSnapshot;

        // Older deferred fetches must precede any newer fetches for the same partition.
        // Cross-partition order is unspecified, so temporarily move the active queue aside,
        // restore resumed data first, then append the active queue without allocating.
        while (_pendingFetches.TryDequeue(out PendingFetchData? activePending))
        {
            _pendingFetchScratch.Enqueue(activePending);
        }

        int count = _pausedPendingFetches.Count;
        // Fetches set aside by a held skip during this batch loop are older than any of their
        // partition's fetches still queued, so they rejoin ahead of the active queue. Held
        // partitions stay held, and the loop sets them aside again when they reach the head.
        int heldCount = _heldSkippedFetches.Count;
        for (int i = 0; i < count; i++)
        {
            PendingFetchData pending = _pausedPendingFetches.Dequeue();
            if (paused.Contains(pending.TopicPartition))
            {
                _pausedPendingFetches.Enqueue(pending);
            }
            else
            {
                _pendingFetches.Enqueue(pending);
            }
        }

        for (int i = 0; i < heldCount; i++)
        {
            _pendingFetches.Enqueue(_heldSkippedFetches.Dequeue());
        }

        while (_pendingFetchScratch.TryDequeue(out PendingFetchData? retainedPending))
        {
            _pendingFetches.Enqueue(retainedPending);
        }

        // Pause changes are infrequent control-plane operations. Scan once here so all
        // already-queued fetches for newly paused partitions retain their original order.
        count = _pendingFetches.Count;
        for (int i = 0; i < count; i++)
        {
            PendingFetchData pending = _pendingFetches.Peek();
            if (paused.Contains(pending.TopicPartition))
            {
                MovePendingFetchToPaused(pending);
            }
            else
            {
                _pendingFetches.Enqueue(_pendingFetches.Dequeue());
            }
        }

        PublishHeadFetch();
        _deliveryPausedSnapshot = paused;
        _observedPausedSnapshotVersion = pausedSnapshotVersion;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private RecordIterationStatus GetRecordIterationStatus(
        TopicPartition partition,
        ref int observedVersion)
    {
        int currentVersion = Volatile.Read(ref _batchIterationEpoch.Version);
        if ((currentVersion & 1) == 0 && currentVersion == observedVersion)
        {
            return RecordIterationStatus.Continue;
        }

        return GetRecordIterationStatusSlow(partition, ref observedVersion);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private RecordIterationStatus GetConsumeOneDeliveryStatus(TopicPartition partition)
    {
        if (Volatile.Read(ref _batchIterationEpoch.ConsumeOneDeliveryChangesPending) == 0)
        {
            return RecordIterationStatus.Continue;
        }

        return GetConsumeOneDeliveryStatusSlow(partition);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private RecordIterationStatus GetConsumeOneDeliveryStatusSlow(TopicPartition partition)
    {
        int observedVersion = 0;
        return GetRecordIterationStatusSlow(partition, ref observedVersion);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private RecordIterationStatus GetRecordIterationStatusSlow(
        TopicPartition partition,
        ref int observedVersion)
    {
        var spin = new SpinWait();
        while (true)
        {
            int currentVersion = Volatile.Read(ref _batchIterationEpoch.Version);
            if ((currentVersion & 1) != 0)
            {
                spin.SpinOnce();
                continue;
            }

            bool canContinue = CanContinueBatchIterationWithPause(partition, out bool pausedAtVersion);

            if (Volatile.Read(ref _batchIterationEpoch.Version) == currentVersion)
            {
                if (!canContinue)
                {
                    return pausedAtVersion
                        ? RecordIterationStatus.Paused
                        : RecordIterationStatus.Stopped;
                }

                observedVersion = currentVersion;
                return RecordIterationStatus.Continue;
            }
        }
    }

    private enum RecordIterationStatus : byte
    {
        Continue,
        Paused,
        Stopped
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void HandleStoppedRecordIteration(TopicPartition partition, bool paused)
    {
        if (paused || !HasPendingFetchClear(partition))
        {
            return;
        }

        // Preserve the existing revocation/divergence recovery path. It owns discard;
        // Pause owns preservation only while the partition remains assigned.
        ClearFetchBufferForPendingCoordinatorRevocations();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool StopConsumeOneDelivery(PendingFetchData pending, bool paused)
    {
        HandleStoppedRecordIteration(pending.TopicPartition, paused);
        if (!paused)
        {
            return _pendingFetches.Count == 0
                   || !ReferenceEquals(_pendingFetches.Peek(), pending);
        }

        pending.BufferCurrentForRedelivery();
        // An assignment change inside the delivery may have set the fetch aside already.
        if (_pendingFetches.TryPeek(out PendingFetchData? head) && ReferenceEquals(head, pending))
        {
            MovePendingFetchToPaused(pending);
        }

        return true;
    }

    private void StagePendingFetchClear(TopicPartition partition)
    {
        // Publish before synchronous buffer disposal so an in-flight consume callback
        // observes the clear without adding another fence to the per-record hot path.
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            SetPendingFetchClearMarkerLocked(partition, PendingFetchClearMarkerSource.PositionChange);

            _batchIterationEpoch.BeginPublication();
            try
            {
                Volatile.Write(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent, 1);
                Volatile.Write(ref _coordinatorRevokedPartitionsPendingFetchClearPending, 1);
            }
            finally
            {
                _batchIterationEpoch.EndPublication();
            }
        }
    }

    private void SetPendingFetchClearMarkerLocked(
        TopicPartition partition,
        PendingFetchClearMarkerSource source)
    {
        long version = Interlocked.Increment(ref _pendingFetchClearVersion);
        if (version == NoPendingFetchClearVersion)
        {
            version = Interlocked.Increment(ref _pendingFetchClearVersion);
        }

        _bufferedBatchProof?.Invalidate(partition);
        _coordinatorRevokedPartitionsPendingFetchClear[partition] = version;
        _pendingFetchClearMarkerSources[partition] = source;
    }

    private void ClearFetchBuffer()
    {
        ClearActiveConsumedPosition();
        _stuckFetchPositionTracker.Clear();

        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            InvalidateAllFetchesLocked();
            _pendingDivergingEpochResets.Clear();
            _pendingCallbackSeeks.Clear();
            // With the epochs: a backoff installed after this lock belongs to the new epoch and
            // stays. Error claims are released by the items that hold them, as they are drained.
            ClearFetchBackoffs(partitions: null);
        }

        CaptureDepartingFetchPositions();

        // Dispose and clear pending fetches to release pooled memory
        Volatile.Write(ref _headFetch, null);
        while (_pendingFetches.TryDequeue(out PendingFetchData? pending))
        {
            Interlocked.Decrement(ref _pendingFetchDepth);
            StagePendingFetchClear(pending.TopicPartition);
            DisposeQueuedFetch(pending);
        }

        while (_pausedPendingFetches.TryDequeue(out PendingFetchData? pausedPending))
        {
            Interlocked.Decrement(ref _pendingFetchDepth);
            StagePendingFetchClear(pausedPending.TopicPartition);
            DisposeQueuedFetch(pausedPending);
        }

        while (_heldSkippedFetches.TryDequeue(out PendingFetchData? heldPending))
        {
            Interlocked.Decrement(ref _pendingFetchDepth);
            StagePendingFetchClear(heldPending.TopicPartition);
            DisposeQueuedFetch(heldPending);
        }

        _heldSkippedPartitions.Clear();
        // Also drain prefetched items that haven't been moved to _pendingFetches yet.
        // Without this, stale data from old partitions would surface after reassignment.
        while (_prefetchBuffer.TryRead(out PendingFetchData? prefetched))
        {
            ReleasePrefetchedBytes(prefetched.PrefetchedBytes);
            ReleaseFetchErrorClaim(prefetched);
            prefetched.Dispose();
        }

        // Clear pending EOF events as they are stale after buffer clear
        _pendingEofEvents.Clear();
        // Flag first: a bound written concurrently either survives with the flag set again, or
        // is cleared with it. The flag may stay set over an empty dictionary, never the reverse.
        _hasEofSupersededBounds = false;
        _eofSupersededBelow.Clear();
    }

    private void ClearFetchBufferForPartitions(
        IEnumerable<TopicPartition> partitionsToRemove,
        bool invalidateAllFetches = false,
        bool stagePendingClear = false,
        bool preserveDivergingEpochResets = false)
    {
        // Create a set for efficient lookup
        HashSet<TopicPartition> removeSet = partitionsToRemove is HashSet<TopicPartition> set
            ? set
            : new HashSet<TopicPartition>(partitionsToRemove);

        if (removeSet.Count == 0)
        {
            return;
        }

        // Freeze pause routing for this ordered drain. A concurrent Pause/Resume is
        // reconciled at the next delivery boundary instead of splitting retained
        // fetches between the active and paused queues.
        int pausedSnapshotVersion = Volatile.Read(ref _pausedSnapshotVersion);
        if (pausedSnapshotVersion != _observedPausedSnapshotVersion)
        {
            ApplyPausedSnapshotToPendingFetches(pausedSnapshotVersion);
            // The fetch a stream is iterating may have moved: the stream must look at the queue again.
            Interlocked.Increment(ref _pendingFetchesVersion);
        }

        foreach (TopicPartition partition in removeSet)
        {
            ClearActiveConsumedPosition(partition);
            _stuckFetchPositionTracker.Reset(partition);
            // The partition's held data is dropped below; a reassignment must not inherit the hold.
            _heldSkippedPartitions.Remove(partition);
        }

        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            if (invalidateAllFetches)
            {
                InvalidateAllFetchesLocked();
            }
            else
            {
                InvalidateFetchesForPartitionSetLocked(removeSet);
            }

            // With the epochs, as in ClearFetchBuffer: a backoff from after this lock belongs to
            // the new epoch and stays. Error claims are released by the items that hold them.
            ClearFetchBackoffs(removeSet);

            if (!preserveDivergingEpochResets)
            {
                foreach (TopicPartition partition in removeSet)
                {
                    _pendingDivergingEpochResets.TryRemove(partition, out _);
                    _pendingCallbackSeeks.TryRemove(partition, out _);
                }
            }
        }

        RemoveQueuedFetchesForPartitions(removeSet, stagePendingClear, keep: null);
    }

    /// <summary>
    /// Disposes the partitions' queued, held, paused and prefetched fetches, except <paramref name="keep"/>,
    /// and their queued end-of-partition events. Consumer thread; control plane and error paths only.
    /// </summary>
    private void RemoveQueuedFetchesForPartitions(
        HashSet<TopicPartition> removeSet,
        bool stagePendingClear,
        PendingFetchData? keep)
    {
        // A removed head is disposed below, so stop publishing it first.
        if (_pendingFetches.TryPeek(out PendingFetchData? head)
            && removeSet.Contains(head.TopicPartition)
            && !ReferenceEquals(head, keep))
        {
            Volatile.Write(ref _headFetch, null);
        }

        // Filter in-place without allocating a temporary queue
        // Dequeue all items and re-enqueue only those we want to keep
        int count = _pendingFetches.Count;

        for (int i = 0; i < count; i++)
        {
            PendingFetchData pending = DequeuePendingFetchCore();

            // Check if this partition should be kept
            // Build TopicPartition inline for the Contains check
            if (!removeSet.Contains(pending.TopicPartition) || ReferenceEquals(pending, keep))
            {
                // Keep this item by re-enqueueing it
                EnqueuePendingFetchCore(pending);
            }
            else
            {
                // Dispose removed items to release pooled memory
                if (stagePendingClear)
                {
                    StagePendingFetchClear(pending.TopicPartition);
                }

                DisposeQueuedFetch(pending);
            }
        }

        // Once, after the rotation: a kept head stays published throughout it.
        PublishHeadFetch();

        count = _heldSkippedFetches.Count;
        for (int i = 0; i < count; i++)
        {
            PendingFetchData pending = _heldSkippedFetches.Dequeue();
            if (!removeSet.Contains(pending.TopicPartition) || ReferenceEquals(pending, keep))
            {
                _heldSkippedFetches.Enqueue(pending);
            }
            else
            {
                Interlocked.Decrement(ref _pendingFetchDepth);
                if (stagePendingClear)
                {
                    StagePendingFetchClear(pending.TopicPartition);
                }

                DisposeQueuedFetch(pending);
            }
        }

        count = _pausedPendingFetches.Count;
        for (int i = 0; i < count; i++)
        {
            PendingFetchData pending = _pausedPendingFetches.Dequeue();
            if (!removeSet.Contains(pending.TopicPartition) || ReferenceEquals(pending, keep))
            {
                _pausedPendingFetches.Enqueue(pending);
            }
            else
            {
                Interlocked.Decrement(ref _pendingFetchDepth);
                if (stagePendingClear)
                {
                    StagePendingFetchClear(pending.TopicPartition);
                }

                DisposeQueuedFetch(pending);
            }
        }

        // Also drain prefetch buffer items for revoked partitions.
        // Without this, stale data from revoked partitions sitting in the prefetch
        // buffer would be consumed after an incremental unassign (cooperative rebalance),
        // causing data for partitions no longer owned by this consumer to be yielded.
        DrainPrefetchBufferForPartitionsCore(removeSet);

        ClearPendingEofEventsForPartitions(removeSet);
    }

    private void ClearPendingEofEventsForPartitions(HashSet<TopicPartition> partitionsToRemove)
    {
        // A replaced position (seek, revocation, release) starts a new EOF history.
        if (_hasEofSupersededBounds)
        {
            foreach (TopicPartition partition in partitionsToRemove)
            {
                _eofSupersededBelow.TryRemove(partition, out _);
            }
        }

        // Seek, revocation and every skipped-batch release land here: once per control operation
        // or batch loop, never per publication. With no queued EOF this is one read; otherwise
        // rotate the queue once in place instead of copying it out.
        if (_pendingEofEvents.IsEmpty)
        {
            return;
        }

        int count = _pendingEofEvents.Count;
        for (int i = 0; i < count && _pendingEofEvents.TryDequeue(out (TopicPartition Partition, long Offset) eofEvent); i++)
        {
            if (!partitionsToRemove.Contains(eofEvent.Partition))
            {
                _pendingEofEvents.Enqueue(eofEvent);
            }
        }
    }

    /// <summary>The coordinator's revocation hook: a revocation or loss has just been recorded.</summary>
    private void QueueCoordinatorRevokedPartitionsForFetchClear(IReadOnlyList<TopicPartition> partitions)
    {
        QueueCoordinatorRevokedPartitionsForFetchClear(partitions, retainSeeks: null);
    }

    /// <param name="partitions">The partitions whose fetches and buffered records are invalidated.</param>
    /// <param name="retainSeeks">
    /// Partitions whose pending rebalance seek is kept: assignment sync passes the partitions
    /// assigned again after a revocation, whose seek came from the new assignment's callback.
    /// </param>
    private void QueueCoordinatorRevokedPartitionsForFetchClear(
        IReadOnlyList<TopicPartition> partitions,
        HashSet<TopicPartition>? retainSeeks)
    {
        Volatile.Read(ref _activeSnapshot)?.InvalidateConsumerState();

        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            foreach (TopicPartition partition in partitions)
            {
                // Coordinator revocation supersedes any correction from the old assignment.
                // Keep the revocation marker so the consume loop still drains stale buffers.
                if (retainSeeks is null || !retainSeeks.Contains(partition))
                {
                    _pendingRebalanceSeeks.TryRemove(partition, out _);
                    // The callback's ownership has ended: sync must not restore its pause, but
                    // cleanup still needs to know the pause came from it.
                    _rebalancePausedPartitions.TryUpdate(partition, false, true);
                }

                _pendingDivergingEpochResets.TryRemove(partition, out _);
                _pendingCallbackSeeks.TryRemove(partition, out _);
                MarkBufferedBatchPositionReplaced(partition);
                SetPendingFetchClearMarkerLocked(
                    partition,
                    PendingFetchClearMarkerSource.CoordinatorRevocation);
            }

            // Invalidate broker fetches that started before the revocation immediately.
            // Waiting for the consume loop to drain the queued clear lets an ABA reassignment
            // make a stale response look current and advance the reinitialized fetch position.
            InvalidateFetchesForPartitionsLocked(partitions);
            _batchIterationEpoch.BeginPublication();
            try
            {
                Volatile.Write(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent, 1);
                Volatile.Write(ref _coordinatorRevokedPartitionsPendingFetchClearPending, 1);
            }
            finally
            {
                _batchIterationEpoch.EndPublication();
            }
        }

        // Prefetch stops for every partition until the consume loop has cleared these.
        WakeForeground();
    }

    private bool StageDivergingEpochReset(
        TopicPartition partition,
        long endOffset,
        int epoch,
        int fetchBufferEpoch,
        bool startsBatch)
    {
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            return TryQueueDivergingEpochResetLocked(
                partition,
                endOffset,
                epoch,
                fetchBufferEpoch,
                startsBatch);
        }
    }

    private bool TryQueueDivergingEpochResetLocked(
        TopicPartition partition,
        long endOffset,
        int epoch,
        int fetchBufferEpoch,
        bool startsBatch)
    {
        if (ShouldDropStaleFetchPartition(partition, fetchBufferEpoch))
        {
            return false;
        }

        _pendingDivergingEpochResets[partition] = (endOffset, epoch);
        SetPendingFetchClearMarkerLocked(partition, PendingFetchClearMarkerSource.DivergingEpoch);
        if (startsBatch)
        {
            _stagedDivergingEpochResetBatches++;
        }

        _batchIterationEpoch.BeginPublication();
        try
        {
            Volatile.Read(ref _activeSnapshot)?.InvalidateConsumerState();
            Volatile.Write(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent, 1);
        }
        finally
        {
            _batchIterationEpoch.EndPublication();
        }

        return true;
    }

    private void CompleteDivergingEpochResets()
    {
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            if (_stagedDivergingEpochResetBatches > 0)
            {
                _stagedDivergingEpochResetBatches--;
            }

            if (_stagedDivergingEpochResetBatches == 0)
            {
                Volatile.Write(ref _coordinatorRevokedPartitionsPendingFetchClearPending, 1);
            }
        }

        WakeForeground();
    }

    private bool ClearFetchBufferForPendingCoordinatorRevocations()
    {
        if (!HasPendingCoordinatorRevocations())
        {
            return false;
        }

        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            return ClearFetchBufferForPendingCoordinatorRevocationsLocked();
        }
    }

    private bool ClearFetchBufferForPendingCoordinatorRevocationsLocked()
    {
        if (!HasPendingCoordinatorRevocations())
        {
            return false;
        }

        if (_coordinatorRevokedPartitionsPendingFetchClear.IsEmpty)
        {
            Volatile.Write(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent, 0);
            Volatile.Write(ref _coordinatorRevokedPartitionsPendingFetchClearPending, 0);
            return false;
        }

        var partitionsToRemove = _coordinatorRevokedPartitionsPendingFetchClear.Keys.ToHashSet();
        HashSet<TopicPartition>? reservedPartitions = null;
        foreach (TopicPartition partition in _topicIdentityResetPartitions)
        {
            if (partitionsToRemove.Remove(partition))
            {
                (reservedPartitions ??= []).Add(partition);
            }
        }

        // A newer marker on a reserved partition must remain available to reject the
        // in-flight identity reset, but its stale queued fetch still must be discarded.
        if (reservedPartitions is not null)
        {
            ClearFetchBufferForPartitions(
                reservedPartitions,
                preserveDivergingEpochResets: true);
        }

        if (partitionsToRemove.Count == 0)
        {
            return reservedPartitions is not null;
        }

        // Keep partitions marked while clearing. Background prefetches use this
        // marker to avoid advancing positions for data that will be discarded.
        LogTruncationException? logTruncationException = ApplyPendingDivergingEpochResets(partitionsToRemove);
        List<TopicPartitionOffset>? callbackSeeks = null;
        foreach (TopicPartition partition in partitionsToRemove)
        {
            if (_pendingCallbackSeeks.TryGetValue(partition, out TopicPartitionOffset seek)
                && IsCurrentlyAssigned(partition))
            {
                (callbackSeeks ??= []).Add(seek);
            }
        }

        ClearFetchBufferForPartitions(partitionsToRemove);
        if (callbackSeeks is not null)
        {
            foreach (TopicPartitionOffset seek in callbackSeeks)
            {
                SetExplicitPosition(new TopicPartition(seek.Topic, seek.Partition), seek, dirty: true);
            }
        }

        foreach (TopicPartition partition in partitionsToRemove)
        {
            _coordinatorRevokedPartitionsPendingFetchClear.TryRemove(partition, out _);
            _pendingFetchClearMarkerSources.Remove(partition);
        }

        bool markersRemain = !_coordinatorRevokedPartitionsPendingFetchClear.IsEmpty;
        Volatile.Write(
            ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent,
            markersRemain ? 1 : 0);
        Volatile.Write(
            ref _coordinatorRevokedPartitionsPendingFetchClearPending,
            markersRemain ? 1 : 0);

        if (logTruncationException is not null)
        {
            throw logTruncationException;
        }

        return true;
    }

    private bool RecoverAndClearFetchBufferForPendingCoordinatorRevocations()
    {
        if (!HasPendingCoordinatorRevocations()
            && _coordinatorRevokedPartitionsPendingFetchClear.IsEmpty)
        {
            return false;
        }

        bool recovered;
        bool cleared;
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            recovered = TryRecoverMissingPendingFetchClearMarkersLocked();
            cleared = ClearFetchBufferForPendingCoordinatorRevocationsLocked();
        }

        if (recovered)
        {
            LogRecoveredPendingFetchClearInvariant();
        }

        return cleared;
    }

    private LogTruncationException? ApplyPendingDivergingEpochResets(
        IReadOnlyCollection<TopicPartition> partitions)
    {
        List<TopicPartitionOffset>? truncationOffsets = null;
        foreach (TopicPartition partition in partitions)
        {
            if (!_pendingDivergingEpochResets.TryRemove(partition, out (long EndOffset, int Epoch) reset))
            {
                continue;
            }

            if (_options.AutoOffsetReset == AutoOffsetReset.None)
            {
                (truncationOffsets ??= []).Add(new TopicPartitionOffset(
                    partition.Topic,
                    partition.Partition,
                    reset.EndOffset,
                    reset.Epoch));
                continue;
            }

            // Refetch unread common-prefix records. Cap positions from the corrected epoch at
            // its boundary, but preserve records already delivered from a newer leader epoch.
            long resumeOffset = BoundDivergingResumeOffset(
                _positions.GetValueOrDefault(partition, reset.EndOffset),
                GetLastConsumedLeaderEpoch(partition),
                reset);

            if (TryGetActiveConsumedPosition(
                    partition,
                    out long activePosition,
                    out int activeLeaderEpoch,
                    includeFilteredProgress: false))
            {
                resumeOffset = Math.Max(
                    resumeOffset,
                    BoundDivergingResumeOffset(activePosition, activeLeaderEpoch, reset));
            }

            foreach (PendingFetchData pending in _pendingFetches)
            {
                // The reset invalidates the fetch epoch. Preserve only delivered records;
                // filtered/control progress from that stale fetch cannot override the broker's
                // divergence boundary.
                if (TryGetConsumedPosition(
                        pending,
                        out TopicPartition pendingPartition,
                        out long nextOffset,
                        out int pendingLeaderEpoch,
                        includeFilteredProgress: false)
                    && pendingPartition.Equals(partition))
                {
                    resumeOffset = Math.Max(
                        resumeOffset,
                        BoundDivergingResumeOffset(nextOffset, pendingLeaderEpoch, reset));
                }
            }

            foreach (PendingFetchData pending in _pausedPendingFetches)
            {
                if (TryGetConsumedPosition(
                        pending,
                        out TopicPartition pendingPartition,
                        out long nextOffset,
                        out int pendingLeaderEpoch)
                    && pendingPartition.Equals(partition))
                {
                    resumeOffset = Math.Max(
                        resumeOffset,
                        BoundDivergingResumeOffset(nextOffset, pendingLeaderEpoch, reset));
                }
            }

            SetFetchPosition(partition, resumeOffset);
            SetPosition(partition, resumeOffset, dirty: false);
            // Clearing the pending fetch bypasses its normal position flush. Discard the
            // matching auto-commit snapshot so a later commit/position read cannot restore
            // the pre-divergence leader epoch after the reset below clears it.
            ClearActiveConsumedPosition(partition);
            // The diverging epoch is the last common epoch, not the new leader epoch.
            // Reusing it would make every subsequent fetch report the same divergence.
            ClearLastConsumedLeaderEpoch(partition);
            LogDivergingEpochReset(
                partition.Topic,
                partition.Partition,
                resumeOffset,
                reset.EndOffset,
                reset.Epoch);
            // The broker's end offset decides the position here, not the reset policy.
            RecordOffsetReset(partition, DekafDiagnostics.OffsetResetLogTruncation, policy: null);
        }

        return truncationOffsets is null ? null : new LogTruncationException(truncationOffsets);
    }

    private static long BoundDivergingResumeOffset(
        long nextOffset,
        int consumedLeaderEpoch,
        (long EndOffset, int Epoch) reset)
    {
        return nextOffset > reset.EndOffset && consumedLeaderEpoch <= reset.Epoch
            ? reset.EndOffset
            : nextOffset;
    }

    private bool HasPendingCoordinatorRevocations()
    {
        return Volatile.Read(ref _coordinatorRevokedPartitionsPendingFetchClearPending) != 0;
    }

    private bool IsCurrentlyAssigned(TopicPartition partition)
    {
        return _assignmentSnapshot.Contains(partition);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasPendingFetchClear(TopicPartition partition)
    {
        return Volatile.Read(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent) != 0
        && _coordinatorRevokedPartitionsPendingFetchClear.ContainsKey(partition);
    }

    private bool TryRecoverMissingPendingFetchClearMarkers()
    {
        if (Volatile.Read(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent) != 0
            && Volatile.Read(ref _coordinatorRevokedPartitionsPendingFetchClearPending) != 0)
        {
            return false;
        }

        if (_coordinatorRevokedPartitionsPendingFetchClear.IsEmpty)
        {
            return false;
        }

        bool recovered;
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            recovered = TryRecoverMissingPendingFetchClearMarkersLocked();
        }

        if (!recovered)
        {
            return false;
        }

        LogRecoveredPendingFetchClearInvariant();
        return true;
    }

    private bool TryRecoverMissingPendingFetchClearMarkersLocked()
    {
        if (_coordinatorRevokedPartitionsPendingFetchClear.IsEmpty)
        {
            return false;
        }

        bool recovered = false;
        if (Volatile.Read(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent) == 0)
        {
            _batchIterationEpoch.BeginPublication();
            try
            {
                Volatile.Write(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent, 1);
            }
            finally
            {
                _batchIterationEpoch.EndPublication();
            }

            recovered = true;
        }

        if (_stagedDivergingEpochResetBatches == 0
            && Volatile.Read(ref _coordinatorRevokedPartitionsPendingFetchClearPending) == 0)
        {
            Volatile.Write(ref _coordinatorRevokedPartitionsPendingFetchClearPending, 1);
            recovered = true;
        }

        return recovered;
    }

    private BatchIterationStatus GetBatchIterationStatus(TopicPartition partition)
    {
        bool canContinue = CanContinueBatchIterationWithPause(partition, out bool paused);
        return canContinue
            ? BatchIterationStatus.Continue
            : paused
                ? BatchIterationStatus.Paused
                : BatchIterationStatus.Stopped;
    }

    private bool CanContinueBatchIterationWithPause(TopicPartition partition, out bool paused)
    {
        // Revocation/diverging-epoch discard owns invalid data even when Pause also
        // contains the partition. Only a still-valid paused record may be redelivered.
        if (HasPendingFetchClear(partition))
        {
            paused = false;
            return false;
        }

        if (!IsCurrentlyAssigned(partition))
        {
            paused = false;
            return false;
        }

        paused = _pausedSnapshot.Contains(partition);
        return !paused;
    }

    private bool IsFetchBufferEpochStale(TopicPartition partition, int fetchBufferEpoch)
    {
        return fetchBufferEpoch < Volatile.Read(ref _minimumFetchBufferEpoch)
        || (_minimumFetchBufferEpochsByPartition.TryGetValue(partition, out int minimumEpoch)
            && fetchBufferEpoch < minimumEpoch);
    }

    private int GetMinimumFetchBufferEpoch(TopicPartition partition)
    {
        int minimumEpoch = Volatile.Read(ref _minimumFetchBufferEpoch);
        return _minimumFetchBufferEpochsByPartition.TryGetValue(partition, out int partitionMinimumEpoch)
            && partitionMinimumEpoch > minimumEpoch
                ? partitionMinimumEpoch
                : minimumEpoch;
    }

    private bool ShouldDropStaleFetchPartition(TopicPartition partition, int fetchBufferEpoch)
    {
        return IsFetchBufferEpochStale(partition, fetchBufferEpoch)
        || _coordinatorRevokedPartitionsPendingFetchClear.ContainsKey(partition)
        || !IsCurrentlyAssigned(partition);
    }

    private void InvalidateAllFetchesLocked()
    {
        _bufferedBatchProof?.InvalidateAll();
        int minimumEpoch = Interlocked.Increment(ref _fetchBufferEpoch);
        Volatile.Write(ref _minimumFetchBufferEpoch, minimumEpoch);
        _minimumFetchBufferEpochsByPartition.Clear();
    }

    // Set variant: the struct enumerator keeps seek and skipped-batch release allocation-free.
    private void InvalidateFetchesForPartitionSetLocked(HashSet<TopicPartition> partitions)
    {
        int minimumEpoch = Interlocked.Increment(ref _fetchBufferEpoch);
        foreach (TopicPartition partition in partitions)
        {
            _bufferedBatchProof?.Invalidate(partition);
            _minimumFetchBufferEpochsByPartition[partition] = minimumEpoch;
        }
    }

    private void InvalidateFetchesForPartitionsLocked(IEnumerable<TopicPartition> partitions)
    {
        int minimumEpoch = Interlocked.Increment(ref _fetchBufferEpoch);
        foreach (TopicPartition partition in partitions)
        {
            _bufferedBatchProof?.Invalidate(partition);
            _minimumFetchBufferEpochsByPartition[partition] = minimumEpoch;
        }
    }

    private async ValueTask WritePrefetchedItemsAsync(
        IReadOnlyList<PendingFetchData> pendingItems,
        int fetchBufferEpoch,
        CancellationToken cancellationToken)
    {
        // Count the whole response with one atomic. Each fetch's size was summed when it was
        // created; a fetch that is dropped instead of published is subtracted again, once per wait
        // or at the end.
        long trackedBytes = 0;
        for (int j = 0; j < pendingItems.Count; j++)
        {
            trackedBytes += pendingItems[j].PrefetchedBytes;
        }

        Interlocked.Add(ref _prefetchedBytes, trackedBytes);
        long unpublishedBytes = 0;
        int i = 0;
        try
        {
            while (i < pendingItems.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // One lock acquisition publishes every fetch that fits; it is released only to
                // wait for buffer space.
                lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
                {
                    while (i < pendingItems.Count)
                    {
                        PendingFetchData pending = pendingItems[i];

                        // Seek uses this same lock, so a fetch is either published before its
                        // invalidation and drained, or observes the new epoch and is dropped.
                        if (ShouldDropStaleFetchPartition(pending.TopicPartition, fetchBufferEpoch))
                        {
                            i++;
                            unpublishedBytes += pending.PrefetchedBytes;
                            pending.Dispose();
                            continue;
                        }

                        // Replica routing can leave overlapping responses in flight.
                        // Refresh the floor at publication, after earlier responses have
                        // advanced the fetch position, including after a full-buffer wait.
                        TopicPartition partition = pending.TopicPartition;
                        pending.RaiseStartOffset(_fetchPositions.GetValueOrDefault(partition, -1));
                        long nextOffset = pending.FetchEndOffsetExclusive;
                        int nextOffsetLeaderEpoch = pending.FetchEndLeaderEpoch;
                        bool hasRecords = pending.GetBatches().Count > 0;
                        // Claimed under this lock, before the write: overlapping responses can each
                        // carry an error for the same position, and the reader may deliver the
                        // error, and remove the claim, as soon as it is written.
                        bool claimsPosition = pending.ClaimsFetchPosition;
                        long errorPosition = PendingFetchData.NoErrorClaim;
                        if (claimsPosition)
                        {
                            errorPosition = _fetchPositions.GetValueOrDefault(partition, -1);
                            if (_queuedFetchErrorPositions.TryGetValue(partition, out long queuedAt)
                                && queuedAt == errorPosition)
                            {
                                i++;
                                unpublishedBytes += pending.PrefetchedBytes;
                                pending.Dispose();
                                continue;
                            }

                            _queuedFetchErrorPositions[partition] = errorPosition;
                            pending.ClaimedErrorPosition = errorPosition;
                        }

                        if (_prefetchBuffer.TryWrite(pending))
                        {
                            // Published: the reader owns it now and releases its bytes.
                            i++;
                            RearmPartitionEofForPublishedRecords(partition, hasRecords, nextOffset);
                            // The reader can dispose pending immediately after TryWrite.
                            // Use captured values, and never advance for an unpublished item.
                            UpdateFetchPositionsFromPrefetch(
                                partition, nextOffset, nextOffsetLeaderEpoch, fetchBufferEpoch);
                            continue;
                        }

                        if (claimsPosition)
                        {
                            _queuedFetchErrorPositions.TryRemove(
                                new KeyValuePair<TopicPartition, long>(partition, errorPosition));
                            pending.ClaimedErrorPosition = PendingFetchData.NoErrorClaim;
                        }

                        break;
                    }
                }

                if (i < pendingItems.Count)
                {
                    // Return dropped fetches' bytes before a wait that can be long.
                    ReleasePrefetchedBytes(unpublishedBytes);
                    unpublishedBytes = 0;
                    await _prefetchBuffer.WaitToWriteAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            for (int j = i; j < pendingItems.Count; j++)
            {
                unpublishedBytes += pendingItems[j].PrefetchedBytes;
                pendingItems[j].Dispose();
            }

            throw;
        }
        finally
        {
            ReleasePrefetchedBytes(unpublishedBytes);
        }
    }

    private void DrainPrefetchBufferForPartitions(HashSet<TopicPartition> partitionsToRemove)
    {
        PreparePendingFetchesForDelivery();
        DrainPrefetchBufferForPartitionsCore(partitionsToRemove);
    }

    private void DrainPrefetchBufferForPartitionsCore(HashSet<TopicPartition> partitionsToRemove)
    {
        // O(n) over the prefetch buffer is acceptable on this infrequent rebalance path.
        while (_prefetchBuffer.TryRead(out PendingFetchData? prefetched))
        {
            ReleasePrefetchedBytes(prefetched.PrefetchedBytes);
            if (partitionsToRemove.Contains(prefetched.TopicPartition))
            {
                ReleaseFetchErrorClaim(prefetched);
                prefetched.Dispose();
            }
            else
            {
                EnqueuePendingFetch(prefetched);
            }
        }
    }

    public void Pause(params TopicPartition[] partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);

        List<TopicPartition>? changedPartitions = null;
        lock (_pauseStateLock)
        {
            foreach (TopicPartition partition in partitions)
            {
                if (_coordinator is not { IsDeliveringAssignedCallback: true })
                {
                    if (_paused.TryAdd(partition, 0))
                    {
                        AfterPartitionPausedForTest?.Invoke(this, partition);
                        (changedPartitions ??= []).Add(partition);
                    }

                    continue;
                }

                // Decided before anything changes, and atomic with the revocation hook: a pause
                // from a callback whose ownership has ended is a no-op; otherwise the pause and its
                // marker are one step, so the hook flips the marker of a pause it races with.
                lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
                {
                    if (IsStaleAssignedCallbackPartitionLocked(partition, out bool isCallbackPartition))
                    {
                        LogStaleRebalanceCallbackCallIgnored(nameof(Pause), partition.Topic, partition.Partition);
                        continue;
                    }

                    if (_paused.TryAdd(partition, 0))
                    {
                        AfterPartitionPausedForTest?.Invoke(this, partition);
                        (changedPartitions ??= []).Add(partition);
                    }

                    // Also when already paused: that pause may be the previous ownership's, which
                    // sync clears.
                    if (isCallbackPartition)
                    {
                        _rebalancePausedPartitions[partition] = true;
                    }
                }
            }
        }

        if (changedPartitions is null)
        {
            return;
        }

        PublishPausedSnapshot();
        UpdateCachesForPausedPartitions(changedPartitions);
    }

    public void Resume(params TopicPartition[] partitions)
    {
        ArgumentNullException.ThrowIfNull(partitions);

        List<TopicPartition>? changedPartitions = null;
        lock (_pauseStateLock)
        {
            foreach (TopicPartition partition in partitions)
            {
                if (_coordinator is { IsDeliveringAssignedCallback: true })
                {
                    // A callback whose ownership has ended must not resume the new ownership.
                    bool stale;
                    lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
                    {
                        stale = IsStaleAssignedCallbackPartitionLocked(partition, out _);
                    }

                    if (stale)
                    {
                        LogStaleRebalanceCallbackCallIgnored(nameof(Resume), partition.Topic, partition.Partition);
                        continue;
                    }
                }

                if (_paused.TryRemove(partition, out _))
                {
                    _rebalancePausedPartitions.TryRemove(partition, out _);
                    (changedPartitions ??= []).Add(partition);
                }
            }
        }

        if (changedPartitions is null)
        {
            return;
        }

        PublishPausedSnapshot();
        UpdateCachesForResumedPartitions(changedPartitions);
        _prefetchResumed.Signal();
        WakePausedDirectFetch();
        _prefetchBuffer.SignalReader();
    }

    private void WakePausedDirectFetch()
    {
        lock (_pausedDirectFetchCancellationSourceLock)
        {
            CancellationTokenSource? consumeCts = _pausedDirectFetchCancellationSource;

            // Taking the source marks this cancellation as a wake. Clear it before Cancel,
            // which can run the waiter's continuation inline.
            Volatile.Write(ref _pausedDirectFetchCancellationSource, null);
            consumeCts?.Cancel();
        }
    }

    private void CancelActiveConsumeOperations()
    {
        foreach (CancellationTokenSource cts in _activeConsumeCancellationSources.Keys)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                continue;
            }
        }
    }

    public WatermarkOffsets? GetWatermarkOffsets(TopicPartition topicPartition)
    {
        return _watermarks.TryGetValue(topicPartition, out WatermarkCacheEntry? entry)
            ? entry.ReadWatermarks()
            : null;
    }

    public long? GetCurrentLag(TopicPartition partition)
    {
        if (Volatile.Read(ref _consumerDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }

        ThrowIfClosed();

        int assignmentVersion = Volatile.Read(ref _assignmentEnsureVersion);
        if (!_assignmentSnapshot.Contains(partition)
            || ObservePosition(partition) is not { } position
            || position < 0
            || !_watermarks.TryGetValue(partition, out WatermarkCacheEntry? watermarks))
        {
            return null;
        }

        return CalculateLagIfAssignmentUnchanged(assignmentVersion, position, watermarks);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long? CalculateLagIfAssignmentUnchanged(
        int assignmentVersion,
        long position,
        WatermarkCacheEntry watermarks)
    {
        long lag = CalculateLag(position, watermarks.ReadLagEndOffset());
        return assignmentVersion == Volatile.Read(ref _assignmentEnsureVersion) ? lag : null;
    }

    public ValueTask<long?> QueryCurrentLagAsync(
        TopicPartition partition,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _consumerDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }

        ThrowIfClosed();
        ThrowIfNotInitialized();
        cancellationToken.ThrowIfCancellationRequested();

        if (!_assignmentSnapshot.Contains(partition)
            || ObservePosition(partition) is not { } position
            || position < 0
            || !_watermarkAssignmentVersions.TryGetValue(partition, out int assignmentVersion))
        {
            return new ValueTask<long?>((long?)null);
        }

        return QueryCurrentLagCoreAsync(partition, assignmentVersion, cancellationToken);
    }

    private async ValueTask<long?> QueryCurrentLagCoreAsync(
        TopicPartition partition,
        int assignmentVersion,
        CancellationToken cancellationToken)
    {
        (long Offset, int LeaderEpoch, long UpdateSequence) latestOffset = await QueryLatestOffsetCoreAsync(partition, cancellationToken)
            .ConfigureAwait(false);
        lock (_snapshotStateGate)
        {
            if (!_assignmentSnapshot.Contains(partition)
                || ObservePosition(partition) is not { } position
                || position < 0
                || !_watermarkAssignmentVersions.TryGetValue(partition, out int currentVersion)
                || currentVersion != assignmentVersion)
            {
                return null;
            }

            UpdateCachedLagEndOffset(
                partition,
                latestOffset.Offset,
                latestOffset.LeaderEpoch,
                latestOffset.UpdateSequence);
            return CalculateLag(position, latestOffset.Offset);
        }
    }

    private static long CalculateLag(long position, long endOffset)
    {
        return position >= endOffset ? 0 : endOffset - position;
    }

    private static ListOffsetsRequest CreateWatermarkListOffsetsRequest(
        TopicPartition topicPartition,
        IsolationLevel isolationLevel,
        long timestamp,
        int currentLeaderEpoch)
    {
        return new()
        {
            ReplicaId = -1,
            IsolationLevel = isolationLevel,
            Topics =
            [
                new ListOffsetsRequestTopic
                {
                    Name = topicPartition.Topic,
                    Partitions =
                    [
                        new ListOffsetsRequestPartition
                        {
                            PartitionIndex = topicPartition.Partition,
                            Timestamp = timestamp,
                            CurrentLeaderEpoch = currentLeaderEpoch
                        }
                    ]
                }
            ]
        };
    }

    private static ListOffsetsResponsePartition? FindListOffsetsPartition(
        ListOffsetsResponse response,
        TopicPartition topicPartition)
    {
        foreach (ListOffsetsResponseTopic topic in response.Topics)
        {
            if (topic.Name != topicPartition.Topic)
            {
                continue;
            }

            foreach (ListOffsetsResponsePartition partition in topic.Partitions)
            {
                if (partition.PartitionIndex == topicPartition.Partition)
                {
                    return partition;
                }
            }

            return null;
        }

        return null;
    }

    private ValueTask<TResponse> SendWithWatermarkWriteSequenceAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        IKafkaConnection connection,
        TRequest request,
        short apiVersion,
        CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>, IRequestWriteSequenceTarget
        where TResponse : IKafkaResponse
    {
        request.WriteSequenceSource = this;
        if (connection is IKafkaRequestWriteObserverConnection writeObserverConnection)
        {
            return writeObserverConnection.SendWithWriteObservationAsync<TRequest, TResponse>(
                request,
                apiVersion,
                request.RequestWriteStarted,
                cancellationToken);
        }

        request.RequestWriteStarted();
        return connection.SendWithClientTelemetryAsync<TRequest, TResponse>(request, apiVersion, _telemetryMetricCollector, cancellationToken);
    }

    long IRequestWriteSequenceSource.NextRequestWriteSequence()
    {
        return Interlocked.Increment(ref _watermarkUpdateSequence);
    }

    ClientTelemetryMetricCollector IClientTelemetrySource.TelemetryMetricCollector => _telemetryMetricCollector;

    private async ValueTask<(long Offset, int LeaderEpoch, long UpdateSequence)> QueryLatestOffsetCoreAsync(
        TopicPartition topicPartition,
        CancellationToken cancellationToken)
    {
        using var apiTimeout = new ApiTimeoutScope(_options.DefaultApiTimeoutMs, cancellationToken);
        try
        {
            return await RetryHelper.WithRetryAsync(async () =>
            {
                KafkaConnectionLease? connectionLease = await GetPartitionLeaderControlConnectionAsync(
                        topicPartition,
                        apiTimeout.Token)
                    .ConfigureAwait(false);
                if (connectionLease is null)
                {
                    throw new KafkaException(ErrorCode.LeaderNotAvailable, $"No leader found for partition {topicPartition}");
                }

                using KafkaConnectionLease lease = connectionLease.Value;
                IKafkaConnection connection = lease.Connection;

                short listOffsetsVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    ApiKey.ListOffsets,
                    ListOffsetsRequest.LowestSupportedVersion,
                    ListOffsetsRequest.HighestSupportedVersion);
                ListOffsetsRequest request = CreateWatermarkListOffsetsRequest(
                    topicPartition,
                    _options.IsolationLevel,
                    LatestOffsetTimestamp,
                    GetCurrentLeaderEpoch(topicPartition));
                ListOffsetsResponse response = await SendWithWatermarkWriteSequenceAsync<ListOffsetsRequest, ListOffsetsResponse>(
                        connection,
                        request,
                        listOffsetsVersion,
                        apiTimeout.Token)
                    .ConfigureAwait(false);
                long watermarkUpdateSequence = ((IRequestWriteSequenceTarget)request).WriteSequence;
                ListOffsetsResponsePartition? partitionResponse = FindListOffsetsPartition(response, topicPartition);

                if (partitionResponse is null)
                {
                    throw new KafkaException(
                        ErrorCode.UnknownServerError,
                        $"Failed to query latest offset for {topicPartition}: missing partition response");
                }

                if (partitionResponse.ErrorCode != ErrorCode.None)
                {
                    throw KafkaException.FromErrorCode(
                        partitionResponse.ErrorCode,
                        $"Failed to query latest offset for {topicPartition}: {partitionResponse.ErrorCode}");
                }

                return (partitionResponse.Offset, partitionResponse.LeaderEpoch, watermarkUpdateSequence);
            }, _metadataManager, apiTimeout.Token, _options.RetryBackoffMs, _options.RetryBackoffMaxMs,
                deadline: OffsetLookupDeadline(nameof(QueryCurrentLagAsync), Timeout.InfiniteTimeSpan))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (apiTimeout.DefaultTimeoutExpired)
        {
            throw apiTimeout.CreateTimeoutException(nameof(QueryCurrentLagAsync), ex);
        }
    }

    public ValueTask<WatermarkOffsets> QueryWatermarkOffsetsAsync(
        TopicPartition topicPartition,
        CancellationToken cancellationToken = default)
    {
        int? assignmentGeneration = _watermarkAssignmentVersions.TryGetValue(topicPartition, out int generation)
            ? generation
            : null;
        return QueryWatermarkOffsetsCoreAsync(
            topicPartition,
            cacheResult: true,
            assignmentGeneration,
            cancellationToken);
    }

    private async ValueTask<WatermarkOffsets> QueryWatermarkOffsetsCoreAsync(
        TopicPartition topicPartition,
        bool cacheResult,
        int? assignmentGeneration,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _consumerDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }

        ThrowIfClosed();
        ThrowIfNotInitialized();

        using var apiTimeout = new ApiTimeoutScope(_options.DefaultApiTimeoutMs, cancellationToken);
        try
        {
            return await RetryHelper.WithRetryAsync(async () =>
            {
                KafkaConnectionLease? connectionLease = await GetPartitionLeaderControlConnectionAsync(topicPartition, apiTimeout.Token)
                    .ConfigureAwait(false);
                if (connectionLease is null)
                {
                    throw new KafkaException(ErrorCode.LeaderNotAvailable, $"No leader found for partition {topicPartition}");
                }

                using KafkaConnectionLease lease = connectionLease.Value;
                IKafkaConnection connection = lease.Connection;
                Guid topicId = GetTopicId(
                    _metadataManager.Metadata.CaptureSnapshot(),
                    topicPartition.Topic);

                short listOffsetsVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    ApiKey.ListOffsets,
                    ListOffsetsRequest.LowestSupportedVersion,
                    ListOffsetsRequest.HighestSupportedVersion);

                int currentLeaderEpoch = GetCurrentLeaderEpoch(topicPartition);
                ListOffsetsRequest earliestRequest = CreateWatermarkListOffsetsRequest(
                    topicPartition,
                    _options.IsolationLevel,
                    EarliestOffsetTimestamp,
                    currentLeaderEpoch);
                ListOffsetsRequest latestRequest = CreateWatermarkListOffsetsRequest(
                    topicPartition,
                    _options.IsolationLevel,
                    LatestOffsetTimestamp,
                    currentLeaderEpoch);

                Task<ListOffsetsResponse> earliestResponseTask = connection.SendWithClientTelemetryAsync<ListOffsetsRequest, ListOffsetsResponse>(
                    earliestRequest,
                    listOffsetsVersion, _telemetryMetricCollector,
                    apiTimeout.Token).AsTask();

                Task<ListOffsetsResponse> latestResponseTask = SendWithWatermarkWriteSequenceAsync<ListOffsetsRequest, ListOffsetsResponse>(
                    connection,
                    latestRequest,
                    listOffsetsVersion,
                    apiTimeout.Token).AsTask();

                await Task.WhenAll(earliestResponseTask, latestResponseTask).ConfigureAwait(false);
                long watermarkUpdateSequence = ((IRequestWriteSequenceTarget)latestRequest).WriteSequence;

                ListOffsetsResponsePartition? earliestPartitionResponse = FindListOffsetsPartition(earliestResponseTask.Result, topicPartition);

                if (earliestPartitionResponse is null)
                {
                    throw new KafkaException(ErrorCode.UnknownServerError,
                        $"Failed to query earliest offset for {topicPartition}: missing partition response");
                }

                if (earliestPartitionResponse.ErrorCode != ErrorCode.None)
                {
                    throw KafkaException.FromErrorCode(earliestPartitionResponse.ErrorCode,
                        $"Failed to query earliest offset for {topicPartition}: {earliestPartitionResponse.ErrorCode}");
                }

                long lowWatermark = earliestPartitionResponse.Offset;

                ListOffsetsResponsePartition? latestPartitionResponse = FindListOffsetsPartition(latestResponseTask.Result, topicPartition);

                if (latestPartitionResponse is null)
                {
                    throw new KafkaException(ErrorCode.UnknownServerError,
                        $"Failed to query latest offset for {topicPartition}: missing partition response");
                }

                if (latestPartitionResponse.ErrorCode != ErrorCode.None)
                {
                    throw KafkaException.FromErrorCode(latestPartitionResponse.ErrorCode,
                        $"Failed to query latest offset for {topicPartition}: {latestPartitionResponse.ErrorCode}");
                }

                long highWatermark = latestPartitionResponse.Offset;

                var watermarks = new WatermarkOffsets(lowWatermark, highWatermark);

                if (cacheResult)
                {
                    bool cacheUpdated = UpdateQueriedCachedWatermarks(
                        topicPartition,
                        lowWatermark,
                        highWatermark,
                        highWatermark,
                        assignmentGeneration,
                        latestPartitionResponse.LeaderEpoch,
                        watermarkUpdateSequence,
                        topicId);
                    if (!cacheUpdated && assignmentGeneration is null)
                    {
                        // ListOffsets responses do not carry topic IDs. Refresh identity only
                        // when a regressive unassigned snapshot was rejected as stale.
                        Guid refreshedTopicId = GetTopicId(
                            _metadataManager.Metadata.CaptureSnapshot(),
                            topicPartition.Topic);
                        if (refreshedTopicId == topicId)
                        {
                            await _metadataManager.RefreshTopicMetadataAsync(
                                    [topicPartition.Topic],
                                    _options.AllowAutoCreateTopics,
                                    cancellationToken: apiTimeout.Token)
                                .ConfigureAwait(false);
                            refreshedTopicId = GetTopicId(
                                _metadataManager.Metadata.CaptureSnapshot(),
                                topicPartition.Topic);
                        }

                        if (refreshedTopicId != topicId)
                        {
                            _ = UpdateQueriedCachedWatermarks(
                                topicPartition,
                                lowWatermark,
                                highWatermark,
                                highWatermark,
                                assignmentGeneration,
                                latestPartitionResponse.LeaderEpoch,
                                watermarkUpdateSequence,
                                refreshedTopicId);
                        }
                    }
                }

                return watermarks;
            }, _metadataManager, apiTimeout.Token, _options.RetryBackoffMs, _options.RetryBackoffMaxMs,
                deadline: OffsetLookupDeadline(nameof(QueryWatermarkOffsetsAsync), Timeout.InfiniteTimeSpan))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (apiTimeout.DefaultTimeoutExpired)
        {
            throw apiTimeout.CreateTimeoutException(nameof(QueryWatermarkOffsetsAsync), ex);
        }
    }

    private bool UpdateQueriedCachedWatermarks(
        TopicPartition partition,
        long low,
        long high,
        long lagEndOffset,
        int? assignmentGeneration,
        int leaderEpoch,
        long watermarkUpdateSequence,
        Guid topicId)
    {
        lock (_snapshotStateGate)
        {
            if (assignmentGeneration is { } expectedGeneration)
            {
                if (!_assignmentSnapshot.Contains(partition)
                    || !_watermarkAssignmentVersions.TryGetValue(partition, out int currentGeneration)
                    || currentGeneration != expectedGeneration)
                {
                    return false;
                }
            }
            else if (_assignmentSnapshot.Contains(partition)
                     || _watermarkAssignmentVersions.ContainsKey(partition))
            {
                return false;
            }

            if (assignmentGeneration is null)
            {
                var retainedEntry = new WatermarkCacheEntry(
                    low,
                    high,
                    lagEndOffset,
                    GetMinimumFetchBufferEpoch(partition),
                    leaderEpoch,
                    watermarkUpdateSequence,
                    topicId);
                if (_watermarks.TryGetValue(partition, out WatermarkCacheEntry? existingEntry))
                {
                    if (!existingEntry.TryReplaceWithNewerSnapshot(
                            _watermarks,
                            partition,
                            retainedEntry))
                    {
                        return false;
                    }
                }
                else
                {
                    _watermarks[partition] = retainedEntry;
                }

                RetainUnassignedWatermarkSnapshot(partition, retainedEntry, _assignmentSnapshot);
                return true;
            }

            if (_watermarks.TryGetValue(partition, out WatermarkCacheEntry? entry))
            {
                entry.Update(
                    low,
                    high,
                    lagEndOffset,
                    GetMinimumFetchBufferEpoch(partition),
                    leaderEpoch,
                    watermarkUpdateSequence);
                return true;
            }

            _watermarks.TryAdd(
                partition,
                new WatermarkCacheEntry(
                    low,
                    high,
                    lagEndOffset,
                    GetMinimumFetchBufferEpoch(partition),
                    leaderEpoch,
                    watermarkUpdateSequence,
                    topicId));
            return true;
        }
    }

    // Must run under _snapshotStateGate. Every unassigned cache entry owns a current
    // ticket. Refreshes replace the entry, so stale tickets cannot remove newer values.
    private void RetainUnassignedWatermarkSnapshot(
        TopicPartition partition,
        WatermarkCacheEntry entry,
        TopicPartitionSet assignmentSnapshot)
    {
        entry.AdvanceMinimumFetchBufferEpoch(GetMinimumFetchBufferEpoch(partition));
        Queue<RetainedWatermarkSnapshot> retained = _retainedWatermarkSnapshots ??=
            new Queue<RetainedWatermarkSnapshot>(MaxRetainedUnassignedWatermarkSnapshots + 1);
        retained.Enqueue(new RetainedWatermarkSnapshot(partition, entry));

        while (retained.Count > MaxRetainedUnassignedWatermarkSnapshots)
        {
            RetainedWatermarkSnapshot expired = retained.Dequeue();
            if (!assignmentSnapshot.Contains(expired.Partition))
            {
                _watermarks.TryRemove(
                    new KeyValuePair<TopicPartition, WatermarkCacheEntry>(
                        expired.Partition,
                        expired.Entry));
            }
        }
    }

    private readonly record struct RetainedWatermarkSnapshot(
        TopicPartition Partition,
        WatermarkCacheEntry Entry);

    /// <inheritdoc />
    public async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _consumerDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }

        ThrowIfClosed();

        // Fast path: already initialized (volatile read provides acquire semantics)
        if (_initialized)
        {
            return;
        }

        using var apiTimeout = new ApiTimeoutScope(_options.DefaultApiTimeoutMs, cancellationToken);
        try
        {
            await SemaphoreHelper.AcquireOrThrowDisposedAsync(
                _initLock,
                nameof(KafkaConsumer<TKey, TValue>),
                apiTimeout.Token).ConfigureAwait(false);
            try
            {
                // Double-check after acquiring lock
                if (_initialized)
                {
                    return;
                }

                await _metadataManager.InitializeAsync(apiTimeout.Token).ConfigureAwait(false);
                await _telemetryManager.StartAsync(apiTimeout.Token).ConfigureAwait(false);
                _initialized = true;
            }
            finally
            {
                SemaphoreHelper.ReleaseSafely(_initLock);
            }
        }
        catch (OperationCanceledException ex) when (apiTimeout.DefaultTimeoutExpired)
        {
            throw apiTimeout.CreateTimeoutException(nameof(InitializeAsync), ex);
        }
    }

    /// <summary>
    /// Throws <see cref="ObjectDisposedException"/> once close has finished. A cancelled close can leave
    /// rebalance callbacks running or queued for disposal to deliver; those can still use the consumer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfClosed()
    {
        if (Volatile.Read(ref _closeCompleted) != 0)
        {
            ThrowClosedUnlessInRebalanceCallback();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowClosedUnlessInRebalanceCallback()
    {
        if (_coordinator is not { IsInsideRebalanceCallback: true })
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> if the consumer has not been initialized.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfNotInitialized()
    {
        if (!_initialized)
        {
            ThrowNotInitialized();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowNotInitialized()
    {
        throw new InvalidOperationException(
            "Call InitializeAsync() or use BuildAsync() before consuming messages.");
    }

    /// <summary>
    /// Refreshes the subscription topics based on the current topic filter.
    /// Rate-limited to avoid excessive metadata requests (30 second interval).
    /// </summary>
    /// <returns>True if the subscription changed.</returns>
    private async ValueTask<bool> RefreshFilteredTopicsAsync(Func<string, bool> filter, CancellationToken cancellationToken)
    {
        if (!IsFilterRefreshDue())
        {
            return false;
        }

        long now = Dekaf.MonotonicClock.GetMilliseconds();
        long previousRefresh = Volatile.Read(ref _lastFilterRefreshTicks);

        Volatile.Write(ref _lastFilterRefreshTicks, now);

        // Refresh metadata to get all topics (null = all topics)
        try
        {
            await _metadataManager.RefreshMetadataAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsFatalFilterRefreshError(ex))
        {
            // This refresh is best-effort and runs on the foreground poll: a cluster-wide blip
            // must not throw a transport failure out of ConsumeAsync. The caller's cancellation
            // wins over a failure that raced it.
            cancellationToken.ThrowIfCancellationRequested();

            // An established subscription stays usable until the next regular refresh. Without
            // one the consumer has nothing to fetch, so try again after a retry backoff.
            int currentCount = _subscriptionSnapshot.Count;
            long retryMs = currentCount == 0 ? _options.RetryBackoffMaxMs : FilterRefreshIntervalMilliseconds;
            Volatile.Write(ref _lastFilterRefreshTicks, now - FilterRefreshIntervalMilliseconds + retryMs);
            LogPatternSubscriptionRefreshFailed(ex, currentCount, retryMs);
            return false;
        }
        catch
        {
            RestoreFilterRefreshDue(previousRefresh, now);
            throw;
        }

        IReadOnlyList<TopicInfo> allTopics = _metadataManager.Metadata.GetTopics();
        bool changed = false;

        // Build new subscription from matching topics
        var newTopics = new HashSet<string>();
        try
        {
            foreach (TopicInfo topic in allTopics)
            {
                // Skip internal topics (e.g., __consumer_offsets, __transaction_state)
                if (topic.IsInternal)
                {
                    continue;
                }

                if (filter(topic.Name))
                {
                    newTopics.Add(topic.Name);
                }
            }
        }
        catch (Exception ex) when (IsFatalFilterRefreshError(ex))
        {
            // A fatal failure from the caller's filter also leaves the refresh due.
            RestoreFilterRefreshDue(previousRefresh, now);
            throw;
        }

        // Check if subscription changed (use volatile snapshot — already published, avoids allocation)
        StringSet currentKeys = _subscriptionSnapshot;
        if (newTopics.Count != currentKeys.Count || !newTopics.SetEquals(currentKeys))
        {
            _subscription.Clear();
            foreach (string topic in newTopics)
            {
                _subscription.TryAdd(topic, 0);
            }

            PublishSubscriptionSnapshot();
            changed = true;

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                string topics = string.Join(", ", _subscription.Keys);
                LogPatternSubscriptionMatched(_subscription.Count, topics);
            }
        }

        return changed;
    }

    /// <summary>
    /// Leaves the filter refresh due after a fatal failure. The prefetch loop logs a fatal failure only
    /// at Debug, so the next foreground poll must repeat the refresh and throw it to the caller. A
    /// concurrent refresh that already advanced the timestamp wins.
    /// </summary>
    private void RestoreFilterRefreshDue(long previousRefresh, long attemptStarted)
    {
        Interlocked.CompareExchange(ref _lastFilterRefreshTicks, previousRefresh, attemptStarted);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask RecordPollAsync(CancellationToken cancellationToken)
    {
        return _coordinator is { } coordinator
            ? coordinator.RecordPollAsync(cancellationToken)
            : ValueTask.CompletedTask;
    }

    internal async ValueTask EnsureAssignmentForPollAsync(CancellationToken cancellationToken)
    {
        ConsumerCoordinator? coordinator = _coordinator;
        coordinator?.BeginForegroundPollActivity();
        try
        {
            ValueTask assignment = EnsureAssignmentAsync(deliverRebalanceCallbacks: true, cancellationToken);
            if (assignment.IsCompletedSuccessfully)
            {
                assignment.GetAwaiter().GetResult();
                return;
            }

            // This helper is also reached by buffered asynchronous deserializers.
            // Record only an actual assignment wait, never a clock read per record.
            _telemetryMetricCollector.StandardMetrics?.BeginPollWait();
            try
            {
                await assignment.ConfigureAwait(false);
            }
            finally
            {
                _telemetryMetricCollector.StandardMetrics?.EndPollWait();
            }
        }
        finally
        {
            coordinator?.EndForegroundPollActivity();
        }
    }

    internal async ValueTask DelayForForegroundPollAsync(int milliseconds, CancellationToken cancellationToken)
    {
        ConsumerCoordinator? coordinator = _coordinator;
        coordinator?.BeginForegroundPollActivity();
        _telemetryMetricCollector.StandardMetrics?.BeginPollWait();
        try
        {
            await Task.Delay(milliseconds, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            coordinator?.EndForegroundPollActivity();
            _telemetryMetricCollector.StandardMetrics?.EndPollWait();
        }
    }

    /// <summary>Synchronizes the assignment as a read does, delivering queued rebalance callbacks.</summary>
    internal ValueTask EnsureAssignmentAsync(CancellationToken cancellationToken)
    {
        return EnsureAssignmentAsync(deliverRebalanceCallbacks: true, cancellationToken);
    }

    /// <param name="deliverRebalanceCallbacks">
    /// True for a read, which delivers queued rebalance callbacks and joins the group. False for
    /// the prefetch loop, which leaves both to the read, so a callback never runs while the
    /// application is between reads.
    /// </param>
    internal async ValueTask EnsureAssignmentAsync(bool deliverRebalanceCallbacks, CancellationToken cancellationToken)
    {
        // Refresh pattern subscription BEFORE acquiring the lock — RefreshFilteredTopicsAsync
        // only touches thread-safe structures (ConcurrentDictionary, volatile snapshots,
        // MetadataManager with its own locking) and involves a network call that would block
        // both the consume loop and prefetch loop if done under _assignmentLock.
        // Capture to local to avoid TOCTOU: Subscribe() can set _topicFilter = null concurrently.
        Func<string, bool>? topicFilter = _topicFilter;
        if (topicFilter is not null)
        {
            await RefreshFilteredTopicsAsync(topicFilter, cancellationToken).ConfigureAwait(false);
        }

        ConsumerCoordinator? coordinator = _coordinator;
        // Before the subscription: a subscription change after this read makes the generation stale.
        int subscriptionGeneration = coordinator?.SubscriptionGeneration ?? 0;
        StringSet subscriptionSnapshot = _subscriptionSnapshot;
        string? topicPattern = _topicPattern;
        if ((subscriptionSnapshot.Count != 0 || topicPattern is not null) && coordinator is not null)
        {
            BeforeEnsureActiveGroupForTest?.Invoke();
            await coordinator.EnsureActiveGroupAsync(
                    subscriptionSnapshot,
                    topicPattern,
                    subscriptionGeneration,
                    deliverRebalanceCallbacks,
                    cancellationToken)
                .ConfigureAwait(false);

            if (IsCoordinatorAssignmentSyncCurrent(coordinator, out int coordinatorAssignmentVersion))
            {
                coordinator.AcknowledgeAssignmentSync(coordinatorAssignmentVersion);
                return;
            }
        }
        else if (IsManualAssignmentEnsureCurrent())
        {
            return;
        }

        // Serialize the write path: both ConsumeAsync and PrefetchLoopAsync call this method
        // concurrently. Without synchronization, concurrent access to non-thread-safe
        // _assignment HashSet causes NullReferenceException during enumeration.
        // Readers use the volatile _assignmentSnapshot instead of acquiring this lock.
        bool rejoinRequired = false;
        while (true)
        {
            // Position initialization found the member had left the group. Rejoin here, outside
            // the assignment lock: the rejoin delivers rebalance callbacks, and a callback's seek
            // takes that lock.
            if (rejoinRequired && coordinator is not null)
            {
                // The read rejoins; the prefetch loop leaves the rejoin and its callbacks to it.
                if (!deliverRebalanceCallbacks)
                {
                    return;
                }

                rejoinRequired = false;
                subscriptionGeneration = coordinator.SubscriptionGeneration;
                subscriptionSnapshot = _subscriptionSnapshot;
                topicPattern = _topicPattern;
                if (subscriptionSnapshot.Count != 0 || topicPattern is not null)
                {
                    await coordinator.EnsureActiveGroupAsync(
                            subscriptionSnapshot,
                            topicPattern,
                            subscriptionGeneration,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            // A new assignment is synchronized only after its OnPartitionsAssigned has run, so a
            // seek the callback stages is applied before fetching starts. Waited for before the
            // assignment lock: the callback's seek takes that lock.
            if (coordinator is not null)
            {
                // The read delivers them itself: no other flow does.
                if (deliverRebalanceCallbacks)
                {
                    await coordinator.DeliverAssignmentCallbacksAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await coordinator.WaitForAssignmentCallbacksAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await SemaphoreHelper.AcquireOrThrowDisposedAsync(_assignmentLock, nameof(KafkaConsumer<TKey, TValue>), cancellationToken).ConfigureAwait(false);
            (ConsumerCoordinator Coordinator, HashSet<TopicPartition> Partitions)? unacknowledgedCoordinatorRevocations = null;
            try
            {
                coordinator = _coordinator;
                if ((!_subscription.IsEmpty || topicPattern is not null) && coordinator is not null)
                {
                    // A newer assignment was published after the wait above: wait for its
                    // callbacks too before taking the snapshot.
                    if (coordinator.HasPendingAssignmentCallbacks())
                    {
                        continue;
                    }

                    BeforeCoordinatorAssignmentSnapshotForTest?.Invoke();
                    (TopicPartitionSet Assignment, int Version, HashSet<TopicPartition>? Revocations, HashSet<TopicPartition> NewlyExpandedPartitions, Dictionary<TopicPartition, long>? RevocationSequences) snapshot;
                    if (deliverRebalanceCallbacks)
                    {
                        // Only the read runs a revocation commit, and not while it holds this
                        // lock: release it and deliver the commit at the top of the loop.
                        if (!coordinator.TryGetAssignmentSnapshotAndDrainRevocations(out snapshot, out _))
                        {
                            continue;
                        }
                    }
                    else
                    {
                        snapshot = await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(cancellationToken)
                            .ConfigureAwait(false);
                    }

                    (TopicPartitionSet coordinatorAssignment, int coordinatorAssignmentVersion, HashSet<TopicPartition>? coordinatorRevocations, HashSet<TopicPartition> newlyExpandedPartitions, Dictionary<TopicPartition, long>? coordinatorRevocationSequences) =
                        snapshot;
                    if (coordinatorRevocationSequences is not null)
                    {
                        foreach (KeyValuePair<TopicPartition, long> drained in coordinatorRevocationSequences)
                        {
                            if (!_drainedRevocationSequences.TryGetValue(drained.Key, out long current)
                                || current < drained.Value)
                            {
                                _drainedRevocationSequences[drained.Key] = drained.Value;
                            }
                        }
                    }

                    IReadOnlyDictionary<TopicPartition, long>? drainedRevocations = coordinatorRevocations is null ? null : coordinator.DrainedRevocationGenerations;
                    if (coordinatorRevocations is not null)
                    {
                        unacknowledgedCoordinatorRevocations = (coordinator, coordinatorRevocations);
                    }

                    // A broker can classify expanded partitions even when the client has not
                    // configured a distinct reset policy. Acknowledge that advisory metadata,
                    // but keep initialized positions and buffered data untouched.
                    if (_options.AutoOffsetResetNewPartitions is null
                        && newlyExpandedPartitions.Count != 0)
                    {
                        coordinator.AcknowledgeInitializedPartitions(
                            newlyExpandedPartitions,
                            coordinatorAssignmentVersion);
                        newlyExpandedPartitions = [];
                    }

                    // Set equality alone is insufficient: the assignment can change away and back
                    // between polls. Unseen revocations require stale-fetch cleanup and position reset.
                    if (_assignment.SetEquals(coordinatorAssignment)
                        && coordinatorRevocations is null
                        && newlyExpandedPartitions.Count == 0
                        && HasInitializedFetchPositions(coordinatorAssignment))
                    {
                        if (coordinator.AssignmentVersion != coordinatorAssignmentVersion)
                        {
                            continue;
                        }

                        // A seek or revocation gave every deferred partition a position meanwhile.
                        ClearDeferredPositionRetry();

                        Volatile.Write(ref _lastCoordinatorAssignmentVersion, coordinatorAssignmentVersion);
                        if (coordinator.AcknowledgeAssignmentSync(coordinatorAssignmentVersion))
                        {
                            CompleteAcknowledgedSync();
                        }

                        return;
                    }

                    // Check for new partitions that need initialization
                    List<TopicPartition>? newPartitions = null;
                    List<TopicPartition>? reclassifiedPartitions = null;
                    foreach (TopicPartition partition in coordinatorAssignment)
                    {
                        bool wasAssigned = _assignment.Contains(partition);
                        bool hadFetchPosition = _fetchPositions.ContainsKey(partition);
                        bool wasNewlyExpanded = newlyExpandedPartitions.Contains(partition);
                        if (!wasAssigned || !hadFetchPosition || wasNewlyExpanded)
                        {
                            newPartitions ??= new List<TopicPartition>();
                            newPartitions.Add(partition);

                            if (wasAssigned && hadFetchPosition && wasNewlyExpanded)
                            {
                                reclassifiedPartitions ??= new List<TopicPartition>();
                                reclassifiedPartitions.Add(partition);
                            }
                        }
                    }

                    // Check for partitions that were removed (for EOF state cleanup)
                    List<TopicPartition>? removedPartitions = null;
                    foreach (TopicPartition partition in _assignment)
                    {
                        if (!coordinatorAssignment.Contains(partition))
                        {
                            removedPartitions ??= new List<TopicPartition>();
                            removedPartitions.Add(partition);
                        }
                    }

                    if (coordinatorRevocations is not null)
                    {
                        foreach (TopicPartition partition in coordinatorRevocations)
                        {
                            if (removedPartitions is null || !removedPartitions.Contains(partition))
                            {
                                (removedPartitions ??= []).Add(partition);
                            }

                            if (!coordinatorAssignment.Contains(partition))
                            {
                                continue;
                            }

                            if (newPartitions is null || !newPartitions.Contains(partition))
                            {
                                (newPartitions ??= []).Add(partition);
                            }
                        }
                    }

                    if (newPartitions is { Count: > 0 })
                    {
                        LogPartitionsAdded(newPartitions.Count);
                    }

                    if (removedPartitions is { Count: > 0 })
                    {
                        LogPartitionsRemoved(removedPartitions.Count);
                    }

                    // A seek staged for a partition that was revoked and then assigned again
                    // came from the new assignment's OnPartitionsAssigned: publishing the
                    // revocation dropped any seek staged before it, and StageRebalanceSeek
                    // discards one from a callback that predates the revocation. The cleanup below
                    // leaves it in place so position initialization applies it. It is never
                    // removed and put back, so a revocation published meanwhile drops it for good.
                    HashSet<TopicPartition>? reassignedPartitions = null;
                    if (coordinatorRevocations is not null)
                    {
                        foreach (TopicPartition partition in coordinatorRevocations)
                        {
                            if (coordinatorAssignment.Contains(partition))
                            {
                                (reassignedPartitions ??= []).Add(partition);
                            }
                        }
                    }

                    BeforeRevokedPartitionStateCleanupForTest?.Invoke(this);

                    // Invalidate in-flight fetches before publishing an ABA reassignment or
                    // reinitializing its position. The consume loop owns the actual buffer drain.
                    if (removedPartitions is not null)
                    {
                        QueueCoordinatorRevokedPartitionsForFetchClear(removedPartitions, reassignedPartitions);
                    }

                    if (reclassifiedPartitions is not null)
                    {
                        // Reclassification keeps ownership: its staged seek and pause marker stay.
                        var retained = new HashSet<TopicPartition>(reclassifiedPartitions);
                        if (reassignedPartitions is not null)
                        {
                            retained.UnionWith(reassignedPartitions);
                        }

                        QueueCoordinatorRevokedPartitionsForFetchClear(reclassifiedPartitions, retained);
                    }

                    // Update assignment from coordinator
                    _assignment.Clear();
                    foreach (TopicPartition partition in coordinatorAssignment)
                    {
                        _assignment.Add(partition);
                    }

                    lock (_snapshotStateGate)
                    {
                        PublishAssignmentSnapshotCore(newPartitions, reassignedPartitions);
                        AfterAssignmentSyncPublishedForTest?.Invoke(this);

                        // Position initialization replaces whatever was stored for a partition
                        // before this ownership; drop it now so a commit before initialization
                        // cannot send an offset a Seek or StoreOffset left while it was unowned.
                        if (newPartitions is not null)
                        {
                            foreach (TopicPartition partition in newPartitions)
                            {
                                ClearStoredOffset(partition);
                            }
                        }

                        // Clean up state for removed partitions while lag-query cache publication
                        // is excluded from the assignment transition.
                        if (removedPartitions is not null
                            && RemovePartitionState(removedPartitions, reassignedPartitions))
                        {
                            PublishPausedSnapshot();
                        }

                        // Last: the drained revocations stay pending until the old ownership's
                        // stored offsets and positions are gone. Stored-offset commits decide
                        // ownership under this same gate, so they see either the revocation
                        // pending or the cleaned state, never the stale state as owned.
                        if (drainedRevocations is not null)
                        {
                            ForgetDrainedRevocations(drainedRevocations);
                        }
                    }

                    InvalidatePartitionCache();
                    InvalidateFetchRequestCache();

                    // Ratchet pool sizes based on actual partition count
                    RatchetConsumerPoolSizes(_assignment.Count);

                    // Initialize positions for new partitions
                    if (newPartitions is { Count: > 0 })
                    {
                        try
                        {
                            await InitializePositionsAsync(
                                    newPartitions,
                                    newlyExpandedPartitions,
                                    coordinatorAssignmentVersion,
                                    cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (GroupRejoinRequiredException)
                        {
                            // The committed-offset fetch was fenced. Its recovery would rejoin
                            // and run rebalance callbacks under this lock, so release the lock
                            // and rejoin at the top of the loop instead.
                            rejoinRequired = true;
                            continue;
                        }
                    }

                    // A heartbeat can publish a newer assignment while positions initialize.
                    // Synchronize the latest snapshot before publishing this pass as current.
                    if (coordinator.AssignmentVersion != coordinatorAssignmentVersion)
                    {
                        continue;
                    }

                    BeforeAssignmentSyncAcknowledgedForTest?.Invoke();
                    Volatile.Write(ref _lastCoordinatorAssignmentVersion, coordinatorAssignmentVersion);
                    // A newer version published after the check above supersedes this pass: its
                    // callback state stays pending for the pass that synchronizes that version.
                    if (coordinator.AcknowledgeAssignmentSync(coordinatorAssignmentVersion))
                    {
                        AfterAssignmentSyncAcknowledgedForTest?.Invoke();
                        CompleteAcknowledgedSync();
                    }

                    unacknowledgedCoordinatorRevocations = null;
                }
                else
                {
                    if (_assignment.Count > 0)
                    {
                        // Ratchet pool sizes based on actual partition count (manual assignment)
                        RatchetConsumerPoolSizes(_assignment.Count);

                        // Manual assignment - initialize positions for partitions that don't have positions yet
                        List<TopicPartition>? uninitializedPartitions = null;
                        foreach (TopicPartition p in _assignment)
                        {
                            if (!_fetchPositions.ContainsKey(p))
                            {
                                uninitializedPartitions ??= new List<TopicPartition>();
                                uninitializedPartitions.Add(p);
                            }
                        }

                        if (uninitializedPartitions is not null)
                        {
                            await InitializeManualAssignmentPositionsAsync(uninitializedPartitions, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    Volatile.Write(ref _lastManualAssignmentEnsureVersion, Volatile.Read(ref _assignmentEnsureVersion));
                }
            }
            finally
            {
                // Position initialization and assignment-version publication acknowledge the drain.
                // Restore on failure so the next sync repeats revocation cleanup and initialization.
                if (unacknowledgedCoordinatorRevocations is { } revocations)
                {
                    revocations.Coordinator.RestoreRevokedPartitionsSinceLastSync(revocations.Partitions);
                }

                SemaphoreHelper.ReleaseSafely(_assignmentLock);
            }

            return;
        }
    }

    private bool IsManualAssignmentEnsureCurrent()
    {
        // Read the published snapshot, not _subscription: ConcurrentDictionary.IsEmpty
        // acquires every stripe lock, which dominated the buffered ConsumeOne fast path
        // (~45% of per-poll CPU, issue #2211). The snapshot is republished after every
        // subscription mutation, and CanUseBufferedConsumeOneFastPath already keys its
        // subscription-vs-manual routing off the same snapshot.
        if (_topicFilter is not null || _topicPattern is not null || _subscriptionSnapshot.Count != 0)
        {
            return false;
        }

        int assignmentEnsureVersion = Volatile.Read(ref _assignmentEnsureVersion);
        return Volatile.Read(ref _lastManualAssignmentEnsureVersion) == assignmentEnsureVersion;
    }

    private bool HasInitializedFetchPositions(TopicPartitionSet partitions)
    {
        foreach (TopicPartition partition in partitions)
        {
            if (!_fetchPositions.ContainsKey(partition))
            {
                return false;
            }
        }

        return true;
    }

    private async ValueTask InitializeManualAssignmentPositionsAsync(List<TopicPartition> partitions, CancellationToken cancellationToken)
    {
        // With a group, a manually assigned partition resumes from the group's committed offset,
        // as in the Java client and librdkafka; auto offset reset applies only when nothing is
        // committed. Manual assignment has no membership, so the fetch is sent as a non-member
        // and never rejoins (it runs under the assignment lock).
        IReadOnlyDictionary<TopicPartition, TopicPartitionOffset>? committedOffsets = null;
        if (_coordinator is { } coordinator)
        {
            committedOffsets = await coordinator.FetchOffsetsAsync(
                    partitions,
                    rejoinOnMembershipLoss: false,
                    unstablePartitions: null,
                    retryOnFailure: true,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var resets = new Dictionary<TopicPartition, OffsetResolution>();
        foreach (TopicPartition partition in partitions)
        {
            if ((committedOffsets is null
                    || !committedOffsets.TryGetValue(partition, out TopicPartitionOffset committed)
                    || committed.Offset < 0)
                && !_fetchPositions.ContainsKey(partition))
            {
                resets.Add(partition, CreateAutoResetResolution(partition));
            }
        }

        await ResolveOffsetsAsync(resets, cancellationToken).ConfigureAwait(false);

        Exception? resetFailure = null;
        foreach (TopicPartition partition in partitions)
        {
            long offset;
            int leaderEpoch = -1;
            bool isReset = false;
            if (committedOffsets is not null
                && committedOffsets.TryGetValue(partition, out TopicPartitionOffset committedOffset)
                && committedOffset.Offset >= 0)
            {
                offset = committedOffset.Offset;
                leaderEpoch = committedOffset.LeaderEpoch;
                SeedPartitionCommittedOffset(partition, offset);
            }
            else if (_fetchPositions.ContainsKey(partition))
            {
                // A Seek during an earlier await already positioned the partition. Skip the reset
                // policy, which throws for AutoOffsetReset.None.
                continue;
            }
            else
            {
                // A position present when resets were collected can disappear during the lookup.
                if (!resets.TryGetValue(partition, out OffsetResolution? reset))
                {
                    continue;
                }

                if (reset.Error is not null)
                {
                    resetFailure ??= reset.Error;
                    continue;
                }

                offset = reset.Offset!.Value;
                isReset = true;
            }

            // Seek does not take the assignment lock, so it can position the partition while the
            // lookups above await. Apply under Seek's lock, and let an explicit position win.
            lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
            {
                if (_fetchPositions.ContainsKey(partition))
                {
                    continue;
                }

                SetPosition(partition, offset, dirty: false);
                if (leaderEpoch >= 0)
                {
                    SetLastConsumedLeaderEpoch(partition, leaderEpoch);
                }
                else
                {
                    ClearLastConsumedLeaderEpoch(partition);
                }

                SetFetchPosition(partition, offset);
            }

            if (isReset)
            {
                RecordNoCommittedOffsetReset(partition, offset, isNewPartition: false);
            }
        }

        if (resetFailure is not null)
        {
            ExceptionDispatchInfo.Capture(resetFailure).Throw();
        }
    }

    private async ValueTask InitializePositionsAsync(
        List<TopicPartition> partitions,
        HashSet<TopicPartition> newlyExpandedPartitions,
        int assignmentVersion,
        CancellationToken cancellationToken)
    {
        ConsumerCoordinator coordinator = _coordinator!;
        int initializationEpoch = Volatile.Read(ref _fetchBufferEpoch);
        List<TopicPartition>? initializedNewPartitions = null;
        try
        {
            // Fetch committed offsets for all partitions
            // Runs under the assignment lock, so a fenced fetch must not rejoin (and run rebalance
            // callbacks) here; EnsureAssignmentAsync rejoins once the lock is released.
            // A pending transaction's offsets (KIP-447) are not waited out here, and a lookup that
            // keeps failing for a retriable reason does not fail the poll: as in Java's consumer,
            // those partitions stay without a position, so they are not fetched, while every
            // other partition is initialized and fetched. A later poll retries them.
            var unstablePartitions = new HashSet<TopicPartition>();
            IReadOnlyDictionary<TopicPartition, TopicPartitionOffset>? committedOffsets;
            Exception? lookupFailure = null;
            try
            {
                committedOffsets = await coordinator.FetchOffsetsAsync(
                        partitions,
                        rejoinOnMembershipLoss: false,
                        unstablePartitions,
                        retryOnFailure: false,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is KafkaTimeoutException || TransportFailureClassifier.IsRetriable(
                    ex, TransportRetryPolicy.Request, ownerDisposed: Volatile.Read(ref _consumerDisposed) != 0))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // One request failed or timed out. Release the assignment lock before any retry
                // delay, so partitions with positions can keep delivering records.
                committedOffsets = null;
                lookupFailure = ex;
            }

            var resets = new Dictionary<TopicPartition, OffsetResolution>();
            if (committedOffsets is not null)
            {
                foreach (TopicPartition partition in partitions)
                {
                    if (!unstablePartitions.Contains(partition)
                        && (!committedOffsets.TryGetValue(partition, out TopicPartitionOffset committed) || committed.Offset < 0))
                    {
                        resets.Add(partition, CreateAutoResetResolution(partition, newlyExpandedPartitions.Contains(partition)));
                    }
                }
            }

            await ResolveOffsetsAsync(resets, cancellationToken).ConfigureAwait(false);

            Exception? resetFailure = null;
            int deferredCount = 0;
            foreach (TopicPartition partition in partitions)
            {
                bool isNewlyExpanded = newlyExpandedPartitions.Contains(partition);
                // For a deferred partition neither the committed offset nor the reset policy
                // decides the position yet; only a seek the rebalance callback staged does.
                bool deferred = committedOffsets is null || unstablePartitions.Contains(partition);
                TopicPartitionOffset committedOffset = default;
                bool hasCommittedOffset = committedOffsets is not null
                    && committedOffsets.TryGetValue(partition, out committedOffset)
                    && committedOffset.Offset >= 0;
                // Known to the group even when an explicit seek wins the position below.
                if (hasCommittedOffset)
                {
                    SeedPartitionCommittedOffset(partition, committedOffset.Offset);
                }

                long? appliedResetOffset = null;

                // Seek changes this partition's fetch epoch under the same lock. Do not replace
                // a seek made during either the committed-offset fetch or the batched resets.
                lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
                {
                    if (!IsFetchBufferEpochStale(partition, initializationEpoch))
                    {
                        if (hasCommittedOffset)
                        {
                            SetPosition(partition, committedOffset.Offset, dirty: false);
                            if (committedOffset.LeaderEpoch >= 0)
                            {
                                SetLastConsumedLeaderEpoch(partition, committedOffset.LeaderEpoch);
                            }
                            else
                            {
                                ClearLastConsumedLeaderEpoch(partition);
                            }

                            SetFetchPosition(partition, committedOffset.Offset);
                        }
                        else if (!deferred)
                        {
                            OffsetResolution reset = resets[partition];
                            if (reset.Error is not null)
                            {
                                resetFailure ??= reset.Error;
                                ApplyPendingRebalanceSeek(partition, untilSyncAcknowledged: true);
                                continue;
                            }

                            long offset = reset.Offset!.Value;
                            SetPosition(partition, offset, dirty: false);
                            ClearLastConsumedLeaderEpoch(partition);
                            SetFetchPosition(partition, offset);

                            // A seek that the rebalance callback staged replaces this position below.
                            if (!_pendingRebalanceSeeks.ContainsKey(partition))
                            {
                                appliedResetOffset = offset;
                            }
                        }

                        ApplyPendingRebalanceSeek(partition, untilSyncAcknowledged: true);
                    }
                }

                if (appliedResetOffset is { } resetOffset)
                {
                    RecordNoCommittedOffsetReset(partition, resetOffset, isNewlyExpanded);
                }

                // A deferred partition that keeps a position from before this pass (reclassified
                // as newly expanded) keeps fetching from it.
                if (deferred && !_fetchPositions.ContainsKey(partition))
                {
                    deferredCount++;
                    continue;
                }

                if (isNewlyExpanded)
                {
                    (initializedNewPartitions ??= []).Add(partition);
                }
            }

            if (resetFailure is not null)
            {
                ExceptionDispatchInfo.Capture(resetFailure).Throw();
            }

            if (deferredCount == 0)
            {
                ClearDeferredPositionRetry();
            }
            else
            {
                int attempts = ++_deferredPositionAttempts;
                int retryMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
                    _options.RetryBackoffMs,
                    _options.RetryBackoffMaxMs,
                    attempts);
                // Nonzero, so the retry stays scheduled even with a zero backoff.
                Volatile.Write(
                    ref _deferredPositionRetryDueMs,
                    Math.Max(1, Dekaf.MonotonicClock.GetMilliseconds() + retryMs));
                LogPositionInitializationDeferred(
                    lookupFailure,
                    deferredCount,
                    lookupFailure is null
                        ? "a pending transaction committed their offsets"
                        : "the committed-offset lookup failed with a retriable error",
                    retryMs);
            }
        }
        finally
        {
            if (initializedNewPartitions is not null)
            {
                coordinator.AcknowledgeInitializedPartitions(initializedNewPartitions, assignmentVersion);
            }
        }
    }

    // Caller holds _assignmentLock.
    private void ClearDeferredPositionRetry()
    {
        _deferredPositionAttempts = 0;
        Volatile.Write(ref _deferredPositionRetryDueMs, 0);
    }

    /// <param name="untilSyncAcknowledged">
    /// Assignment sync passes true: the seek stays staged until the sync is acknowledged
    /// (<see cref="CompleteAcknowledgedSync"/>), so a retried pass applies it again.
    /// </param>
    private void ApplyPendingRebalanceSeek(TopicPartition partition, bool untilSyncAcknowledged = false)
    {
        TopicPartitionOffset offset;
        if (untilSyncAcknowledged)
        {
            if (!_pendingRebalanceSeeks.TryGetValue(partition, out offset))
            {
                return;
            }

            _unacknowledgedAppliedRebalanceSeeks[partition] = offset;
        }
        else if (!_pendingRebalanceSeeks.TryRemove(partition, out offset))
        {
            return;
        }

        // Keep invalidation and position replacement atomic with prefetch publication. This runs in
        // a callback or in assignment sync, which the prefetch loop also runs, so it does not own
        // the fetch queues.
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            if (_fetchPositions.ContainsKey(partition)
                || _coordinatorRevokedPartitionsPendingFetchClear.ContainsKey(partition))
            {
                SeekWithoutQueueOwnershipLocked(offset);
            }
            else
            {
                // Never fetched under this assignment, so no queue holds its records.
                SetExplicitPosition(partition, offset, dirty: true);
            }
        }
    }

    /// <summary>
    /// Drops the revocation bookkeeping on abandon: entries a sync drained are pruned on the
    /// coordinator too (unless revoked again since). Caller holds <c>_assignmentLock</c>. Runs per
    /// abandon, never per message.
    /// </summary>
    private void ForgetRevocationSequences()
    {
        if (_coordinator is { } coordinator)
        {
            foreach (KeyValuePair<TopicPartition, long> drained in _drainedRevocationSequences)
            {
                coordinator.PruneRevocationSequence(drained.Key, drained.Value);
            }

            foreach (KeyValuePair<TopicPartition, long> acknowledged in _acknowledgedRevocationSequences)
            {
                coordinator.PruneRevocationSequence(acknowledged.Key, acknowledged.Value);
            }

            coordinator.ForgetQueuedRevocationSequences();
        }

        _drainedRevocationSequences.Clear();
        _acknowledgedRevocationSequences.Clear();
    }

    /// <summary>
    /// The coordinator confirmed this sync pass: the acknowledged assignment and revocation
    /// sequences advance, and the staged seeks it applied are no longer pending. Removed only
    /// while unchanged, so a seek a later callback staged for the same partition is kept. Caller
    /// holds <c>_assignmentLock</c>. Runs per acknowledged sync, never per message.
    /// </summary>
    private void CompleteAcknowledgedSync()
    {
        _acknowledgedCoordinatorAssignment = _assignmentSnapshot;

        // Every revocation drained so far is synchronized now (an acknowledgement requires the
        // queue to be empty): the acknowledged assignment is the ownership that followed it. A
        // revocation recorded since carries a newer sequence and stays uncovered.
        // Covered revocations are forgotten on both sides (absent reads as 0, which answers the
        // same), so this bookkeeping stays bounded by revocations not yet acknowledged.
        ConsumerCoordinator? coordinator = _coordinator;
        foreach (KeyValuePair<TopicPartition, long> drained in _drainedRevocationSequences)
        {
            if (coordinator is not null && coordinator.GetLastRevocationSequence(drained.Key) <= drained.Value)
            {
                coordinator.PruneRevocationSequence(drained.Key, drained.Value);
                _acknowledgedRevocationSequences.Remove(drained.Key);
            }
            else if (!_acknowledgedRevocationSequences.TryGetValue(drained.Key, out long acknowledged)
                || acknowledged < drained.Value)
            {
                // Revoked again since: keep what was covered until a later sync covers the rest.
                _acknowledgedRevocationSequences[drained.Key] = drained.Value;
            }
        }

        _drainedRevocationSequences.Clear();
        if (_unacknowledgedAppliedRebalanceSeeks.Count == 0)
        {
            return;
        }

        var pending = (ICollection<KeyValuePair<TopicPartition, TopicPartitionOffset>>)_pendingRebalanceSeeks;
        foreach (KeyValuePair<TopicPartition, TopicPartitionOffset> applied in _unacknowledgedAppliedRebalanceSeeks)
        {
            pending.Remove(applied);
        }

        _unacknowledgedAppliedRebalanceSeeks.Clear();
    }

    private OffsetResolution CreateAutoResetResolution(TopicPartition partition, bool isNewPartition = false)
    {
        try
        {
            return new OffsetResolution(AutoOffsetResetStrategy.GetListOffsetsTimestamp(
                _options, DateTimeOffset.UtcNow, partition, isNewPartition));
        }
        catch (KafkaException ex)
        {
            // AutoOffsetReset.None is a partition failure; still initialize committed partitions.
            return new OffsetResolution(0) { Error = ex };
        }
    }

    private string GetAutoOffsetResetName()
    {
        return _options.AutoOffsetReset == AutoOffsetReset.ByDuration
            ? $"by_duration:{_options.AutoOffsetResetDuration}"
            : _options.AutoOffsetReset.ToString().ToLowerInvariant();
    }

    private async ValueTask<long> ResolveAutoResetOffsetAsync(
        TopicPartition partition,
        long timestamp,
        CancellationToken cancellationToken)
    {
        var resolution = new OffsetResolution(timestamp);
        await ResolveOffsetsAsync(new Dictionary<TopicPartition, OffsetResolution> { [partition] = resolution }, cancellationToken)
            .ConfigureAwait(false);
        if (resolution.Error is not null)
        {
            ExceptionDispatchInfo.Capture(resolution.Error).Throw();
        }

        return resolution.Offset!.Value;
    }

    private async ValueTask ResolveSpecialOffsetsAsync(
        List<TopicPartition> partitions, int startIndex, int count, CancellationToken cancellationToken)
    {
        Dictionary<TopicPartition, OffsetResolution>? resolutions = null;
        int endIndex = startIndex + count;
        for (int i = startIndex; i < endIndex; i++)
        {
            TopicPartition partition = partitions[i];
            if (_fetchPositions.TryGetValue(partition, out long position) && position is -1 or -2)
            {
                (resolutions ??= []).Add(partition, new OffsetResolution(position));
            }
        }

        if (resolutions is null)
        {
            return;
        }

        await ResolveOffsetsAsync(resolutions, cancellationToken).ConfigureAwait(false);
        Exception? failure = null;
        foreach ((TopicPartition partition, OffsetResolution? resolution) in resolutions)
        {
            string? resetReason;

            // Seeks write positions under this lock. A seek during ListOffsets must win.
            lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
            {
                if (!_fetchPositions.TryGetValue(partition, out long current) || current != resolution.Timestamp)
                {
                    continue;
                }

                if (resolution.Error is not null)
                {
                    failure ??= resolution.Error;
                    continue;
                }

                long offset = resolution.Offset!.Value;
                SetFetchPosition(partition, offset);
                ClearLastConsumedLeaderEpoch(partition);
                bool isReset = _pendingOffsetResetReasons.TryRemove(partition, out resetReason);
                if (_options.EnableAutoOffsetStore)
                {
                    // A seek to the beginning or end is committed like a seek to the same offset.
                    // An AutoOffsetReset position is not progress to commit.
                    SetPosition(partition, offset, dirty: !isReset);
                }
                else
                {
                    // Only the application stores offsets in this mode, so an offset it stored
                    // survives the resolution as it survives the seek itself.
                    _positions[partition] = offset;
                }
            }

            if (resetReason is not null)
            {
                RecordOffsetReset(partition, resetReason, _options.AutoOffsetReset);
            }
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    // Deadline-mode retry (see RetryDeadline) for idempotent offset lookups.
    private RetryDeadline OffsetLookupDeadline(string operation, TimeSpan budget)
    {
        return new(operation, budget, () => Volatile.Read(ref _consumerDisposed) != 0);
    }

    internal static KafkaException CreateOffsetResolutionUnavailableException(TopicPartition partition)
    {
        return new(
            ErrorCode.LeaderNotAvailable,
            $"No partition leader connection is available to resolve the offset for {partition}.");
    }

    private async ValueTask<KafkaConnectionLease?> GetPartitionLeaderControlConnectionAsync(
        TopicPartition partition,
        CancellationToken cancellationToken)
    {
        BrokerNode? leader = await _metadataManager.GetPartitionLeaderAsync(partition.Topic, partition.Partition, _options.AllowAutoCreateTopics, cancellationToken)
            .ConfigureAwait(false);

        if (leader is null)
        {
            return null;
        }

        // Keep offset-control requests off fetch connections. A delayed fetch response must not
        // block assignment position initialization or watermark queries during a rebalance.
        int connectionCount = Volatile.Read(ref _appliedConnectionCount);
        int connectionIndex = ConsumerCoordinator.GetCoordinationConnectionIndex(connectionCount);
        return await _connectionPool.LeaseConnectionByIndexAsync(leader.NodeId, connectionIndex, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask FetchRecordsAsync(CancellationToken cancellationToken)
    {
        // Rent a CTS from the pool to avoid allocating a LinkedCTS
        CancellationTokenSource consumeCts = _ctsPool.Rent();
        _activeConsumeCancellationSources.TryAdd(consumeCts, 0);

        try
        {
            _coordinator?.BeginForegroundPollActivity();
            _telemetryMetricCollector.StandardMetrics?.BeginPollWait();

            // Forward outer cancellation into the pooled CTS via registration
            // instead of allocating a LinkedCTS (matches the prefetch path pattern)
            using CancellationTokenRegistration reg = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(static s => ((CancellationTokenSource)s!).Cancel(), consumeCts)
                : default;

            // Close any race window: if token was cancelled between method entry and registration
            if (cancellationToken.IsCancellationRequested)
            {
                consumeCts.Cancel();
            }

            int pausedSnapshotVersion = Volatile.Read(ref _pausedSnapshotVersion);
            // Capture before grouping: a topic recreation clears partitions there, which applies a
            // pending resume and moves the parked fetches out of the paused queue.
            TopicPartitionSet? parkedPartitions = _pausedPendingFetches.Count == 0 ? null : _deliveryPausedSnapshot;
            Dictionary<int, List<TopicPartition>> groupedPartitions = await GroupPartitionsByBrokerAsync(cancellationToken).ConfigureAwait(false);
            Dictionary<int, List<TopicPartition>> partitionsByBroker = ExcludePartitionsWithParkedFetches(groupedPartitions, parkedPartitions);
            int fetchBufferEpoch = Volatile.Read(ref _fetchBufferEpoch);
            KeyValuePair<(int BrokerId, int ConnectionIndex), FetchSessionHandler>[] fetchSessionSnapshot = ShouldUseFetchSessions && !_fetchSessions.IsEmpty
                ? _fetchSessions.ToArray()
                : Array.Empty<KeyValuePair<(int BrokerId, int ConnectionIndex), FetchSessionHandler>>();

            // If all partitions are paused, delay to prevent tight spin loop
            // that would starve timeout/cancellation mechanisms of CPU time
            int brokerCount = partitionsByBroker.Count;
            if (brokerCount == 0 && fetchSessionSnapshot.Length == 0)
            {
                if (!ReferenceEquals(partitionsByBroker, groupedPartitions))
                {
                    // Only parked fetches of resumed partitions were withheld. Return so the
                    // caller applies the resume and delivers them instead of sleeping.
                    return;
                }

                await DelayPausedDirectFetchAsync(
                    pausedSnapshotVersion,
                    consumeCts,
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            // Fetch from all brokers in parallel for maximum throughput
            // Use pooled array to avoid allocation per fetch cycle
            Task<List<PendingFetchData>?>[] fetchTasks = ArrayPool<Task<List<PendingFetchData>?>>.Shared.Rent(brokerCount + fetchSessionSnapshot.Length);
            try
            {
                int taskCount = 0;
                HashSet<int>? scheduledFetchSessionBrokers = fetchSessionSnapshot.Length == 0 ? null : [];
                foreach ((int brokerId, List<TopicPartition>? partitions) in partitionsByBroker)
                {
                    scheduledFetchSessionBrokers?.Add(brokerId);
                    fetchTasks[taskCount++] = FetchFromBrokerWithErrorHandlingAsync(
                        brokerId,
                        partitions,
                        fetchBufferEpoch,
                        consumeCts.Token,
                        consumeCts.Token);
                }

                foreach (((int BrokerId, int ConnectionIndex) key, FetchSessionHandler? handler) in fetchSessionSnapshot)
                {
                    if (key.ConnectionIndex != 0)
                    {
                        _fetchSessions.TryRemove(key, out _);
                        continue;
                    }

                    bool isScheduled = scheduledFetchSessionBrokers is not null
                        && scheduledFetchSessionBrokers.Contains(key.BrokerId);
                    if (!handler.HasActiveSession)
                    {
                        // A scheduled handler that the broker just rejected keeps its rejection
                        // count, so a repeat before the next accepted fetch still escalates.
                        if (!isScheduled || handler.ConsecutiveSessionResets == 0)
                        {
                            _fetchSessions.TryRemove(key, out _);
                        }

                        continue;
                    }

                    if (isScheduled)
                    {
                        continue;
                    }

                    fetchTasks[taskCount++] = FetchFromBrokerWithErrorHandlingAsync(
                        key.BrokerId,
                        [],
                        fetchBufferEpoch,
                        consumeCts.Token,
                        consumeCts.Token);
                }

                if (taskCount == 0)
                {
                    if (!ReferenceEquals(partitionsByBroker, groupedPartitions))
                    {
                        // As above: return so the caller delivers the withheld parked fetches.
                        return;
                    }

                    await DelayPausedDirectFetchAsync(
                        pausedSnapshotVersion,
                        consumeCts,
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                // Timing wraps the entire parallel fetch cycle (all brokers via Task.WhenAll)
                // rather than individual broker fetches. This avoids a data race on the timing
                // fields from concurrent FetchFromBrokerAsync calls, and correctly measures
                // the bottleneck (slowest broker) which is the right signal for adaptive sizing.
                _adaptiveFetchSizer?.RecordFetchStart();

                try
                {
#if NETSTANDARD2_0
                    await Task.WhenAll(fetchTasks.Take(taskCount)).ConfigureAwait(false);
#else
                    // ReadOnlySpan overload: same zero-copy benefit as above
                    await Task.WhenAll(new ReadOnlySpan<Task<List<PendingFetchData>?>>(fetchTasks, 0, taskCount)).ConfigureAwait(false);
#endif
                }
                catch
                {
                    DisposeCompletedFetchResults(fetchTasks, taskCount);
                    throw;
                }

                _adaptiveFetchSizer?.RecordFetchEnd();

                // Enqueue results from all brokers (now on main thread, safe for Queue)
                for (int j = 0; j < taskCount; j++)
                {
                    List<PendingFetchData>? pendingItems = fetchTasks[j].Result;
                    if (pendingItems is not null)
                    {
                        try
                        {
                            foreach (PendingFetchData pending in pendingItems)
                            {
                                if (ShouldDropStaleFetchPartition(pending.TopicPartition, fetchBufferEpoch))
                                {
                                    pending.Dispose();
                                    continue;
                                }

                                // Direct fetches complete before this loop, so no EOF report can
                                // interleave with this publication on the consumer thread.
                                RearmPartitionEofForPublishedRecords(
                                    pending.TopicPartition,
                                    pending.GetBatches().Count > 0,
                                    pending.FetchEndOffsetExclusive);
                                EnqueuePendingFetch(pending);
                            }
                        }
                        finally
                        {
                            ConsumerFetchPools.ReturnPendingFetchDataList(pendingItems);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<Task<List<PendingFetchData>?>>.Shared.Return(fetchTasks, clearArray: true);
            }
        }
        finally
        {
            _activeConsumeCancellationSources.TryRemove(consumeCts, out _);
            lock (_pausedDirectFetchCancellationSourceLock)
            {
                if (ReferenceEquals(_pausedDirectFetchCancellationSource, consumeCts))
                {
                    _pausedDirectFetchCancellationSource = null;
                }

                consumeCts.Dispose();
            }

            _coordinator?.EndForegroundPollActivity();
            _telemetryMetricCollector.StandardMetrics?.EndPollWait();
        }
    }

    /// <summary>
    /// Withholds, from a direct fetch, every partition whose partly delivered fetch is parked by a
    /// pause the batch loop has not yet reversed. Parking rewinds the direct fetch position to the
    /// consumed offset, so a resume published before this fetch would otherwise fetch the parked
    /// records again and deliver them twice once the parked fetch is restored. The partition is
    /// fetched again after the loop applies the resume and delivers the parked records, which
    /// advances the position past them. <paramref name="parked"/> is the applied paused snapshot,
    /// captured before grouping while a fetch was parked, or <see langword="null"/> when none was.
    /// Foreground only. One count check per fetch cycle while nothing is parked; allocates only
    /// when a resume races the fetch.
    /// </summary>
    private static Dictionary<int, List<TopicPartition>> ExcludePartitionsWithParkedFetches(
        Dictionary<int, List<TopicPartition>> partitionsByBroker,
        TopicPartitionSet? parked)
    {
        if (parked is null)
        {
            return partitionsByBroker;
        }

        // Every parked fetch's partition is in the applied snapshot, and the live paused set
        // already excludes it unless a resume is pending, so this usually returns unchanged.
        Dictionary<int, List<TopicPartition>>? filtered = null;
        foreach ((int brokerId, List<TopicPartition>? partitions) in partitionsByBroker)
        {
            List<TopicPartition>? retained = null;
            for (int i = 0; i < partitions.Count; i++)
            {
                if (parked.Contains(partitions[i]))
                {
                    retained ??= partitions.GetRange(0, i);
                }
                else
                {
                    retained?.Add(partitions[i]);
                }
            }

            if (retained is null)
            {
                continue;
            }

            if (filtered is null)
            {
                filtered = new Dictionary<int, List<TopicPartition>>(partitionsByBroker.Count);
                foreach ((int copiedBrokerId, List<TopicPartition>? copiedPartitions) in partitionsByBroker)
                {
                    filtered[copiedBrokerId] = copiedPartitions;
                }
            }

            if (retained.Count > 0)
            {
                filtered[brokerId] = retained;
            }
            else
            {
                filtered.Remove(brokerId);
            }
        }

        return filtered ?? partitionsByBroker;
    }

    private async ValueTask DelayPausedDirectFetchAsync(
        int pausedSnapshotVersion,
        CancellationTokenSource consumeCts,
        CancellationToken cancellationToken)
    {
        lock (_pausedDirectFetchCancellationSourceLock)
        {
            _pausedDirectFetchCancellationSource = consumeCts;
        }

        // Resume may publish before the waiter is visible. The version check closes
        // that race; a later Resume takes the published field and cancels consumeCts.
        // The version cannot identify that wake: Resume publishes it before updating the
        // partition cache, so this fetch can already have captured the new version.
        if (Volatile.Read(ref _pausedSnapshotVersion) != pausedSnapshotVersion)
        {
            return;
        }

#if NET
        var delay = Task.Delay(AllPartitionsPausedDelayMs, consumeCts.Token);
        await delay.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (delay.IsCanceled && (cancellationToken.IsCancellationRequested
            || ReferenceEquals(Volatile.Read(ref _pausedDirectFetchCancellationSource), consumeCts)))
        {
            // Propagate caller/shutdown cancellation. Resume only wakes the delay;
            // avoid constructing and throwing an exception for that routine signal.
            await delay.ConfigureAwait(false);
        }
#else
        // The netstandard polyfill suppresses cancellation by catching it. Keep
        // the original await here rather than adding its extra async wrapper.
        try
        {
            await Task.Delay(AllPartitionsPausedDelayMs, consumeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
            && !ReferenceEquals(Volatile.Read(ref _pausedDirectFetchCancellationSource), consumeCts))
        {
            // Resume is a control-plane wake, not caller cancellation.
        }
#endif
    }

    internal static void DisposeCompletedFetchResults(
        Task<List<PendingFetchData>?>[] fetchTasks,
        int taskCount)
    {
        for (int i = 0; i < taskCount; i++)
        {
            Task<List<PendingFetchData>?> task = fetchTasks[i];
            if (task.Status != TaskStatus.RanToCompletion || task.Result is not { } pendingItems)
            {
                continue;
            }

            DisposePendingFetches(pendingItems);
            ConsumerFetchPools.ReturnPendingFetchDataList(pendingItems);
        }
    }

    private async Task<List<PendingFetchData>?> FetchFromBrokerWithErrorHandlingAsync(
        int brokerId,
        List<TopicPartition> partitions,
        int fetchBufferEpoch,
        CancellationToken linkedToken,
        CancellationToken consumeCancellationToken)
    {
        try
        {
            List<PendingFetchData>? pendingItems = await FetchFromBrokerAsync(
                    brokerId,
                    partitions,
                    fetchBufferEpoch,
                    linkedToken)
                .ConfigureAwait(false);
            Volatile.Read(ref _directFetchFailures)?.TryRemove(brokerId, out _);
            return pendingItems;
        }
        catch (OperationCanceledException) when (consumeCancellationToken.IsCancellationRequested)
        {
            // Consume cancellation requested, exit silently. The failure count stays: a poll that
            // timed out during an outage is not a successful fetch.
            return null;
        }
        catch (Exception ex) when (IsFatalPrefetchError(ex))
        {
            RecordPartitionFetchFailures(partitions, 0, partitions.Count, fetchBufferEpoch);
            LogFatalPrefetchError(ex, brokerId);
            throw;
        }
        catch (Exception ex)
        {
            RecordPartitionFetchFailures(partitions, 0, partitions.Count, fetchBufferEpoch);
            ClearPreferredReadReplicasForBroker(brokerId, partitions);
            int consecutiveFailures = LazyInitializer
                .EnsureInitialized(ref _directFetchFailures, static () => new ConcurrentDictionary<int, int>())!
                .AddOrUpdate(brokerId, 1, static (_, count) => count + 1);
            LogLevel logLevel = GetFetchFromBrokerFailureLevel(ex, consecutiveFailures);
            LogFetchFromBrokerError(ex, brokerId, logLevel);
            return null;
        }
    }

    /// <summary>
    /// Publishes an immutable snapshot of <see cref="_assignment"/> for lock-free reads.
    /// Must be called after every mutation to <see cref="_assignment"/>.
    /// Rotates watermark cache generations only for partitions whose ownership changed.
    /// Also marks manual assignment state dirty and invalidates the coordinator assignment
    /// fast path, so all assignment mutation paths must use this method.
    /// </summary>
    private void PublishAssignmentSnapshot()
    {
        PublishAssignmentSnapshotCore(initializedPartitions: null, reassignedPartitions: null);
    }

    /// <summary>Whether the partition is paused, or its topic is no longer subscribed.</summary>
    private bool IsWithheld(TopicPartition partition)
    {
        return _paused.ContainsKey(partition) || _unsubscribedPartitions.Contains(partition);
    }

    /// <summary>
    /// The partitions of <paramref name="assignment"/> whose topic is not subscribed. Empty for a
    /// manual assignment, and for a pattern, which only the broker evaluates. Control plane.
    /// </summary>
    private HashSet<TopicPartition> FindUnsubscribedPartitions(HashSet<TopicPartition> assignment)
    {
        Func<string, bool>? topicFilter = _topicFilter;
        StringSet subscription = _subscriptionSnapshot;
        if (_topicPattern is not null || (topicFilter is null && subscription.Count == 0))
        {
            return s_noUnsubscribedPartitions;
        }

        HashSet<TopicPartition>? unsubscribed = null;
        foreach (TopicPartition partition in assignment)
        {
            // The filter decides, not the topics it matched at the last metadata refresh, which a
            // new filter has not had yet.
            bool subscribed = topicFilter is not null
                ? topicFilter(partition.Topic)
                : subscription.Contains(partition.Topic);
            if (!subscribed)
            {
                (unsubscribed ??= []).Add(partition);
            }
        }

        return unsubscribed ?? s_noUnsubscribedPartitions;
    }

    /// <param name="initializedPartitions">Partitions whose position is initialized after this call.</param>
    /// <param name="reassignedPartitions">Those of them that were revoked and assigned again.</param>
    private void PublishAssignmentSnapshotCore(
        IReadOnlyCollection<TopicPartition>? initializedPartitions,
        HashSet<TopicPartition>? reassignedPartitions)
    {
        var assignmentSnapshot = new HashSet<TopicPartition>(_assignment);
        HashSet<TopicPartition> unsubscribedPartitions = FindUnsubscribedPartitions(assignmentSnapshot);
        lock (_snapshotStateGate)
        {
            // Before the assignment, so a partition is never deliverable first and withheld after.
            if (!unsubscribedPartitions.SetEquals(_unsubscribedPartitions))
            {
                _unsubscribedPartitions = unsubscribedPartitions;
                PublishPausedSnapshot();
            }

            HashSet<TopicPartition> previousAssignment = _assignmentSnapshot;
            int assignmentVersion = Interlocked.Increment(ref _assignmentEnsureVersion);
            // Records fetched up to this generation belong to an earlier ownership of the
            // partitions whose ownership starts here.
            long ownershipStart = PendingFetchData.NextFetchGeneration();

            foreach (TopicPartition partition in previousAssignment)
            {
                if (assignmentSnapshot.Contains(partition))
                {
                    continue;
                }

                EndOwnership(partition, ownershipStart);
                _watermarkAssignmentVersions.TryRemove(partition, out _);
                if (_watermarks.TryGetValue(partition, out WatermarkCacheEntry? entry))
                {
                    RetainUnassignedWatermarkSnapshot(partition, entry, assignmentSnapshot);
                }
            }

            foreach (TopicPartition partition in assignmentSnapshot)
            {
                if (previousAssignment.Contains(partition))
                {
                    continue;
                }

                StartOwnership(partition, ownershipStart);
                _watermarkAssignmentVersions[partition] = assignmentVersion;
                _watermarks.TryRemove(partition, out _);
            }

            if (initializedPartitions is not null)
            {
                foreach (TopicPartition partition in initializedPartitions)
                {
                    if (!assignmentSnapshot.Contains(partition))
                    {
                        continue;
                    }

                    // A retried position lookup is still the same assignment to the gauges: the
                    // time since the last fetch keeps growing.
                    if (reassignedPartitions is not null && reassignedPartitions.Contains(partition))
                    {
                        _partitionFetchStates[partition] = new PartitionFetchState();
                    }

                    StartOwnership(partition, ownershipStart);
                    _watermarkAssignmentVersions[partition] = assignmentVersion;
                    _watermarks.TryRemove(partition, out _);
                }
            }

            _batchIterationEpoch.BeginPublication();
            try
            {
                _assignmentSnapshot = assignmentSnapshot;
            }
            finally
            {
                _batchIterationEpoch.EndPublication();
            }
        }

        Volatile.Write(ref _lastCoordinatorAssignmentVersion, -1);
        Volatile.Write(ref _observedTopicIdentityMarker, assignmentSnapshot);
    }

    private IEnumerable<string>? GetMetadataTopics()
    {
        // A client-side predicate must discover topics created since its previous poll.
        if (_topicFilter is not null)
        {
            return null;
        }

        // The broker assigns a regex subscription by ID. Keep its resolved names between
        // heartbeats, even before the poll loop has synchronized the new assignment.
        return _topicPattern is not null && _coordinator is { } coordinator
            ? coordinator.GetRegexMetadataTopics()
            : MetadataManager.GetConsumerTopics(_subscriptionSnapshot, _assignmentSnapshot);
    }

    /// <summary>
    /// Publishes an immutable snapshot of <see cref="_subscription"/> for lock-free reads.
    /// Must be called after every mutation to <see cref="_subscription"/>.
    /// </summary>
    private void PublishSubscriptionSnapshot()
    {
        var snapshot = _subscription.Keys.ToHashSet();
        _subscriptionSnapshot = snapshot;
        _isGroupManaged = _topicFilter is not null || _topicPattern is not null || snapshot.Count != 0;
    }

    /// <summary>
    /// Publishes an immutable snapshot of <see cref="_paused"/> for lock-free reads.
    /// Must be called after every mutation to <see cref="_paused"/> or <see cref="_unsubscribedPartitions"/>.
    /// </summary>
    private void PublishPausedSnapshot()
    {
        lock (_snapshotStateGate)
        {
            _batchIterationEpoch.BeginPublication();
            try
            {
                var applicationPaused = _paused.Keys.ToHashSet();
                HashSet<TopicPartition> withheld = applicationPaused;
                HashSet<TopicPartition> unsubscribed = _unsubscribedPartitions;
                if (unsubscribed.Count != 0)
                {
                    withheld = new HashSet<TopicPartition>(applicationPaused);
                    withheld.UnionWith(unsubscribed);
                }

                _applicationPausedSnapshot = applicationPaused;
                _pausedSnapshot = withheld;
                Interlocked.Increment(ref _pausedSnapshotVersion);
            }
            finally
            {
                _batchIterationEpoch.EndPublication();
            }
        }
    }

    /// <summary>
    /// Invalidates the cached partition grouping. Called whenever _assignment or _paused changes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InvalidatePartitionCache()
    {
        Interlocked.Increment(ref _assignmentVersion);
        lock (_partitionCacheLock)
        {
            _cachedPartitionsByBroker = null;
        }
    }

    private void UpdateCachesForPausedPartitions(IReadOnlyList<TopicPartition> partitions)
    {
        Interlocked.Increment(ref _assignmentVersion);
        RemovePausedPartitionsFromPartitionCache(partitions);
        InvalidateFetchRequestCache();
    }

    private void UpdateCachesForResumedPartitions(IReadOnlyList<TopicPartition> partitions)
    {
        Interlocked.Increment(ref _assignmentVersion);
        AddResumedPartitionsToPartitionCache(partitions);
        InvalidateFetchRequestCache();
    }

    private void RemovePausedPartitionsFromPartitionCache(IReadOnlyList<TopicPartition> partitions)
    {
        lock (_partitionCacheLock)
        {
            PartitionBrokerCacheEntry? cachedEntry = _cachedPartitionsByBroker;
            if (cachedEntry is null)
            {
                return;
            }

            PartitionBrokerCacheEntry cached = cachedEntry.Value;
            Dictionary<int, List<TopicPartition>> partitionsByBroker = cached.PartitionsByBroker;
            var updated = new Dictionary<int, List<TopicPartition>>(partitionsByBroker.Count);
            bool changed = false;
            foreach (KeyValuePair<int, List<TopicPartition>> kvp in partitionsByBroker)
            {
                List<TopicPartition>? filtered = RemovePartitions(kvp.Value, partitions);
                if (filtered is null)
                {
                    updated.Add(kvp.Key, kvp.Value);
                }
                else if (filtered.Count > 0)
                {
                    changed = true;
                    updated.Add(kvp.Key, filtered);
                }
                else
                {
                    changed = true;
                }
            }

            if (changed)
            {
                _cachedPartitionsByBroker = new PartitionBrokerCacheEntry(
                    updated,
                    cached.ExpiresAtTimestamp,
                    cached.MetadataLastRefreshed);
            }
        }
    }

    private void AddResumedPartitionsToPartitionCache(IReadOnlyList<TopicPartition> partitions)
    {
        lock (_partitionCacheLock)
        {
            PartitionBrokerCacheEntry? cachedEntry = _cachedPartitionsByBroker;
            if (cachedEntry is null)
            {
                return;
            }

            PartitionBrokerCacheEntry cached = cachedEntry.Value;
            if (!_preferredReadReplicas.IsEmpty || _partitionFetchBackoffs.Count > 0)
            {
                _cachedPartitionsByBroker = null;
                return;
            }

            Dictionary<int, List<TopicPartition>>? updated = null;
            HashSet<TopicPartition> assignment = _assignmentSnapshot;
            foreach (TopicPartition partition in partitions)
            {
                if (IsWithheld(partition) || !ContainsPartition(assignment, partition))
                {
                    continue;
                }

                BrokerNode? leader = _metadataManager.TryGetCachedPartitionLeader(partition.Topic, partition.Partition);
                if (leader is null)
                {
                    _cachedPartitionsByBroker = null;
                    return;
                }

                updated ??= new Dictionary<int, List<TopicPartition>>(cached.PartitionsByBroker);
                if (!updated.TryGetValue(leader.NodeId, out List<TopicPartition>? brokerPartitions))
                {
                    updated[leader.NodeId] = [partition];
                    continue;
                }

                if (ContainsPartition(brokerPartitions, partition))
                {
                    continue;
                }

                var replacement = new List<TopicPartition>(brokerPartitions.Count + 1);
                replacement.AddRange(brokerPartitions);
                replacement.Add(partition);
                updated[leader.NodeId] = replacement;
            }

            if (updated is not null)
            {
                _cachedPartitionsByBroker = new PartitionBrokerCacheEntry(
                    updated,
                    cached.ExpiresAtTimestamp,
                    cached.MetadataLastRefreshed);
            }
        }
    }

    private async ValueTask<Dictionary<int, List<TopicPartition>>> GroupPartitionsByBrokerAsync(CancellationToken cancellationToken)
    {
        await HandleTopicIdentityChangesAsync(cancellationToken).ConfigureAwait(false);

        // Check cache and capture version to detect concurrent invalidation
        int capturedVersion;
        TopicPartition[] assignmentArray;
        int assignmentCount;
        long now = Stopwatch.GetTimestamp();
        long fetchBackoffExpiresAtTimestamp = NoExpiry;

        lock (_partitionCacheLock)
        {
            if (_cachedPartitionsByBroker is { } cached)
            {
                if (IsPartitionBrokerCacheValid(cached, now))
                {
                    return cached.PartitionsByBroker;
                }

                _cachedPartitionsByBroker = null;
            }

            // Capture version and copy assignment/paused data under lock
            // Uses the immutable snapshot for thread-safe enumeration without _assignmentLock
            capturedVersion = Volatile.Read(ref _assignmentVersion);
            HashSet<TopicPartition> snapshot = _assignmentSnapshot;
            int maxPartitions = snapshot.Count;
            assignmentArray = ArrayPool<TopicPartition>.Shared.Rent(maxPartitions);
            assignmentCount = 0;
            SnapshotConsumeState? activeSnapshot = Volatile.Read(ref _activeSnapshot);
            bool hasFetchBackoffs = PruneExpiredFetchBackoffs(now);

            foreach (TopicPartition partition in snapshot)
            {
                if (!IsWithheld(partition)
                    && (activeSnapshot is null || !activeSnapshot.IsPartitionComplete(partition))
                    && (!hasFetchBackoffs || !IsFetchBackingOff(partition, ref fetchBackoffExpiresAtTimestamp)))
                {
                    assignmentArray[assignmentCount++] = partition;
                }
            }
        }

        var result = new Dictionary<int, List<TopicPartition>>();
        long preferredReplicaExpiresAtTimestamp = NoExpiry;
        Task<PartitionFetchBrokerResolution>[]? brokerTasks = null;
        int brokerTaskCount = 0;
        try
        {
            for (int i = 0; i < assignmentCount; i++)
            {
                TopicPartition partition = assignmentArray[i];
                if (TryResolvePartitionFetchBroker(
                        partition,
                        now,
                        out BrokerNode? broker,
                        out long partitionPreferredReplicaExpiresAtTimestamp))
                {
                    AddPartitionFetchBroker(
                        result,
                        new PartitionFetchBrokerResolution(
                            partition,
                            broker,
                            partitionPreferredReplicaExpiresAtTimestamp),
                        ref preferredReplicaExpiresAtTimestamp);
                    continue;
                }

                brokerTasks ??= ArrayPool<Task<PartitionFetchBrokerResolution>>.Shared.Rent(assignmentCount - i);
                brokerTasks[brokerTaskCount++] = ResolvePartitionFetchBrokerAsync(partition, cancellationToken);
            }

            if (brokerTaskCount > 0)
            {
#if NETSTANDARD2_0
                await Task.WhenAll(brokerTasks!.Take(brokerTaskCount)).ConfigureAwait(false);
#else
                await Task.WhenAll(new ReadOnlySpan<Task<PartitionFetchBrokerResolution>>(brokerTasks!, 0, brokerTaskCount)).ConfigureAwait(false);
#endif

                for (int i = 0; i < brokerTaskCount; i++)
                {
                    AddPartitionFetchBroker(result, brokerTasks![i].Result, ref preferredReplicaExpiresAtTimestamp);
                }
            }
        }
        finally
        {
            ArrayPool<TopicPartition>.Shared.Return(assignmentArray, clearArray: true);
            if (brokerTasks is not null)
            {
                ArrayPool<Task<PartitionFetchBrokerResolution>>.Shared.Return(brokerTasks, clearArray: true);
            }
        }

        // Cache the result - will be reused until assignment/paused changes.
        // Don't cache empty results: an empty dictionary means partition leaders
        // couldn't be resolved (metadata not yet available). Caching it would prevent
        // recovery when metadata becomes available, causing the prefetch loop to spin
        // forever producing nothing.
        lock (_partitionCacheLock)
        {
            if (result.Count > 0 && _cachedPartitionsByBroker is null
                && Volatile.Read(ref _assignmentVersion) == capturedVersion)
            {
                _cachedPartitionsByBroker = new PartitionBrokerCacheEntry(
                    result,
                    Math.Min(preferredReplicaExpiresAtTimestamp, fetchBackoffExpiresAtTimestamp),
                    _metadataManager.Metadata.LastRefreshed);
            }

            if (_cachedPartitionsByBroker is { } cached
                && IsPartitionBrokerCacheValid(cached, Stopwatch.GetTimestamp()))
            {
                return cached.PartitionsByBroker;
            }

            return result;
        }
    }

    private ValueTask HandleTopicIdentityChangesAsync(
        CancellationToken cancellationToken,
        string? rejectedTopic = null,
        Guid rejectedTopicId = default)
    {
        ClusterMetadataSnapshot metadataSnapshot = _metadataManager.Metadata.CaptureSnapshot();
        if (ReferenceEquals(metadataSnapshot, Volatile.Read(ref _observedTopicIdentityMarker)))
        {
            return ValueTask.CompletedTask;
        }

        return HandleTopicIdentityChangesSlowAsync(
            rejectedTopic,
            rejectedTopicId,
            rejectedTopics: null,
            cancellationToken: cancellationToken);
    }

    private ValueTask HandleRejectedTopicIdentityChangesAsync(
        Dictionary<string, Guid> rejectedTopics,
        CancellationToken cancellationToken)
    {
        return HandleTopicIdentityChangesSlowAsync(
            rejectedTopic: null,
            rejectedTopicId: default,
            rejectedTopics: rejectedTopics,
            cancellationToken: cancellationToken);
    }

    private async ValueTask HandleTopicIdentityChangesSlowAsync(
        string? rejectedTopic,
        Guid rejectedTopicId,
        Dictionary<string, Guid>? rejectedTopics,
        CancellationToken cancellationToken)
    {
        await SemaphoreHelper.AcquireOrThrowDisposedAsync(
            _topicIdentityLock,
            nameof(KafkaConsumer<TKey, TValue>),
            cancellationToken).ConfigureAwait(false);
        try
        {
            ClusterMetadataSnapshot metadataSnapshot = _metadataManager.Metadata.CaptureSnapshot();
            object? observedTopicIdentityMarker = Volatile.Read(ref _observedTopicIdentityMarker);
            if (rejectedTopics is null
                && rejectedTopic is not { Length: > 0 }
                && ReferenceEquals(metadataSnapshot, observedTopicIdentityMarker))
            {
                return;
            }

            if (rejectedTopic is { Length: > 0 } &&
                rejectedTopicId != Guid.Empty &&
                !_observedTopicIds.ContainsKey(rejectedTopic))
            {
                _observedTopicIds[rejectedTopic] = rejectedTopicId;
            }

            if (rejectedTopics is not null)
            {
                foreach ((string? topic, Guid topicId) in rejectedTopics)
                {
                    if (topicId != Guid.Empty && !_observedTopicIds.ContainsKey(topic))
                    {
                        _observedTopicIds[topic] = topicId;
                    }
                }
            }

            Dictionary<string, (Guid Previous, Guid Current)>? changedTopics = null;
            var assignedTopics = new HashSet<string>(StringComparer.Ordinal);
            HashSet<TopicPartition> assignment = _assignmentSnapshot;
            foreach (TopicPartition partition in assignment)
            {
                assignedTopics.Add(partition.Topic);

                if (!metadataSnapshot.Topics.TryGetValue(partition.Topic, out TopicInfo? topicInfo) ||
                    topicInfo.TopicId == Guid.Empty)
                {
                    continue;
                }

                if (_observedTopicIds.TryGetValue(partition.Topic, out Guid previousTopicId) &&
                    previousTopicId != Guid.Empty &&
                    previousTopicId != topicInfo.TopicId)
                {
                    changedTopics ??= [];
                    changedTopics[partition.Topic] = (previousTopicId, topicInfo.TopicId);
                }
                else
                {
                    _observedTopicIds[partition.Topic] = topicInfo.TopicId;
                }
            }

            PruneObservedTopicIds(assignedTopics);

            if (changedTopics is not null)
            {
                var recreatedPartitions = new HashSet<TopicPartition>();
                foreach (TopicPartition partition in assignment)
                {
                    if (changedTopics.ContainsKey(partition.Topic))
                    {
                        recreatedPartitions.Add(partition);
                    }
                }

                InvalidateWatermarkCacheGenerations(recreatedPartitions);

                Dictionary<TopicPartition, long>? preexistingPendingFetchClearVersions = null;
                Task[]? resetTasks = null;
                int resetTaskCount = 0;

                try
                {
                    preexistingPendingFetchClearVersions =
                        CapturePendingFetchClearVersionsAndClearFetchBuffer(recreatedPartitions);
                    InvalidatePartitionCache();
                    InvalidateFetchRequestCache();
                    int fetchBufferEpoch = Volatile.Read(ref _fetchBufferEpoch);

                    foreach (TopicPartition partition in recreatedPartitions)
                    {
                        ClearStoredOffset(partition);
                        _pendingRebalanceSeeks.TryRemove(partition, out _);
                        ClearPartitionLogOffsets(partition);
                        _eofEmitted.TryRemove(partition, out _);

                        TopicInfo topicInfo = metadataSnapshot.Topics[partition.Topic];
                        if ((uint)partition.Partition >= (uint)topicInfo.PartitionCount)
                        {
                            _positions.TryRemove(partition, out _);
                            _fetchPositions.TryRemove(partition, out _);
                            _pendingOffsetResetReasons.TryRemove(partition, out _);
                            ClearLastConsumedLeaderEpoch(partition);
                            _lastFetchedLeaderEpochs.TryRemove(partition, out _);
                            continue;
                        }

                        (Guid Previous, Guid Current) identities = changedTopics[partition.Topic];
                        // Only the exact fetch-clear marker captured before this recovery belongs
                        // to the old topic identity. New marker versions reject ABA invalidations
                        // even if assignment cleanup removes their fetch-epoch minimum.
                        ValueTask reset = ResetOffsetOutOfRangeAsync(
                            partition,
                            fetchBufferEpoch,
                            DekafDiagnostics.OffsetResetTopicRecreated,
                            cancellationToken,
                            allowedPendingFetchClearVersion: preexistingPendingFetchClearVersions?.GetValueOrDefault(partition)
                                ?? NoPendingFetchClearVersion);
                        if (reset.IsCompletedSuccessfully)
                        {
                            reset.GetAwaiter().GetResult();
                            LogTopicIdentityReset(partition, identities);
                            continue;
                        }

                        resetTasks ??= ArrayPool<Task>.Shared.Rent(recreatedPartitions.Count);
                        resetTasks[resetTaskCount++] = CompleteTopicIdentityResetAsync(
                            reset,
                            partition,
                            identities);
                    }

#if NETSTANDARD2_0
                    if (resetTaskCount > 0)
                    {
                        await Task.WhenAll(resetTasks!.Take(resetTaskCount)).ConfigureAwait(false);
                    }
#else
                    if (resetTaskCount > 0)
                    {
                        await Task.WhenAll(
                            new ReadOnlySpan<Task>(resetTasks!, 0, resetTaskCount)).ConfigureAwait(false);
                    }
#endif

                    RotateWatermarkCacheGenerations(recreatedPartitions);
                }
                finally
                {
                    if (resetTasks is not null)
                    {
                        ArrayPool<Task>.Shared.Return(resetTasks, clearArray: true);
                    }

                    ReleaseTopicIdentityResetReservations(recreatedPartitions);
                }

                foreach ((string? topic, (Guid Previous, Guid Current) identities) in changedTopics)
                {
                    _observedTopicIds[topic] = identities.Current;
                }

                // Publish recreated-topic state before allowing a background poll to rejoin.
                // Rejoining first can stage a temporary revocation; the reset's stale-fetch
                // guard then skips the reset and leaves the old topic's committed position.
                _coordinator?.RequestRejoin();
            }

            // Publish only if no assignment snapshot replaced the marker while resets awaited.
            Interlocked.CompareExchange(
                ref _observedTopicIdentityMarker,
                metadataSnapshot,
                observedTopicIdentityMarker);
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_topicIdentityLock);
        }
    }

    private void RotateWatermarkCacheGenerations(HashSet<TopicPartition> recreatedPartitions)
    {
        lock (_snapshotStateGate)
        {
            int assignmentVersion = Interlocked.Increment(ref _assignmentEnsureVersion);
            foreach (TopicPartition partition in recreatedPartitions)
            {
                if (!_assignmentSnapshot.Contains(partition))
                {
                    continue;
                }

                _watermarkAssignmentVersions[partition] = assignmentVersion;
                _watermarks.TryRemove(partition, out _);
            }
        }
    }

    private void InvalidateWatermarkCacheGenerations(HashSet<TopicPartition> recreatedPartitions)
    {
        lock (_snapshotStateGate)
        {
            Interlocked.Increment(ref _assignmentEnsureVersion);
            foreach (TopicPartition partition in recreatedPartitions)
            {
                if (!_assignmentSnapshot.Contains(partition))
                {
                    continue;
                }

                _watermarkAssignmentVersions.TryRemove(partition, out _);
                _watermarks.TryRemove(partition, out _);
            }
        }
    }

    private Dictionary<TopicPartition, long>? CapturePendingFetchClearVersionsAndClearFetchBuffer(
        HashSet<TopicPartition> partitions)
    {
        Dictionary<TopicPartition, long>? versions = null;
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            foreach (TopicPartition partition in partitions)
            {
                _topicIdentityResetPartitions.Add(partition);
                MarkBufferedBatchPositionReplaced(partition);
            }

            foreach (TopicPartition partition in partitions)
            {
                if (_coordinatorRevokedPartitionsPendingFetchClear.TryGetValue(partition, out long version)
                    && _pendingFetchClearMarkerSources.TryGetValue(partition, out PendingFetchClearMarkerSource source)
                    && source is PendingFetchClearMarkerSource.CoordinatorRevocation
                        or PendingFetchClearMarkerSource.DivergingEpoch)
                {
                    (versions ??= [])[partition] = version;
                }
            }

            // Claim old-identity markers before a background drain can invalidate the
            // freshly captured epoch. The lock stays held across the ordered clear, as
            // it does for the ordinary pending-revocation drain path.
            ClearFetchBufferForPartitions(partitions);

            if (versions is not null)
            {
                foreach ((TopicPartition partition, long version) in versions)
                {
                    if (_coordinatorRevokedPartitionsPendingFetchClear.TryGetValue(partition, out long currentVersion)
                        && currentVersion == version)
                    {
                        _coordinatorRevokedPartitionsPendingFetchClear.TryRemove(partition, out _);
                        _pendingFetchClearMarkerSources.Remove(partition);
                    }
                }
            }

            if (_coordinatorRevokedPartitionsPendingFetchClear.IsEmpty)
            {
                Volatile.Write(ref _coordinatorRevokedPartitionsPendingFetchClearMarkerPresent, 0);
                Volatile.Write(ref _coordinatorRevokedPartitionsPendingFetchClearPending, 0);
            }
        }

        return versions;
    }

    private void ReleaseTopicIdentityResetReservations(HashSet<TopicPartition> partitions)
    {
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            foreach (TopicPartition partition in partitions)
            {
                _topicIdentityResetPartitions.Remove(partition);
            }
        }
    }

    private void PruneObservedTopicIds(HashSet<string> assignedTopics)
    {
        List<string>? removedTopics = null;
        foreach (string topic in _observedTopicIds.Keys)
        {
            if (assignedTopics.Contains(topic))
            {
                continue;
            }

            removedTopics ??= [];
            removedTopics.Add(topic);
        }

        if (removedTopics is null)
        {
            return;
        }

        foreach (string topic in removedTopics)
        {
            _observedTopicIds.Remove(topic);
        }
    }

    private async Task CompleteTopicIdentityResetAsync(
        ValueTask reset,
        TopicPartition partition,
        (Guid Previous, Guid Current) identities)
    {
        await reset.ConfigureAwait(false);
        LogTopicIdentityReset(partition, identities);
    }

    private void LogTopicIdentityReset(
        TopicPartition partition,
        (Guid Previous, Guid Current) identities)
    {
        long fetchPosition = _fetchPositions.GetValueOrDefault(partition, long.MinValue);
        LogTopicIdentityReset(
            partition.Topic,
            partition.Partition,
            identities.Previous,
            identities.Current,
            fetchPosition);
    }

    private bool IsPartitionBrokerCacheValid(PartitionBrokerCacheEntry cached, long now)
    {
        if (cached.ExpiresAtTimestamp == NoExpiry)
        {
            return true;
        }

        return cached.ExpiresAtTimestamp > now
            && cached.MetadataLastRefreshed == _metadataManager.Metadata.LastRefreshed;
    }

    private static void AddPartitionFetchBroker(
        Dictionary<int, List<TopicPartition>> result,
        PartitionFetchBrokerResolution resolution,
        ref long preferredReplicaExpiresAtTimestamp)
    {
        if (resolution.Broker is null)
        {
            return;
        }

        if (resolution.PreferredReplicaExpiresAtTimestamp < preferredReplicaExpiresAtTimestamp)
        {
            preferredReplicaExpiresAtTimestamp = resolution.PreferredReplicaExpiresAtTimestamp;
        }

        if (!result.TryGetValue(resolution.Broker.NodeId, out List<TopicPartition>? list))
        {
            list = [];
            result[resolution.Broker.NodeId] = list;
        }

        list.Add(resolution.Partition);
    }

    private bool TryResolvePartitionFetchBroker(
        TopicPartition partition,
        long now,
        out BrokerNode? broker,
        out long preferredReplicaExpiresAtTimestamp)
    {
        preferredReplicaExpiresAtTimestamp = NoExpiry;
        BrokerNode? leader = _metadataManager.TryGetCachedPartitionLeader(partition.Topic, partition.Partition);
        if (leader is null)
        {
            broker = null;
            return false;
        }

        broker = GetPreferredReadReplicaBrokerOrLeader(partition, leader, now, out preferredReplicaExpiresAtTimestamp);
        return true;
    }

    private async Task<PartitionFetchBrokerResolution> ResolvePartitionFetchBrokerAsync(
        TopicPartition partition,
        CancellationToken cancellationToken)
    {
        BrokerNode? leader = await _metadataManager.GetPartitionLeaderAsync(
            partition.Topic, partition.Partition, _options.AllowAutoCreateTopics, cancellationToken).ConfigureAwait(false);
        if (leader is null)
        {
            return new PartitionFetchBrokerResolution(partition, null, NoExpiry);
        }

        BrokerNode broker = GetPreferredReadReplicaBrokerOrLeader(
            partition,
            leader,
            Stopwatch.GetTimestamp(),
            out long preferredReplicaExpiresAtTimestamp);
        return new PartitionFetchBrokerResolution(partition, broker, preferredReplicaExpiresAtTimestamp);
    }

    private BrokerNode GetPreferredReadReplicaBrokerOrLeader(
        TopicPartition partition,
        BrokerNode leader,
        long now,
        out long preferredReplicaExpiresAtTimestamp)
    {
        preferredReplicaExpiresAtTimestamp = NoExpiry;

        if (string.IsNullOrEmpty(_options.ClientRack)
            || !_preferredReadReplicas.TryGetValue(partition, out PreferredReadReplicaState preferred))
        {
            return leader;
        }

        ClusterMetadata metadata = _metadataManager.Metadata;
        if (preferred.ExpiresAtTimestamp <= now
            || preferred.MetadataLastRefreshed != metadata.LastRefreshed)
        {
            ClearPreferredReadReplica(partition);
            return leader;
        }

        BrokerNode? preferredBroker = metadata.GetBroker(preferred.ReplicaId);
        if (preferredBroker is null)
        {
            ClearPreferredReadReplica(partition);
            return leader;
        }

        LogUsingPreferredReadReplica(partition.Topic, partition.Partition, preferred.ReplicaId, leader.NodeId);
        preferredReplicaExpiresAtTimestamp = preferred.ExpiresAtTimestamp;
        return preferredBroker;
    }

    private async ValueTask<List<PendingFetchData>?> FetchFromBrokerAsync(
        int brokerId,
        List<TopicPartition> partitions,
        int fetchBufferEpoch,
        CancellationToken cancellationToken)
    {
        int fetchMaxBytes = CurrentFetchMaxBytes;
        using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionByIndexAsync(
            brokerId,
            0,
            cancellationToken).ConfigureAwait(false);
        IKafkaConnection connection = connectionLease.Connection;

        short apiVersion = _metadataManager.GetNegotiatedApiVersion(
            connection,
            ApiKey.Fetch,
            FetchRequest.LowestSupportedVersion,
            FetchRequest.HighestSupportedVersion);

        // Resolve any special offset values (-1 for end, -2 for beginning) before fetching
        await ResolveSpecialOffsetsAsync(partitions, 0, partitions.Count, cancellationToken).ConfigureAwait(false);

        // Build fetch request - use imperative code to avoid LINQ allocations
        List<FetchRequestTopic> topicData = BuildFetchRequestTopicsWithSnapshot(
            partitions,
            0,
            partitions.Count,
            brokerId,
            out ClusterMetadataSnapshot requestMetadataSnapshot);
        FetchSessionHandler? fetchSessionHandler = null;
        FetchSessionBuildResult? fetchSessionBuild = null;
        bool fetchSessionGateHeld = false;
        FetchResponse response;
        long watermarkUpdateSequence;
        IPooledMemory? memoryOwner;
        try
        {
            if (ShouldUseFetchSessions && apiVersion >= 7)
            {
                fetchSessionHandler = _fetchSessions.GetOrAdd((brokerId, 0), static _ => new FetchSessionHandler());
                // A build reuses the handler's request scratch, so hold its gate until the
                // response is applied, as the prefetch path does.
                try
                {
                    await fetchSessionHandler.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    ConsumerFetchPools.ReturnFetchRequestTopics(topicData);
                    throw;
                }

                fetchSessionGateHeld = true;
                fetchSessionBuild = fetchSessionHandler.BuildFromSnapshot(topicData, requestMetadataSnapshot);
            }

            var request = FetchRequest.Rent();
            request.MaxWaitMs = _options.FetchMaxWaitMs;
            request.MinBytes = _options.FetchMinBytes;
            request.MaxBytes = fetchMaxBytes;
            request.CheckCrcs = _options.CheckCrcs;
            request.MaxDecompressedBatchBytes = _options.MaxDecompressedBatchBytes;
            request.ResponseMemoryPool = _fetchBufferMemoryPool;
            request.IsolationLevel = _options.IsolationLevel;
            request.RackId = _options.ClientRack;
            request.Topics = fetchSessionBuild?.Topics ?? topicData;
            request.ForgottenTopicsData = fetchSessionBuild?.ForgottenTopicsData;
            request.SessionId = fetchSessionBuild?.SessionId ?? 0;
            request.SessionEpoch = fetchSessionBuild?.SessionEpoch ?? -1;

            long fetchStarted = StartFetchDuration();

            try
            {
                response = await SendWithWatermarkWriteSequenceAsync<FetchRequest, FetchResponse>(
                    connection,
                    request,
                    (short)apiVersion,
                    cancellationToken).ConfigureAwait(false);
                watermarkUpdateSequence = ((IRequestWriteSequenceTarget)request).WriteSequence;
            }
            catch
            {
                fetchSessionHandler?.HandleError();
                throw;
            }
            finally
            {
                request.ReturnToPool();
                ConsumerFetchPools.ReturnFetchRequestTopics(topicData);
            }

            RecordFetchDuration(fetchStarted, brokerId);

            // Take ownership of pooled memory from the response (if zero-copy was used)
            memoryOwner = response.PooledMemoryOwner;
            response.PooledMemoryOwner = null; // Clear to prevent double-dispose

            if (response.ErrorCode != ErrorCode.None)
            {
                fetchSessionHandler?.HandleResponse(response);
                RecordPartitionFetchFailures(partitions, 0, partitions.Count, fetchBufferEpoch);
                ClearPreferredReadReplicasForBroker(brokerId, partitions);
                LogFetchSessionError(brokerId, response.ErrorCode, fetchSessionHandler);
                response.ReturnToPool();
                memoryOwner?.Dispose();
                return null;
            }

            fetchSessionHandler?.HandleResponse(response);
        }
        finally
        {
            if (fetchSessionGateHeld)
            {
                fetchSessionHandler!.Release();
            }
        }

        // Collect pending fetch data items - we need to assign memory owner to the last one
        List<PendingFetchData>? pendingItems = null;
        bool queuedDivergingEpochReset = false;
        Dictionary<string, Guid>? topicIdentityRefreshes = null;

        // Queue pending fetch data for lazy iteration - don't parse records yet!
        try
        {
            IReadOnlyList<FetchResponseTopic> responseTopics = response.Responses;
            for (int responseTopicIndex = 0; responseTopicIndex < responseTopics.Count; responseTopicIndex++)
            {
                FetchResponseTopic topicResponse = responseTopics[responseTopicIndex];
                string topic = ResolveTopicName(
                    topicResponse,
                    requestMetadataSnapshot,
                    fetchSessionHandler);
                if (string.IsNullOrEmpty(topic))
                {
                    continue;
                }

                string activityName = _activityNameCache.GetOrAdd(topic, static t => Diagnostics.DekafDiagnostics.ProcessSpanName(t));

                IReadOnlyList<FetchResponsePartition> responsePartitions = topicResponse.Partitions;
                for (int responsePartitionIndex = 0; responsePartitionIndex < responsePartitions.Count; responsePartitionIndex++)
                {
                    FetchResponsePartition partitionResponse = responsePartitions[responsePartitionIndex];
                    var tp = new TopicPartition(topic, partitionResponse.PartitionIndex);

                    // Before the stale check: if the partition is reassigned after the lookup, this response
                    // updates the old assignment's state. Once per partition response.
                    _partitionFetchStates.TryGetValue(tp, out PartitionFetchState? fetchState);
                    if (ShouldDropStaleFetchPartition(tp, fetchBufferEpoch))
                    {
                        continue;
                    }

                    // Update watermark cache from fetch response (even on errors, watermarks may be valid)
                    UpdateWatermarksFromFetchResponse(
                        tp,
                        partitionResponse,
                        fetchBufferEpoch,
                        GetLeaderEpoch(requestMetadataSnapshot, tp),
                        watermarkUpdateSequence);
                    UpdatePreferredReadReplica(topic, partitionResponse);

                    if (partitionResponse.RecordParseError is { } parseError)
                    {
                        fetchState?.RecordFailure();
                        pendingItems ??= ConsumerFetchPools.RentPendingFetchDataList();
                        AddRecordParseFailure(
                            pendingItems,
                            tp,
                            fetchBufferEpoch,
                            partitionResponse,
                            activityName,
                            fetchState,
                            parseError);
                        continue;
                    }

                    if (partitionResponse.DivergingEpoch is not null)
                    {
                        _stuckFetchPositionTracker.Reset(tp);
                        if (ResetToDivergingEpoch(
                            topic,
                            partitionResponse,
                            fetchBufferEpoch,
                            startsBatch: !queuedDivergingEpochReset))
                        {
                            queuedDivergingEpochReset = true;
                        }

                        continue;
                    }

                    if (partitionResponse.ErrorCode != ErrorCode.None)
                    {
                        fetchState?.RecordFailure();
                        _stuckFetchPositionTracker.Reset(tp);
                        PendingFetchData? partitionError = null;
                        if (partitionResponse.ErrorCode == ErrorCode.OffsetOutOfRange)
                        {
                            try
                            {
                                await HandleFetchOffsetOutOfRangeAsync(
                                    tp, brokerId, requestMetadataSnapshot, fetchBufferEpoch, cancellationToken).ConfigureAwait(false);
                            }
                            catch (KafkaException ex) when (ex.ErrorCode == ErrorCode.OffsetOutOfRange)
                            {
                                // auto.offset.reset is 'none': the error is this partition's alone.
                                partitionError = CreateFetchPartitionError(tp, brokerId, fetchBufferEpoch, ex);
                            }
                        }
                        else if (IsLeaderEpochRefreshError(partitionResponse.ErrorCode))
                        {
                            await HandleLeaderEpochRefreshAsync(
                                topic,
                                partitionResponse,
                                response.NodeEndpoints,
                                fetchState).ConfigureAwait(false);
                        }
                        else if (IsTopicIdentityRefreshError(partitionResponse.ErrorCode))
                        {
                            QueueTopicIdentityRefresh(
                                ref topicIdentityRefreshes,
                                topic,
                                topicResponse.TopicId,
                                tp);
                        }
                        else if (IsFatalFetchPartitionError(partitionResponse.ErrorCode))
                        {
                            partitionError = CreateFetchPartitionError(
                                tp,
                                brokerId,
                                fetchBufferEpoch,
                                CreateFatalFetchPartitionException(tp, partitionResponse.ErrorCode));
                        }
                        else
                        {
                            LogFetchError(topic, partitionResponse.PartitionIndex, partitionResponse.ErrorCode);
                            BackOffPartitionFetch(tp, brokerId);
                        }

                        if (partitionError is not null)
                        {
                            pendingItems ??= ConsumerFetchPools.RentPendingFetchDataList();
                            pendingItems.Add(partitionError);
                        }

                        continue;
                    }

                    // The visible end: the LSO under read_committed, else the high watermark. EOF
                    // and the lag gauge both measure against it. Once per partition response.
                    long visibleEndOffset = GetVisibleEndOffset(partitionResponse);

                    // Cache Records reference to avoid repeated Volatile.Read from the pool guard
                    IReadOnlyList<RecordBatch>? records = partitionResponse.Records;
                    fetchState?.RecordSuccess(visibleEndOffset, hasRecords: records is { Count: > 0 });

                    if (records is { Count: > 0 })
                    {
                        _stuckFetchPositionTracker.Reset(tp);
                        // EOF is re-armed when these records are queued for delivery.

                        // Collect pending fetch data for lazy record iteration
                        pendingItems ??= ConsumerFetchPools.RentPendingFetchDataList();
                        pendingItems.Add(PendingFetchData.Create(
                            topic,
                            partitionResponse.PartitionIndex,
                            records,
                            partitionResponse.AbortedTransactions,
                            activityName: activityName,
                            skipRecordsBelowOffset: _fetchPositions.GetValueOrDefault(tp, -1),
                            stopAtOffsetExclusive: GetSnapshotEndOffset(tp),
                            ownershipStart: _ownershipStartGenerations.GetValueOrDefault(tp),
                            fetchState: fetchState));
                        // Moved: the response must not dispose it when it goes back to its pool.
                        partitionResponse.Records = null;
                    }
                    else
                    {
                        ConsumeException? stuckError = HandleEmptyFetchResponse(tp, records, visibleEndOffset, fetchBufferEpoch);
                        if (stuckError is not null)
                        {
                            if (pendingItems is not null)
                            {
                                DisposePendingFetches(pendingItems);
                                ConsumerFetchPools.ReturnPendingFetchDataList(pendingItems);
                                pendingItems = null;
                            }

                            throw stuckError;
                        }

                        if (TryCreateSnapshotEndMarker(tp, partitionResponse) is { } marker)
                        {
                            pendingItems ??= ConsumerFetchPools.RentPendingFetchDataList();
                            pendingItems.Add(marker);
                        }
                    }
                }
            }

            if (topicIdentityRefreshes is not null)
            {
                await HandleTopicIdentityRefreshesAsync(
                    topicIdentityRefreshes,
                    fetchSessionHandler,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            if (pendingItems is not null)
            {
                DisposePendingFetches(pendingItems);
                ConsumerFetchPools.ReturnPendingFetchDataList(pendingItems);
                pendingItems = null;
            }

            memoryOwner?.Dispose();
            memoryOwner = null;
            throw;
        }
        finally
        {
            if (queuedDivergingEpochReset)
            {
                CompleteDivergingEpochResets();
            }

            // Return the response and its nested objects to their pools.
            // Data has been transferred to PendingFetchData; the response wrappers are no longer needed.
            response.ReturnToPool();
        }

        if (pendingItems is { Count: > 0 } && memoryOwner is not null)
        {
            AssignSharedMemoryOwner(pendingItems, memoryOwner);
            memoryOwner = null; // Transferred
        }

        memoryOwner?.Dispose();

        return pendingItems;
    }

    /// <summary>
    /// Assigns a ref-counted memory owner to all pending items so the underlying pooled buffer
    /// is only returned when every item has been disposed, regardless of disposal order.
    /// </summary>
    private static void AssignSharedMemoryOwner(List<PendingFetchData> pendingItems, IPooledMemory memoryOwner)
    {
        var shared = RefCountedMemoryOwner.Create(memoryOwner, pendingItems.Count);
        for (int i = 0; i < pendingItems.Count; i++)
        {
            pendingItems[i].SetMemoryOwner(shared);
        }
    }

    private static void DisposePendingFetches(List<PendingFetchData> pendingItems)
    {
        for (int i = 0; i < pendingItems.Count; i++)
        {
            pendingItems[i].Dispose();
        }

        pendingItems.Clear();
    }

    /// <summary>
    /// Creates and configures a tracing Activity for consume operations.
    /// Separated from the hot path to avoid inlining overhead when no listeners are active.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private System.Diagnostics.Activity? StartConsumeActivity(
        PendingFetchData pending,
        ReadOnlySpan<Header> headers,
        long offset,
        bool isTombstone,
        bool isProcessSpan)
    {
        // Use span links (not parent-child) per OTel messaging semantic conventions:
        // the consumer span gets its own trace root, linked to the producer span.
        // Two flavors, matching the activity's actual lifetime at the call site:
        // - Streaming ConsumeAsync (isProcessSpan): the activity stays open until the
        //   next MoveNext, so its duration covers the caller's handling of the record —
        //   a "process" span (CONSUMER kind). Note it is NOT Activity.Current inside the
        //   caller's loop body (Current is restored below, and AsyncLocal changes made
        //   here would not flow out of the iterator anyway), so handler-created spans do
        //   not parent under it — they correlate via duration overlap only.
        // - ConsumeOne (sync + async): the activity ends in a finally before the record
        //   is returned, covering only delivery/deserialization — a "receive" span
        //   named "poll" (CLIENT kind). Labeling it "process" would report
        //   non-processing spans as processing; labeling the streaming span "receive"
        //   would report handling time as poll latency.
        ActivityContext? producerContext = Diagnostics.TraceContextPropagator.ExtractTraceContext(headers);
        string activityName = isProcessSpan
            ? pending.ActivityName
            : _pollActivityNameCache.GetOrAdd(pending.Topic, static t => Diagnostics.DekafDiagnostics.PollSpanName(t));
        ActivityKind activityKind = isProcessSpan
            ? System.Diagnostics.ActivityKind.Consumer
            : System.Diagnostics.ActivityKind.Client;
        System.Diagnostics.Activity? activity = null;
        // Activity.Current is an AsyncLocal: write it only when there is a caller span to hide
        // from the root consumer span, or a started span to take back out of Current. If an
        // ActivityStarted callback throws, StartActivity has already made the span current
        // but never returns it, so the exceptional exit always restores.
        bool started = false;
        Activity? savedActivity = System.Diagnostics.Activity.Current;
        if (savedActivity is not null)
        {
            System.Diagnostics.Activity.Current = null;
        }

        try
        {
            if (producerContext.HasValue)
            {
                // Samplers and Activity.Create copy the links during StartActivity, so a
                // thread-local one-element array serves every traced record on this thread.
                // Take it out of the slot while in use: a Sample callback that consumes from
                // another consumer re-enters here and must not overwrite this record's link.
                System.Diagnostics.ActivityLink[] links = s_consumeActivityLink ?? new System.Diagnostics.ActivityLink[1];
                s_consumeActivityLink = null;
                links[0] = new System.Diagnostics.ActivityLink(producerContext.Value);
                try
                {
                    activity = Diagnostics.DekafDiagnostics.Source.StartActivity(
                        activityName,
                        activityKind,
                        parentContext: default(System.Diagnostics.ActivityContext),
                        tags: null,
                        links: links);
                    started = true;
                }
                finally
                {
                    // Do not keep the producer's tracestate reachable from the thread.
                    links[0] = default;
                    s_consumeActivityLink = links;
                }
            }
            else
            {
                activity = Diagnostics.DekafDiagnostics.Source.StartActivity(
                    activityName,
                    activityKind);
                started = true;
            }
        }
        finally
        {
            if (savedActivity is not null || activity is not null || !started)
            {
                System.Diagnostics.Activity.Current = savedActivity;
            }
        }

        // Propagation-only spans (head sampling declined) export no tags; skip their boxing and lookups.
        if (activity is { IsAllDataRequested: true })
        {
            activity.SetTag(Diagnostics.DekafDiagnostics.MessagingSystem, Diagnostics.DekafDiagnostics.MessagingSystemValue);
            activity.SetTag(Diagnostics.DekafDiagnostics.MessagingDestinationName, pending.Topic);
            activity.SetTag(Diagnostics.DekafDiagnostics.MessagingOperationName, isProcessSpan
                ? Diagnostics.DekafDiagnostics.OperationNameProcess
                : Diagnostics.DekafDiagnostics.OperationNamePoll);
            activity.SetTag(Diagnostics.DekafDiagnostics.MessagingOperationType, isProcessSpan
                ? Diagnostics.DekafDiagnostics.OperationTypeProcess
                : Diagnostics.DekafDiagnostics.OperationTypeReceive);
            activity.SetTag(Diagnostics.DekafDiagnostics.MessagingDestinationPartitionId, Diagnostics.DekafDiagnostics.PartitionIdTagValue(pending.PartitionIndex));
            activity.SetTag(Diagnostics.DekafDiagnostics.MessagingKafkaOffset, offset);
            // messaging.message.body.size is Opt-In in the OTel messaging conventions.
            // Dekaf does not expose that opt-in, so avoid its tag node and per-record int box.
            if (isTombstone)
            {
                activity.SetTag(Diagnostics.DekafDiagnostics.MessagingKafkaTombstone, Diagnostics.DekafDiagnostics.BoxedTrue);
            }

            string? clusterId = _metadataManager.ClusterId;
            if (clusterId is not null)
            {
                activity.SetTag(Diagnostics.DekafDiagnostics.MessagingKafkaClusterId, clusterId);
            }

            if (_options.ClientId is not null)
            {
                activity.SetTag(Diagnostics.DekafDiagnostics.MessagingClientId, _options.ClientId);
            }

            if (_options.GroupId is not null)
            {
                activity.SetTag(Diagnostics.DekafDiagnostics.MessagingConsumerGroupName, _options.GroupId);
            }
        }

        return activity;
    }

    /// <summary>
    /// Applies OnConsume interceptors to a consume result before yielding to the user.
    /// Interceptor exceptions are caught and logged - the original result is used on failure.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ConsumeResult<TKey, TValue> ApplyOnConsumeInterceptors(in ConsumeResult<TKey, TValue> result)
    {
        if (_interceptors is null)
        {
            return result;
        }

        return ApplyOnConsumeInterceptorsSlow(in result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ConsumeResult<TKey, TValue> ApplyOnConsumeInterceptorsSlow(in ConsumeResult<TKey, TValue> result)
    {
        // Keep chain updates in a local: the caller's result is read-only here and may be the
        // variable the caller assigns the returned result to.
        ConsumeResult<TKey, TValue> current = result;
        foreach (IConsumerInterceptor<TKey, TValue> interceptor in _interceptors!)
        {
            try
            {
                ConsumeResult<TKey, TValue> replacement = interceptor.OnConsume(current);
                ConsumeResult<TKey, TValue>.PreserveStorageOwner(ref replacement, in current);
                current = replacement;
            }
            catch (Exception ex)
            {
                LogInterceptorOnConsumeError(ex, interceptor.GetType().Name);
            }
        }

        return current;
    }

    /// <summary>
    /// Invokes OnCommit on all interceptors.
    /// Interceptor exceptions are caught and logged.
    /// </summary>
    private void InvokeOnCommitInterceptors(IReadOnlyList<TopicPartitionOffset> offsets)
    {
        if (_interceptors is null)
        {
            return;
        }

        foreach (IConsumerInterceptor<TKey, TValue> interceptor in _interceptors)
        {
            try
            {
                interceptor.OnCommit(offsets);
            }
            catch (Exception ex)
            {
                LogInterceptorOnCommitError(ex, interceptor.GetType().Name);
            }
        }
    }

    /// <summary>
    /// Updates the watermark cache from a fetch response partition.
    /// The fetch response contains HighWatermark and LogStartOffset which correspond to
    /// the high and low watermarks respectively.
    /// </summary>
    private void UpdateWatermarksFromFetchResponse(
        TopicPartition partition,
        FetchResponsePartition partitionResponse,
        int fetchBufferEpoch,
        int leaderEpoch,
        long watermarkUpdateSequence)
    {
        // Only update if we have valid watermark data
        // HighWatermark is the next offset to be written (end of log)
        // LogStartOffset is the earliest available offset (start of log, may be > 0 due to retention)
        if (partitionResponse.HighWatermark >= 0)
        {
            long low = partitionResponse.LogStartOffset >= 0 ? partitionResponse.LogStartOffset : 0;
            UpdateCachedWatermarks(
                partition,
                low,
                partitionResponse.HighWatermark,
                GetVisibleEndOffset(partitionResponse),
                fetchBufferEpoch,
                leaderEpoch,
                watermarkUpdateSequence);
        }
    }

    private void UpdateCachedWatermarks(
        TopicPartition partition,
        long low,
        long high,
        long lagEndOffset,
        int fetchBufferEpoch,
        int leaderEpoch,
        long watermarkUpdateSequence)
    {
        if (!_watermarks.TryGetValue(partition, out WatermarkCacheEntry? entry))
        {
            CreateOrUpdateCachedWatermarksSlow(
                partition,
                low,
                high,
                lagEndOffset,
                fetchBufferEpoch,
                leaderEpoch,
                watermarkUpdateSequence);
            return;
        }

        entry.Update(
            low,
            high,
            lagEndOffset,
            fetchBufferEpoch,
            leaderEpoch,
            watermarkUpdateSequence);
    }

    // Called only after QueryCurrentLagCoreAsync revalidates assignment under
    // _snapshotStateGate. A lag-only query must not fabricate public watermarks.
    private void UpdateCachedLagEndOffset(
        TopicPartition partition,
        long lagEndOffset,
        int leaderEpoch,
        long watermarkUpdateSequence)
    {
        if (_watermarks.TryGetValue(partition, out WatermarkCacheEntry? entry))
        {
            entry.UpdateLagEndOffset(lagEndOffset, leaderEpoch, watermarkUpdateSequence);
            return;
        }

        _watermarks.TryAdd(
            partition,
            new WatermarkCacheEntry(
                lagEndOffset,
                GetMinimumFetchBufferEpoch(partition),
                leaderEpoch,
                watermarkUpdateSequence,
                GetTopicId(
                    _metadataManager.Metadata.CaptureSnapshot(),
                    partition.Topic)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CreateOrUpdateCachedWatermarksSlow(
        TopicPartition partition,
        long low,
        long high,
        long lagEndOffset,
        int fetchBufferEpoch,
        int leaderEpoch,
        long watermarkUpdateSequence)
    {
        BeforeWatermarkCacheEntryCreationForTest?.Invoke();
        WatermarkCacheEntry entry;
        while (true)
        {
            lock (_snapshotStateGate)
            {
                if (IsFetchBufferEpochStale(partition, fetchBufferEpoch)
                    || (_assignmentSnapshot.Contains(partition)
                        && !_watermarkAssignmentVersions.ContainsKey(partition)))
                {
                    return;
                }

                if (_watermarks.TryGetValue(partition, out entry!))
                {
                    break;
                }

                if (_watermarks.TryAdd(
                    partition,
                    new WatermarkCacheEntry(
                        low,
                        high,
                        lagEndOffset,
                        fetchBufferEpoch,
                        leaderEpoch,
                        watermarkUpdateSequence,
                        GetTopicId(
                            _metadataManager.Metadata.CaptureSnapshot(),
                            partition.Topic))))
                {
                    return;
                }
            }
        }

        entry.Update(
            low,
            high,
            lagEndOffset,
            fetchBufferEpoch,
            leaderEpoch,
            watermarkUpdateSequence);
    }

    private sealed class WatermarkCacheEntry
    {
        private const long UnknownWatermarkOffset = -1;
        private const int UnknownLeaderEpoch = -1;

        // Allocate once per partition, then update in place. The version is a seqlock:
        // odd while a writer owns the entry, even when readers can take a coherent snapshot.
        // Writers also reject each field set when its response predates the last applied request.
        private int _version;
        // Uses the padding beside _version and is read only while state is divergent.
        private int _watermarkOffsetsUpdateSequenceLow;
        private int _leaderEpoch;
        private int _minimumFetchBufferEpoch;
        private readonly Guid _topicId;
        private long _low;
        private long _high;
        private long _lagEndOffset;
        // The low 63 bits hold lag freshness; the sign bit marks divergence.
        // During divergence, the public-watermark sequence's low 32 bits live in
        // the padding field above. Known leader epochs use monotonic offsets;
        // unknown epochs retain sequence ordering as a compatibility fallback.
        private long _watermarkUpdateState;

        public WatermarkCacheEntry(
            long lagEndOffset,
            int minimumFetchBufferEpoch,
            int leaderEpoch,
            long watermarkUpdateSequence,
            Guid topicId)
        {
            _low = UnknownWatermarkOffset;
            _high = UnknownWatermarkOffset;
            _lagEndOffset = lagEndOffset;
            _leaderEpoch = leaderEpoch;
            _minimumFetchBufferEpoch = minimumFetchBufferEpoch;
            _topicId = topicId;
            _watermarkUpdateState = long.MinValue | watermarkUpdateSequence;
        }

        public WatermarkCacheEntry(
            long low,
            long high,
            long lagEndOffset,
            int minimumFetchBufferEpoch,
            int leaderEpoch,
            long watermarkUpdateSequence,
            Guid topicId)
        {
            _low = low;
            _high = high;
            _lagEndOffset = lagEndOffset;
            _leaderEpoch = leaderEpoch;
            _minimumFetchBufferEpoch = minimumFetchBufferEpoch;
            _topicId = topicId;
            _watermarkUpdateState = watermarkUpdateSequence;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Update(
            long low,
            long high,
            long lagEndOffset,
            int fetchBufferEpoch,
            int leaderEpoch,
            long watermarkUpdateSequence)
        {
            var spinner = new SpinWait();
            while (true)
            {
                int version = Volatile.Read(ref _version);
                if ((version & 1) != 0
                    || Interlocked.CompareExchange(ref _version, version + 1, version) != version)
                {
                    spinner.SpinOnce();
                    continue;
                }

                if (fetchBufferEpoch < _minimumFetchBufferEpoch)
                {
                    Volatile.Write(ref _version, version + 2);
                    return;
                }

                int currentLeaderEpoch = _leaderEpoch;
                if (leaderEpoch == currentLeaderEpoch)
                {
                    if (leaderEpoch != UnknownLeaderEpoch)
                    {
                        if (low < _low || high < _high || lagEndOffset < _lagEndOffset)
                        {
                            UpdateSameLeaderEpoch(low, high, lagEndOffset);
                        }
                        else
                        {
                            Volatile.Write(ref _low, low);
                            Volatile.Write(ref _high, high);
                            Volatile.Write(ref _lagEndOffset, lagEndOffset);
                        }

                        Volatile.Write(ref _version, version + 2);
                        return;
                    }
                }
                else if (currentLeaderEpoch != UnknownLeaderEpoch
                         && (leaderEpoch == UnknownLeaderEpoch || leaderEpoch < currentLeaderEpoch))
                {
                    Volatile.Write(ref _version, version + 2);
                    return;
                }

                if ((ulong)watermarkUpdateSequence < (ulong)_watermarkUpdateState
                    && leaderEpoch <= currentLeaderEpoch)
                {
                    UpdateStale(low, high, lagEndOffset, watermarkUpdateSequence);

                    Volatile.Write(ref _version, version + 2);
                    return;
                }

                Volatile.Write(ref _low, low);
                Volatile.Write(ref _high, high);
                Volatile.Write(ref _lagEndOffset, lagEndOffset);
                _leaderEpoch = leaderEpoch;
                _watermarkUpdateState = watermarkUpdateSequence;
                Volatile.Write(ref _version, version + 2);
                return;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void UpdateSameLeaderEpoch(long low, long high, long lagEndOffset)
        {
            if (low > _low)
            {
                Volatile.Write(ref _low, low);
            }

            if (high > _high)
            {
                Volatile.Write(ref _high, high);
            }

            if (lagEndOffset > _lagEndOffset)
            {
                Volatile.Write(ref _lagEndOffset, lagEndOffset);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void UpdateLagEndOffset(
            long lagEndOffset,
            int leaderEpoch,
            long watermarkUpdateSequence)
        {
            var spinner = new SpinWait();
            while (true)
            {
                int version = Volatile.Read(ref _version);
                if ((version & 1) != 0
                    || Interlocked.CompareExchange(ref _version, version + 1, version) != version)
                {
                    spinner.SpinOnce();
                    continue;
                }

                int currentLeaderEpoch = _leaderEpoch;
                if (currentLeaderEpoch != UnknownLeaderEpoch
                    && leaderEpoch == UnknownLeaderEpoch)
                {
                    Volatile.Write(ref _version, version + 2);
                    return;
                }

                if (leaderEpoch != UnknownLeaderEpoch
                    && currentLeaderEpoch != UnknownLeaderEpoch)
                {
                    if (leaderEpoch < currentLeaderEpoch
                        || (leaderEpoch == currentLeaderEpoch && lagEndOffset < _lagEndOffset))
                    {
                        Volatile.Write(ref _version, version + 2);
                        return;
                    }

                    if (leaderEpoch > currentLeaderEpoch)
                    {
                        Volatile.Write(ref _low, UnknownWatermarkOffset);
                        Volatile.Write(ref _high, UnknownWatermarkOffset);
                    }

                    Volatile.Write(ref _lagEndOffset, lagEndOffset);
                    _leaderEpoch = leaderEpoch;
                    _watermarkUpdateState = long.MinValue | Math.Max(
                        _watermarkUpdateState & long.MaxValue,
                        watermarkUpdateSequence);
                    Volatile.Write(ref _version, version + 2);
                    return;
                }

                long updateState = _watermarkUpdateState;
                long lagEndOffsetUpdateSequence = updateState & long.MaxValue;
                if (watermarkUpdateSequence >= lagEndOffsetUpdateSequence)
                {
                    if (updateState >= 0)
                    {
                        _watermarkOffsetsUpdateSequenceLow = (int)lagEndOffsetUpdateSequence;
                    }

                    Volatile.Write(ref _lagEndOffset, lagEndOffset);
                    _leaderEpoch = leaderEpoch;
                    _watermarkUpdateState = long.MinValue | watermarkUpdateSequence;
                }

                Volatile.Write(ref _version, version + 2);
                return;
            }
        }

        public void AdvanceMinimumFetchBufferEpoch(int minimumFetchBufferEpoch)
        {
            var spinner = new SpinWait();
            while (true)
            {
                int version = Volatile.Read(ref _version);
                if ((version & 1) != 0
                    || Interlocked.CompareExchange(ref _version, version + 1, version) != version)
                {
                    spinner.SpinOnce();
                    continue;
                }

                if (minimumFetchBufferEpoch > _minimumFetchBufferEpoch)
                {
                    _minimumFetchBufferEpoch = minimumFetchBufferEpoch;
                }

                Volatile.Write(ref _version, version + 2);
                return;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void UpdateStale(
            long low,
            long high,
            long lagEndOffset,
            long watermarkUpdateSequence)
        {
            long updateState = _watermarkUpdateState;
            if (updateState >= 0)
            {
                return;
            }

            long lagEndOffsetUpdateSequence = updateState & long.MaxValue;
            if (watermarkUpdateSequence >= lagEndOffsetUpdateSequence)
            {
                Volatile.Write(ref _low, low);
                Volatile.Write(ref _high, high);
                Volatile.Write(ref _lagEndOffset, lagEndOffset);
                _watermarkUpdateState = watermarkUpdateSequence;
                return;
            }

            long watermarkOffsetsUpdateSequence = (lagEndOffsetUpdateSequence & ~uint.MaxValue)
                | (uint)_watermarkOffsetsUpdateSequenceLow;
            if (watermarkOffsetsUpdateSequence > lagEndOffsetUpdateSequence)
            {
                watermarkOffsetsUpdateSequence -= 1L << 32;
            }

            if (_low != UnknownWatermarkOffset
                && watermarkUpdateSequence < watermarkOffsetsUpdateSequence)
            {
                return;
            }

            Volatile.Write(ref _low, low);
            Volatile.Write(ref _high, high);
            _watermarkOffsetsUpdateSequenceLow = (int)watermarkUpdateSequence;
        }

        public bool TryReplaceWithNewerSnapshot(
            ConcurrentDictionary<TopicPartition, WatermarkCacheEntry> watermarks,
            TopicPartition partition,
            WatermarkCacheEntry replacement)
        {
            var spinner = new SpinWait();
            while (true)
            {
                int version = Volatile.Read(ref _version);
                if ((version & 1) != 0
                    || Interlocked.CompareExchange(ref _version, version + 1, version) != version)
                {
                    spinner.SpinOnce();
                    continue;
                }

                bool replaced = CanReplaceWith(replacement)
                    && watermarks.TryUpdate(partition, replacement, this);
                Volatile.Write(ref _version, version + 2);
                return replaced;
            }
        }

        private bool CanReplaceWith(WatermarkCacheEntry replacement)
        {
            if (replacement._topicId != Guid.Empty
                && replacement._topicId != _topicId)
            {
                return (ulong)replacement._watermarkUpdateState
                       >= (ulong)(_watermarkUpdateState & long.MaxValue);
            }

            int currentLeaderEpoch = _leaderEpoch;
            int replacementLeaderEpoch = replacement._leaderEpoch;
            if (currentLeaderEpoch != UnknownLeaderEpoch)
            {
                if (replacementLeaderEpoch == UnknownLeaderEpoch)
                {
                    return false;
                }

                return replacementLeaderEpoch > currentLeaderEpoch
                       || (replacementLeaderEpoch == currentLeaderEpoch
                           && replacement._low >= _low
                           && replacement._high >= _high
                           && replacement._lagEndOffset >= _lagEndOffset);
            }

            return replacement._watermarkUpdateState >= (_watermarkUpdateState & long.MaxValue);
        }

        public WatermarkOffsets? ReadWatermarks()
        {
            var spinner = new SpinWait();
            while (true)
            {
                int version = Volatile.Read(ref _version);
                if ((version & 1) != 0)
                {
                    spinner.SpinOnce();
                    continue;
                }

                long low = Volatile.Read(ref _low);
                long high = Volatile.Read(ref _high);
                if (version == Volatile.Read(ref _version))
                {
                    return low >= 0 && high >= 0
                        ? new WatermarkOffsets(low, high)
                        : null;
                }

                spinner.SpinOnce();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long ReadLagEndOffset()
        {
            return IntPtr.Size == sizeof(long)
            ? Volatile.Read(ref _lagEndOffset)
            : ReadLagEndOffset32Bit();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private long ReadLagEndOffset32Bit()
        {
            var spinner = new SpinWait();
            while (true)
            {
                int version = Volatile.Read(ref _version);
                if ((version & 1) != 0)
                {
                    spinner.SpinOnce();
                    continue;
                }

                long lagEndOffset = Volatile.Read(ref _lagEndOffset);
                if (version == Volatile.Read(ref _version))
                {
                    return lagEndOffset;
                }

                spinner.SpinOnce();
            }
        }
    }

    private int GetCurrentLeaderEpoch(TopicPartition partition)
    {
        return _metadataManager.Metadata.GetPartitionInfo(partition.Topic, partition.Partition)?.LeaderEpoch ?? -1;
    }

    private int GetLastConsumedLeaderEpoch(TopicPartition partition)
    {
        return _lastConsumedLeaderEpochs.GetValueOrDefault(partition, -1);
    }

    private bool ResetToDivergingEpoch(
        string topic,
        FetchResponsePartition partitionResponse,
        int fetchBufferEpoch,
        bool startsBatch)
    {
        if (partitionResponse.DivergingEpoch is not { } divergingEpoch)
        {
            return false;
        }

        var partition = new TopicPartition(topic, partitionResponse.PartitionIndex);
        if (ShouldDropStaleFetchPartition(partition, fetchBufferEpoch))
        {
            return false;
        }

        return StageDivergingEpochReset(
            partition,
            divergingEpoch.EndOffset,
            divergingEpoch.Epoch,
            fetchBufferEpoch,
            startsBatch);
    }

    private ValueTask HandleFetchOffsetOutOfRangeAsync(
        TopicPartition partition,
        int brokerId,
        ClusterMetadataSnapshot requestMetadataSnapshot,
        int fetchBufferEpoch,
        CancellationToken cancellationToken)
    {
        // Replica preferences were already cleared on the error. Classify the actual
        // destination against the request snapshot, not that mutable preference: a
        // follower's missing offset requires a leader retry at the unchanged position.
        if (!requestMetadataSnapshot.PartitionsByTopicIndex.TryGetValue(partition.Topic, out PartitionInfo?[]? partitions)
            || (uint)partition.Partition >= (uint)partitions.Length
            || partitions[partition.Partition] is not { } requestLeader
            || requestLeader.LeaderId != brokerId)
        {
            // Metadata may change after broker grouping without a preferred replica
            // to clear. Rebuild routing before retrying the current leader.
            InvalidatePartitionCache();
            return default;
        }

        return ResetOffsetOutOfRangeAsync(
            partition, fetchBufferEpoch, DekafDiagnostics.OffsetResetOutOfRange, cancellationToken,
            expectedLeader: requestLeader,
            expectedMetadataSnapshot: requestMetadataSnapshot);
    }

    private ValueTask ResetOffsetOutOfRangeAsync(
        TopicPartition partition,
        int fetchBufferEpoch,
        string reason,
        CancellationToken cancellationToken,
        long allowedPendingFetchClearVersion = NoPendingFetchClearVersion,
        PartitionInfo? expectedLeader = null,
        ClusterMetadataSnapshot? expectedMetadataSnapshot = null)
    {
        AutoOffsetReset policy = _options.AutoOffsetReset;
        if (policy is not (AutoOffsetReset.Earliest or AutoOffsetReset.Latest))
        {
            if (policy == AutoOffsetReset.None)
            {
                // Deciding to throw needs the same atomic leader/assignment validation as a reset.
                TryApplyOffsetReset(partition, fetchBufferEpoch, reason, allowedPendingFetchClearVersion,
                    resetOffset: null, expectedLeader, expectedMetadataSnapshot);
                return default;
            }

            return ResolveOffsetOutOfRangeAsync(
                partition, fetchBufferEpoch, reason, allowedPendingFetchClearVersion,
                expectedLeader, cancellationToken);
        }

        // Immediate resets need no clock or asynchronous lookup. Validate once under
        // the position-write lock; duration lookups still validate before and after awaiting.
        long resetOffset = policy == AutoOffsetReset.Earliest ? EarliestOffsetTimestamp : LatestOffsetTimestamp;
        if (TryApplyOffsetReset(
                partition, fetchBufferEpoch, reason, allowedPendingFetchClearVersion,
                resetOffset, expectedLeader, expectedMetadataSnapshot))
        {
            LogOffsetOutOfRangeReset(partition.Topic, partition.Partition, GetAutoOffsetResetName());
        }

        return default;
    }

    private async ValueTask ResolveOffsetOutOfRangeAsync(
        TopicPartition partition,
        int fetchBufferEpoch,
        string reason,
        long allowedPendingFetchClearVersion,
        PartitionInfo? expectedLeader,
        CancellationToken cancellationToken)
    {
        // Reset fetch position based on auto.offset.reset policy. Without this, the
        // consumer would retry the same invalid offset forever.
        if (ShouldDropOffsetReset(
                partition,
                fetchBufferEpoch,
                allowedPendingFetchClearVersion,
                expectedLeader))
        {
            return;
        }

        long resetTimestamp = AutoOffsetResetStrategy.GetListOffsetsTimestamp(_options, DateTimeOffset.UtcNow, partition);
        long resetOffset = resetTimestamp;
        if (resetTimestamp != LatestOffsetTimestamp && resetTimestamp != EarliestOffsetTimestamp)
        {
            resetOffset = await ResolveAutoResetOffsetAsync(partition, resetTimestamp, cancellationToken).ConfigureAwait(false);
        }

        if (!TryApplyOffsetReset(
                partition,
                fetchBufferEpoch,
                reason,
                allowedPendingFetchClearVersion,
                resetOffset,
                expectedLeader))
        {
            return;
        }

        LogOffsetOutOfRangeReset(partition.Topic, partition.Partition, GetAutoOffsetResetName());
        if (resetOffset >= 0)
        {
            RecordOffsetReset(partition, reason, _options.AutoOffsetReset);
        }
    }

    private bool TryApplyOffsetReset(
        TopicPartition partition,
        int fetchBufferEpoch,
        string reason,
        long allowedPendingFetchClearVersion,
        long? resetOffset,
        PartitionInfo? expectedLeader,
        ClusterMetadataSnapshot? expectedMetadataSnapshot = null)
    {
        // Keep the final validation and position write atomic with diverging-epoch staging.
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            // Only an authoritative leader error needs metadata synchronization.
            // Writers never take the consumer lock, so the order stays one-way.
            // Successful fetches and follower retries do not enter this reset path.
            object? metadataLock = expectedLeader is null ? null : _metadataManager.Metadata.UpdateLock;
            bool metadataLockTaken = false;
            try
            {
                if (metadataLock is not null)
                {
                    Monitor.Enter(metadataLock, ref metadataLockTaken);
                }

                if (ShouldDropOffsetReset(
                        partition,
                        fetchBufferEpoch,
                        allowedPendingFetchClearVersion,
                        expectedLeader, expectedMetadataSnapshot))
                {
                    return false;
                }

                BeforeOffsetResetCommitForTest?.Invoke();
                if (resetOffset is not { } offset)
                {
                    // auto.offset.reset is 'none': the position stays, and the error is the partition's.
                    throw AutoOffsetResetStrategy.CreateOutOfRangeException(
                        partition,
                        _fetchPositions.GetValueOrDefault(partition, -1));
                }

                SetFetchPosition(partition, offset);
                SetPosition(partition, offset, dirty: false);
                ClearLastConsumedLeaderEpoch(partition);
                if (offset < 0)
                {
                    // ResolveSpecialOffsetsAsync counts the reset when it applies the real offset.
                    _pendingOffsetResetReasons[partition] = reason;
                }

                return true;
            }
            finally
            {
                if (metadataLockTaken)
                {
                    Monitor.Exit(metadataLock!);
                }
            }
        }
    }

    private bool ShouldDropOffsetReset(
        TopicPartition partition,
        int fetchBufferEpoch,
        long allowedPendingFetchClearVersion,
        PartitionInfo? expectedLeader,
        ClusterMetadataSnapshot? expectedMetadataSnapshot = null)
    {
        if (IsFetchBufferEpochStale(partition, fetchBufferEpoch)
            || PendingFetchClearVersionChanged(partition, allowedPendingFetchClearVersion)
            || !IsCurrentlyAssigned(partition))
        {
            return true;
        }

        if (expectedLeader is not null
            && (expectedMetadataSnapshot is null
                || !ReferenceEquals(_metadataManager.Metadata.CaptureSnapshot(), expectedMetadataSnapshot))
            && !IsCurrentOffsetResetLeader(partition, expectedLeader))
        {
            // A leader change after request construction also invalidates cached
            // broker grouping, including after an asynchronous duration lookup.
            InvalidatePartitionCache();
            return true;
        }

        return false;
    }

    private bool IsCurrentOffsetResetLeader(TopicPartition partition, PartitionInfo expectedLeader)
    {
        // Recheck after an asynchronous duration-based lookup as well as before it.
        PartitionInfo? current = _metadataManager.Metadata.GetPartitionInfo(partition.Topic, partition.Partition);
        return current is not null
            && current.LeaderId == expectedLeader.LeaderId
            && current.LeaderEpoch == expectedLeader.LeaderEpoch;
    }

    private bool PendingFetchClearVersionChanged(
        TopicPartition partition,
        long allowedPendingFetchClearVersion)
    {
        return _coordinatorRevokedPartitionsPendingFetchClear.TryGetValue(partition, out long currentVersion)
        && currentVersion != allowedPendingFetchClearVersion;
    }

    private static bool IsLeaderEpochRefreshError(ErrorCode errorCode)
    {
        return errorCode is ErrorCode.NotLeaderOrFollower or ErrorCode.FencedLeaderEpoch or ErrorCode.UnknownLeaderEpoch;
    }

    private static bool IsTopicIdentityRefreshError(ErrorCode errorCode)
    {
        return errorCode is ErrorCode.UnknownTopicId or ErrorCode.UnknownTopicOrPartition;
    }

    /// <summary>
    /// Fetch partition errors that refetching cannot fix, such as <see cref="ErrorCode.TopicAuthorizationFailed"/>.
    /// They reach the application through <see cref="CreateFetchPartitionError"/>, as the Java consumer
    /// throws them from <c>poll()</c>. The list is explicit: every other code without a dedicated
    /// recovery path, including codes a newer broker adds, backs off and refreshes metadata instead.
    /// </summary>
    internal static bool IsFatalFetchPartitionError(ErrorCode errorCode)
    {
        return errorCode is ErrorCode.TopicAuthorizationFailed
            or ErrorCode.ClusterAuthorizationFailed
            or ErrorCode.UnsupportedCompressionType
            or ErrorCode.UnsupportedVersion;
    }

    private static KafkaException CreateFatalFetchPartitionException(TopicPartition partition, ErrorCode errorCode)
    {
        return KafkaException.FromErrorCode(
            errorCode,
            $"Fetch failed for {partition.Topic}-{partition.Partition}: {errorCode}");
    }

    /// <summary>
    /// How long a partition waits at most to refetch a batch over the decompression limit while its
    /// error is queued. The error's delivery replaces the wait with <c>RetryBackoffMs</c>; this bound
    /// covers an error item that is disposed before it is published.
    /// </summary>
    private const int OversizedBatchFetchHoldMs = 30_000;

    /// <summary>
    /// Queues a partition's record parse failure. For a batch over the decompression limit, or one whose
    /// codec is not registered, the whole batches before it are queued first, so the error comes at the
    /// failing batch's own offset, and the partition does not refetch the batch until the error is
    /// delivered. Once per failed partition response.
    /// </summary>
    private void AddRecordParseFailure(
        List<PendingFetchData> pendingItems,
        TopicPartition partition,
        int fetchBufferEpoch,
        FetchResponsePartition partitionResponse,
        string activityName,
        PartitionFetchState? fetchState,
        Exception parseError)
    {
        var error = ConsumeException.ForRecordBatchReadFailure(
            partition.Topic,
            partition.Partition,
            parseError);
        long batchOffset = parseError switch
        {
            DecompressedBatchTooLargeException oversized => oversized.BaseOffset,
            CompressionCodecNotRegisteredException { BaseOffset: >= 0 } missingCodec => missingCodec.BaseOffset,
            _ => -1
        };
        if (batchOffset < 0)
        {
            pendingItems.Add(PendingFetchData.CreateError(partition.Topic, partition.Partition, error));
            return;
        }

        if (partitionResponse.Records is { Count: > 0 } readable)
        {
            _stuckFetchPositionTracker.Reset(partition);
            pendingItems.Add(PendingFetchData.Create(
                partition.Topic,
                partition.Partition,
                readable,
                partitionResponse.AbortedTransactions,
                activityName: activityName,
                skipRecordsBelowOffset: _fetchPositions.GetValueOrDefault(partition, -1),
                stopAtOffsetExclusive: GetSnapshotEndOffset(partition),
                ownershipStart: _ownershipStartGenerations.GetValueOrDefault(partition),
                fetchState: fetchState));
            partitionResponse.Records = null;
        }

        if (CreateOversizedBatchError(partition, fetchBufferEpoch, batchOffset, error) is { } errorItem)
        {
            pendingItems.Add(errorItem);
        }
    }

    /// <summary>
    /// As <see cref="CreateFetchPartitionError"/>, but the partition is held whichever broker served
    /// the fetch, a preferred read replica included: refetching an oversized batch, or one whose codec is
    /// not registered, would read it again only to repeat the error. The hold lasts until the error is
    /// delivered (see <see cref="ReleaseFetchErrorClaim"/>), then <c>RetryBackoffMs</c> paces the next fetch.
    /// </summary>
    private PendingFetchData? CreateOversizedBatchError(
        TopicPartition partition,
        int fetchBufferEpoch,
        long batchOffset,
        KafkaException error)
    {
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            if (ShouldDropStaleFetchPartition(partition, fetchBufferEpoch))
            {
                return null;
            }

            long heldUntil = Stopwatch.GetTimestamp() + (long)OversizedBatchFetchHoldMs * Stopwatch.Frequency / 1000;

            // The backoff and its hold record change together, under one lock, as in SetPartitionFetchBackoff:
            // a delivery that ends an earlier hold sees either both or neither.
            lock (_partitionCacheLock)
            {
                Interlocked.Increment(ref _assignmentVersion);
                _partitionFetchBackoffs[partition] = heldUntil;
                _cachedPartitionsByBroker = null;

                // The delivery count belongs to one batch: a different batch, reached by any path, starts over.
                int deliveries = _oversizedBatchHolds.TryGetValue(partition, out OversizedBatchHold hold) &&
                    hold.BatchOffset == batchOffset
                        ? hold.Deliveries
                        : 0;
                _oversizedBatchHolds[partition] = new OversizedBatchHold
                {
                    HeldUntil = heldUntil,
                    BatchOffset = batchOffset,
                    Deliveries = deliveries
                };
            }
        }

        var item = PendingFetchData.CreateError(partition.Topic, partition.Partition, error);
        item.ClaimsFetchPosition = true;
        item.HoldsPartitionFetch = true;
        return item;
    }

    /// <summary>
    /// Creates the item that carries, in the partition's fetch order, an error that refetching
    /// cannot fix: a fatal fetch partition error, or an out-of-range position with
    /// auto.offset.reset 'none'. The consume call that reaches it throws it; the consumer and
    /// its other partitions go on, and a seek, an assignment or an unassignment of the partition
    /// drops it and ends its backoff. Until then the partition backs off as for a retriable error
    /// and is refetched, so the error recurs, as from the Java consumer's <c>poll()</c>. Unlike
    /// a retriable error, it schedules no metadata refresh: a refresh cannot fix it, and one per
    /// recurrence would be a request every <c>RetryBackoffMs</c>. The
    /// item does not own the backoff (the backoff rule is on <c>_partitionFetchBackoffs</c>). Prefetch
    /// publishes no second error while one waits undelivered at the same fetch position
    /// (<see cref="WritePrefetchedItemsAsync"/>). Returns null, and backs nothing off, when a
    /// seek or a revocation has replaced the position the response was fetched for. Error path only.
    /// </summary>
    private PendingFetchData? CreateFetchPartitionError(
        TopicPartition partition,
        int brokerId,
        int fetchBufferEpoch,
        KafkaException error)
    {
        // Seek invalidates the fetch epoch and ends the backoff under this lock, so the backoff
        // is either installed before it, and ended by it, or not installed at all.
        lock (_coordinatorRevokedPartitionsPendingFetchClearLock)
        {
            if (ShouldDropStaleFetchPartition(partition, fetchBufferEpoch))
            {
                return null;
            }

            TrySetPartitionFetchBackoff(partition, brokerId);
        }

        var item = PendingFetchData.CreateError(partition.Topic, partition.Partition, error);
        item.ClaimsFetchPosition = true;
        return item;
    }

    /// <summary>
    /// Handles a retriable fetch partition error that has no dedicated recovery path, such as
    /// <see cref="ErrorCode.KafkaStorageError"/>, <see cref="ErrorCode.ReplicaNotAvailable"/> or
    /// <see cref="ErrorCode.OffsetNotAvailable"/>. The broker answers these at once, skipping the
    /// long poll, so the partition stays out of fetch requests for <c>RetryBackoffMs</c> while
    /// its topic metadata refreshes. Other partitions on the same broker keep fetching.
    /// An error from a preferred read replica needs no backoff: <see cref="UpdatePreferredReadReplica"/>
    /// already cleared the replica, so the next fetch goes to the leader.
    /// </summary>
    private void BackOffPartitionFetch(TopicPartition partition, int brokerId)
    {
        if (TrySetPartitionFetchBackoff(partition, brokerId))
        {
            ScheduleLeaderRefresh(partition.Topic);
        }
    }

    /// <summary>
    /// The backoff write of <see cref="BackOffPartitionFetch"/>, without the metadata refresh it
    /// schedules. Returns whether the partition was backed off.
    /// </summary>
    private bool TrySetPartitionFetchBackoff(TopicPartition partition, int brokerId)
    {
        BrokerNode? leader = _metadataManager.TryGetCachedPartitionLeader(partition.Topic, partition.Partition);
        if (leader is not null && leader.NodeId != brokerId)
        {
            return false;
        }

        SetPartitionFetchBackoff(partition, _options.RetryBackoffMs);
        return true;
    }

    /// <summary>Backs the partition off for <paramref name="backoffMs"/> and returns the expiry it wrote.</summary>
    private long SetPartitionFetchBackoff(TopicPartition partition, int backoffMs)
    {
        long expiresAtTimestamp = Stopwatch.GetTimestamp() + (long)backoffMs * Stopwatch.Frequency / 1000;

        // Bump the version under the lock with the backoff write: a grouping rebuild captures
        // the version under this lock, so it sees either both changes or neither and cannot
        // cache a grouping that still contains the backing-off partition.
        lock (_partitionCacheLock)
        {
            Interlocked.Increment(ref _assignmentVersion);
            _partitionFetchBackoffs[partition] = expiresAtTimestamp;
            _cachedPartitionsByBroker = null;
        }

        return expiresAtTimestamp;
    }

    /// <summary>
    /// Ends the fetch backoff of partitions whose fetch position was replaced, all of them when
    /// <paramref name="partitions"/> is null. The backoff belonged to the old position, such as
    /// a partition error the application has just recovered from with a seek, which must not
    /// wait out <c>RetryBackoffMs</c>. Every fetch-buffer clear runs it, so it also ends a
    /// retriable error's backoff on a rewind, a skipped-batch release, a snapshot reset, a
    /// rebalance seek, a topic re-creation and an assignment: at most one early fetch for each
    /// replaced position. Control path only; with no backoff it is one count read.
    /// </summary>
    private void ClearFetchBackoffs(HashSet<TopicPartition>? partitions)
    {
        lock (_partitionCacheLock)
        {
            // A replaced position starts a new oversized-batch history.
            if (_oversizedBatchHolds.Count != 0)
            {
                if (partitions is null)
                {
                    _oversizedBatchHolds.Clear();
                }
                else
                {
                    foreach (TopicPartition partition in partitions)
                    {
                        _oversizedBatchHolds.Remove(partition);
                    }
                }
            }

            if (_partitionFetchBackoffs.Count == 0)
            {
                return;
            }

            bool removed = false;
            if (partitions is null)
            {
                _partitionFetchBackoffs.Clear();
                removed = true;
            }
            else
            {
                foreach (TopicPartition partition in partitions)
                {
                    removed |= _partitionFetchBackoffs.Remove(partition);
                }
            }

            if (removed)
            {
                // As in BackOffPartitionFetch: the version and the grouping change together.
                Interlocked.Increment(ref _assignmentVersion);
                _cachedPartitionsByBroker = null;
            }
        }
    }

    /// <summary>
    /// Removes expired fetch backoffs. Returns whether any backoff is still active.
    /// Caller holds <see cref="_partitionCacheLock"/>.
    /// </summary>
    private bool PruneExpiredFetchBackoffs(long now)
    {
        if (_partitionFetchBackoffs.Count == 0)
        {
            return false;
        }

        List<TopicPartition>? expired = null;
        foreach (KeyValuePair<TopicPartition, long> entry in _partitionFetchBackoffs)
        {
            if (entry.Value <= now)
            {
                (expired ??= []).Add(entry.Key);
            }
        }

        if (expired is not null)
        {
            foreach (TopicPartition partition in expired)
            {
                _partitionFetchBackoffs.Remove(partition);
            }
        }

        return _partitionFetchBackoffs.Count > 0;
    }

    /// <summary>
    /// Caller holds <see cref="_partitionCacheLock"/> and has pruned expired entries.
    /// </summary>
    private bool IsFetchBackingOff(TopicPartition partition, ref long earliestExpiresAtTimestamp)
    {
        if (!_partitionFetchBackoffs.TryGetValue(partition, out long expiresAtTimestamp))
        {
            return false;
        }

        if (expiresAtTimestamp < earliestExpiresAtTimestamp)
        {
            earliestExpiresAtTimestamp = expiresAtTimestamp;
        }

        return true;
    }

    private void QueueTopicIdentityRefresh(
        ref Dictionary<string, Guid>? topicIdentityRefreshes,
        string topic,
        Guid rejectedTopicId,
        TopicPartition partition)
    {
        ClearPreferredReadReplica(partition);
        topicIdentityRefreshes ??= new Dictionary<string, Guid>(StringComparer.Ordinal);
        topicIdentityRefreshes.TryAdd(topic, rejectedTopicId);
    }

    private async ValueTask HandleTopicIdentityRefreshesAsync(
        Dictionary<string, Guid> rejectedTopics,
        FetchSessionHandler? fetchSessionHandler,
        CancellationToken cancellationToken)
    {
        fetchSessionHandler?.HandleError();

        await _metadataManager.RefreshTopicMetadataAsync(
            rejectedTopics.Keys,
            _options.AllowAutoCreateTopics,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        InvalidatePartitionCache();
        await HandleRejectedTopicIdentityChangesAsync(rejectedTopics, cancellationToken)
            .ConfigureAwait(false);
    }

    private ValueTask HandleLeaderEpochRefreshAsync(
        string topic,
        FetchResponsePartition partitionResponse,
        IReadOnlyList<NodeEndpoint> nodeEndpoints,
        PartitionFetchState? fetchState)
    {
        ClearPreferredReadReplica(new TopicPartition(topic, partitionResponse.PartitionIndex));

        LeaderIdAndEpoch? currentLeader = partitionResponse.CurrentLeader;
        NodeEndpoint? endpoint = currentLeader is null
            ? null
            : LeaderDiscoveryFields.FindNodeEndpoint(nodeEndpoints, currentLeader.LeaderId);

        bool updated = currentLeader is not null
            && _metadataManager.TryUpdatePartitionLeader(
                topic,
                partitionResponse.PartitionIndex,
                currentLeader.LeaderId,
                currentLeader.LeaderEpoch,
                endpoint);

        InvalidatePartitionCache();

        // Leadership moves during routine broker churn and the refresh below follows it, so warn
        // only once refreshes have not fixed the partition. Later repeats stay at debug level.
        int leaderErrors = fetchState?.RecordLeaderError() ?? 1;
        if (leaderErrors == LeaderErrorWarningThreshold)
        {
            LogLeaderEpochRefreshPersists(topic, partitionResponse.PartitionIndex, partitionResponse.ErrorCode, leaderErrors);
        }
        else
        {
            LogLeaderEpochRefresh(topic, partitionResponse.PartitionIndex, partitionResponse.ErrorCode);
        }

        if (!updated)
        {
            ScheduleLeaderRefresh(topic);
        }

        return default;
    }

    private void UpdatePreferredReadReplica(string topic, FetchResponsePartition partitionResponse)
    {
        var partition = new TopicPartition(topic, partitionResponse.PartitionIndex);

        if (partitionResponse.ErrorCode != ErrorCode.None)
        {
            ClearPreferredReadReplica(partition);
            return;
        }

        if (string.IsNullOrEmpty(_options.ClientRack)
            || partitionResponse.PreferredReadReplica < 0)
        {
            ClearPreferredReadReplica(partition);
            return;
        }

        ClusterMetadata metadata = _metadataManager.Metadata;
        PartitionInfo? partitionInfo = metadata.GetPartitionInfo(topic, partitionResponse.PartitionIndex);
        if (partitionInfo is not null && partitionResponse.PreferredReadReplica == partitionInfo.LeaderId)
        {
            ClearPreferredReadReplica(partition);
            return;
        }

        if (metadata.GetBroker(partitionResponse.PreferredReadReplica) is null)
        {
            ClearPreferredReadReplica(partition);
            return;
        }

        var state = new PreferredReadReplicaState(
            partitionResponse.PreferredReadReplica,
            metadata.LastRefreshed,
            Stopwatch.GetTimestamp() + s_preferredReadReplicaMaxAgeTimestampDelta);

        bool changed = !_preferredReadReplicas.TryGetValue(partition, out PreferredReadReplicaState existing)
            || existing.ReplicaId != state.ReplicaId;

        _preferredReadReplicas[partition] = state;

        if (changed)
        {
            InvalidatePartitionCache();
            LogPreferredReadReplicaSelected(topic, partitionResponse.PartitionIndex, state.ReplicaId);
        }
    }

    private void ClearPreferredReadReplica(TopicPartition partition)
    {
        if (_preferredReadReplicas.TryRemove(partition, out PreferredReadReplicaState existing))
        {
            InvalidatePartitionCache();
            LogPreferredReadReplicaCleared(partition.Topic, partition.Partition, existing.ReplicaId);
        }
    }

    private void ClearPreferredReadReplicasForBroker(int brokerId, IReadOnlyList<TopicPartition> partitions)
    {
        ClearPreferredReadReplicasForBroker(brokerId, partitions, 0, partitions.Count);
    }

    private void ClearPreferredReadReplicasForBroker(
        int brokerId,
        IReadOnlyList<TopicPartition> partitions,
        int startIndex,
        int count)
    {
        int endIndex = startIndex + count;
        for (int i = startIndex; i < endIndex; i++)
        {
            TopicPartition partition = partitions[i];
            if (_preferredReadReplicas.TryGetValue(partition, out PreferredReadReplicaState existing)
                && existing.ReplicaId == brokerId)
            {
                ClearPreferredReadReplica(partition);
            }
        }
    }

    private void ScheduleLeaderRefresh(string topic)
    {
        if (Volatile.Read(ref _consumerDisposed) != 0 || Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        TaskCompletionSource refreshCompletion;
        CancellationToken cancellationToken;

        lock (_leaderRefreshTasksLock)
        {
            if (Volatile.Read(ref _consumerDisposed) != 0 || Volatile.Read(ref _closed) != 0)
            {
                return;
            }

            if (_pendingLeaderRefreshTasks.ContainsKey(topic))
            {
                return;
            }

            try
            {
                cancellationToken = _leaderRefreshCts.Token;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            refreshCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingLeaderRefreshTasks[topic] = refreshCompletion.Task;
        }

        _ = ExecuteLeaderRefreshAsync(topic, refreshCompletion, cancellationToken);
    }

    private async Task ExecuteLeaderRefreshAsync(
        string topic,
        TaskCompletionSource refreshCompletion,
        CancellationToken cancellationToken)
    {
        try
        {
            await _metadataManager.RefreshTopicMetadataAsync([topic], _options.AllowAutoCreateTopics, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Best-effort refresh; the next fetch cycle will retry leader resolution.
        }
        finally
        {
            lock (_leaderRefreshTasksLock)
            {
                if (_pendingLeaderRefreshTasks.TryGetValue(topic, out Task? task)
                    && ReferenceEquals(task, refreshCompletion.Task))
                {
                    _pendingLeaderRefreshTasks.TryRemove(topic, out _);
                }
            }

            refreshCompletion.TrySetResult();
        }
    }

    private async ValueTask WaitForLeaderRefreshTasksAsync(CancellationToken cancellationToken = default)
    {
        Task[] refreshTasks;
        lock (_leaderRefreshTasksLock)
        {
            if (_pendingLeaderRefreshTasks.IsEmpty)
            {
                return;
            }

            refreshTasks = [.. _pendingLeaderRefreshTasks.Values];
        }

        try
        {
            await Task.WhenAll(refreshTasks)
                .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Leader refresh is best-effort. Shutdown cancels the refresh token before this wait;
            // if it still outlives the bound, teardown continues and the refresh task observes
            // any late dependency-disposal exception internally.
        }
    }

    private List<FetchRequestTopic> BuildFetchRequestTopics(
        List<TopicPartition> partitions, int startIndex, int count, int brokerId)
    {
        return BuildFetchRequestTopicsForConnection(partitions, startIndex, count, brokerId, connectionIndex: 0);
    }

    private List<FetchRequestTopic> BuildFetchRequestTopicsWithSnapshot(
        List<TopicPartition> partitions,
        int startIndex,
        int count,
        int brokerId,
        out ClusterMetadataSnapshot metadataSnapshot)
    {
        return BuildFetchRequestTopicsForConnectionWithSnapshot(
            partitions,
            startIndex,
            count,
            brokerId,
            connectionIndex: 0,
            out metadataSnapshot);
    }

    private List<FetchRequestTopic> BuildFetchRequestTopicsForConnection(
        List<TopicPartition> partitions, int startIndex, int count, int brokerId, int connectionIndex)
    {
        ClusterMetadataSnapshot metadataSnapshot = _metadataManager.Metadata.CaptureSnapshot();
        return BuildFetchRequestTopicsForConnectionCore(
            partitions,
            startIndex,
            count,
            brokerId,
            connectionIndex,
            metadataSnapshot);
    }

    private List<FetchRequestTopic> BuildFetchRequestTopicsForConnectionWithSnapshot(
        List<TopicPartition> partitions,
        int startIndex,
        int count,
        int brokerId,
        int connectionIndex,
        out ClusterMetadataSnapshot metadataSnapshot)
    {
        metadataSnapshot = _metadataManager.Metadata.CaptureSnapshot();
        return BuildFetchRequestTopicsForConnectionCore(
            partitions,
            startIndex,
            count,
            brokerId,
            connectionIndex,
            metadataSnapshot);
    }

    private List<FetchRequestTopic> BuildFetchRequestTopicsForConnectionCore(
        List<TopicPartition> partitions,
        int startIndex,
        int count,
        int brokerId,
        int connectionIndex,
        ClusterMetadataSnapshot metadataSnapshot)
    {
        if (count == 0)
        {
            return ConsumerFetchPools.RentFetchRequestTopicList(0);
        }

        FetchPartitionOrderState orderState = _fetchPartitionOrderStates.GetOrAdd(
            (brokerId, connectionIndex),
            static _ => new FetchPartitionOrderState());
        int rotation = orderState.GetAndAdvance();
        var cacheKey = new FetchRequestCacheKey(brokerId, startIndex, count);

        // Take snapshots of current state under lock
        FetchRequestTemplateCacheEntry? cachedEntry;

        lock (_fetchCacheLock)
        {
            _fetchRequestTemplateCache.TryGetValue(cacheKey, out cachedEntry);
        }

        // Check if cache is valid for this range. Multi-connection fetches use deterministic
        // subranges, so stable assignments can reuse one template per connection group.
        if (cachedEntry is not null
            && cachedEntry.Matches(partitions, startIndex, count))
        {
            (int TopicIndex, int PartitionIndex) cachedRotationStart = cachedEntry.RotationStarts[(int)((uint)rotation % (uint)cachedEntry.RotationStarts.Count)];
            // Cache hit: build a result list with snapshot offsets. Each broker task gets its
            // own rented lists and entries, so concurrent calls cannot mutate offsets visible to
            // another task. Steady state reuses the entries the rented lists held last time.
            return cachedRotationStart == default
                ? BuildFetchResult(
                    cachedEntry.TopicPartitions,
                    _fetchPositions,
                    _adaptiveFetchSizer?.CurrentPartitionFetchBytes,
                    metadataSnapshot: metadataSnapshot,
                    lastConsumedLeaderEpochs: _lastConsumedLeaderEpochs,
                    lastFetchedLeaderEpochs: _lastFetchedLeaderEpochs)
                : BuildRotatedFetchResult(
                    cachedEntry.TopicPartitions,
                    _fetchPositions,
                    cachedEntry.TopicOrder,
                    cachedRotationStart.TopicIndex,
                    cachedRotationStart.PartitionIndex,
                    _adaptiveFetchSizer?.CurrentPartitionFetchBytes,
                    metadataSnapshot: metadataSnapshot,
                    lastConsumedLeaderEpochs: _lastConsumedLeaderEpochs,
                    lastFetchedLeaderEpochs: _lastFetchedLeaderEpochs);
        }

        // Cache miss: build fresh structure with TopicPartition stored alongside.
        var topicPartitions = new Dictionary<string, List<(FetchRequestPartition Partition, TopicPartition TopicPartition)>>();
        var topicIndexes = new Dictionary<string, int>();
        var topicOrder = new List<string>();
        var rotationStarts = new List<(int TopicIndex, int PartitionIndex)>(count);
        var rangePartitions = new List<TopicPartition>(count);

        int endIndex = startIndex + count;
        for (int i = startIndex; i < endIndex; i++)
        {
            TopicPartition p = partitions[i];
            rangePartitions.Add(p);
            if (!topicPartitions.TryGetValue(p.Topic, out List<(FetchRequestPartition Partition, TopicPartition TopicPartition)>? list))
            {
                list = [];
                topicPartitions[p.Topic] = list;
                topicIndexes[p.Topic] = topicOrder.Count;
                topicOrder.Add(p.Topic);
            }

            rotationStarts.Add((topicIndexes[p.Topic], list.Count));

            list.Add((
                new FetchRequestPartition
                {
                    Partition = p.Partition,
                    FetchOffset = 0, // Placeholder; BuildFetchResult reads fresh from _fetchPositions
                    PartitionMaxBytes = _adaptiveFetchSizer?.CurrentPartitionFetchBytes ?? _options.MaxPartitionFetchBytes
                },
                p // Store TopicPartition for reuse in hot path
            ));
        }

        // Build result with fresh copies so the caller owns its own FetchRequestPartition
        // instances. The cached dict stores templates; each caller gets independent copies
        // to prevent any shared-state issues with concurrent PrefetchFromBrokerAsync calls.
        (int TopicIndex, int PartitionIndex) newRotationStart = rotationStarts[(int)((uint)rotation % (uint)rotationStarts.Count)];
        List<FetchRequestTopic> result = newRotationStart == default
            ? BuildFetchResult(
                topicPartitions,
                _fetchPositions,
                _adaptiveFetchSizer?.CurrentPartitionFetchBytes,
                metadataSnapshot: metadataSnapshot,
                lastConsumedLeaderEpochs: _lastConsumedLeaderEpochs,
                lastFetchedLeaderEpochs: _lastFetchedLeaderEpochs)
            : BuildRotatedFetchResult(
                topicPartitions,
                _fetchPositions,
                topicOrder,
                newRotationStart.TopicIndex,
                newRotationStart.PartitionIndex,
                _adaptiveFetchSizer?.CurrentPartitionFetchBytes,
                metadataSnapshot: metadataSnapshot,
                lastConsumedLeaderEpochs: _lastConsumedLeaderEpochs,
                lastFetchedLeaderEpochs: _lastFetchedLeaderEpochs);

        // Update cache if this range is new or the cached partition range is stale.
        lock (_fetchCacheLock)
        {
            if (!_fetchRequestTemplateCache.TryGetValue(cacheKey, out FetchRequestTemplateCacheEntry? currentEntry)
                || !currentEntry.Matches(partitions, startIndex, count))
            {
                _fetchRequestTemplateCache[cacheKey] = new FetchRequestTemplateCacheEntry(
                    partitions,
                    startIndex,
                    rangePartitions,
                    topicPartitions,
                    topicOrder,
                    rotationStarts);
            }
        }

        return result;
    }

    private readonly record struct FetchRequestCacheKey(int BrokerId, int StartIndex, int Count);

    private sealed class FetchRequestTemplateCacheEntry(
        List<TopicPartition> sourcePartitions,
        int sourceStartIndex,
        List<TopicPartition> partitions,
        Dictionary<string, List<(FetchRequestPartition Partition, TopicPartition TopicPartition)>> topicPartitions,
        List<string> topicOrder,
        List<(int TopicIndex, int PartitionIndex)> rotationStarts)
    {
        // The broker partition list the template was built from. Those lists are copy-on-write
        // (the partition cache publishes a new list rather than editing one), so the same list
        // and start index always describe the same range.
        private readonly List<TopicPartition> _sourcePartitions = sourcePartitions;
        private readonly int _sourceStartIndex = sourceStartIndex;
        private HashSet<TopicPartition>? _partitionSet;

        public List<TopicPartition> Partitions
        {
            get;
        } = partitions;

        public Dictionary<string, List<(FetchRequestPartition Partition, TopicPartition TopicPartition)>> TopicPartitions
        {
            get;
        } = topicPartitions;

        public List<string> TopicOrder
        {
            get;
        } = topicOrder;

        public List<(int TopicIndex, int PartitionIndex)> RotationStarts
        {
            get;
        } = rotationStarts;

        /// <summary>
        /// Whether the template covers the same partitions as this range. The cache key already
        /// matched the count, so the range of the list the template came from matches at once.
        /// </summary>
        public bool Matches(List<TopicPartition> partitions, int startIndex, int count)
        {
            if (ReferenceEquals(partitions, _sourcePartitions) && startIndex == _sourceStartIndex)
            {
                return true;
            }

            if (count != Partitions.Count)
            {
                return false;
            }

            if (count <= 16)
            {
                return PartitionRangeEquals(partitions, startIndex, count, Partitions);
            }

            // Built once per template; a racing build creates an equal set.
            HashSet<TopicPartition>? partitionSet = Volatile.Read(ref _partitionSet);
            if (partitionSet is null)
            {
                partitionSet = new HashSet<TopicPartition>(Partitions);
                Interlocked.CompareExchange(ref _partitionSet, partitionSet, null);
            }

            int endIndex = startIndex + count;
            for (int i = startIndex; i < endIndex; i++)
            {
                if (!partitionSet.Contains(partitions[i]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private sealed class FetchPartitionOrderState
    {
        private int _nextRotation = -1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetAndAdvance()
        {
            return Interlocked.Increment(ref _nextRotation);
        }
    }

    /// <summary>
    /// Resolves the topic name for a fetch response topic. Topic-ID-keyed responses are mapped
    /// through the request metadata snapshot, then the fetch session's ID-to-name cache; an
    /// unresolvable ID falls back to the name carried on the response.
    /// </summary>
    private string ResolveTopicName(
        FetchResponseTopic topicResponse,
        ClusterMetadataSnapshot requestMetadataSnapshot,
        FetchSessionHandler? fetchSessionHandler)
    {
        if (topicResponse.TopicId != Guid.Empty)
        {
            if (requestMetadataSnapshot.TopicsById.TryGetValue(topicResponse.TopicId, out TopicInfo? requestTopic))
            {
                return requestTopic.Name;
            }

            if (fetchSessionHandler?.TryResolveResponseTopicName(topicResponse.TopicId, out string sessionTopic) == true)
            {
                return sessionTopic;
            }

            LogUnknownTopicId(topicResponse.TopicId);
            return topicResponse.Topic ?? string.Empty;
        }

        return topicResponse.Topic ?? string.Empty;
    }

    /// <summary>
    /// Builds a <see cref="FetchRequestTopic"/> list from a partition template dictionary.
    /// Works for both the shared cache and freshly-built dictionaries (cache-miss path) —
    /// in both cases, the result's lists and <see cref="FetchRequestPartition"/> entries belong
    /// to this call alone and carry snapshot offsets from <paramref name="fetchPositions"/>, so
    /// concurrent callers cannot observe each other's offset values. The rented lists reuse
    /// the entries they held when last returned.
    /// </summary>
    internal static List<FetchRequestTopic> BuildFetchResult(
        Dictionary<string, List<(FetchRequestPartition Partition, TopicPartition TopicPartition)>> templateDict,
        ConcurrentDictionary<TopicPartition, long> fetchPositions,
        int? adaptivePartitionMaxBytes = null,
        ClusterMetadata? clusterMetadata = null,
        ConcurrentDictionary<TopicPartition, int>? lastConsumedLeaderEpochs = null,
        ClusterMetadataSnapshot? metadataSnapshot = null,
        ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch>? lastFetchedLeaderEpochs = null)
    {
        metadataSnapshot ??= clusterMetadata?.CaptureSnapshot();
        List<FetchRequestTopic> result = ConsumerFetchPools.RentFetchRequestTopicList(templateDict.Count);

        foreach (KeyValuePair<string, List<(FetchRequestPartition Partition, TopicPartition TopicPartition)>> kvp in templateDict)
        {
            List<(FetchRequestPartition Partition, TopicPartition TopicPartition)> cachedPartitions = kvp.Value;
            List<FetchRequestPartition> partitionList = ConsumerFetchPools.RentFetchRequestPartitionList(cachedPartitions.Count);

            for (int i = 0; i < cachedPartitions.Count; i++)
            {
                AddFetchRequestPartition(
                    partitionList,
                    cachedPartitions[i],
                    fetchPositions,
                    adaptivePartitionMaxBytes,
                    metadataSnapshot,
                    lastConsumedLeaderEpochs,
                    lastFetchedLeaderEpochs);
            }

            if (partitionList.Count == 0)
            {
                ConsumerFetchPools.ReturnFetchRequestPartitionList(partitionList);
                continue;
            }

            ConsumerFetchPools.AddFetchRequestTopic(
                result,
                kvp.Key,
                GetTopicId(metadataSnapshot, kvp.Key),
                partitionList);
        }

        return result;
    }

    internal static List<FetchRequestTopic> BuildRotatedFetchResult(
        Dictionary<string, List<(FetchRequestPartition Partition, TopicPartition TopicPartition)>> templateDict,
        ConcurrentDictionary<TopicPartition, long> fetchPositions,
        List<string> topicOrder,
        int topicRotation,
        int partitionRotation,
        int? adaptivePartitionMaxBytes = null,
        ClusterMetadata? clusterMetadata = null,
        ConcurrentDictionary<TopicPartition, int>? lastConsumedLeaderEpochs = null,
        ClusterMetadataSnapshot? metadataSnapshot = null,
        ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch>? lastFetchedLeaderEpochs = null)
    {
        metadataSnapshot ??= clusterMetadata?.CaptureSnapshot();
        List<FetchRequestTopic> result = ConsumerFetchPools.RentFetchRequestTopicList(templateDict.Count);
        int topicCount = topicOrder.Count;
        int topicStart = (int)((uint)topicRotation % (uint)topicCount);
        for (int topicOffset = 0; topicOffset < topicCount; topicOffset++)
        {
            string topic = topicOrder[(topicStart + topicOffset) % topicCount];
            AddFetchRequestTopic(
                result,
                topic,
                templateDict[topic],
                fetchPositions,
                adaptivePartitionMaxBytes,
                metadataSnapshot,
                lastConsumedLeaderEpochs,
                lastFetchedLeaderEpochs,
                partitionRotation);
        }

        return result;
    }

    private static void AddFetchRequestTopic(
        List<FetchRequestTopic> result,
        string topic,
        List<(FetchRequestPartition Partition, TopicPartition TopicPartition)> cachedPartitions,
        ConcurrentDictionary<TopicPartition, long> fetchPositions,
        int? adaptivePartitionMaxBytes,
        ClusterMetadataSnapshot? metadataSnapshot,
        ConcurrentDictionary<TopicPartition, int>? lastConsumedLeaderEpochs,
        ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch>? lastFetchedLeaderEpochs,
        int partitionRotation)
    {
        List<FetchRequestPartition> partitionList = ConsumerFetchPools.RentFetchRequestPartitionList(cachedPartitions.Count);
        int partitionCount = cachedPartitions.Count;
        int partitionStart = (int)((uint)partitionRotation % (uint)partitionCount);

        for (int partitionIndex = partitionStart; partitionIndex < partitionCount; partitionIndex++)
        {
            AddFetchRequestPartition(
                partitionList,
                cachedPartitions[partitionIndex],
                fetchPositions,
                adaptivePartitionMaxBytes,
                metadataSnapshot,
                lastConsumedLeaderEpochs,
                lastFetchedLeaderEpochs);
        }

        for (int partitionIndex = 0; partitionIndex < partitionStart; partitionIndex++)
        {
            AddFetchRequestPartition(
                partitionList,
                cachedPartitions[partitionIndex],
                fetchPositions,
                adaptivePartitionMaxBytes,
                metadataSnapshot,
                lastConsumedLeaderEpochs,
                lastFetchedLeaderEpochs);
        }

        if (partitionList.Count == 0)
        {
            ConsumerFetchPools.ReturnFetchRequestPartitionList(partitionList);
            return;
        }

        ConsumerFetchPools.AddFetchRequestTopic(
            result,
            topic,
            GetTopicId(metadataSnapshot, topic),
            partitionList);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddFetchRequestPartition(
        List<FetchRequestPartition> partitionList,
        (FetchRequestPartition Partition, TopicPartition TopicPartition) cachedPartition,
        ConcurrentDictionary<TopicPartition, long> fetchPositions,
        int? adaptivePartitionMaxBytes,
        ClusterMetadataSnapshot? metadataSnapshot,
        ConcurrentDictionary<TopicPartition, int>? lastConsumedLeaderEpochs,
        ConcurrentDictionary<TopicPartition, FetchedLeaderEpoch>? lastFetchedLeaderEpochs)
    {
        (FetchRequestPartition template, TopicPartition tp) = cachedPartition;
        if (!fetchPositions.TryGetValue(tp, out long fetchOffset))
        {
            return;
        }

        ConsumerFetchPools.AddFetchRequestPartition(
            partitionList,
            template.Partition,
            fetchOffset,
            GetLeaderEpoch(metadataSnapshot, tp),
            ResolveLastFetchedEpoch(tp, fetchOffset, lastConsumedLeaderEpochs, lastFetchedLeaderEpochs),
            template.LogStartOffset,
            adaptivePartitionMaxBytes ?? template.PartitionMaxBytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Guid GetTopicId(ClusterMetadataSnapshot? metadataSnapshot, string topic)
    {
        return metadataSnapshot is not null && metadataSnapshot.Topics.TryGetValue(topic, out TopicInfo? topicInfo)
            ? topicInfo.TopicId
            : Guid.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetLeaderEpoch(ClusterMetadataSnapshot? metadataSnapshot, TopicPartition partition)
    {
        if (metadataSnapshot is null
            || !metadataSnapshot.PartitionsByTopicIndex.TryGetValue(partition.Topic, out PartitionInfo?[]? partitions)
            || (uint)partition.Partition >= (uint)partitions.Length)
        {
            return -1;
        }

        return partitions[partition.Partition]?.LeaderEpoch ?? -1;
    }

    internal static List<ForgottenTopic> BuildForgottenTopicsData(
        Dictionary<string, List<int>> forgottenPartitions,
        ClusterMetadata? clusterMetadata = null)
    {
        var result = new List<ForgottenTopic>(forgottenPartitions.Count);

        foreach (KeyValuePair<string, List<int>> kvp in forgottenPartitions)
        {
            result.Add(new ForgottenTopic
            {
                Topic = kvp.Key,
                TopicId = clusterMetadata?.GetTopic(kvp.Key)?.TopicId ?? Guid.Empty,
                Partitions = [.. kvp.Value]
            });
        }

        return result;
    }

    /// <summary>
    /// Pairwise comparison for small ranges; the count already matches. Large ranges use the
    /// template's partition set instead.
    /// </summary>
    private static bool PartitionRangeEquals(
        List<TopicPartition> partitions,
        int startIndex,
        int count,
        List<TopicPartition> cached)
    {
        int endIndex = startIndex + count;
        for (int i = startIndex; i < endIndex; i++)
        {
            TopicPartition partition = partitions[i];
            bool found = false;
            for (int j = 0; j < cached.Count; j++)
            {
                TopicPartition cachedPartition = cached[j];
                if (partition.Partition == cachedPartition.Partition && partition.Topic == cachedPartition.Topic)
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Invalidates the fetch request cache. Called when assignment or paused partitions change.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InvalidateFetchRequestCache()
    {
        lock (_fetchCacheLock)
        {
            _fetchRequestTemplateCache.Clear();
        }
    }

    private static List<TopicPartition>? RemovePartitions(
        List<TopicPartition> source,
        IReadOnlyList<TopicPartition> partitions)
    {
        List<TopicPartition>? updated = null;
        for (int i = 0; i < source.Count; i++)
        {
            TopicPartition partition = source[i];
            if (ContainsPartition(partitions, partition))
            {
                if (updated is null)
                {
                    updated = new List<TopicPartition>(source.Count - 1);
                    for (int j = 0; j < i; j++)
                    {
                        updated.Add(source[j]);
                    }
                }

                continue;
            }

            updated?.Add(partition);
        }

        return updated;
    }

    private static bool ContainsPartition(IEnumerable<TopicPartition> partitions, TopicPartition partition)
    {
        foreach (TopicPartition candidate in partitions)
        {
            if (candidate == partition)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Ratchets process-global consumer pool sizes based on actual partition count.
    /// Pending fetch and record wrapper pools grow process-wide; the per-instance
    /// CTS pool is fixed at construction and cannot be resized after creation.
    /// </summary>
    private void RatchetConsumerPoolSizes(int partitionCount)
    {
        PoolSizing.ConsumerPoolSizes sizes = PoolSizing.ForConsumer(partitionCount);
        PendingFetchData.RatchetPoolSize(
            sizes.FetchDataPool,
            sizes.ParsedRecordSlabsPerBucket);
        RatchetRecordWrapperPools(partitionCount);
    }

    private void RatchetRecordWrapperPools(int partitionCount)
    {
        long prefetchMaxBytes = CalculatePrefetchMaxBytes(CurrentQueuedMaxBytes);
        int wrapperPoolSize = PoolSizing.ForConsumerRecordWrappers(prefetchMaxBytes);
        RecordBatch.RatchetPoolSize(wrapperPoolSize);
        LazyRecordList.RatchetPoolSize(wrapperPoolSize);
    }

    private void ReportAdaptiveProcessingComplete(TimeSpan processingDuration)
    {
        AdaptiveFetchSizer? sizer = _adaptiveFetchSizer;
        if (sizer is null)
        {
            return;
        }

        int previousPartitionFetchBytes = sizer.CurrentPartitionFetchBytes;
        int previousFetchMaxBytes = sizer.CurrentFetchMaxBytes;

        int pressureSignals = Interlocked.Exchange(ref _adaptiveFetchMemoryPressureSignals, 0);
        if (pressureSignals == 0)
        {
            sizer.ReportProcessingComplete(processingDuration);
        }
        else
        {
            for (int i = 0; i < pressureSignals; i++)
            {
                sizer.ReportMemoryPressure();
            }
        }

        if (sizer.CurrentPartitionFetchBytes > previousPartitionFetchBytes
            || sizer.CurrentFetchMaxBytes > previousFetchMaxBytes)
        {
            RatchetRecordWrapperPools(_assignmentSnapshot.Count);
        }
    }

    private async Task StartAutoCommitAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _consumerDisposed) != 0 || Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        if (IsAutoCommitRunning())
        {
            return;
        }

        Task? oldTask;
        CancellationTokenSource? oldCts;
        lock (_autoCommitStartLock)
        {
            if (Volatile.Read(ref _consumerDisposed) != 0 || Volatile.Read(ref _closed) != 0)
            {
                return;
            }

            Task? currentTask = _autoCommitTask;
            if (IsAutoCommitRunning())
            {
                return;
            }

            oldTask = currentTask;
            oldCts = _autoCommitCts;

            _autoCommitCts = new CancellationTokenSource();
            _autoCommitTask = AutoCommitLoopAsync(_autoCommitCts.Token);
        }

        if (oldTask is not null)
        {
            try
            {
                await oldTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Swallow — old task may have completed from cancellation or fault.
            }
        }

        oldCts?.Dispose();
    }

    /// <summary>
    /// Background auto-commit timer loop. Offset-safety contract: this loop commits only
    /// stored offsets (<see cref="CommitStoredOffsetsAsync(OffsetCommitReason, CancellationToken)"/>), which are populated at
    /// fetch-boundary position flushes — i.e. only for records the caller has already
    /// iterated past. It never reads the active consumed snapshot, so a record that has
    /// been yielded but not yet processed (or prefetched but not yet yielded) can never be
    /// committed by this loop. A subscribed consumer skips commits unless the coordinator is
    /// Stable, which prevents committing with a stale generation mid-rebalance. A manually
    /// assigned consumer never joins the group, so it commits in any state, as a non-member.
    /// On failure the loop retries once after the configured request backoff, then waits for
    /// the next interval.
    /// </summary>
    private async Task AutoCommitLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_options.AutoCommitIntervalMs, cancellationToken).ConfigureAwait(false);
                await TryAutoCommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task TryAutoCommitAsync(CancellationToken cancellationToken)
    {
        if (_coordinator is null)
        {
            return;
        }

        // A subscribed consumer commits only once it has fully joined. A manually assigned one
        // has no membership to wait for.
        if (IsGroupManagedSubscription() && _coordinator.State != CoordinatorState.Stable)
        {
            return;
        }

        try
        {
            await CommitStoredOffsetsAsync(OffsetCommitReason.Periodic, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogAutoCommitFailed(ex);
            try
            {
                int delayMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
                    _options.RetryBackoffMs,
                    _options.RetryBackoffMaxMs,
                    failureCount: 1);
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                await CommitStoredOffsetsAsync(OffsetCommitReason.Periodic, cancellationToken).ConfigureAwait(false);
            }
            catch { /* Best effort — will retry on next interval */ }
        }
    }

    /// <inheritdoc />
    public ValueTask CloseAsync(CancellationToken cancellationToken = default)
    {
        return CloseAsync(new ConsumerCloseOptions(), cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask CloseAsync(
        ConsumerCloseOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.GroupMembershipOperation))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.GroupMembershipOperation,
                "The group membership operation is invalid.");
        }

        // Idempotent - return early if already closed/disposed
        if (Interlocked.Exchange(ref _closed, 1) != 0 || Volatile.Read(ref _consumerDisposed) != 0)
        {
            return;
        }

        using var apiTimeout = new ApiTimeoutScope(_options.DefaultApiTimeoutMs, cancellationToken);
        try
        {
            await CloseAsyncCore(options, _options.DefaultApiTimeoutMs, apiTimeout.Token).ConfigureAwait(false);
            apiTimeout.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException ex) when (apiTimeout.DefaultTimeoutExpired)
        {
            throw apiTimeout.CreateTimeoutException(nameof(CloseAsync), ex);
        }
        finally
        {
            Volatile.Write(ref _closeCompleted, 1);
        }
    }

    /// <summary>
    /// Core teardown logic shared by <see cref="CloseAsync(CancellationToken)"/> and <see cref="DisposeAsync"/>.
    /// Callers must ensure this is invoked at most once via an atomic CAS on <c>_closed</c>.
    /// </summary>
    /// <param name="options">How the member leaves the group.</param>
    /// <param name="closeTimeoutMs">
    /// The budget that bounds <paramref name="cancellationToken"/>; part of it is kept back for
    /// the LeaveGroup request so the final commit cannot use it all.
    /// </param>
    /// <param name="cancellationToken">Cancelled by the caller or once the close budget runs out.</param>
    private async ValueTask CloseAsyncCore(
        ConsumerCloseOptions options,
        int closeTimeoutMs,
        CancellationToken cancellationToken)
    {
        long closeStartedAt = Stopwatch.GetTimestamp();
        LogClosingConsumer();
        _coordinator?.BeginClose();

        // Step 1: Stop the prefetch task first. It runs assignment synchronization, which could
        // otherwise rejoin a fenced member and start a new heartbeat after the steps below
        // stopped it. Its WaitAsync is bounded like step 4's: a mid-flight FetchAsync network
        // operation could hang for up to RequestTimeoutMs. The coordinator also refuses any
        // join once close has begun, whichever path asks.
        Task? prefetchTask;
        CancellationTokenSource? prefetchCts;
        lock (_prefetchStartLock)
        {
            prefetchCts = _prefetchCts;
            prefetchTask = _prefetchTask;
        }

        prefetchCts?.Cancel();
        if (prefetchTask is not null)
        {
            try
            {
                await prefetchTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore — task may not exit promptly after cancellation
            }
        }

        // Step 2: Stop heartbeat background task
        if (_coordinator is not null)
        {
            await _coordinator.StopHeartbeatAsyncCore(cancellationToken).ConfigureAwait(false);

            // Rebalance callbacks the heartbeat stop interrupted (a fenced member's
            // OnPartitionsLost, say) are delivered now, whether or not a leave is sent.
            await _coordinator.InvokePendingRebalanceCallbacksUnlessCancelledAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        // Step 3: Stop leader-refresh tasks before metadata dependencies are disposed
        _leaderRefreshCts.Cancel();
        await WaitForLeaderRefreshTasksAsync(cancellationToken).ConfigureAwait(false);

        // Step 4: Stop auto-commit task
        // Use WaitAsync with both a hard timeout and the caller's cancellation token so that
        // DisposeAsync's 30s CTS actually bounds this step. Without this, a mid-flight
        // CommitAsync (which waits up to RequestTimeoutMs=30s for network I/O) would cause
        // CloseAsync to hang for the full network timeout, chaining across multiple consumers
        // during sequential `await using` disposal and exceeding test timeouts.
        Task? autoCommitTask;
        CancellationTokenSource? autoCommitCts;
        lock (_autoCommitStartLock)
        {
            autoCommitCts = _autoCommitCts;
            autoCommitTask = _autoCommitTask;
        }

        autoCommitCts?.Cancel();
        if (autoCommitTask is not null)
        {
            try
            {
                await autoCommitTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore — task may not exit promptly after cancellation
            }
        }

        // Partitions the coordinator revoked or reported lost since the last assignment sync (a
        // fence's loss the drain in step 2 delivered, say). Their stored offsets all predate that
        // loss: records of a partition assigned again are consumed only after a sync, which
        // resets its position. So they are dropped, as the sync would drop them, and the shutdown
        // commit cannot send them. Only the ones the coordinator does not own again are left out
        // of the stop notification: a partition assigned again has its resources set up by the
        // assigned callback, and they are stopped like any other. A manual assignment never syncs,
        // so revocations left from an earlier membership say nothing about the partitions it holds
        // now; offsets stored under that membership are not committed either way.
        HashSet<TopicPartition>? noLongerOwned = null;
        if (IsGroupManagedSubscription()
            && _coordinator?.PeekPartitionsRevokedSinceLastSync() is { } revokedSinceSync)
        {
            foreach (TopicPartition partition in revokedSinceSync)
            {
                ClearStoredOffset(partition);
            }

            revokedSinceSync.ExceptWith(_coordinator.Assignment);
            if (revokedSinceSync.Count > 0)
            {
                noLongerOwned = revokedSinceSync;
            }
        }

        // Step 5: Notify partition-scoped resources of normal stop before final commit/leave.
        OperationCanceledException? partitionStopCancellation = await InvokePartitionStopListenerAsync(noLongerOwned, cancellationToken)
            .ConfigureAwait(false);

        bool leavesGroup = _coordinator is not null &&
            options.GroupMembershipOperation != ConsumerGroupMembershipOperation.RemainInGroup;
        // Time is kept back only when a leave request will actually be sent: a member that never
        // joined (or uses manual assignment) sends none, so its commit keeps the whole budget.
        bool sendsLeaveRequest = leavesGroup && _coordinator!.CanSendLeaveRequest;
        int leaveReserveMs = GetCloseLeaveGroupReserveMs(closeTimeoutMs);

        // Step 6: Commit pending offsets (if auto-commit enabled and we have a coordinator).
        // A coordinator that answers nothing would let the commit wait out the whole close
        // budget, and the leave after it would then be cancelled before it was sent. So when the
        // member is leaving, the commit stops early enough to keep leaveReserveMs of the budget
        // for step 7, as Java bounds its close commit and still sends the leave best-effort.
        if (_options.OffsetCommitMode == OffsetCommitMode.Auto && _coordinator is not null)
        {
            using var commitTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (sendsLeaveRequest && closeTimeoutMs > 0)
            {
                long elapsedMs = (long)Stopwatch.GetElapsedTime(closeStartedAt).TotalMilliseconds;
                commitTimeout.CancelAfter((int)Math.Max(0, closeTimeoutMs - leaveReserveMs - elapsedMs));
                CloseCommitBudgetReservedForTest?.Invoke();
            }

            await CommitPendingOffsetsOnCloseAsync(commitTimeout.Token).ConfigureAwait(false);
            if (commitTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                LogCloseCommitStoppedForLeave(leaveReserveMs);
            }
        }

        // Step 7: Send LeaveGroup request to coordinator. Once the request is on the wire the
        // coordinator acts on it whether or not the response is awaited, so close's token only
        // stops the wait for the response. Getting the request onto the wire (stopping the
        // heartbeat, leasing the connection, writing) is not cut short by it: whenever close is
        // cancelled (by the caller, or by its budget running out), before or during the leave,
        // that part gets leaveReserveMs more, rather than the leave being dropped and the member
        // holding its partitions until the session timeout. The earlier steps catch their own
        // cancellation, so a cancelled close always reaches this step. Rebalance callbacks still
        // queued are delivered only until close is cancelled; after that the leave goes first and
        // disposal delivers them.
        if (leavesGroup)
        {
            using var leaveTimeout = new CancellationTokenSource();
            using CancellationTokenRegistration leaveGrace = cancellationToken.Register(
                static state =>
                {
                    (CancellationTokenSource timeout, int graceMs) = ((CancellationTokenSource, int))state!;
                    timeout.CancelAfter(graceMs);
                },
                (leaveTimeout, leaveReserveMs));
            try
            {
                await _coordinator!.LeaveGroupAsync(
                    options.GroupMembershipOperation,
                    leaveTimeout.Token,
                    cancellationToken).ConfigureAwait(false);
                LogLeftConsumerGroup();
            }
            catch (Exception ex)
            {
                LogLeaveGroupFailed(ex);
            }
        }

        // Step 8: Cancel any blocked fetch operations
        CancelActiveConsumeOperations();

        // Step 9: Clear local assignment and per-partition state
        ClearAssignmentAfterClose();

        // Step 10: Clear pending fetch data and dispose to release pooled memory
        Volatile.Write(ref _headFetch, null);
        while (_pendingFetches.TryDequeue(out PendingFetchData? pending))
        {
            Interlocked.Decrement(ref _pendingFetchDepth);
            pending.Dispose();
        }

        while (_pausedPendingFetches.TryDequeue(out PendingFetchData? pausedPending))
        {
            Interlocked.Decrement(ref _pendingFetchDepth);
            pausedPending.Dispose();
        }

        while (_heldSkippedFetches.TryDequeue(out PendingFetchData? heldPending))
        {
            Interlocked.Decrement(ref _pendingFetchDepth);
            heldPending.Dispose();
        }

        while (_prefetchBuffer.TryRead(out PendingFetchData? prefetched))
        {
            ReleasePrefetchedBytes(prefetched.PrefetchedBytes);
            prefetched.Dispose();
        }

        await _telemetryManager.StopAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

        LogConsumerClosed();

        if (partitionStopCancellation is not null)
        {
            ExceptionDispatchInfo.Capture(partitionStopCancellation).Throw();
        }
    }

    internal Action? CloseCommitBudgetReservedForTest
    {
        get; set;
    }

    // The part of the close budget kept for LeaveGroup (see CloseAsyncCore step 6). At most half
    // the budget, so a short budget still leaves the commit at least the other half.
    private const int CloseLeaveGroupReserveMaxMs = 5_000;

    private static int GetCloseLeaveGroupReserveMs(int closeTimeoutMs)
    {
        return closeTimeoutMs <= 0
            ? CloseLeaveGroupReserveMaxMs
            : Math.Max(1, Math.Min(CloseLeaveGroupReserveMaxMs, closeTimeoutMs / 2));
    }

    /// <summary>
    /// The final commit of close: up to three attempts with backoff. Never throws; a failure or
    /// a cancellation (including one during the backoff) ends it so that the leave and the
    /// remaining cleanup steps still run.
    /// </summary>
    private async ValueTask CommitPendingOffsetsOnCloseAsync(CancellationToken cancellationToken)
    {
        const int MaxAttempts = 3;
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                // Close commits proven offsets only — never the in-doubt last yielded
                // record. Callers that processed everything and want a clean handoff
                // should call CommitAsync() before CloseAsync().
                if (await CommitProvenOffsetsAsync(cancellationToken).ConfigureAwait(false))
                {
                    LogCommittedPendingOffsets();
                }

                return;
            }
            catch (OperationCanceledException)
            {
                return; // Cancelled or out of budget — don't retry
            }
            catch (Exception ex)
            {
                LogCommitOffsetsDuringCloseFailed(ex, attempt);
                if (attempt == MaxAttempts)
                {
                    return;
                }
            }

            try
            {
                int delayMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
                    _options.RetryBackoffMs,
                    _options.RetryBackoffMaxMs,
                    attempt);
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async ValueTask<OperationCanceledException?> InvokePartitionStopListenerAsync(
        HashSet<TopicPartition>? noLongerOwned,
        CancellationToken cancellationToken)
    {
        if (_options.RebalanceListener is not IPartitionStopListener listener)
        {
            return null;
        }

        TopicPartition[] partitions = noLongerOwned is null
            ? _assignmentSnapshot.ToArray()
            : _assignmentSnapshot.Where(partition => !noLongerOwned.Contains(partition)).ToArray();
        if (partitions.Length == 0)
        {
            return null;
        }

        LogPartitionStopListenerCall(partitions.Length);
        using var listenerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        listenerTimeout.CancelAfter(_options.PartitionStopTimeout);
        try
        {
            Task listenerTask = listener.OnPartitionsStoppedAsync(partitions, listenerTimeout.Token).AsTask();
            await listenerTask.WaitAsync(listenerTimeout.Token).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && listenerTimeout.IsCancellationRequested)
        {
            LogPartitionStopListenerTimedOut(_options.PartitionStopTimeout);
            return null;
        }
        catch (OperationCanceledException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            LogPartitionStopListenerCallbackError(ex);
            return null;
        }
    }

    private void ClearAssignmentAfterClose()
    {
        HashSet<TopicPartition> assignment = _assignmentSnapshot;
        if (assignment.Count != 0)
        {
            RemoveAssignedPartitions(assignment, clearAll: true);
            return;
        }

        // Nothing was ever synchronized, but an OnPartitionsAssigned callback may still have staged
        // seeks or paused partitions for the assignment it announced.
        bool hadPaused = false;
        SemaphoreHelper.AcquireOrThrowDisposed(_assignmentLock, nameof(KafkaConsumer<TKey, TValue>));
        try
        {
            lock (_snapshotStateGate)
            {
                hadPaused = DiscardUnsynchronizedRebalanceState(synchronizedAssignment: []);
            }
        }
        finally
        {
            SemaphoreHelper.ReleaseSafely(_assignmentLock);
        }

        if (hadPaused)
        {
            PublishPausedSnapshot();
            InvalidatePartitionCache();
            InvalidateFetchRequestCache();
        }
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, long>> GetOffsetsForTimesAsync(
        IEnumerable<TopicPartitionTimestamp> timestampsToSearch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timestampsToSearch);

        if (Volatile.Read(ref _consumerDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaConsumer<TKey, TValue>));
        }

        ThrowIfClosed();
        ThrowIfNotInitialized();

        using var apiTimeout = new ApiTimeoutScope(_options.DefaultApiTimeoutMs, cancellationToken);
        try
        {
            IReadOnlyList<TopicPartitionTimestamp> timestamps = timestampsToSearch as IReadOnlyList<TopicPartitionTimestamp>
                ?? [.. timestampsToSearch];

            return await RetryHelper.WithRetryAsync<IReadOnlyDictionary<TopicPartition, long>>(async () =>
            {
                // Group partitions by broker leader for efficient batch requests.
                // Retrying the whole operation re-groups after metadata refreshes.
                var partitionsByBroker = new Dictionary<int, List<TopicPartitionTimestamp>>();
                foreach (TopicPartitionTimestamp tpt in timestamps)
                {
                    BrokerNode? leader = await _metadataManager.GetPartitionLeaderAsync(
                        tpt.Topic,
                        tpt.Partition,
                        _options.AllowAutoCreateTopics,
                        apiTimeout.Token).ConfigureAwait(false);

                    if (leader is null)
                    {
                        throw new KafkaException(ErrorCode.LeaderNotAvailable, $"No leader found for partition {tpt.TopicPartition}");
                    }

                    if (!partitionsByBroker.TryGetValue(leader.NodeId, out List<TopicPartitionTimestamp>? list))
                    {
                        list = [];
                        partitionsByBroker[leader.NodeId] = list;
                    }

                    list.Add(tpt);
                }

                var results = new Dictionary<TopicPartition, long>();

                // Send ListOffsets requests to each broker
                foreach ((int brokerId, List<TopicPartitionTimestamp>? partitions) in partitionsByBroker)
                {
                    Dictionary<TopicPartition, long> brokerResults = await GetOffsetsForTimesFromBrokerAsync(
                        brokerId,
                        partitions,
                        apiTimeout.Token).ConfigureAwait(false);

                    foreach (KeyValuePair<TopicPartition, long> kvp in brokerResults)
                    {
                        results[kvp.Key] = kvp.Value;
                    }
                }

                return results;
            }, _metadataManager, apiTimeout.Token, _options.RetryBackoffMs, _options.RetryBackoffMaxMs,
                deadline: OffsetLookupDeadline(nameof(GetOffsetsForTimesAsync), Timeout.InfiniteTimeSpan))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (apiTimeout.DefaultTimeoutExpired)
        {
            throw apiTimeout.CreateTimeoutException(nameof(GetOffsetsForTimesAsync), ex);
        }
    }

    private async ValueTask<Dictionary<TopicPartition, long>> GetOffsetsForTimesFromBrokerAsync(
        int brokerId,
        List<TopicPartitionTimestamp> partitions,
        CancellationToken cancellationToken)
    {
        using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionByIndexAsync(
            brokerId,
            0,
            cancellationToken).ConfigureAwait(false);
        IKafkaConnection connection = connectionLease.Connection;

        short listOffsetsVersion = _metadataManager.GetNegotiatedApiVersion(
            connection,
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);

        // Group partitions by topic
        var topicPartitions = new Dictionary<string, List<ListOffsetsRequestPartition>>();
        foreach (TopicPartitionTimestamp tpt in partitions)
        {
            if (!topicPartitions.TryGetValue(tpt.Topic, out List<ListOffsetsRequestPartition>? list))
            {
                list = [];
                topicPartitions[tpt.Topic] = list;
            }

            list.Add(new ListOffsetsRequestPartition
            {
                PartitionIndex = tpt.Partition,
                Timestamp = tpt.Timestamp,
                CurrentLeaderEpoch = GetCurrentLeaderEpoch(tpt.TopicPartition)
            });
        }

        // Build topics list
        var topics = new List<ListOffsetsRequestTopic>(topicPartitions.Count);
        foreach (KeyValuePair<string, List<ListOffsetsRequestPartition>> kvp in topicPartitions)
        {
            topics.Add(new ListOffsetsRequestTopic
            {
                Name = kvp.Key,
                Partitions = kvp.Value
            });
        }

        var request = new ListOffsetsRequest
        {
            ReplicaId = -1,
            IsolationLevel = _options.IsolationLevel,
            Topics = topics
        };

        ListOffsetsResponse response = await connection.SendWithClientTelemetryAsync<ListOffsetsRequest, ListOffsetsResponse>(
            request,
            listOffsetsVersion, _telemetryMetricCollector,
            cancellationToken).ConfigureAwait(false);

        var results = new Dictionary<TopicPartition, long>();

        foreach (ListOffsetsResponseTopic topicResponse in response.Topics)
        {
            string topicName = topicResponse.Name;

            foreach (ListOffsetsResponsePartition partitionResponse in topicResponse.Partitions)
            {
                var tp = new TopicPartition(topicName, partitionResponse.PartitionIndex);

                if (partitionResponse.ErrorCode != ErrorCode.None)
                {
                    LogListOffsetsError(topicName, partitionResponse.PartitionIndex, partitionResponse.ErrorCode);
                    throw new Errors.ConsumeException(partitionResponse.ErrorCode,
                        $"ListOffsets failed for {topicName}-{partitionResponse.PartitionIndex}: {partitionResponse.ErrorCode}");
                }

                results[tp] = partitionResponse.Offset;
            }
        }

        foreach (TopicPartitionTimestamp tpt in partitions)
        {
            if (!results.ContainsKey(tpt.TopicPartition))
            {
                throw new KafkaException(
                    ErrorCode.UnknownServerError,
                    $"Failed to look up the offset for {tpt.TopicPartition}: missing partition response");
            }
        }

        return results;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _consumerDisposed, 1) != 0)
        {
            return;
        }

        using IDisposable? topicRegistration = _sharedTopicRegistration;
        if (_options.IsAutoTuned)
        {
            _memoryBudget.UnregisterConsumer(this);
        }
        else
        {
            _memoryBudget.ReleaseExplicit((ulong)_options.QueuedMaxMessagesKbytes * 1024);
        }

        long disposeStart = Stopwatch.GetTimestamp();
        LogConsumerDisposing();

        // Unregister lag callback so the OTel SDK no longer invokes it on this disposed instance
        Diagnostics.DekafMetrics.UnregisterConsumerLagCallback(ObserveConsumerLag);
        Diagnostics.DekafMetrics.UnregisterConsumerPartitionCallback(ObservePartitionFetchStates);

        if (_coordinator is not null)
        {
            Diagnostics.DekafMetrics.UnregisterConsumerGroupCallback(ObserveGroup);
        }

        Diagnostics.DekafMetrics.UnregisterConsumerFetchBufferState(_fetchBufferMetricSource);

        // If not already closed, perform graceful close first
        // Preserve the existing 30-second disposal cap while honoring a shorter configured API timeout.
        // Interlocked.Exchange prevents the TOCTOU gap where both CloseAsync and DisposeAsync
        // could race to run teardown concurrently when using Volatile.Read + separate CloseAsync CAS.
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            try
            {
                int closeTimeoutMs = Math.Min(_options.DefaultApiTimeoutMs, 30_000);
                using var cts = new CancellationTokenSource(closeTimeoutMs);
                await CloseAsyncCore(new ConsumerCloseOptions(), closeTimeoutMs, cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Ignore errors during dispose
            }
            finally
            {
                Volatile.Write(ref _closeCompleted, 1);
            }
        }

        double closeElapsedMs = Stopwatch.GetElapsedTime(disposeStart).TotalMilliseconds;
        LogConsumerCloseCompleted(closeElapsedMs);

        CancelActiveConsumeOperations();
        _leaderRefreshCts.Cancel();
        Task? autoCommitTask;
        Task? prefetchTask;
        CancellationTokenSource? autoCommitCts;
        CancellationTokenSource? prefetchCts;
        lock (_autoCommitStartLock)
        {
            autoCommitCts = _autoCommitCts;
            autoCommitTask = _autoCommitTask;
        }

        lock (_prefetchStartLock)
        {
            prefetchCts = _prefetchCts;
            prefetchTask = _prefetchTask;
        }

        autoCommitCts?.Cancel();
        prefetchCts?.Cancel();

        await WaitForLeaderRefreshTasksAsync().ConfigureAwait(false);

        if (autoCommitTask is not null)
        {
            try
            {
                await autoCommitTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore — task may not exit promptly after cancellation
            }
        }

        if (prefetchTask is not null)
        {
            try
            {
                await prefetchTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore — task may not exit promptly after cancellation
            }
        }

        if (_connectionScaler is not null)
        {
            if (_ownsInfrastructure)
            {
                await _connectionScaler.StopAndDrainAsync().ConfigureAwait(false);
            }
            else
            {
                await _connectionScaler.StopAndDrainAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }

            _connectionScaler.Dispose();
        }

        Task[] retiredConnectionDisposals = _retiredConnectionDisposalTasks.Keys.ToArray();
        if (retiredConnectionDisposals.Length > 0)
        {
            try
            {
                await Task.WhenAll(retiredConnectionDisposals).ConfigureAwait(false);
            }
            catch
            {
                // Completion continuations observe individual disposal failures.
            }
        }

        autoCommitCts?.Dispose();
        prefetchCts?.Dispose();
        _leaderRefreshCts.Dispose();

        // Dispose CancellationTokenSource pool
        // Note: active consume cancellation sources are managed by the pool and should not be disposed here
        _ctsPool.Dispose();

        // Clear and dispose any pending fetch data to release pooled memory
        Volatile.Write(ref _headFetch, null);
        while (_pendingFetches.TryDequeue(out PendingFetchData? pending))
        {
            Interlocked.Decrement(ref _pendingFetchDepth);
            pending.Dispose();
        }

        while (_pausedPendingFetches.TryDequeue(out PendingFetchData? pausedPending))
        {
            Interlocked.Decrement(ref _pendingFetchDepth);
            pausedPending.Dispose();
        }

        while (_heldSkippedFetches.TryDequeue(out PendingFetchData? heldPending))
        {
            Interlocked.Decrement(ref _pendingFetchDepth);
            heldPending.Dispose();
        }

        // Drain and dispose prefetch buffer items
        while (_prefetchBuffer.TryRead(out PendingFetchData? prefetched))
        {
            ReleasePrefetchedBytes(prefetched.PrefetchedBytes);
            prefetched.Dispose();
        }

        _prefetchBuffer.Dispose(prefetchTask);

        _fetchBufferMemoryPool.Dispose();

        _assignmentLock.Dispose();
        _initLock.Dispose();
        _topicIdentityLock.Dispose();
        _prefetchResumed.Dispose();
        _prefetchMemoryAvailable.Dispose();

        if (_coordinator is not null)
        {
            await _coordinator.DisposeAsync().ConfigureAwait(false);
        }

        await _telemetryManager.DisposeAsync().ConfigureAwait(false);
        if (_ownsInfrastructure)
        {
            await _metadataManager.DisposeAsync().ConfigureAwait(false);
            await _connectionPool.DisposeAsync().ConfigureAwait(false);
        }

        double disposeElapsedMs = Stopwatch.GetElapsedTime(disposeStart).TotalMilliseconds;
        LogConsumerDisposed(disposeElapsedMs);
    }

    #region Logging

    [LoggerMessage(Level = LogLevel.Warning, Message = "CommitAsync from a rebalance callback of Unsubscribe or a switch to manual assignment ran after the group was left (the callback overran the {RebalanceTimeoutMs} ms rebalance timeout); nothing was committed because the partitions may already belong to another member")]
    private partial void LogLeaveCallbackCommitAfterLeave(int rebalanceTimeoutMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Committed offsets for {Count} assigned partitions are not available yet because {Reason}; those partitions are not fetched until a retry in {RetryMs} ms reads them")]
    private partial void LogPositionInitializationDeferred(Exception? exception, int count, string reason, int retryMs);

    [LoggerMessage(Message = "Error in prefetch loop")]
    private partial void LogPrefetchLoopError(Exception exception, LogLevel level);

    [LoggerMessage(Level = LogLevel.Error, Message = "Fatal error prefetching from broker {BrokerId}")]
    private partial void LogFatalPrefetchError(Exception exception, int brokerId);

    [LoggerMessage(Message = "Failed to prefetch from broker {BrokerId}")]
    private partial void LogPrefetchFromBrokerError(Exception exception, int brokerId, LogLevel logLevel);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OffsetOutOfRange for {Topic}-{Partition}, resetting to {Reset}")]
    private partial void LogOffsetOutOfRangeReset(string topic, int partition, string reset);

    // Leader errors in a row on one partition, each followed by a metadata refresh, before the
    // consumer warns. Two refreshes that leave the partition on a stale leader are not routine.
    private const int LeaderErrorWarningThreshold = 3;

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Error} for {Topic}-{Partition}, refreshing leader metadata")]
    private partial void LogLeaderEpochRefresh(string topic, int partition, ErrorCode error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Error} for {Topic}-{Partition} persists after metadata refreshes ({Count} in a row without a successful fetch), refreshing leader metadata")]
    private partial void LogLeaderEpochRefreshPersists(string topic, int partition, ErrorCode error, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Log truncation detected for {Topic}-{Partition}; reset fetch position to offset {ResumeOffset} from broker correction {EndOffset} at leader epoch {LeaderEpoch}")]
    private partial void LogDivergingEpochReset(
        string topic,
        int partition,
        long resumeOffset,
        long endOffset,
        int leaderEpoch);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recovered pending fetch-clear state with missing coordination markers")]
    private partial void LogRecoveredPendingFetchClearInvariant();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Preferred read replica {ReplicaId} selected for {Topic}-{Partition}")]
    private partial void LogPreferredReadReplicaSelected(string topic, int partition, int replicaId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Preferred read replica {ReplicaId} cleared for {Topic}-{Partition}")]
    private partial void LogPreferredReadReplicaCleared(string topic, int partition, int replicaId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Fetching {Topic}-{Partition} from preferred read replica {ReplicaId} instead of leader {LeaderId}")]
    private partial void LogUsingPreferredReadReplica(string topic, int partition, int replicaId, int leaderId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Prefetch error for {Topic}-{Partition}: {Error}")]
    private partial void LogPrefetchError(string topic, int partition, ErrorCode error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Pattern subscription matched {Count} topics: {Topics}")]
    private partial void LogPatternSubscriptionMatched(int count, string topics);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pattern subscription refresh failed; keeping the current {Count} matched topics and retrying in {RetryMs} ms")]
    private partial void LogPatternSubscriptionRefreshFailed(Exception exception, int count, long retryMs);

    [LoggerMessage(Message = "Failed to fetch from broker {BrokerId}")]
    private partial void LogFetchFromBrokerError(Exception exception, int brokerId, LogLevel logLevel);

    private void LogFetchSessionError(int brokerId, ErrorCode error, FetchSessionHandler? fetchSessionHandler)
    {
        // Brokers evict incremental sessions under cache pressure, and the next request opens a
        // full session. Warn only when the broker rejects sessions again before accepting a fetch.
        if (error is ErrorCode.FetchSessionIdNotFound or ErrorCode.InvalidFetchSessionEpoch)
        {
            int resets = fetchSessionHandler?.ConsecutiveSessionResets ?? 1;
            if (resets <= 1)
            {
                LogFetchSessionReset(brokerId, error);
            }
            else
            {
                LogFetchSessionResetRepeated(brokerId, error, resets);
            }

            return;
        }

        LogFetchSessionError(brokerId, error);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Fetch session error from broker {BrokerId}: {Error}")]
    private partial void LogFetchSessionError(int brokerId, ErrorCode error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Fetch session on broker {BrokerId} ended ({Error}); starting a full fetch session")]
    private partial void LogFetchSessionReset(int brokerId, ErrorCode error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Fetch session on broker {BrokerId} ended again ({Error}) before any fetch succeeded: {Resets} session resets in a row; starting a full fetch session")]
    private partial void LogFetchSessionResetRepeated(int brokerId, ErrorCode error, int resets);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Fetch error for {Topic}-{Partition}: {Error}")]
    private partial void LogFetchError(string topic, int partition, ErrorCode error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Record parsing error for {Topic}-{Partition}, discarding fetch data and continuing")]
    private partial void LogRecordParsingError(Exception exception, string topic, int partition);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Consumer interceptor {Interceptor} OnConsume threw an exception")]
    private partial void LogInterceptorOnConsumeError(Exception exception, string interceptor);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Consumer interceptor {Interceptor} OnCommit threw an exception")]
    private partial void LogInterceptorOnCommitError(Exception exception, string interceptor);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auto-commit failed, retrying once")]
    private partial void LogAutoCommitFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Committed stored offsets before partition revocation")]
    private partial void LogCommittedRevokedOffsets();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Not committing stored offset {Offset} for {Topic}[{Partition}]: the partition is not owned by this member")]
    private partial void LogStoredOffsetOfUnownedPartitionNotCommitted(string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ignoring StoreOffset for {Topic}[{Partition}]@{Offset}: the record was fetched under an ownership of the partition that has ended")]
    private partial void LogStoredOffsetOfEndedOwnershipIgnored(string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Commit of revoked offsets timed out after {TimeoutMs}ms; continuing rebalance")]
    private partial void LogCommitRevokedOffsetsTimedOut(int timeoutMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to commit revoked offsets; continuing rebalance")]
    private partial void LogCommitRevokedOffsetsFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Offset commit observer threw; the commit proceeds unchanged")]
    private partial void LogCommitObserverFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Closing consumer gracefully")]
    private partial void LogClosingConsumer();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Calling OnPartitionsStopped for {PartitionCount} partitions")]
    private partial void LogPartitionStopListenerCall(int partitionCount);

    [LoggerMessage(Level = LogLevel.Error, Message = "OnPartitionsStopped partition stop listener callback threw an exception")]
    private partial void LogPartitionStopListenerCallbackError(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OnPartitionsStopped exceeded timeout {Timeout}; continuing shutdown")]
    private partial void LogPartitionStopListenerTimedOut(TimeSpan timeout);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Committed pending offsets during close")]
    private partial void LogCommittedPendingOffsets();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to commit offsets during close (attempt {Attempt}/3)")]
    private partial void LogCommitOffsetsDuringCloseFailed(Exception exception, int attempt);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Left consumer group during close")]
    private partial void LogLeftConsumerGroup();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Offset commit during close did not finish in time; stopped it to keep {LeaveReserveMs}ms of the close timeout for leaving the group")]
    private partial void LogCloseCommitStoppedForLeave(int leaveReserveMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to leave group during close")]
    private partial void LogLeaveGroupFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Consumer closed gracefully")]
    private partial void LogConsumerClosed();

    [LoggerMessage(Level = LogLevel.Warning, Message = "TopicId {TopicId} not found in local metadata, falling back to topic name from response")]
    private partial void LogUnknownTopicId(Guid topicId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Topic identity changed for {Topic}-{Partition} from {PreviousTopicId} to {CurrentTopicId}; reset fetch position to {FetchPosition}")]
    private partial void LogTopicIdentityReset(
        string topic,
        int partition,
        Guid previousTopicId,
        Guid currentTopicId,
        long fetchPosition);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ListOffsets error for {Topic}-{Partition}: {Error}")]
    private partial void LogListOffsetsError(string topic, int partition, ErrorCode error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Prefetch paused: memory limit reached ({CurrentBytes}/{MaxBytes} bytes)")]
    private partial void LogPrefetchMemoryLimitPaused(long currentBytes, long maxBytes);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Assignment change: {Count} partitions added")]
    private partial void LogPartitionsAdded(int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Assignment change: {Count} partitions removed")]
    private partial void LogPartitionsRemoved(int count);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Committing offsets for {PartitionCount} partitions")]
    private partial void LogCommitStarted(int partitionCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Seeking {Topic}-{Partition} to offset {Offset}")]
    private partial void LogSeek(string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ignoring {Operation} of {Topic}-{Partition} from an OnPartitionsAssigned callback whose ownership of the partition has already ended")]
    private partial void LogStaleRebalanceCallbackCallIgnored(string operation, string topic, int partition);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Consumer disposing: beginning shutdown")]
    private partial void LogConsumerDisposing();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Consumer close phase completed in {ElapsedMs:F0}ms")]
    private partial void LogConsumerCloseCompleted(double elapsedMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "Consumer disposed in {ElapsedMs:F0}ms")]
    private partial void LogConsumerDisposed(double elapsedMs);

    #endregion

    #region IRawRecordAccessor

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlyMemory<byte> NormalizeRawRecordBytes(ReadOnlyMemory<byte> bytes, bool isNull)
    {
        if (isNull)
        {
            return default;
        }

        return bytes.IsEmpty ? Array.Empty<byte>() : bytes;
    }

    void DeadLetter.IRawRecordAccessor.EnableRawRecordTracking()
    {
        _rawRecordTrackingEnabled = true;
    }

    bool DeadLetter.IRawRecordAccessor.TryGetCurrentRawRecord(
        out ReadOnlyMemory<byte> rawKey, out ReadOnlyMemory<byte> rawValue)
    {
        if (!_rawRecordTrackingEnabled)
        {
            rawKey = default;
            rawValue = default;
            return false;
        }

        rawKey = _currentRawKey;
        rawValue = _currentRawValue;
        return true;
    }

    #endregion
}
