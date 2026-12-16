using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using Dekaf.Compression;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Microsoft.Extensions.Logging;
#if NETSTANDARD2_0
using SpinLock = Dekaf.Producer.CompatibilitySpinLock;
#endif

namespace Dekaf.Producer;

#if NETSTANDARD2_0
internal sealed class CompatibilitySpinLock
{
    private readonly object _gate = new();
    private readonly bool _enableThreadOwnerTracking;
    private int _ownerThreadId;

    public CompatibilitySpinLock(bool enableThreadOwnerTracking = false)
    {
        _enableThreadOwnerTracking = enableThreadOwnerTracking;
    }

    public bool IsHeldByCurrentThread =>
        _enableThreadOwnerTracking && _ownerThreadId == Environment.CurrentManagedThreadId;

    public void Enter(ref bool lockTaken)
    {
        Monitor.Enter(_gate);
        if (_enableThreadOwnerTracking)
        {
            _ownerThreadId = Environment.CurrentManagedThreadId;
        }

        lockTaken = true;
    }

    public void Exit()
    {
        if (_enableThreadOwnerTracking)
        {
            _ownerThreadId = 0;
        }

        Monitor.Exit(_gate);
    }
}
#endif

/// <summary>
/// RAII guard for SpinLock that ensures Exit() is called on dispose.
/// Must be used with <c>using var guard = new SpinLockGuard(ref spinLock);</c>.
/// </summary>
#if NETSTANDARD2_0
internal readonly struct SpinLockGuard : IDisposable
{
    private readonly SpinLock _lock;
    private readonly bool _taken;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SpinLockGuard(ref SpinLock spinLock)
    {
        _lock = spinLock;
        bool taken = false;
        _lock.Enter(ref taken);
        _taken = taken;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
        if (_taken)
        {
            _lock.Exit();
        }
    }
}
#else
internal ref struct SpinLockGuard
{
    private ref SpinLock _lock;
    private readonly bool _taken;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SpinLockGuard(ref SpinLock spinLock)
    {
        _lock = ref spinLock;
        _taken = false;
        _lock.Enter(ref _taken);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
        // Keep the full-fence Exit(). Exit(useMemoryBarrier: false) — a plain release store of
        // the cleared owned bit — saved nothing measurable single-threaded and made four threads
        // appending to four distinct partitions ~1.7x slower per record
        // (AccumulatorAdmissionAppendBenchmarks, 4T-split: 92 ns → 154-195 ns).
        if (_taken)
        {
            _lock.Exit();
        }
    }
}
#endif

/// <summary>
/// Debug-only tracking for message flow through the producer pipeline.
/// Tracks messages at each stage to identify where messages are lost.
/// All recording methods use [Conditional("DEBUG")] so calls are stripped in Release builds.
/// </summary>
internal static class ProducerDebugCounters
{
    // Stage 1: Messages appended to batches
    private static int s_messagesAppended;
    private static int s_messagesAppendedWithCompletion;
    private static int s_messagesAppendedFireAndForget;
    private static int s_completionSourcesStoredInBatch;

    // Stage 2: Batches completed and queued
    private static int s_batchesCompleted;
    private static int s_completionSourcesInCompletedBatches;
    private static int s_batchesQueuedToReadyChannel;
    private static int s_batchesFailedToQueue;

    // Stage 3: Batches processed by completion loop
    private static int s_batchesProcessedByCompletionLoop;
    private static int s_batchesForwardedToSendable;

    // Stage 4: Batches sent by sender loop
    private static int s_batchesSentSuccessfully;
    private static int s_batchesFailed;
    private static int s_completionSourcesCompleted;
    private static int s_completionSourcesFailed;
    private static int s_inlineContinuationExceptions;

    // ReadyBatch pool lifecycle. A return count above the rent count proves the same
    // object entered the pool more than once and can be handed to concurrent renters.
    private static int s_readyBatchesRented;
    private static int s_readyBatchesReturned;
    private static int s_readyBatchDuplicateReturns;

    // Stage 5: Flush and disposal
    private static int s_flushCalls;
    private static int s_batchesFlushedFromDictionary;

    [Conditional("DEBUG")]
    public static void RecordMessageAppended(bool hasCompletionSource)
    {
        Interlocked.Increment(ref s_messagesAppended);
        if (hasCompletionSource)
        {
            Interlocked.Increment(ref s_messagesAppendedWithCompletion);
        }
        else
        {
            Interlocked.Increment(ref s_messagesAppendedFireAndForget);
        }
    }

    [Conditional("DEBUG")]
    public static void RecordCompletionSourceStoredInBatch()
    {
        Interlocked.Increment(ref s_completionSourcesStoredInBatch);
    }

    [Conditional("DEBUG")]
    public static void RecordBatchCompleted(int completionSourceCount)
    {
        Interlocked.Increment(ref s_batchesCompleted);
        Interlocked.Add(ref s_completionSourcesInCompletedBatches, completionSourceCount);
    }

    [Conditional("DEBUG")]
    public static void RecordBatchQueuedToReady()
    {
        Interlocked.Increment(ref s_batchesQueuedToReadyChannel);
    }

    [Conditional("DEBUG")]
    public static void RecordBatchFailedToQueue()
    {
        Interlocked.Increment(ref s_batchesFailedToQueue);
    }

    [Conditional("DEBUG")]
    public static void RecordBatchProcessedByCompletionLoop()
    {
        Interlocked.Increment(ref s_batchesProcessedByCompletionLoop);
    }

    [Conditional("DEBUG")]
    public static void RecordBatchForwardedToSendable()
    {
        Interlocked.Increment(ref s_batchesForwardedToSendable);
    }

    [Conditional("DEBUG")]
    public static void RecordBatchSentSuccessfully()
    {
        Interlocked.Increment(ref s_batchesSentSuccessfully);
    }

    [Conditional("DEBUG")]
    public static void RecordBatchFailed()
    {
        Interlocked.Increment(ref s_batchesFailed);
    }

    [Conditional("DEBUG")]
    public static void RecordCompletionSourceCompleted(int count = 1)
    {
        Interlocked.Add(ref s_completionSourcesCompleted, count);
    }

    [Conditional("DEBUG")]
    public static void RecordCompletionSourceFailed(int count = 1)
    {
        Interlocked.Add(ref s_completionSourcesFailed, count);
    }

    [Conditional("DEBUG")]
    public static void RecordInlineContinuationException()
    {
        Interlocked.Increment(ref s_inlineContinuationExceptions);
    }

    [Conditional("DEBUG")]
    public static void RecordReadyBatchRented()
    {
        Interlocked.Increment(ref s_readyBatchesRented);
    }

    [Conditional("DEBUG")]
    public static void RecordReadyBatchReturned()
    {
        Interlocked.Increment(ref s_readyBatchesReturned);
    }

    [Conditional("DEBUG")]
    public static void RecordReadyBatchDuplicateReturn()
    {
        Interlocked.Increment(ref s_readyBatchDuplicateReturns);
    }

    [Conditional("DEBUG")]
    public static void RecordFlushCall()
    {
        Interlocked.Increment(ref s_flushCalls);
    }

    [Conditional("DEBUG")]
    public static void RecordBatchFlushedFromDictionary()
    {
        Interlocked.Increment(ref s_batchesFlushedFromDictionary);
    }

    [Conditional("DEBUG")]
    public static void Reset()
    {
        s_messagesAppended = 0;
        s_messagesAppendedWithCompletion = 0;
        s_messagesAppendedFireAndForget = 0;
        s_completionSourcesStoredInBatch = 0;
        s_batchesCompleted = 0;
        s_completionSourcesInCompletedBatches = 0;
        s_batchesQueuedToReadyChannel = 0;
        s_batchesFailedToQueue = 0;
        s_batchesProcessedByCompletionLoop = 0;
        s_batchesForwardedToSendable = 0;
        s_batchesSentSuccessfully = 0;
        s_batchesFailed = 0;
        s_completionSourcesCompleted = 0;
        s_completionSourcesFailed = 0;
        s_inlineContinuationExceptions = 0;
        s_readyBatchesRented = 0;
        s_readyBatchesReturned = 0;
        s_readyBatchDuplicateReturns = 0;
        s_flushCalls = 0;
        s_batchesFlushedFromDictionary = 0;
    }

    public static ProducerDebugCounterSnapshot GetSnapshot()
    {
#if DEBUG
        return new ProducerDebugCounterSnapshot
        {
            MessagesAppended = Volatile.Read(ref s_messagesAppended),
            MessagesAppendedWithCompletion = Volatile.Read(ref s_messagesAppendedWithCompletion),
            MessagesAppendedFireAndForget = Volatile.Read(ref s_messagesAppendedFireAndForget),
            CompletionSourcesStoredInBatch = Volatile.Read(ref s_completionSourcesStoredInBatch),
            BatchesCompleted = Volatile.Read(ref s_batchesCompleted),
            BatchesSentSuccessfully = Volatile.Read(ref s_batchesSentSuccessfully),
            BatchesFailed = Volatile.Read(ref s_batchesFailed),
            CompletionSourcesCompleted = Volatile.Read(ref s_completionSourcesCompleted),
            CompletionSourcesFailed = Volatile.Read(ref s_completionSourcesFailed),
            ReadyBatchesRented = Volatile.Read(ref s_readyBatchesRented),
            ReadyBatchesReturned = Volatile.Read(ref s_readyBatchesReturned),
            ReadyBatchDuplicateReturns = Volatile.Read(ref s_readyBatchDuplicateReturns),
            FlushCalls = Volatile.Read(ref s_flushCalls)
        };
#else
        return default;
#endif
    }

    public static string GetSummary()
    {
#if DEBUG
        return $"""
            [ProducerDebugCounters Summary]
            Stage 1 - Append:
              Messages appended: {s_messagesAppended}
              - With completion source: {s_messagesAppendedWithCompletion}
              - Fire-and-forget: {s_messagesAppendedFireAndForget}
              Completion sources stored (inside lock): {s_completionSourcesStoredInBatch}
              LOSS AT APPEND: {s_messagesAppendedWithCompletion - s_completionSourcesStoredInBatch}
            Stage 2 - Batch Complete:
              Batches completed: {s_batchesCompleted}
              Completion sources in completed batches: {s_completionSourcesInCompletedBatches}
              LOSS AT COMPLETE: {s_completionSourcesStoredInBatch - s_completionSourcesInCompletedBatches}
              Batches queued to ready channel: {s_batchesQueuedToReadyChannel}
              Batches failed to queue: {s_batchesFailedToQueue}
            Stage 3 - Completion Loop:
              Batches processed: {s_batchesProcessedByCompletionLoop}
              Batches forwarded to sendable: {s_batchesForwardedToSendable}
            Stage 4 - Sender Loop:
              Batches sent successfully: {s_batchesSentSuccessfully}
              Batches failed: {s_batchesFailed}
              Completion sources completed: {s_completionSourcesCompleted}
              Completion sources failed: {s_completionSourcesFailed}
              Inline continuation exceptions: {s_inlineContinuationExceptions}
            Stage 5 - Flush/Dispose:
              Flush calls: {s_flushCalls}
              Batches flushed from dictionary: {s_batchesFlushedFromDictionary}
            DISCREPANCY CHECK:
              Expected callbacks: {s_messagesAppendedWithCompletion}
              Actual callbacks: {s_completionSourcesCompleted + s_completionSourcesFailed}
              Missing: {s_messagesAppendedWithCompletion - s_completionSourcesCompleted - s_completionSourcesFailed}
            """;
#else
        return "[ProducerDebugCounters disabled in Release build]";
#endif
    }

    [Conditional("DEBUG")]
    public static void DumpToConsole()
    {
        Console.WriteLine(GetSummary());
    }
}

internal readonly record struct ProducerDebugCounterSnapshot
{
    public int MessagesAppended
    {
        get; init;
    }
    public int MessagesAppendedWithCompletion
    {
        get; init;
    }
    public int MessagesAppendedFireAndForget
    {
        get; init;
    }
    public int CompletionSourcesStoredInBatch
    {
        get; init;
    }
    public int BatchesCompleted
    {
        get; init;
    }
    public int BatchesSentSuccessfully
    {
        get; init;
    }
    public int BatchesFailed
    {
        get; init;
    }
    public int CompletionSourcesCompleted
    {
        get; init;
    }
    public int CompletionSourcesFailed
    {
        get; init;
    }
    public int ReadyBatchesRented
    {
        get; init;
    }
    public int ReadyBatchesReturned
    {
        get; init;
    }
    public int ReadyBatchDuplicateReturns
    {
        get; init;
    }
    public int FlushCalls
    {
        get; init;
    }
}

/// <summary>
/// Dedicated <see cref="ArrayPool{T}"/> for producer key/value data arrays.
/// <para/>
/// <b>Why not <see cref="ArrayPool{T}.Shared"/>?</b>
/// <c>ArrayPool&lt;byte&gt;.Shared</c> is a <c>TlsOverPerCoreLockedStacksArrayPool</c> that retains
/// returned arrays in per-thread (TLS) and per-core stacks. These stacks grow to accommodate access
/// patterns but never shrink. Producer key/value arrays are rented on the caller's thread during
/// serialization but returned on BrokerSender LongRunning threads during batch cleanup. With N
/// brokers, N dedicated BrokerSender threads each accumulate returned arrays in their TLS slots,
/// causing working set growth proportional to broker count (~1-2 GB per broker over 15 minutes).
/// <para/>
/// <c>ArrayPool&lt;byte&gt;.Create()</c> returns a <c>ConfigurableArrayPool</c> that uses per-bucket
/// locks instead of TLS caching. Cross-thread rent/return patterns do not cause unbounded growth
/// because all threads share the same bounded bucket arrays.
/// </summary>
internal static class ProducerDataPool
{
    private static readonly RatchetableArrayPool<byte> s_pool = new(
        maxArrayLength: 4 * 1024 * 1024,
        initialArraysPerBucket: 16);

    /// <summary>
    /// Shared pool for producer key/value data arrays. Bounded to 4 MB max array size
    /// (covers the default 1 MB BatchSize with headroom for oversized messages).
    /// Bucket depth is scaled via <see cref="RatchetBucketCapacity"/> when multi-broker
    /// configurations are detected.
    /// </summary>
    internal static ArrayPool<byte> BytePool => s_pool.Pool;

    /// <summary>
    /// Gets the current per-bucket array capacity. Used by <see cref="RecordAccumulator"/>
    /// to read the actual pool depth when deciding whether to ratchet further.
    /// </summary>
    internal static int CurrentArraysPerBucket => s_pool.CurrentArraysPerBucket;

    /// <inheritdoc cref="RatchetableArrayPool{T}.RatchetBucketCapacity"/>
    internal static void RatchetBucketCapacity(int arraysPerBucket)
    {
        s_pool.RatchetBucketCapacity(arraysPerBucket);
    }
}

/// <summary>
/// Dedicated <see cref="ArrayPool{T}"/> instances for producer batch container arrays.
/// <para/>
/// <b>Why not <see cref="ArrayPool{T}.Shared"/>?</b>
/// Batch container arrays (<c>PooledValueTaskSource[]</c>, <c>int[]</c>, <c>Header[]</c>, <c>Action[]</c>)
/// are rented on the producer/accumulator thread during batch creation but returned on
/// BrokerSender LongRunning threads during
/// <see cref="ReadyBatch.Cleanup"/>. <c>ArrayPool&lt;T&gt;.Shared</c> uses TLS-based caching
/// (<c>TlsOverPerCoreLockedStacksArrayPool</c>) that retains returned arrays in per-thread slots
/// that grow but never shrink. With N brokers, N BrokerSender threads each accumulate returned
/// arrays in their TLS slots while the producer thread allocates fresh arrays — causing linear
/// working set growth proportional to message throughput (~10-14 MB per million messages).
/// <para/>
/// The <see cref="BatchArrayReuseQueue"/> mitigates this by recycling arrays directly between
/// PartitionBatch and ReadyBatch, but when the queue overflows (transient batch churn spikes),
/// the fallback path must use <c>ArrayPool</c>. Using <c>ArrayPool&lt;T&gt;.Create()</c> for the
/// fallback ensures cross-thread rent/return does not cause TLS accumulation.
/// <para/>
/// Most pools use <c>maxArraysPerBucket: 16</c> — sufficient for concurrent access from
/// producer threads and BrokerSender threads while bounding total retention. The per-message
/// <c>Header[]</c> pool is ratcheted separately because header arrays stay in-flight for
/// the whole batch round trip, and header-heavy workloads can have thousands outstanding.
/// <c>maxArrayLength</c> values are set to accommodate both the initial capacity and one
/// round of doubling via <c>GrowArray</c>. Arrays that grow beyond this (extremely rare —
/// requires more records per batch than <c>_initialRecordCapacity × 2</c>) fall through to
/// unpooled allocations, which is acceptable.
/// </summary>
internal static class ProducerContainerPools
{
    // Max initial record capacity is 16384 (from ComputeInitialRecordCapacity).
    // GrowArray doubles, so allow up to 32768 to cover one growth step.
    internal const int MaxRecordArrayLength = 32768;
    private static readonly RatchetableArrayPool<Header> s_headers = new(
        maxArrayLength: 1024,
        initialArraysPerBucket: 16);

    /// <summary>Pool for PooledValueTaskSource[] container arrays.</summary>
    internal static readonly ArrayPool<PooledValueTaskSource<RecordMetadata>> CompletionSources =
        ArrayPool<PooledValueTaskSource<RecordMetadata>>.Create(
            maxArrayLength: MaxRecordArrayLength, maxArraysPerBucket: 16);

    /// <summary>Pool for sparse delivery record-index arrays.</summary>
    internal static readonly ArrayPool<int> DeliveryIndexes =
        ArrayPool<int>.Create(maxArrayLength: MaxRecordArrayLength, maxArraysPerBucket: 16);

    /// <summary>Pool for Header[] arrays (per-message headers).</summary>
    internal static ArrayPool<Header> Headers => s_headers.Pool;

    internal static int CurrentHeaderArraysPerBucket => s_headers.CurrentArraysPerBucket;

    /// <inheritdoc cref="RatchetableArrayPool{T}.RatchetBucketCapacity"/>
    internal static void RatchetHeaderBucketCapacity(int arraysPerBucket)
    {
        s_headers.RatchetBucketCapacity(arraysPerBucket);
    }

    /// <summary>Pool for callback arrays (Send with callback pattern).</summary>
    internal static readonly ArrayPool<DeliveryCallback> Callbacks =
        ArrayPool<DeliveryCallback>.Create(
            maxArrayLength: MaxRecordArrayLength, maxArraysPerBucket: 16);
}

/// <summary>A record's delivery handler with the Kafka timestamp that its metadata reports.</summary>
internal readonly record struct DeliveryCallback(Action<RecordMetadata, Exception?>? Handler, long TimestampMs);

internal static class PooledCompletionSource
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TrySetResult(
        PooledValueTaskSource<RecordMetadata>? source,
        RecordMetadata metadata)
    {
        if (source is null)
        {
            return false;
        }

        return source.RunContinuationsAsynchronously
            ? TrySetResultAsynchronous(source, metadata)
            : TrySetResultInline(source, metadata);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TrySetResultAsynchronous(
        PooledValueTaskSource<RecordMetadata> source,
        RecordMetadata metadata)
    {
        try
        {
            return source.TrySetResult(metadata);
        }
        catch
        {
            RecordCompletionSourceFault();
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TrySetResultInline(
        PooledValueTaskSource<RecordMetadata> source,
        RecordMetadata metadata)
    {
        try
        {
            return source.TrySetResult(metadata);
        }
        catch
        {
            // A raw inline continuation can throw after the source is complete.
            // Isolate it so sibling completions and producer cleanup can continue.
            RecordInlineContinuationException();
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TrySetException(
        PooledValueTaskSource<RecordMetadata>? source,
        Exception exception)
    {
        if (source is null)
        {
            return false;
        }

        return source.RunContinuationsAsynchronously
            ? TrySetExceptionAsynchronous(source, exception)
            : TrySetExceptionInline(source, exception);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TrySetExceptionAsynchronous(
        PooledValueTaskSource<RecordMetadata> source,
        Exception exception)
    {
        try
        {
            return source.TrySetException(exception);
        }
        catch
        {
            RecordCompletionSourceFault();
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TrySetExceptionInline(
        PooledValueTaskSource<RecordMetadata> source,
        Exception exception)
    {
        try
        {
            return source.TrySetException(exception);
        }
        catch
        {
            RecordInlineContinuationException();
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TrySetCanceled(
        PooledValueTaskSource<RecordMetadata>? source,
        CancellationToken cancellationToken)
    {
        if (source is null)
        {
            return false;
        }

        return source.RunContinuationsAsynchronously
            ? TrySetCanceledAsynchronous(source, cancellationToken)
            : TrySetCanceledInline(source, cancellationToken);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TrySetCanceledAsynchronous(
        PooledValueTaskSource<RecordMetadata> source,
        CancellationToken cancellationToken)
    {
        try
        {
            return source.TrySetCanceled(cancellationToken);
        }
        catch
        {
            RecordCompletionSourceFault();
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TrySetCanceledInline(
        PooledValueTaskSource<RecordMetadata> source,
        CancellationToken cancellationToken)
    {
        try
        {
            return source.TrySetCanceled(cancellationToken);
        }
        catch
        {
            RecordInlineContinuationException();
            return true;
        }
    }

    private static void RecordInlineContinuationException()
    {
        // The source already completed. Preserve sibling progress while exposing the raw
        // continuation failure through Release telemetry and richer DEBUG diagnostics.
        ProducerDebugCounters.RecordInlineContinuationException();
        Diagnostics.DekafMetrics.InlineContinuationExceptions.Add(1);
    }

    private static void RecordCompletionSourceFault()
    {
        Diagnostics.DekafMetrics.CompletionSourceFaults.Add(1);
    }
}

/// <summary>
/// Represents memory rented from <see cref="ProducerDataPool.BytePool"/> that must be returned
/// when no longer needed.
/// </summary>
public readonly struct PooledMemory
{
    private readonly byte[]? _array;
    private readonly int _length;
    private readonly bool _isNull;

    /// <summary>
    /// Creates a null PooledMemory instance.
    /// </summary>
    public static PooledMemory Null => new(null, 0, isNull: true);

    /// <summary>
    /// Creates a PooledMemory from a rented array.
    /// </summary>
    public PooledMemory(byte[]? array, int length, bool isNull = false)
    {
        _array = array;
        _length = length;
        _isNull = isNull;
    }

    /// <summary>
    /// Whether this represents a null key/value.
    /// </summary>
    public bool IsNull => _isNull;

    /// <summary>
    /// The length of the valid data in the array.
    /// </summary>
    public int Length => _length;

    /// <summary>
    /// Gets the underlying array (may be larger than Length).
    /// </summary>
    public byte[]? Array => _array;

    /// <summary>
    /// Gets the data as ReadOnlyMemory.
    /// </summary>
    public ReadOnlyMemory<byte> Memory => _array is null ? ReadOnlyMemory<byte>.Empty : _array.AsMemory(0, _length);

    /// <summary>
    /// Gets the data as ReadOnlySpan.
    /// </summary>
    public ReadOnlySpan<byte> Span => _array is null ? ReadOnlySpan<byte>.Empty : _array.AsSpan(0, _length);

    /// <summary>
    /// Returns the array to the producer data pool.
    /// </summary>
    public void Return()
    {
        if (_array is not null)
        {
            ProducerDataPool.BytePool.Return(_array, clearArray: false);
        }
    }
}

/// <summary>
/// Data for a single record in batch append operations.
/// This is a readonly struct to enable passing via ReadOnlySpan for batch operations.
/// </summary>
/// <remarks>
/// <para>
/// <b>Ownership Semantics:</b> When passed to batch append methods,
/// ownership of pooled resources (Key.Array, Value.Array, Headers) transfers to the accumulator
/// for successfully appended records. The accumulator will return these arrays to their pools when the
/// batch completes or fails.
/// </para>
/// </remarks>
public readonly struct ProducerRecordData
{
    public long Timestamp
    {
        get; init;
    }
    public PooledMemory Key
    {
        get; init;
    }
    public PooledMemory Value
    {
        get; init;
    }
    public Header[]? Headers
    {
        get; init;
    }
    public int HeaderCount
    {
        get; init;
    }
}

/// <summary>
/// Work item for per-partition-affine append workers.
/// Encapsulates all data needed to append a record to the accumulator via a worker channel.
/// </summary>
internal readonly struct AppendWorkItem
{
    public readonly string Topic;
    public readonly int Partition;
    public readonly int PartitionCount;
    public readonly long Timestamp;
    public readonly PooledMemory Key;
    public readonly PooledMemory Value;
    public readonly Header[]? Headers;
    public readonly int HeaderCount;
    public readonly PooledValueTaskSource<RecordMetadata> Completion;
    public readonly CancellationToken CancellationToken;

    /// <summary>The <see cref="RecordAccumulator.TransactionalAppendGeneration"/> the produce was admitted in.</summary>
    public readonly int TransactionalGeneration;

    /// <summary>The queue purge epoch the item was queued in (see <c>RecordAccumulator._queuePurgeEpoch</c>).</summary>
    public readonly int QueuePurgeEpoch;

    /// <summary>
    /// A pending append from another produce path that must queue behind this partition's
    /// earlier worker items (issue #3784). When set, only <see cref="Topic"/>,
    /// <see cref="Partition"/> and <see cref="DeferredGeneration"/> are meaningful: the pending
    /// append owns the record and its completion.
    /// </summary>
    public readonly PendingAppend? DeferredAppend;

    /// <summary>The <see cref="PendingAppend.Generation"/> of <see cref="DeferredAppend"/>.</summary>
    public readonly int DeferredGeneration;

    public AppendWorkItem(
        string topic,
        int partition,
        int partitionCount,
        long timestamp,
        PooledMemory key,
        PooledMemory value,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata> completion,
        int transactionalGeneration,
        int queuePurgeEpoch,
        CancellationToken cancellationToken)
    {
        TransactionalGeneration = transactionalGeneration;
        QueuePurgeEpoch = queuePurgeEpoch;
        Topic = topic;
        Partition = partition;
        PartitionCount = partitionCount;
        Timestamp = timestamp;
        Key = key;
        Value = value;
        Headers = headers;
        HeaderCount = headerCount;
        Completion = completion;
        CancellationToken = cancellationToken;
    }

    public AppendWorkItem(
        string topic,
        int partition,
        PendingAppend deferredAppend,
        int deferredGeneration,
        int queuePurgeEpoch)
    {
        Topic = topic;
        Partition = partition;
        QueuePurgeEpoch = queuePurgeEpoch;
        Completion = null!;
        DeferredAppend = deferredAppend;
        DeferredGeneration = deferredGeneration;
    }
}

/// <summary>
/// Arena allocator for batch message data. Pre-allocates a contiguous buffer
/// and provides slices for direct serialization, eliminating per-message ArrayPool rentals.
/// </summary>
/// <remarks>
/// <para>
/// Instead of renting an array for each key/value, the arena provides a single large buffer.
/// Messages are serialized directly into the arena, and only an offset+length are stored.
/// When the batch completes, the entire arena is returned to the pool for reuse.
/// </para>
/// <para>
/// This reduces per-message allocations from 2 (key + value) to 0, significantly
/// reducing GC pressure in high-throughput scenarios.
/// </para>
/// <para>
/// Arena buffers are allocated on the Pinned Object Heap (POH) via
/// <c>GC.AllocateUninitializedArray(pinned: true)</c>, avoiding the Large Object Heap
/// entirely. POH buffers are not subject to Gen0/1/2 collection or compaction, eliminating
/// the GC pressure that LOH-allocated buffers would cause during batch rotation churn.
/// Buffers are reclaimable by the GC once all references are dropped (e.g. pool eviction).
/// </para>
/// </remarks>
internal sealed class BatchArena
{
    // Reservoir-backed pool eliminates ConcurrentQueue node allocations. Its capacity is a
    // hard POH-retention bound.
    // It starts small; each RecordAccumulator raises it to its memory-bounded pool size.
    private static readonly BatchArenaPool s_pool = new(InitialPoolSize);
    // Memory tradeoff: pooling arenas retains POH memory for the pool's lifetime.
    // This is a static/process-wide pool shared across all RecordAccumulator instances.
    // POH buffers are reclaimable by the GC when evicted from the pool (references dropped).
    // Each pooled PartitionBatch retains a BatchArena, so the arena pool should be at least
    // as large as PartitionBatchPool.
    //
    // Pool size scales with BufferMemory/BatchSize to handle high batch churn rates
    // (e.g., 16KB batches create ~6,250 batches/sec at 100K msg/sec vs ~100 for 1MB batches).
    // The default (128) covers sustained load with default 256MB buffer and 1MB batches;
    // smaller batches ratchet up automatically via ComputePoolSize. ComputePoolSize also
    // bounds the retained bytes by BufferMemory and available memory, so small containers
    // get smaller pools.
    internal const int DefaultPoolSize = 128;
    // Capacity before any RecordAccumulator sizes the pool. The pool only ratchets up, so this
    // is the smallest memory-bounded pool size a producer can compute: a producer whose bound
    // is that small never retains more arenas than the bound allows.
    internal const int InitialPoolSize = RecordAccumulator.MinimumPoolSize;
    // Upper bound on pool size. Worst-case POH retention: MaxPoolSizeCap × arena capacity.
    // With 16KB batches (the smallest that triggers scaling): 512 × ~18KB ≈ 9MB.
    // With 256KB batches and 256MB buffer: 512 × ~280KB ≈ 140MB POH retention.
    // With 1MB batches: ComputePoolSize returns 128 (not 512), so 128 × ~1.1MB ≈ ~140MB.
    internal const int MaxPoolSizeCap = 512;
    internal const long MissRatchetThreshold = 128;
    private static int s_maxPoolSize = InitialPoolSize;
    // Ceiling for miss-driven growth: the largest memory-bounded pool size any live
    // RecordAccumulator requested. Misses never grow the pool past what the
    // producers' memory bounds allow.
    private static int s_missRatchetLimit = InitialPoolSize;
    // Byte ceiling on pooled arenas. Producers with different batch sizes share this pool, so
    // a count sized for small arenas could otherwise retain as many large ones.
    private static readonly RetainedByteBudget s_retainedBytes = new();
    // Limits requested by live producers. When the producer with the largest request is
    // disposed, the byte and miss limits fall back to the remaining producers' requests.
    // Before any producer registers, only the slot count bounds the pool (benchmarks and tests
    // use arenas without a producer). After the last producer is disposed, keep no arenas.
    private static readonly ArenaPoolLimits s_limits = new(
        idle: new ArenaPoolLimit(InitialPoolSize, InitialPoolSize, RetainedBytes: 0),
        drained: new ArenaPoolLimit(InitialPoolSize, InitialPoolSize, RetainedByteBudget.RetainNone));
    private static readonly Lock s_limitsApplyLock = new();
    // Byte limit most recently published by ApplyLimits (guarded by s_limitsApplyLock). A
    // reduction is judged against this, not against a registry snapshot taken outside the lock.
    private static long s_appliedRetainedBytes;
    // Changes each time a limit reduction releases the pooled arenas. A return that spans a
    // change may have reserved under the old limit, so it releases the pool again.
    private static int s_releaseEpoch;
    private static long s_drops;
    private static long s_lastRatchetMissCount;

    /// <summary>
    /// Registers a producer's arena pool limits. Dispose the result when the producer is disposed.
    /// </summary>
    /// <remarks>
    /// The effective limits are the largest requests among live producers. The slot count only
    /// ever increases (Reservoir capacity is fixed per pool), but the byte limit bounds retention
    /// whatever the slot count: when a disposal lowers it, the pooled arenas are released and
    /// later returns are held to the remaining producers' budget.
    /// </remarks>
    internal static ArenaPoolRegistration Register(ArenaPoolLimit limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit.PoolSize);
        ArenaPoolLimits.Registration registration = s_limits.Register(limit);
        try
        {
            ApplyLimits();
        }
        catch
        {
            // Applying can allocate (a larger Reservoir) under memory pressure. The caller never
            // receives a handle, so remove the request here or it would outlive the producer.
            if (s_limits.Unregister(registration))
            {
                try
                {
                    ApplyLimits();
                }
                catch { /* Keep the original failure; the next registration re-applies limits. */ }
            }

            throw;
        }

        return new ArenaPoolRegistration(registration);
    }

    private static void Unregister(ArenaPoolLimits.Registration registration)
    {
        if (s_limits.Unregister(registration))
        {
            ApplyLimits();
        }
    }

    private static void ApplyLimits()
    {
        lock (s_limitsApplyLock)
        {
            // Read under the apply lock so concurrent registrations publish the latest limits,
            // and compare with the limit this lock last published.
            ArenaPoolLimit current = s_limits.Current;
            long previousBytes = s_appliedRetainedBytes;
            s_appliedRetainedBytes = current.RetainedBytes;
            s_retainedBytes.SetLimit(current.RetainedBytes);
            Volatile.Write(ref s_missRatchetLimit, Math.Max(current.PoolSize, current.MissRatchetLimit));
            RaisePoolSize(current.PoolSize);

            if (current.RetainedBytes != previousBytes
                && ShouldReleasePooledArenas(previousBytes, current.RetainedBytes))
            {
                // Order matters for ReturnToPool: limit, then epoch, then release.
                Interlocked.Increment(ref s_releaseEpoch);
                if (s_retainedBytes.RetainedBytes > 0)
                {
                    s_pool.Clear();
                }
            }
        }
    }

    /// <summary>
    /// A 0 limit is unbounded, so only a finite limit at least as large as before keeps the
    /// pooled arenas. Otherwise (including <see cref="RetainedByteBudget.RetainNone"/>) they are
    /// released and producers re-rent within the new limit.
    /// </summary>
    internal static bool ShouldReleasePooledArenas(long previousLimit, long currentLimit)
    {
        return previousLimit == 0 || currentLimit == 0 || currentLimit < previousLimit;
    }

    /// <summary>A producer's registration with the arena pool limits.</summary>
    internal sealed class ArenaPoolRegistration(ArenaPoolLimits.Registration registration) : IDisposable
    {
        private int _disposed;

        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        internal ArenaPoolLimit Limit => registration.Limit;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Unregister(registration);
            }
        }
    }

    private static void RaisePoolSize(int newSize)
    {
        InterlockedHelper.RatchetUp(ref s_maxPoolSize, newSize);
        s_pool.RatchetMaxPoolSize(newSize);
    }

    /// <summary>
    /// Number of times <see cref="RentOrCreate(int)"/> found the pool empty and had to allocate a new arena.
    /// Use this to diagnose pool sizing — sustained misses under load indicate the pool is too small.
    /// </summary>
    internal static long Misses => s_pool.Misses;

    /// <summary>
    /// Number of arenas discarded because their buffer was oversized, the pool was full,
    /// or a capacity ratchet replaced the previous pool.
    /// </summary>
    internal static long Drops => Volatile.Read(ref s_drops);

    /// <summary>
    /// Current capacity of the process-wide arena pool.
    /// </summary>
    internal static int PoolCapacity => s_pool.MaxPoolSize;

    /// <summary>
    /// Largest size sustained misses may grow the process-wide arena pool to.
    /// </summary>
    internal static int MissRatchetLimit => Volatile.Read(ref s_missRatchetLimit);

    /// <summary>Bytes held by arenas in the process-wide pool.</summary>
    internal static long RetainedBytes => s_retainedBytes.RetainedBytes;

    /// <summary>Number of limit reductions that released the pooled arenas.</summary>
    internal static int ReleaseEpoch => Volatile.Read(ref s_releaseEpoch);

    /// <summary>
    /// Largest idle-arena byte budget among live producers; 0 before the first producer registers,
    /// <see cref="RetainedByteBudget.RetainNone"/> after the last one is disposed.
    /// </summary>
    internal static long RetainedByteLimit => s_retainedBytes.Limit;

    internal static int ComputeRatchetPoolSize(int currentSize, long missesSinceLastRatchet, int limit)
    {
        limit = Math.Min(limit, MaxPoolSizeCap);
        if (missesSinceLastRatchet < MissRatchetThreshold || currentSize >= limit)
        {
            return currentSize;
        }

        return Math.Min(limit, currentSize * 2);
    }

    private static void MaybeRatchetPoolSize(long missCount)
    {
        long previousThreshold = Volatile.Read(ref s_lastRatchetMissCount);
        long nextThreshold = previousThreshold + MissRatchetThreshold;
        if (missCount < nextThreshold)
        {
            return;
        }

        if (Interlocked.CompareExchange(
                ref s_lastRatchetMissCount,
                nextThreshold,
                previousThreshold) != previousThreshold)
        {
            return;
        }

        int currentSize = PoolCapacity;
        int newSize = ComputeRatchetPoolSize(currentSize, MissRatchetThreshold, MissRatchetLimit);
        if (newSize > currentSize)
        {
            RaisePoolSize(newSize);
        }
    }

    /// <summary>
    /// Pre-allocates arenas into the static pool to eliminate ramp-up allocation bursts.
    /// Call during producer initialization.
    /// </summary>
    /// <param name="count">Number of arenas to pre-allocate.</param>
    /// <param name="capacity">Buffer capacity for each arena.</param>
    internal static void PreWarm(int count, int capacity)
    {
        int missing = s_pool.TakePreWarmDeficit(Math.Min(count, Volatile.Read(ref s_maxPoolSize)));
        int created = 0;
        try
        {
            for (; created < missing; created++)
            {
                // Same protocol as ReturnToPool: a limit reduction between reserving and pooling
                // has already released the pool, so release again rather than keep this arena.
                int epoch = Volatile.Read(ref s_releaseEpoch);
                BatchArena? arena;
                try
                {
                    arena = s_retainedBytes.ReserveThenCreate(capacity, static capacity => new BatchArena(capacity));
                }
                catch (OutOfMemoryException)
                {
                    // Pre-warming is an optimization: a heap too full for another arena only means
                    // later batches allocate on demand (and back-pressure there).
                    return;
                }

                if (arena is null)
                {
                    return;
                }

                s_pool.Return(arena);
                if (Volatile.Read(ref s_releaseEpoch) != epoch)
                {
                    s_pool.Clear();
                    return;
                }
            }
        }
        finally
        {
            // An early stop gives back the arenas it did not pool, so a later producer retries them.
            s_pool.ReturnPreWarmDeficit(missing - created);
        }
    }

    private byte[] _buffer;
    private int _position;
    private int _maxPooledCapacity;

    /// <summary>
    /// Creates a new arena with the specified capacity.
    /// The arena does not grow - when full, the batch should be rotated.
    /// </summary>
    /// <param name="capacity">Buffer size. Pinned on the POH permanently (not from ArrayPool) to avoid LOH fragmentation and Gen2 GC pressure.</param>
    public BatchArena(int capacity)
        : this(capacity, capacity)
    {
    }

    internal BatchArena(int capacity, int maxPooledCapacity)
    {
        _buffer = GC.AllocateUninitializedArray<byte>(capacity, pinned: true);
        _position = 0;
        _maxPooledCapacity = maxPooledCapacity;
    }

    private BatchArena()
    {
        _buffer = [];
    }

    /// <summary>
    /// Rents an arena from the pool or creates a new one.
    /// Pooled arenas retain their POH buffers for the pool's lifetime - no ArrayPool rent/return overhead.
    /// </summary>
    public static BatchArena RentOrCreate(int capacity)
    {
        return RentOrCreate(capacity, capacity);
    }

    public static BatchArena RentOrCreate(int capacity, int maxPooledCapacity)
    {
        BatchArena arena = s_pool.Rent();
        // A pooled arena releases its reserved bytes; a newly created one has an empty buffer.
        s_retainedBytes.Release(arena._buffer.Length);
        arena.Reset(capacity, maxPooledCapacity);
        return arena;
    }

    /// <summary>
    /// <see cref="RentOrCreate(int, int)"/> for the cold arena swaps (an oversized first record,
    /// a split batch's normal arena), with the out-of-memory fallback: release the idle pooled
    /// arenas, retry once, then throw a <see cref="ProduceException"/> of kind
    /// <see cref="ProduceErrorKind.ArenaAllocationFailed"/> instead of a raw
    /// <see cref="OutOfMemoryException"/>. Batch rentals take the same fallback in
    /// RecordAccumulator.TryRentBatch, which keeps <see cref="RentOrCreate(int, int)"/> itself
    /// free of exception handling and test seams.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static BatchArena RentOrCreateWithFallback(int capacity, int maxPooledCapacity)
    {
        try
        {
            BeforeArenaSwapRentForTest?.Invoke(capacity);
            return RentOrCreate(capacity, maxPooledCapacity);
        }
        catch (OutOfMemoryException)
        {
            // Fall through to the single retry below.
        }

        ReleaseIdleArenasAfterOutOfMemory();
        try
        {
            BeforeArenaSwapRentForTest?.Invoke(capacity);
            return RentOrCreate(capacity, maxPooledCapacity);
        }
        catch (OutOfMemoryException ex)
        {
            throw CreateAllocationFailedException(capacity, ex);
        }
    }

    /// <summary>
    /// After an arena allocation threw <see cref="OutOfMemoryException"/>: the failed allocation
    /// already ran a full blocking GC, but pooled arenas are still referenced. Dropping them lets
    /// the retry's GC reclaim their pinned pages. Out-of-memory path only.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ReleaseIdleArenasAfterOutOfMemory()
    {
        s_pool.Clear();
        AfterReleasingIdleArenasForTest?.Invoke();
    }

    /// <summary>
    /// Returns an arena to the pool for reuse, or drops the reference for GC collection if the pool is full.
    /// The POH buffer is never returned to ArrayPool.
    /// </summary>
    public static void ReturnToPool(BatchArena arena)
    {
        arena._position = 0;

        int length = arena._buffer.Length;
        int epoch = Volatile.Read(ref s_releaseEpoch);
        if (length > arena._maxPooledCapacity || !s_retainedBytes.TryReserve(length))
        {
            arena._buffer = null!;
            Interlocked.Increment(ref s_drops);
            return;
        }

        // A full pool destroys the arena, which releases the reservation.
        s_pool.Return(arena);

        // A limit reduction publishes the new limit, bumps the epoch, then releases the pool.
        // If it ran while this return was between reserving and pooling, the arena may have
        // been reserved under the old limit and pooled after the release, so release again.
        if (Volatile.Read(ref s_releaseEpoch) != epoch)
        {
            s_pool.Clear();
        }
    }

    // Test seams, read only on the cold arena paths (swaps, growth, the retry after an
    // out-of-memory failure), never in RentOrCreate or per record. Batch-rental failures are
    // tested with real allocation failures instead.
    internal static Action<int>? BeforeArenaSwapRentForTest;
    internal static Action<int>? BeforeArenaGrowForTest;
    internal static Action? AfterReleasingIdleArenasForTest;

    /// <summary>
    /// Allocates the pinned buffer for a growing arena, with the same out-of-memory fallback as
    /// <see cref="RentOrCreateWithFallback"/>. Arena growth only.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] AllocateGrowthBuffer(int capacity)
    {
        try
        {
            BeforeArenaGrowForTest?.Invoke(capacity);
            return GC.AllocateUninitializedArray<byte>(capacity, pinned: true);
        }
        catch (OutOfMemoryException)
        {
            // Fall through to the single retry below.
        }

        ReleaseIdleArenasAfterOutOfMemory();
        try
        {
            BeforeArenaGrowForTest?.Invoke(capacity);
            return GC.AllocateUninitializedArray<byte>(capacity, pinned: true);
        }
        catch (OutOfMemoryException ex)
        {
            throw CreateAllocationFailedException(capacity, ex);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static ProduceException CreateAllocationFailedException(int capacity, OutOfMemoryException innerException)
    {
        string message =
            $"Batch arena allocation failed: could not allocate a {capacity}-byte producer batch arena " +
            $"because the GC heap is at its limit (GC heap limit / available memory: " +
            $"{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes} bytes, in use: {System.GC.GetTotalMemory(forceFullCollection: false)} bytes). " +
            $"Live batch arenas: {LiveArenaBudget.Shared.LiveBytes} bytes. Idle pooled arenas were released " +
            $"and the allocation retried. Consider reducing BatchSize, BufferMemory or the number of " +
            $"partitions written concurrently, or raising the container memory limit.";
        return new ProduceException(ProduceErrorKind.ArenaAllocationFailed, message, innerException);
    }

    // MaxPoolSize is the hard bound on retained POH buffers.
    private sealed class BatchArenaPool(int maxPoolSize)
        : ObjectPool<BatchArena>(maxPoolSize)
    {
        protected override BatchArena Create()
        {
            MaybeRatchetPoolSize(Misses);
            return new BatchArena();
        }

        protected override void Reset(BatchArena item)
        {
        }

        protected override void Destroy(BatchArena item)
        {
            s_retainedBytes.Release(item._buffer?.Length ?? 0);
            item._buffer = null!;
            Interlocked.Increment(ref s_drops);
        }
    }

    /// <summary>
    /// Resets the arena for reuse. Keeps the existing buffer if it's large enough,
    /// otherwise allocates a new permanent buffer.
    /// </summary>
    private void Reset(int capacity, int maxPooledCapacity)
    {
        _maxPooledCapacity = maxPooledCapacity;
        if (_buffer is not null && _buffer.Length >= capacity)
        {
            // Skip clearing — _position reset to 0 means stale bytes are never read,
            // and the next batch overwrites from position 0.
            _position = 0;
            return;
        }

        // Buffer too small (or null) - allocate a new permanent buffer.
        // The old buffer (if any) will be collected by GC.
        _buffer = GC.AllocateUninitializedArray<byte>(capacity, pinned: true);
        _position = 0;
    }

    internal int Capacity => _buffer.Length;

    internal void SetMaxPooledCapacity(int maxPooledCapacity)
    {
        _maxPooledCapacity = maxPooledCapacity;
    }

    internal void Grow(int capacity, int maxPooledCapacity)
    {
        if (capacity <= _buffer.Length)
        {
            _maxPooledCapacity = maxPooledCapacity;
            return;
        }

        int position = Volatile.Read(ref _position);
        byte[] expanded = AllocateGrowthBuffer(capacity);
        _buffer.AsSpan(0, position).CopyTo(expanded);
        _buffer = expanded;
        _maxPooledCapacity = maxPooledCapacity;
    }

    /// <summary>
    /// Gets the current position in the arena (total bytes used).
    /// Uses volatile read for thread-safe access.
    /// </summary>
    public int Position => Volatile.Read(ref _position);

    /// <summary>
    /// Gets the remaining capacity in the current buffer.
    /// Uses volatile read for thread-safe access.
    /// </summary>
    public int RemainingCapacity => _buffer.Length - Volatile.Read(ref _position);

    /// <summary>
    /// Tries to allocate space in the arena and returns a span for writing.
    /// Single-writer: the owning <see cref="PartitionBatch"/> only allocates while its
    /// partition lock is held (see <see cref="PartitionBatch.TryReserveAppendFromSpans"/>),
    /// so the position advance is a plain read-modify-write. The volatile store keeps the
    /// lock-free readers (<see cref="Position"/>, <see cref="RemainingCapacity"/>) coherent.
    /// </summary>
    /// <param name="size">Number of bytes needed.</param>
    /// <param name="span">Output span to write to.</param>
    /// <param name="offset">Output offset where the allocation starts.</param>
    /// <returns>True if allocation succeeded, false if arena is full.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAllocate(int size, out Span<byte> span, out int offset)
    {
        int currentPos = _position;
        int newPos = currentPos + size;

        if (newPos > _buffer.Length)
        {
            // Not enough space - don't grow, let caller rotate batch
            span = default;
            offset = 0;
            return false;
        }

        Volatile.Write(ref _position, newPos);
        offset = currentPos;
        span = _buffer.AsSpan(currentPos, size);
        return true;
    }

    /// <summary>
    /// Gets a read-only span for data at the specified offset and length.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> GetSpan(int offset, int length)
    {
        return _buffer.AsSpan(offset, length);
    }

    /// <summary>
    /// Gets read-only memory for data at the specified offset and length.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlyMemory<byte> GetMemory(int offset, int length)
    {
        return _buffer.AsMemory(offset, length);
    }

    /// <summary>
    /// Rewinds the last allocation if no later allocation has occurred.
    /// Used only while the owning partition lock is held to abandon a failed record encode,
    /// so like <see cref="TryAllocate"/> it is a plain single-writer read-modify-write.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryRewindLastAllocation(int offset, int length)
    {
        if (_position != offset + length)
        {
            return false;
        }

        Volatile.Write(ref _position, offset);
        return true;
    }

    /// <summary>
    /// Gets the underlying buffer for protocol encoding.
    /// </summary>
    public byte[] Buffer => _buffer;

    /// <summary>
    /// Releases the arena's buffer reference.
    /// Defensive nulling to prevent use-after-return — the arena is single-owner
    /// at this point so a plain write is sufficient (no atomic exchange needed).
    /// The buffer is permanently allocated (not from ArrayPool), so it is simply
    /// released for GC collection.
    /// </summary>
    public void Return()
    {
        _buffer = null!;
    }
}

/// <summary>
/// Lightweight reference to data within a BatchArena.
/// Replaces PooledMemory for arena-managed data, eliminating per-message allocations.
/// </summary>
internal readonly struct ArenaSlice
{
    public readonly int Offset;
    public readonly int Length;

    public ArenaSlice(int offset, int length)
    {
        Offset = offset;
        Length = length;
    }

    public bool IsEmpty => Length == 0;

    /// <summary>
    /// Gets the data from the specified arena.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> GetSpan(BatchArena arena)
    {
        return arena.GetSpan(Offset, Length);
    }
}

/// <summary>
/// Accumulates records into batches for efficient sending.
/// Provides backpressure through bounded channel capacity (similar to librdkafka's queue.buffering.max.messages).
/// Simple, reliable, and uses modern C# primitives.
/// </summary>
public sealed partial class RecordAccumulator : IAsyncDisposable
{
    private const int MaxConnectionScaleDiagnosticEvents = 256;
    private const int MaxBrokerBudgetDiagnosticSamples = 4096;
    private const int BrokerBudgetDiagnosticIntervalMs = 1_000;
    private const int MaxTrackedCoalesceWidth = 64;
    // Bounds stranded credit per open partition while amortizing the broker-wide admission
    // CAS across roughly 64 default-sized records.
    private const int MaximumAdmissionLeaseQuantumBytes = 64 * 1024;
    // ReadyBatch lifecycle (seal→send→response→cleanup) is longer than PartitionBatch
    // (create→fill→seal), so its pool needs proportionally more capacity.
    private const int ReadyBatchPoolSizeRatio = 2;
    internal const int ReadyBatchPoolSizeRatioForTest = ReadyBatchPoolSizeRatio;
    private const int DisposeAppendInProgressWaitMs = 5000;
    private static readonly long s_disposeAppendInProgressWaitTicks =
        (long)(DisposeAppendInProgressWaitMs * (Stopwatch.Frequency / 1000.0));

    private readonly ProducerOptions _options;
#if NET
    internal readonly Diagnostics.DekafMetrics.DeliveryTags BatchDeliveryTags;
#else
    internal string? ClientId => _options.ClientId;
#endif
    private readonly bool _serializeBatchesPerPartition;
    private readonly CompressionCodecRegistry? _compressionCodecs;

    /// <summary>
    /// Per-partition deques of sealed ReadyBatches, matching Java's
    /// ConcurrentMap&lt;TopicPartition, Deque&lt;ProducerBatch&gt;&gt;.
    /// Accessed by producer threads (AddLast under lock) and sender thread (drain).
    /// </summary>
    private readonly ConcurrentDictionary<TopicPartition, PartitionDeque> _partitionDeques = new();

    /// <summary>
    /// Per-broker logical-byte admission windows bounding latency under sustained overload.
    /// Populated lazily at the first append for a broker; entries are never removed
    /// (brokers are few and long-lived). Null-pattern: the registry is consulted only when
    /// <see cref="_unackedBudgetEnabled"/> is true.
    /// </summary>
    private readonly ConcurrentDictionary<int, BrokerUnackedByteBudget> _brokerUnackedBudgets = new();

    // Enumerated by the producer state gauges (DekafMetrics) from the metric-collection
    // thread; ConcurrentDictionary enumeration is lock-free and safe concurrently.
    internal IEnumerable<KeyValuePair<int, BrokerUnackedByteBudget>> BrokerUnackedBudgets => _brokerUnackedBudgets;
    private readonly Func<string, int, int>? _resolveLeaderId;
    private readonly bool _unackedBudgetEnabled;
    private readonly int _admissionLeaseQuantumBytes;

    // BufferMemory leasing on the single-lock append path (ReserveBufferLeaseUnderLock).
    private const int MaximumBufferLeaseBytes = 64 * 1024;
    private const int MinimumBufferLeaseShareDivisor = 16;

    // 1 once a chunk may have been granted since the last ReclaimBufferLeases scan (set before
    // the charge), so an append that queues for BufferMemory scans the open batches only when
    // one may hold a lease.
    private int _bufferLeasesMayBeOutstanding;

    /// <summary>
    /// Serializes mute reference acquisition and release with partition retirement.
    /// Never acquire a deque lock while holding this lock.
    /// </summary>
    private readonly System.Threading.Lock _partitionMuteLock = new();

    /// <summary>
    /// Per-broker drain index for fair round-robin partition ordering.
    /// Matches Java's nodesDrainIndex HashMap.
    /// </summary>
    private readonly Dictionary<int, int> _drainIndex = new();

    /// <summary>
    /// Signaled when new data is available for the sender loop to drain.
    /// Set by seal paths and reenqueue. Sender loop resets after wake.
    /// Zero-allocation after warmup (reuses timer, one-time shutdown registration).
    /// </summary>
    private readonly AsyncAutoResetSignal _wakeupSignal = new();

    /// <summary>
    /// Arms the periodic linger cadence when the first unsealed batch becomes active.
    /// </summary>
#if NET
    private readonly AsyncAutoResetSignal _lingerWakeupSignal = new(inlineTimeoutContinuations: true);
#else
    private readonly AsyncAutoResetSignal _lingerWakeupSignal = new();
#endif

    // Per-partition-affine append workers: each worker owns a channel and processes
    // appends for a subset of partitions (partition % workerCount). This reduces
    // contention on ConcurrentDictionary lookups when many threads fall through
    // to the slow (async) append path.
    // Workers are started lazily on first EnqueueAppend call to avoid creating
    // dedicated threads for fire-and-forget producers that never use the async path.
    private readonly Channel<AppendWorkItem>[] _appendWorkerChannels;
    private readonly int _appendWorkerCount;
    private volatile Task[]? _appendWorkerTasks;
    private CancellationToken _appendWorkerCancellationToken;
    private int _appendWorkersReady;
    private int _appendWorkersStarted;
    // Per-worker handoff sequences (#3386). A backpressured ProduceAsync returns once its record
    // is queued here, before it is appended, so FlushAsync waits until each worker has
    // processed the items queued before it looked (not until the queues drain). Strided so
    // workers do not share cache lines. Touched only on the handoff slow path and by flushes.
    private const int AppendWorkerSequenceStride = 16;
    private const int MaxAppendWorkers = 8; // AppendWorkerTargets holds one sequence per worker
    internal int AppendWorkerCountForTest => _appendWorkerCount;
    private readonly long[] _appendWorkerQueuedSequences;
    private readonly long[] _appendWorkerProcessedSequences;
    private int _appendWorkerFlushWaiters;

    private readonly PartitionBatchPool _batchPool;
    internal int BatchPoolMaxSizeForTest => _batchPool.MaxPoolSize;
    // Full-arena producers register their limits with the process-wide arena pool. Budget
    // rebalances replace the registration; the lock orders replacement against disposal.
    private BatchArena.ArenaPoolRegistration? _arenaPoolRegistration;
    private readonly Lock _arenaPoolRegistrationLock = new();
    private bool _arenaPoolReleased; // guarded by _arenaPoolRegistrationLock

    // Live batch-arena accounting (Full strategy only). Every batch rented for an append counts
    // its arena in _liveArenaBudget; one created while live arenas exceed the budget's allowance
    // also charges the arena against this producer's BufferMemory until the arena is released.
    // Both run once per batch, never per record. See LiveArenaBudget.
    private readonly bool _accountsLiveArenas;
    private LiveArenaBudget _liveArenaBudget = LiveArenaBudget.Shared;
    // BufferMemory bytes currently charged for arenas created over the allowance (diagnostics).
    private long _arenaChargedBytes;
    // BufferMemory filled after an arena allocation ran out of GC heap while batches were in
    // flight, so appends back-pressure until a pipeline batch exits and frees its arena.
    private long _arenaDebtBytes;
    private long _arenaAllocationFailures;
    // Arenas of this producer counted by ChargeLiveArena and not yet released (open, sealed,
    // in-flight and awaiting cleanup). Arena debt waits only while one exists: its release is
    // what frees memory, and it releases the debt.
    private long _liveArenaCount;
    // Set by the drain owner's own thread when its scan released the arena debt: the scan
    // suppresses inline drain requests (#2207), so the owner runs another pass instead.
    private bool _arenaDebtReleasedDuringDrainScan;
    // 1 while a deferred pending-append drain is queued (QueueDeferredPendingAppendDrain).
    private int _deferredPendingAppendDrainQueued;
    internal BatchArena.ArenaPoolRegistration? ArenaPoolRegistrationForTest => Volatile.Read(ref _arenaPoolRegistration);
    internal int BatchPoolRetentionLimitForTest => _batchPool.RetentionLimit;
    internal int ReadyBatchPoolMaxSizeForTest => _readyBatchPool.MaxPoolSize;
    internal int BatchPoolRetainedCountForTest => _batchPool.RetainedCount;
    internal void ResizeBatchStorageForTest()
    {
        ResizeBatchStorage();
    }
    internal ProducerOptions OptionsForTest => _options;
    private readonly ReadyBatchPool _readyBatchPool; // Pool for ReadyBatch objects to eliminate per-batch allocations
    private readonly CompressionRatioEstimator _compressionRatioEstimator = new();

    // O(1) counter for fast flush-check (is anything in-flight?).
    // The separate _inFlightBatches dictionary provides reference-tracking for orphan sweep.
    private long _inFlightBatchCount;

    // O(1) counter tracking the number of partition deques with an unsealed CurrentBatch.
    // Replaces O(n) enumeration of _partitionDeques in HasUnsealedBatches().
    // Incremented when pd.CurrentBatch is set to a new batch, decremented when set to null.
    private int _unsealedBatchCount;

    // Partitions whose rotation gate is set: a batch detached from the append path that has
    // not yet entered the in-flight list (or been dropped). Incremented before the detach
    // decrements _unsealedBatchCount and decremented after the batch is counted in flight, so
    // the flush fast path cannot miss a batch in that handover. Changes once per rotation.
    private int _rotatingPartitionCount;
    // TCS for async waiting - created on-demand, completed when counter reaches 0
    // Using TCS instead of ManualResetEventSlim avoids polling and ThreadPool starvation
    // Not volatile - use Volatile.Read/Interlocked for thread-safe access
    private TaskCompletionSource<bool>? _flushTcs;

    // Reference-tracking for in-flight batches using an intrusive doubly-linked list.
    // Eliminates ConcurrentDictionary.Node allocations that caused pathological Gen2 GC
    // promotion: each TryAdd created a ~48-byte Node that survived Gen0 during the batch's
    // network round-trip, got promoted to Gen2, then died after TryRemove — creating a
    // near 1:1 Gen0:Gen2 collection ratio in idempotent producer workloads.
    // The intrusive list embeds prev/next pointers directly in ReadyBatch, so tracking
    // is zero-allocation. SpinLock critical sections are ~5-10 instructions (pointer ops).
    // SpinLock is a mutable struct: a readonly field would make Enter/Exit run on defensive copies.
#pragma warning disable IDE0044
    private SpinLock _inFlightBatchLock = new(enableThreadOwnerTracking: false);
#pragma warning restore IDE0044
    private ReadyBatch? _inFlightBatchHead;
    private ReadyBatch? _inFlightBatchTail;
    // Entry sequence of the newest batch linked into the in-flight list. Written only under
    // _inFlightBatchLock; FlushAsync captures it as its checkpoint (#3386).
    private long _inFlightEntrySequence;
    // Smallest checkpoint a waiting flush is registered for, or long.MaxValue when none.
    // A batch exit that moves the list head past it wakes the flush waiters, so a flush
    // completes at its checkpoint instead of waiting for global quiescence.
    private long _flushCheckpointWakeSequence = long.MaxValue;
    private readonly object _deliveryDiagnosticsLock = new();
    private readonly List<ProducerConnectionScaleDiagnostic> _connectionScaleEvents = [];
    private readonly List<ProducerBrokerBudgetDiagnostic> _brokerBudgetSamples = [];
    private readonly long[]? _coalesceWidthCounts;
    private readonly ConcurrentDictionary<int, ProducerRequestDiagnosticCounters>? _brokerProduceRequestCounters;
    private long _produceRequestCount;
    private long _produceRequestDiagnosticsStartedAt;
    private long _nextBrokerBudgetDiagnosticTimestampMs;

    // Optimization: Track the oldest batch creation time to skip unnecessary enumeration.
    // With LingerMs=5ms and 1ms timer, we'd enumerate 5x per batch without this optimization.
    // By tracking the oldest batch, we can skip enumeration when no batch is old enough to flush.
    // Uses Stopwatch ticks for high-resolution timing. long.MaxValue means no batches exist.
    private long _oldestBatchCreatedTicks = long.MaxValue;

    // Track whether there are unsealed batches containing awaited produces (ProduceAsync).
    // These need short-linger checks regardless of LingerMs, so ExpireLingerAsync drains the
    // active linger queue when this counter is non-zero. Count is per batch, not per message.
    private int _pendingAwaitedProduceCount;

    // Non-zero while a ProduceAllAsync registration loop is appending. Bulk registrations
    // carry per-message completion sources but are awaited as an aggregate, not serially,
    // so the app-limited immediate-seal gate must not fire on their first message (#2510).
    // Incremented/decremented once per bulk call, never per message.
    private int _bulkProduceScopeCount;

    // Non-zero from BeginTransaction until the transaction's first append that the app-limited
    // gate would seal alone (#5071). At that append the caller may still be registering the
    // rest of a pipelined transaction, so that one record lingers instead. Set and cleared
    // once per transaction; read only when every other bypass condition already holds.
    private int _transactionStartBypassDeferred;

    // Records in sealed batches whose delivery has not yet completed. Unlike _inFlightBatchCount —
    // which is decremented in OnBatchExitsPipeline, AFTER CompleteSend has already resumed
    // the awaiting caller (so a serial awaited caller's next append races the sender's
    // bookkeeping and loses ~99% of the time) — this counter is decremented by the sender
    // immediately BEFORE completion sources fire, so that next append deterministically
    // observes zero. Read by the app-limited bypass gate (#2510) and by PendingRecordCount
    // (#4713); flush/dispose continue to key on _inFlightBatchCount. One Interlocked op per
    // batch, not per record.
    private long _undeliveredRecordCount;

    // Push-based notification queue for partitions with an unsealed CurrentBatch.
    // Linger drains this instead of scanning _partitionDeques every 1ms, making awaited-produce
    // checks O(active unsealed partitions) instead of O(all partitions ever touched).
    private readonly ConcurrentQueue<TopicPartition> _lingerPartitions = new();

    // Even when no batch sweep is active, odd while a sweep owns _flushLingerLock.
    // New batches compare the version observed before updating the deadline hint with the
    // version after queueing. A changed or odd version means the sweep may have missed the
    // batch, so the linger loop must be woken after the sweep raises the hint.
    private int _lingerSweepVersion;

    // Deferred batches are excluded from the oldest-batch hint. Reactivation must force
    // a sweep even when that hint describes a younger batch on another partition.
    private int _lingerReactivationPending;

    // Push-based notification queue for partitions with sealed batches ready to send.
    // Populated by append rotation, SealBatchesAsync, and Reenqueue when a batch
    // enters a partition deque. Drained by Ready() instead of scanning all _partitionDeques,
    // converting O(n_partitions) to O(n_ready_partitions) per sender cycle.
    // ConcurrentQueue is lock-free and safe for multi-producer (append workers, linger timer)
    // single-consumer (sender thread) usage.
    //
    // Duplicate entries for the same partition are harmless: Ready() dequeues and checks the
    // partition deque, so extra notifications for an already-drained partition are no-ops.
    // Muted partitions are dropped (not re-enqueued), and UnmutePartition re-enqueues only if
    // sealed batches exist.
    private readonly ConcurrentQueue<TopicPartition> _readyPartitions = new();

    // Sealed batches currently resident in partition deques (enqueued, not yet drained).
    // Maintained by PartitionDeque's add/remove methods so every entry/exit path is
    // counted by construction. Gates the lost-notification backstop and feeds the
    // buffer-timeout diagnostics. One Interlocked op per batch, not per message.
    private long _dispatchQueuedBatchCount;

    // Stopwatch timestamp of the first consecutive idle Ready() pass observed while
    // deque-resident batches existed; 0 when the last pass was not idle. Sender-thread
    // only. See RecoverStrandedSealedBatches.
    private long _dispatchIdleSinceTimestamp;

    // Sustained idle window (1.5 fallback ticks) before rescanning deques for batches
    // whose ready notification was lost. Time-based rather than pass-counted: wakeups
    // are signal-driven, so consecutive passes can be microseconds apart and would fire
    // the rescan during the ordinary seal→publish window.
    private static readonly long s_strandedBatchRescanIdleTicks = Stopwatch.Frequency * 150 / 1000;

    // Per-node partition tracking: populated by Ready() with the specific partitions it
    // consumed from _readyPartitions for each node. Used by DrainBatchesForOneNode to
    // re-enqueue only those specific partitions on leader migration (instead of the O(n)
    // full _partitionDeques scan that _needsFullPartitionScan previously triggered).
    // Single-threaded access: both Ready() and Drain() run on the sender thread.
    // Dictionary reused across cycles (cleared at start of Ready()). Lists are pooled
    // in _partitionListPool to avoid per-cycle allocations.
    // INVARIANT: Ready() and Drain() are called in strict Ready→Drain→Ready order on the sender
    // thread. Entries survive after Drain re-enqueues partitions and are only cleared by the next
    // Ready() call. Breaking this ordering could cause duplicate re-enqueues.
    private readonly Dictionary<int, List<TopicPartition>> _readyPartitionsPerNode = new();
    private readonly HashSet<TopicPartition> _readyPartitionDedup = new();
    private readonly Stack<List<TopicPartition>> _partitionListPool = new();

    // Coordination lock between FlushAsyncCore and ExpireLingerAsyncCore.
    // Ensures linger and flush don't both seal batches simultaneously,
    // which could cause ordering or double-seal issues.
    private readonly SemaphoreSlim _flushLingerLock = new(1, 1);

    private readonly ILogger _logger;
    private readonly Action<string, int>? _onBatchComplete;
    private readonly Action<string, int, int, int>? _onRecordAppended;

    private int _disposed;
    private int _closed;

    // Nonzero while a transaction abort settles its batches: every append commit point checks it
    // under the partition lock, next to _disposed, and rejects the record (see
    // CloseTransactionalAppends).
    private int _transactionalAppendsClosed;

    // See TransactionalAppendGeneration.
    private int _transactionalAppendGeneration;

    // Advanced by every PurgeOptions.Queue purge, after it publishes its exception. An append
    // worker item stamped with an older epoch was queued before the purge and is failed with
    // that exception instead of appended (#3723).
    private int _queuePurgeEpoch;
    private Exception? _queuePurgeException;

    /// <summary>
    /// Passed in place of a captured <see cref="TransactionalAppendGeneration"/> by a
    /// non-transactional produce: the append commit point skips the generation check.
    /// </summary>
    internal const int NoTransactionalGeneration = int.MinValue;

    internal Action? PurgeAppendWaitObservedForTest;
    internal Action? AfterLingerQueueSnapshotForTest;
    internal Action<TopicPartition>? AfterFlushPartitionVisitedForTest;
    internal Action<long>? AfterFlushCheckpointCapturedForTest;
    internal Action? BeforeFlushWaitsForRotationsForTest;
    internal Action? AfterFlushAppendWorkerBacklogCheckedForTest;
    internal Action? BeforeCompletedBatchEnqueueForTest;
    internal Action? BeforeCompletedBatchPublishForTest;
    internal Action? BeforeAppendWorkerAppendForTest;
    internal Action? AfterBatchCountedInFlightForTest;
    internal Action? BeforeAppendWorkerTasksPublishedForTest;
    internal Action? AfterTwoPhaseRotationCompletedForTest;
    internal Action? PurgePendingAppendsGuardHeldForTest;
    internal Action? BeforeFailUnpublishedCompletedBatchForTest;
    internal Action? AfterReservedAppendEncodedForTest;
    /// <summary>Runs on the drain owner after its scan reserved for at least one queued append
    /// and released the queue lock, before any claim (#3389).</summary>
    internal Action? AfterPendingAppendDrainReservationForTest;
    /// <summary>Runs on the drain owner under the queue lock after it moved the queued appends
    /// into its private snapshot, before any of them reserves.</summary>
    internal Action? AfterPendingAppendDrainSnapshotForTest;
    /// <summary>Runs inside a failed <see cref="TryReserveMemory"/> while its BufferMemory charge
    /// is still visible, before the rollback.</summary>
    internal Action? BeforeFailedReservationRollbackForTest;
    /// <summary>Runs under the partition lock right after a BufferMemory lease chunk was
    /// charged, before the batch takes it.</summary>
    internal Action? AfterBufferLeaseChunkReservedForTest;

    /// <summary>
    /// AppContext switch that enables test hooks placed on per-record paths (for example
    /// <see cref="AfterReservedAppendEncodedForTest"/>). The unit test assembly sets it from a
    /// module initializer; nothing else does.
    /// </summary>
    internal const string PerRecordTestHooksSwitchName = "Dekaf.Producer.RecordAccumulator.PerRecordTestHooks";

    // A static readonly bool is a JIT-time constant once the type is initialized, so a guarded
    // per-record hook call is removed entirely when the switch is off: production pays nothing.
    private static readonly bool s_perRecordTestHooks =
        AppContext.TryGetSwitch(PerRecordTestHooksSwitchName, out bool enabled) && enabled;

    /// <summary>
    /// True after CloseAsync has been called. Used by the sender loop to know
    /// when to exit after draining remaining batches.
    /// </summary>
    internal bool Closed => Volatile.Read(ref _closed) != 0;

    // Transaction support: ProducerId, ProducerEpoch, and transactional flag
    // Set by KafkaProducer.InitTransactionsAsync after successful InitProducerId.
    // Uses Volatile.Read/Write to ensure visibility across threads (written under lock,
    // read from append worker threads without synchronization — stale reads on ARM64 otherwise).
    private long _producerId = -1;
    private short _producerEpoch = -1;
    internal long ProducerId
    {
        get
        {
            return Volatile.Read(ref _producerId);
        }
        set
        {
            Volatile.Write(ref _producerId, value);
        }
    }
    internal short ProducerEpoch
    {
        get
        {
            return Volatile.Read(ref _producerEpoch);
        }
        set
        {
            Volatile.Write(ref _producerEpoch, value);
        }
    }
    private bool _isTransactional;
    internal bool IsTransactional
    {
        get
        {
            return Volatile.Read(ref _isTransactional);
        }
        set
        {
            Volatile.Write(ref _isTransactional, value);
        }
    }

    /// <summary>
    /// Transactional producers only (null otherwise): told about every batch of this accumulator
    /// that fails, on whichever path fails it (a produce error, the delivery timeout, a reroute
    /// with no leader, a local rejection, a purge or disposal), with the producer ID and epoch the
    /// batch was stamped with, the error code and the exception its records fail with. Invoked
    /// once per failed batch, before any of its records complete, so a caller resumed by the
    /// failure already sees the transaction state it causes (Java
    /// <c>TransactionManager.handleFailedBatch</c>). Returns false when the batch carries a producer
    /// identity the producer has since replaced, so the report was ignored. Failure paths only.
    /// </summary>
    internal Func<long, short, ErrorCode, Exception, bool>? OnTransactionalBatchFailed
    {
        get; set;
    }

    /// <summary>
    /// Transactional producers only (null otherwise): told about a record that an append worker
    /// could not append, with the generation its produce was admitted in, before the record
    /// completes. Failure path only.
    /// </summary>
    internal Action<Exception, int>? OnTransactionalAppendFailed
    {
        get; set;
    }

    /// <summary>
    /// Acknowledgement report (interceptors) for records that fail outside a BrokerSender,
    /// for example in a purge. Same arguments as the BrokerSender report. Only the path that
    /// completes a batch reports it, so each record is reported once. Failure paths only.
    /// </summary>
    internal Action<TopicPartition, long, DateTimeOffset, int, Exception?>? OnRecordsFailed
    {
        get; set;
    }

    /// <summary>
    /// Called by <see cref="ReadyBatch"/> as its records fail, before any completes; returns the
    /// exception they fail with. See <see cref="OnTransactionalBatchFailed"/>. The sender picks a
    /// fatal exception for a fence of the current producer identity, but an abort can replace that
    /// identity before this report, and the observer then ignores the batch. Its answer is taken
    /// under the same lock as the identity change, so it decides: an ignored batch fails its records
    /// with the non-fatal exception instead of telling the caller to close a usable producer.
    /// Failure paths only.
    /// </summary>
    internal Exception ReportBatchFailure(ReadyBatch batch, Exception exception)
    {
        // Every failure path reports here: a caller that sees the failure must not still see the
        // records as pending.
        MarkBatchDeliveryComplete(batch);

        if (OnTransactionalBatchFailed is not { } report || batch.RecordBatch is not { } recordBatch)
        {
            return exception;
        }

        try
        {
            ErrorCode errorCode = TransactionErrorClassifier.GetFailedBatchErrorCode(exception);
            if (!report(recordBatch.ProducerId, recordBatch.ProducerEpoch, errorCode, exception)
                && exception is FatalTransactionException fatal)
            {
                TopicPartition topicPartition = batch.TopicPartition;
                return TransactionErrorClassifier.CreateFailureForEarlierProducerEpoch(
                    errorCode, topicPartition.Topic, topicPartition.Partition, fatal.TransactionalId);
            }
        }
        catch (Exception reportEx)
        {
            LogBatchCleanupStepFailed(reportEx);
        }

        return exception;
    }

    // Per-partition sequence numbers for idempotent/transactional producing.
    // The broker requires monotonically increasing BaseSequence per partition.
    // Uses a mutable reference type so GetOrAdd returns the counter on the fast path
    // (lock-free hash lookup only), avoiding AddOrUpdate's per-call bucket locking.
    // During leader migration, two BrokerSender threads may access the same partition
    // concurrently, so Next is mutated via Interlocked.Add for atomicity.
    //
    // Reset operations use Interlocked.Exchange(ref Next, 0) instead of TryRemove
    // to avoid re-allocating ConcurrentDictionary internal Node objects (~48 bytes) and
    // counter instances per partition. Under epoch bump recovery, TryRemove
    // followed by GetOrAdd caused these mid-lived objects to survive Gen0, get promoted
    // to Gen2, then die — creating pathological Gen2 GC pressure in idempotent workloads.
    private readonly ConcurrentDictionary<TopicPartition, PartitionSequence> _sequenceNumbers = new();

    /// <summary>
    /// One partition's sequence counter plus the producer state under which it was last restarted
    /// at 0. The broker accepts the first batch of a new producer epoch on a partition only with
    /// sequence 0 (<c>ProducerAppendInfo.checkSequence</c>), so every partition restarts once per
    /// producer state, lazily, on the first batch stamped under that state once nothing sent
    /// before it is in flight (Java's <c>maybeUpdateProducerIdAndEpoch</c>); the stamp records
    /// which state the counter's sequences belong to. The fast path reads the stamp once and
    /// touches <see cref="Next"/> alone. Stamps are written by the restart decision, which takes
    /// no lock of its own: the send loops make it inside <see cref="RegisterWithNextSequence"/>,
    /// under the partition's inflight-tracker lock, which already serializes every claim of the
    /// partition across loops (a state the pruner removed refuses the claim before it runs, so two
    /// tracker states of one partition never claim concurrently). The standalone
    /// <see cref="GetAndIncrementSequence(TopicPartition, int, ProducerIdAndEpoch?, out bool)"/>
    /// is for single-threaded tests and benchmarks.
    /// </summary>
    private sealed class PartitionSequence
    {
        public int Next;

        /// <summary>
        /// The state under which <see cref="Next"/> was last restarted at 0, or null while the
        /// partition has never been restarted (its first batch under any state starts at 0).
        /// </summary>
        public ProducerIdAndEpoch? ResetState;
    }

    // The state the producer published last. Only this state may restart a partition: a send
    // loop that still holds the previous snapshot must not zero a counter that already hands
    // out sequences under the current one. Null for producers without epoch recovery. Written
    // under the producer's epoch-bump lock and read with Volatile.Read: a restart decided just
    // before a publication is ordered before it, as if the publication came a moment later,
    // and the partition then restarts again under the new state.
    private ProducerIdAndEpoch? _currentProducerState;

    // Returned by ClaimSequence when a restart must wait: never a valid sequence.
    private const int SequenceRestartPending = -1;

    /// <summary>
    /// Records <paramref name="state"/> as the state the producer now publishes to its send loops,
    /// without touching any counter: partitions restart under it lazily on their next send.
    /// </summary>
    internal void PublishProducerState(ProducerIdAndEpoch state)
    {
        Volatile.Write(ref _currentProducerState, state);
    }

    /// <summary>
    /// Gets the next base sequence number for a partition and increments by the record count,
    /// without any producer-state restart: for tests and benchmarks that need to manipulate a
    /// counter directly.
    /// </summary>
    internal int GetAndIncrementSequence(TopicPartition topicPartition, int recordCount)
    {
        return GetAndIncrementSequence(topicPartition, recordCount, null, out _);
    }

    /// <summary>
    /// Gets the next base sequence number for a partition and increments by the record count,
    /// restarting the counter at 0 first when <paramref name="state"/> is the producer's current
    /// state and the partition was last restarted under an older one (or never), without regard
    /// to batches in flight: for tests and benchmarks that drive a counter directly. The send loop
    /// claims sequences through <see cref="RegisterWithNextSequence"/>, which checks the partition's
    /// in-flight batches before a restart. Same fast path.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetAndIncrementSequence(
        TopicPartition topicPartition, int recordCount, ProducerIdAndEpoch? state, out bool restarted)
    {
        return ClaimSequence(
            _sequenceNumbers.GetOrAdd(topicPartition, static _ => new PartitionSequence()),
            recordCount, previousBaseSequence: -1, inflight: null, ref state, out restarted);
    }

    /// <summary>
    /// Claims the next base sequence of a partition for a batch and registers the batch in
    /// <paramref name="tracker"/>, both under the partition's tracker lock, and returns its entry
    /// (<see cref="InflightEntry.BaseSequence"/> is the claimed sequence).
    /// <para/>
    /// The broker requires sequence 0 from every partition it holds state for under a new epoch,
    /// so each partition restarts at 0 once per producer state, lazily, on the first batch stamped
    /// under that state (Java's <c>maybeUpdateProducerIdAndEpoch</c>, #3342). A restart must not
    /// overtake a batch of the previous state that the broker may still receive, or the new
    /// epoch's sequence 0 lands ahead of it and the partition is reordered (#3385). Every send loop
    /// claims and registers under the same lock, so the restart decision sees each such batch of
    /// any loop: a partition restarts only when <paramref name="state"/> is the current state and
    /// no in-flight batch comes before <paramref name="previousBaseSequence"/> (negative for a
    /// batch never sent: none at all).
    /// <para/>
    /// When <paramref name="state"/> is the current state but such a batch is still in flight, the
    /// restart must wait: nothing is claimed or registered and null comes back, so the caller holds
    /// the batch until that batch is answered. Continuing the previous epoch's counter instead
    /// would not order the batch behind it: the in-flight batch was registered by another send
    /// loop, so the two travel on different connections and the new leader could receive the
    /// later sequence first and reject it as out of order.
    /// <para/>
    /// A batch that was sent and definitively rejected restarts the partition ahead of its
    /// unanswered successors, which the broker cannot have appended after it. They are re-stamped
    /// behind the restart, so the restart fences the partition
    /// (<see cref="PartitionInflightTracker.FenceRestartLocked"/>): until each has been re-stamped
    /// or answered, a batch never sent is refused like a restart that must wait, and a re-stamped
    /// successor only claims once no earlier successor is still in flight.
    /// <para/>
    /// A caller whose snapshot is out of date, however many states ago, never restarts a partition:
    /// the counter keeps handing out sequences of the state it was last restarted under, and
    /// <paramref name="state"/> comes back as that state, which the batch must be stamped with (a
    /// sequence is only valid on the wire under the epoch its counter belongs to).
    /// <paramref name="restarted"/> reports a restart.
    /// <para/>
    /// Steady state (the counter already belongs to <paramref name="state"/>): one dictionary
    /// lookup, one reference compare and one atomic add, moved inside the lock registration
    /// already takes, plus one read of the partition's fence flag.
    /// </summary>
    internal InflightEntry? RegisterWithNextSequence(
        PartitionInflightTracker tracker,
        TopicPartition topicPartition,
        int recordCount,
        int previousBaseSequence,
        ref ProducerIdAndEpoch? state,
        out bool restarted)
    {
        var claim = new SequenceClaim(
            this,
            _sequenceNumbers.GetOrAdd(topicPartition, static _ => new PartitionSequence()),
            recordCount,
            previousBaseSequence,
            state);
        InflightEntry? entry = tracker.TryRegister(topicPartition, recordCount, ref claim);
        state = claim.State;
        restarted = claim.Restarted;
        return entry;
    }

    /// <summary>
    /// The claim <see cref="RegisterWithNextSequence"/> hands the tracker, run once under the
    /// partition's lock. A struct, so the registration is specialized for it and nothing is boxed.
    /// </summary>
    private struct SequenceClaim(
        RecordAccumulator accumulator,
        PartitionSequence sequence,
        int recordCount,
        int previousBaseSequence,
        ProducerIdAndEpoch? state) : IInflightSequenceClaim
    {
        public ProducerIdAndEpoch? State = state;
        public bool Restarted;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryClaim(PartitionState partition, out int baseSequence)
        {
            // The partition restarted ahead of batches of an earlier state still in flight: they
            // are re-stamped behind the restart, so nothing may claim a sequence ahead of them.
            if (partition.RestartFenced && PartitionInflightTracker.IsRestartFencedLocked(partition, previousBaseSequence))
            {
                baseSequence = SequenceRestartPending;
                return false;
            }

            baseSequence = accumulator.ClaimSequence(
                sequence, recordCount, previousBaseSequence, partition, ref State, out Restarted);
            return baseSequence != SequenceRestartPending;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ClaimSequence(
        PartitionSequence sequence,
        int recordCount,
        int previousBaseSequence,
        PartitionState? inflight,
        ref ProducerIdAndEpoch? state,
        out bool restarted)
    {
        if (state is not null && !ReferenceEquals(Volatile.Read(ref sequence.ResetState), state))
        {
            return ClaimSequenceUnderOtherState(sequence, recordCount, previousBaseSequence, inflight, ref state, out restarted);
        }

        restarted = false;
        return IncrementSequence(sequence, recordCount);
    }

    /// <summary>
    /// Sequences live in [0, int.MaxValue] and the one after int.MaxValue is 0 (Java's
    /// <c>DefaultRecordBatch.incrementSequence</c>). The counter itself runs through the whole
    /// 32-bit space and is reduced modulo 2^31 on the way out, which is the same sequence and
    /// needs no compare-and-swap loop. A partition reaches the end after 2^31 records under one
    /// epoch; without the wrap its base sequence went negative, which the broker rejects and
    /// the send loop reads as "not assigned yet". Interlocked: during a leader move two send
    /// loops can claim for the same partition, and the transactional reset zeroes it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int IncrementSequence(PartitionSequence sequence, int recordCount)
    {
        return unchecked(Interlocked.Add(ref sequence.Next, recordCount) - recordCount) & int.MaxValue;
    }

    /// <summary>
    /// The sequence <paramref name="offset"/> records after <paramref name="baseSequence"/>,
    /// wrapping to 0 after int.MaxValue.
    /// </summary>
    internal static int AdvanceSequence(int baseSequence, int offset)
    {
        return unchecked(baseSequence + offset) & int.MaxValue;
    }

    /// <summary>
    /// True when <paramref name="sequence"/> is <paramref name="other"/> or comes after it in the
    /// wrapping sequence space. Two sequences of one partition that are compared are never half
    /// the space apart, so the shorter way round decides.
    /// </summary>
    internal static bool IsSequenceAtOrAfter(int sequence, int other)
    {
        return (unchecked(sequence - other) & int.MaxValue) < (1 << 30);
    }

    /// <summary>
    /// True when the partition has assigned sequences before and its counter was last restarted
    /// under a state other than <paramref name="state"/>. A partition never assigned sequences is
    /// not stale: it has nothing on the wire and starts at 0 under whichever state it first sees.
    /// Does not create the counter.
    /// </summary>
    internal bool HasStaleSequenceState(TopicPartition topicPartition, ProducerIdAndEpoch state)
    {
        return _sequenceNumbers.TryGetValue(topicPartition, out PartitionSequence? sequence)
            && !ReferenceEquals(Volatile.Read(ref sequence.ResetState), state);
    }

    /// <summary>
    /// The counter belongs to a state other than <paramref name="state"/>. Restarts it under
    /// <paramref name="state"/> when that is the current state and nothing in
    /// <paramref name="inflight"/> (whose lock the caller holds, or null) comes before
    /// <paramref name="previousBaseSequence"/>, and returns <see cref="SequenceRestartPending"/>
    /// without claiming when the current state's restart must wait for such a batch. A caller with
    /// an outdated state gets the counter's next sequence and <paramref name="state"/> becomes the
    /// state the counter belongs to (see <see cref="RegisterWithNextSequence"/>). A counter that
    /// never belonged to any state is adopted by the first one to claim from it. Takes no lock:
    /// the caller serializes the partition's claims (the tracker lock), so no other claim comes
    /// between the decision and the sequence. Runs once per partition per state, and while a
    /// partition waits for its restart.
    /// </summary>
    private int ClaimSequenceUnderOtherState(
        PartitionSequence sequence,
        int recordCount,
        int previousBaseSequence,
        PartitionState? inflight,
        ref ProducerIdAndEpoch? state,
        out bool restarted)
    {
        ProducerIdAndEpoch? resetState = sequence.ResetState;
        restarted = false;
        if (ReferenceEquals(state, Volatile.Read(ref _currentProducerState)))
        {
            if (inflight is not null && PartitionInflightTracker.HasInflightBeforeLocked(inflight, previousBaseSequence))
            {
                return SequenceRestartPending;
            }

            Interlocked.Exchange(ref sequence.Next, 0);
            Volatile.Write(ref sequence.ResetState, state);
            restarted = true;

            // Whatever is still in flight comes after this batch (a rejected head restarting the
            // partition ahead of its unanswered successors). Those successors are rejected and
            // re-stamped behind it, so the partition is fenced until they have been: a fresh
            // batch claiming the next sequence first would reorder them (#3385).
            if (inflight is not null)
            {
                PartitionInflightTracker.FenceRestartLocked(inflight);
            }
        }
        else if (resetState is not null)
        {
            state = resetState;
        }
        else
        {
            Volatile.Write(ref sequence.ResetState, state);
        }

        return IncrementSequence(sequence, recordCount);
    }

    /// <summary>
    /// Resets all sequence numbers. Called after InitTransactionsAsync when epoch changes; the
    /// transactional producer runs no epoch recovery, so no producer state is recorded.
    /// Resets values in place rather than clearing the dictionary to avoid re-allocating
    /// ConcurrentDictionary Node and counter objects when sequences are next assigned.
    /// O(n) over tracked partitions; acceptable for this recovery path since n is bounded
    /// by the partition count the producer writes to.
    /// </summary>
    /// <remarks>
    /// The dictionary is intentionally append-only — entries are never removed, only zeroed.
    /// This avoids Node/counter churn that causes Gen2 GC pressure under high throughput.
    /// </remarks>
    internal void ResetSequenceNumbers()
    {
        ResetSequenceNumbers(null);
    }

    /// <summary>
    /// Restarts every partition's sequences. With a <paramref name="state"/> (the producer ID was
    /// replaced) this only publishes it, exactly like <see cref="PublishProducerState"/>: each
    /// partition restarts at 0 lazily, on its first send under the new ID. Zeroing and stamping
    /// the counters here would make every partition look already restarted, so the send loop
    /// could neither hold a partition's first batch under the new ID behind a request still
    /// pending under the old one (reorder if that request is retried), nor let a retry whose
    /// outcome is unknown keep the old ID's stamp the broker can still deduplicate. Without a
    /// state (transactional producers, which run no epoch recovery) every counter is zeroed now.
    /// </summary>
    internal void ResetSequenceNumbers(ProducerIdAndEpoch? state)
    {
        if (state is not null)
        {
            PublishProducerState(state);
            return;
        }

        // Transactional producers claim without a state, so their claims never write a stamp:
        // nothing here races a restart decision.
        foreach (KeyValuePair<TopicPartition, PartitionSequence> kvp in _sequenceNumbers)
        {
            PartitionSequence sequence = kvp.Value;
            Interlocked.Exchange(ref sequence.Next, 0);
            Volatile.Write(ref sequence.ResetState, null);
        }
    }

    // Buffer memory tracking for backpressure.
    // Stored as long so Volatile.Read/Interlocked.Exchange apply; always holds a non-negative value.
    private long _maxBufferMemory;
    // Updated by every appending thread (once per lease chunk on the single-lock path) and by
    // every release; padded so those writes do not invalidate the read-mostly fields around it.
    private PaddedInt64 _bufferedBytes;
    // ProducerOptions.MaxBufferedRecords: 0 disables the record-count limit, and then
    // _bufferedRecords is never touched. Fixed for the accumulator's lifetime, so every record
    // reserved while it is enabled is released while it is enabled.
    private readonly int _maxBufferedRecords;
    // Records reserved alongside their BufferMemory bytes (appended, or about to be) and not yet
    // delivered or failed. Only maintained when _maxBufferedRecords is non-zero.
    private long _bufferedRecords;
    // Adaptive connection scaling: counts slow-path entries in ReserveMemoryAsync
    private long _bufferPressureEvents;
    // Dynamic pool ratchet: last pressure snapshot when pool was ratcheted.
    // When pressure accumulates beyond the threshold, the ProducerDataPool bucket
    // capacity is ratcheted up to match the workload's actual cold-path depth.
    private long _lastPoolRatchetPressure;
    private readonly CancellationTokenSource _disposalCts = new();
    internal CancellationToken DisposalToken => _disposalCts.Token;
    // Broadcast signal for buffer space waiters. When buffer space is freed, the current
    // TCS is completed (waking ALL waiters simultaneously), then swapped for a fresh one.
    // This eliminates the serial convoy problem of SemaphoreSlim(0,1) where N waiters
    // must wake one-at-a-time in a chain: waiter1 -> CAS -> wake waiter2 -> CAS -> ...
    // With broadcast, all N waiters wake, attempt CAS concurrently, and losers immediately
    // re-enter the wait loop — O(1) wake latency instead of O(N).
    // The TCS allocation per signal is acceptable: it only fires on the backpressure slow
    // path (buffer full), not per-message, and is guarded by a waiter count.
    private volatile TaskCompletionSource _bufferSpaceSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _bufferSpaceWaiters; // Number of threads waiting on _bufferSpaceSignal

    // Pooled slow path: replaces async state machine allocation with a pooled IValueTaskSource<bool>.
    // When TryReserveMemory fails, PendingAppend instances are enqueued here and drained by ReleaseMemory.
    private readonly PendingAppendPool _pendingAppendPool;
    private readonly ConcurrentQueue<QueuedPendingAppend> _pendingAppends = new();
    private readonly object _pendingAppendQueueLock = new();
    private readonly HashSet<TopicPartition> _blockedPendingPartitions = [];
    private readonly List<QueuedPendingAppend> _pendingAppendScan = [];
    private readonly List<DrainablePendingAppend> _drainablePendingAppends = [];
    // Fail outside the queue lock: cancellation-registration disposal can wait for a callback
    // that takes that lock. Allocate this scratch list only on an oversized-record failure.
    private List<(QueuedPendingAppend Entry, ProduceException Exception)>? _oversizedPendingAppends;
    // Drained appends sent back to the head of the queue because a batch arena could not be
    // allocated (out-of-memory path). Owned by the drain guard; created on first use.
    private List<QueuedPendingAppend>? _arenaWaitRequeue;
    private int _draining; // CAS guard for DrainPendingAppends
    private long _pendingAppendDrainRequestVersion;
    private long _pendingAppendDrainEntryCount;

    // Cumulative scan passes across all drain invocations. With self-requests suppressed,
    // growth is bounded by real drain requests; runaway growth is the livelock signature
    // (#2207). Exposed for tests via PendingAppendDrainPassCountForTest.
    private long _pendingAppendDrainPassCount;

    // True while the current thread is the active DrainPendingAppends owner running its
    // scan. Makes re-entrant self-requests no-ops — see the guard at the top of
    // DrainPendingAppends (#2207).
    [ThreadStatic]
    private static bool s_threadInPendingAppendDrainScan;

    private readonly record struct AdmissionReservation(
        PartitionDeque? Deque,
        BrokerUnackedByteBudget? Budget,
        long Generation,
        int Bytes)
    {
        internal bool HasBrokerReservation => Budget is not null && Bytes > 0;
        internal bool HasAdmissionSlot => Deque is not null;
    }

    /// <summary>
    /// A queued slow-path append and the <see cref="PendingAppend.Generation"/> it was enqueued
    /// for. A failed operation stays in the queue until the next scan while its pooled instance
    /// can already be serving a later rental, so the generation tells a stale entry apart from
    /// the live one (#3389).
    /// </summary>
    internal readonly record struct QueuedPendingAppend(PendingAppend Operation, int Generation);

    /// <summary>
    /// An operation the drain reserved for under the queue lock and claims afterwards.
    /// <paramref name="Generation"/> and <paramref name="ReservedBytes"/> are captured at
    /// reservation so a rental that completed and was reused before the claim is neither claimed
    /// nor refunded with the new rental's size (#3389).
    /// </summary>
    private readonly record struct DrainablePendingAppend(
        PendingAppend Operation,
        int Generation,
        int ReservedBytes,
        PartitionDeque Deque,
        AdmissionReservation AdmissionReservation);

    /// <summary>
    /// Per-partition state matching Java's Deque&lt;ProducerBatch&gt; design.
    /// The deque holds sealed ReadyBatches waiting to be drained by the sender loop.
    /// CurrentBatch is the unsealed batch accepting new records.
    /// Thread-safety: all access to Deque and CurrentBatch must be under Lock.
    /// Uses a ring-buffer backing array instead of LinkedList to eliminate per-batch
    /// LinkedListNode and HashSet allocations. Typical deques hold 1-3 batches.
    /// </summary>
    private sealed class PartitionDeque(TopicPartition topicPartition, RecordAccumulator owner)
    {
        private ReadyBatch?[] _items = new ReadyBatch?[4];
        private int _head;
        private int _count;

        public readonly string Topic = topicPartition.Topic;
        public readonly int Partition = topicPartition.Partition;
        public readonly RecordAccumulator Owner = owner;

        /// <summary>
        /// Conservative fixed ProduceRequest body size for a single-batch request to this
        /// topic — a pure function of (TransactionalId, Topic), computed once per deque so
        /// the per-record MaxRequestSize guard is a field read.
        /// </summary>
        public readonly int SingleBatchRequestFixedSize =
            ProduceRequestSizeCalculator.GetConservativeSingleBatchFixedSize(
                owner._options.TransactionalId,
                topicPartition.Topic);

        /// <summary>
        /// Mute reference count — a muted partition is skipped by Ready() and Drain(), and
        /// LingerMs == 0 appends keep its partial batch open. Independent BrokerSenders and
        /// crash-recovery barriers may overlap for the same partition, hence a count rather
        /// than a flag. Updates are serialized by <see cref="_partitionMuteLock"/>; readers
        /// perform a lock-free volatile read.
        /// </summary>
        public int MuteCount;

        // Fences new cache hits and slow-path registrations while retirement checks for
        // a racing reference. Once removed from the dictionary a deque stays retired.
        public int Retired;
        public bool IdleAtLastSweep;

        /// <summary>Per-partition lock for deque access (matches Java's synchronized(deque)).
        /// SpinLock avoids kernel transitions for the brief critical sections in append/drain paths.</summary>
        public SpinLock Lock = new(enableThreadOwnerTracking: false);

        /// <summary>Current unsealed batch accepting new records. Null if no active batch.</summary>
        public PartitionBatch? CurrentBatch;

        /// <summary>1 when this partition has an entry in the linger notification queue.</summary>
        public int LingerQueued;

        /// <summary>
        /// 1 when an expired partial batch is parked behind a muted or in-flight predecessor.
        /// The predecessor's exit reactivates linger instead of polling the partition.
        /// </summary>
        public int LingerDeferred;

        /// <summary>
        /// True while a thread has detached CurrentBatch and is completing it outside Lock.
        /// Appenders wait for the ready batch to be enqueued before creating or rotating another batch.
        /// </summary>
        public bool RotationInProgress;

        /// <summary>
        /// Records and encoded bytes of the batch a rotation has detached and not yet enqueued, so
        /// the pending record count does not miss it in between. Zero otherwise. Written by the
        /// rotation owner, once or twice per batch.
        /// </summary>
        public int RotatingRecordCount;
        public int RotatingBytes;

        /// <summary>
        /// True while a thread has reserved space in CurrentBatch and is encoding record bytes outside Lock.
        /// Appenders and linger sealing wait until the reserved record metadata is committed.
        /// </summary>
        public bool AppendInProgress;

        /// <summary>
        /// One two-phase append owns the admission-to-commit handoff. This keeps the current batch
        /// stable while the gate decides whether the append needs a new batch lease. The
        /// single-lock fast path (<see cref="TryAppendFromSpansSingleLock"/>) decides and commits
        /// under one lock hold, so it never takes the slot; it only refuses to run while a
        /// two-phase appender holds it.
        /// </summary>
        public int AdmissionInProgress;

        public int SlowPathAppendCount;

        /// <summary>
        /// Items for this partition in its append-worker channel, including the one the worker is
        /// processing. While nonzero, other produce paths queue their backpressured appends behind
        /// the worker instead of straight into the pending queue, so call order is kept (#3784).
        /// </summary>
        public int AppendWorkerItemCount;

        /// <summary>
        /// Bytes in sealed or in-flight batches for this partition. Access atomically because
        /// append and sender threads update it concurrently.
        /// </summary>
        public PaddedInt64 QueueBytes;

        /// <summary>
        /// Set when this partition cannot reserve more broker-window bytes. The linger loop
        /// seals the current batch immediately so already-admitted data can reach the wire.
        /// </summary>
        public int AdmissionFlushRequested;

        /// <summary>
        /// Broker-scoped ownership for <see cref="AdmissionFlushRequested"/>. Kept through
        /// rotation so another blocked partition cannot force a second partial batch before
        /// this one becomes sendable.
        /// </summary>
        public BrokerUnackedByteBudget? AdmissionFlushBudget;
        public long AdmissionFlushClaim;

        /// <summary>
        /// Broker budget used by the append admission gate. Refreshed at batch seal/routing
        /// boundaries and whenever the cached budget reports pressure.
        /// </summary>
        public BrokerUnackedByteBudget? AdmissionBudget;
        public int AdmissionBudgetInitialized;

        /// <summary>Number of batches in the deque.</summary>
        public int Count => _count;

        private const int MinCapacity = 4;

        /// <summary>Remove and return the first batch (oldest). Returns null if empty.</summary>
        public ReadyBatch? PollFirst()
        {
            if (_count == 0)
            {
                return null;
            }

            ReadyBatch item = _items[_head]!;
            _items[_head] = null;
            _head = (_head + 1) % _items.Length;
            _count--;
            Interlocked.Decrement(ref Owner._dispatchQueuedBatchCount);

            // Shrink if utilization drops below 25% and array is above minimum capacity.
            // Prevents sticky peak allocation from temporary bursts (e.g., network partition).
            if (_items.Length > MinCapacity && _count <= _items.Length / 4)
            {
                Shrink();
            }

            return item;
        }

        /// <summary>Return the first batch without removing. Returns null if empty.</summary>
        public ReadyBatch? PeekFirst()
        {
            return _count == 0 ? null : _items[_head];
        }

        /// <summary>Add to back of deque (normal seal path).</summary>
        public void AddLast(ReadyBatch batch)
        {
            EnsureCapacity();
            _items[(_head + _count) % _items.Length] = batch;
            _count++;
            Interlocked.Increment(ref Owner._dispatchQueuedBatchCount);
        }

        /// <summary>Add to front of deque (retry/reenqueue — Java's addFirst).</summary>
        public void AddFirst(ReadyBatch batch)
        {
            EnsureCapacity();
            _head = (_head - 1 + _items.Length) % _items.Length;
            _items[_head] = batch;
            _count++;
            Interlocked.Increment(ref Owner._dispatchQueuedBatchCount);
        }

        /// <summary>Whether the deque contains the specified batch. O(n) linear scan.
        /// Only used in diagnostic/orphan-sweep paths, not hot append/drain.</summary>
        public bool Contains(ReadyBatch batch)
        {
            for (int i = 0; i < _count; i++)
            {
                if (ReferenceEquals(_items[(_head + i) % _items.Length], batch))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Removes the batch, keeping the order of the others. O(n), failure paths only.</summary>
        public bool Remove(ReadyBatch batch)
        {
            for (int i = 0; i < _count; i++)
            {
                if (!ReferenceEquals(_items[(_head + i) % _items.Length], batch))
                {
                    continue;
                }

                // Move the batches before it back by one, so that the freed slot is the first one.
                for (int j = i; j > 0; j--)
                {
                    _items[(_head + j) % _items.Length] = _items[(_head + j - 1) % _items.Length];
                }

                _items[_head] = batch;
                PollFirst();
                return true;
            }

            return false;
        }

        /// <summary>
        /// Insert a batch in ascending sequence order for idempotent reenqueue.
        /// Walks to the first position that is unsequenced (&lt; 0) or &gt;= batch's sequence,
        /// then inserts before it to maintain ascending sequence order.
        /// </summary>
        public void InsertInSequenceOrder(ReadyBatch batch)
        {
            if (batch.RecordBatch.BaseSequence < 0)
            {
                AddFirst(batch);
                return;
            }

            // Find insertion position
            int insertAt = _count;
            for (int i = 0; i < _count; i++)
            {
                ReadyBatch existing = _items[(_head + i) % _items.Length]!;
                if (existing.RecordBatch.BaseSequence < 0 ||
                    IsSequenceAtOrAfter(existing.RecordBatch.BaseSequence, batch.RecordBatch.BaseSequence))
                {
                    insertAt = i;
                    break;
                }
            }

            if (insertAt == _count)
            {
                AddLast(batch);
                return;
            }

            // Shift elements right to make room at insertAt.
            // O(n) shift is acceptable — this path is only taken on idempotent retry reenqueue,
            // and typical deque depth is 1-3 batches.
            EnsureCapacity();
            for (int i = _count; i > insertAt; i--)
            {
                _items[(_head + i) % _items.Length] = _items[(_head + i - 1) % _items.Length];
            }

            _items[(_head + insertAt) % _items.Length] = batch;
            _count++;
            Interlocked.Increment(ref Owner._dispatchQueuedBatchCount);
        }

        private void EnsureCapacity()
        {
            if (_count < _items.Length)
            {
                return;
            }

            var newItems = new ReadyBatch?[_items.Length * 2];
            for (int i = 0; i < _count; i++)
            {
                newItems[i] = _items[(_head + i) % _items.Length];
            }

            _items = newItems;
            _head = 0;
        }

        private void Shrink()
        {
            int newCapacity = Math.Max(MinCapacity, _items.Length / 2);
            if (newCapacity >= _items.Length)
            {
                return;
            }

            var newItems = new ReadyBatch?[newCapacity];
            for (int i = 0; i < _count; i++)
            {
                newItems[i] = _items[(_head + i) % _items.Length];
            }

            _items = newItems;
            _head = 0;
        }
    }

    // Only the linger maintenance loop runs this sweep. Two empty observations keep
    // recently used deques warm without reading a clock on the append path.
    internal async ValueTask SweepIdlePartitionDequesAsync(CancellationToken cancellationToken)
    {
        if (!_lingerPartitions.IsEmpty)
        {
            // Normal expiry skips this queue while idle or before the next deadline.
            // Drain stale topic names, requeueing live batches under the usual linger rules.
            await SealBatchesAsync(sealAll: false, cancellationToken).ConfigureAwait(false);
        }

        foreach (KeyValuePair<TopicPartition, PartitionDeque> entry in _partitionDeques)
        {
            PartitionDeque pd = entry.Value;
            using var guard = new SpinLockGuard(ref pd.Lock);
            if (pd.CurrentBatch is not null || pd.Count != 0 || pd.RotationInProgress || pd.AppendInProgress
                || Volatile.Read(ref pd.QueueBytes.Value) != 0 || Volatile.Read(ref pd.AdmissionInProgress) != 0
                || Volatile.Read(ref pd.LingerQueued) != 0)
            {
                pd.IdleAtLastSweep = false;
                continue;
            }

            lock (_partitionMuteLock)
            {
                if (IsMuted(pd) || Volatile.Read(ref pd.SlowPathAppendCount) != 0
                    || Volatile.Read(ref pd.AppendWorkerItemCount) != 0)
                {
                    pd.IdleAtLastSweep = false;
                    continue;
                }

                if (!pd.IdleAtLastSweep)
                {
                    pd.IdleAtLastSweep = true;
                    continue;
                }

                // Pair this full fence with the registering worker's increment-then-check.
                // Either its reference is visible here or it observes retirement and retries.
                Interlocked.Exchange(ref pd.Retired, 1);
                if (Volatile.Read(ref pd.SlowPathAppendCount) != 0 || Volatile.Read(ref pd.AppendWorkerItemCount) != 0)
                {
                    Volatile.Write(ref pd.Retired, 0);
                    pd.IdleAtLastSweep = false;
                    continue;
                }

                _partitionDeques.TryRemove(entry);
                Interlocked.CompareExchange(ref _partitionDequeCache[GetDequeCacheIndex(pd.Topic, pd.Partition)], null, pd);
            }
        }
    }

    private SpinLockGuard EnterLiveDequeLock(ref PartitionDeque pd)
    {
        while (true)
        {
            var guard = new SpinLockGuard(ref pd.Lock);
            if (pd.Retired == 0)
            {
                return guard;
            }

            guard.Dispose();
            pd = GetOrCreateDeque(pd.Topic, pd.Partition);
        }
    }

    private PartitionDeque GetOrCreateDeque(TopicPartition tp)
    {
        return _partitionDeques.GetOrAdd(tp, static (key, owner) => new PartitionDeque(key, owner), this);
    }

    /// <summary>
    /// Drains the push-based notification queue to find partitions with sendable data.
    /// Populates the caller-provided readyNodes set with broker IDs that have at least one
    /// partition whose head batch is sendable (sealed by append overflow, linger expiry, or flush).
    /// Only called from the sender thread.
    ///
    /// Complexity is O(n_ready_partitions) instead of O(n_all_partitions) because only partitions
    /// that had a batch sealed or reenqueued are in the notification queue.
    /// </summary>
    internal (int NextCheckDelayMs, bool UnknownLeadersExist) Ready(
        MetadataManager metadataManager, HashSet<int> readyNodes, HashSet<string>? missingLeaderTopics = null)
    {
        bool unknownLeadersExist = false;
        long nowTimestamp = Stopwatch.GetTimestamp();

        // Return all per-node partition lists to the pool and clear the mapping.
        // This runs once per sender cycle (not per message) so the iteration is acceptable.
        foreach ((_, List<TopicPartition>? list) in _readyPartitionsPerNode)
        {
            list.Clear();
            _partitionListPool.Push(list);
        }

        _readyPartitionsPerNode.Clear();
        _readyPartitionDedup.Clear();

        // Snapshot the current queue length to avoid infinite loop: partitions that need
        // re-enqueue (backoff, unknown leader) are added back during the loop, but we only
        // process items that were present at the start of this call.
        int count = _readyPartitions.Count;

        for (int i = 0; i < count; i++)
        {
            bool dequeued = _readyPartitions.TryDequeue(out TopicPartition tp);
            Debug.Assert(dequeued, "TryDequeue failed despite being the sole consumer of _readyPartitions");

            PartitionDeque? pd = _partitionDeques.GetValueOrDefault(tp);
            if (pd is null)
            {
                continue;
            }

            if (IsMuted(pd))
            {
                // Drop the notification; UnmutePartition() will re-enqueue if the
                // partition still has sealed batches. This avoids unbounded queue
                // growth while a partition stays muted across many sender cycles.
                continue;
            }

            ReadyBatch? head;
            {
                using var guard = new SpinLockGuard(ref pd.Lock);
                head = pd.PeekFirst();
            }

            if (head is null)
            {
                continue;
            }

            // Check retry backoff
            if (head.IsRetry && head.RetryNotBefore > 0)
            {
                long backoffRemaining = head.RetryNotBefore - nowTimestamp;
                if (backoffRemaining > 0)
                {
                    int backoffMs = (int)(backoffRemaining * 1000 / Stopwatch.Frequency);

                    // Defer re-enqueue until backoff expires to avoid per-cycle churn.
                    // The timer fires once, re-enqueues the partition, and wakes the sender.
                    // One Task.Delay allocation per retry batch (not per message) is acceptable.
                    DeferReenqueue(tp, backoffMs);
                    continue;
                }
            }

            // Find leader for this partition
            BrokerNode? leader = metadataManager.TryGetCachedPartitionLeader(tp.Topic, tp.Partition);
            if (leader is null)
            {
                // No BrokerSender owns this batch, so its delivery deadline is enforced here.
                if (IsDeliveryExpired(head, nowTimestamp)
                    && !FailExpiredUnknownLeaderBatches(metadataManager, pd, nowTimestamp))
                {
                    continue;
                }

                // Sealed batch exists but leader is unknown (e.g., after partition expansion).
                // Signal the sender to trigger a metadata refresh, matching Java's
                // RecordAccumulator.ready() unknownLeadersExist behavior.
                unknownLeadersExist = true;
                if (missingLeaderTopics is not null && metadataManager.Metadata.GetTopic(tp.Topic) is null)
                {
                    missingLeaderTopics.Add(tp.Topic);
                }

                // Re-enqueue so the sender loop retries after metadata refresh.
                _readyPartitions.Enqueue(tp);
                continue;
            }

            // Pre-serialization runs on a worker after seal. If a stale or early
            // notification arrives first, preserve it so the fallback sender tick can
            // retry without relying solely on the worker's completion publish.
            if (!head.IsPreSerialized)
            {
                _readyPartitions.Enqueue(tp);
                continue;
            }

            // Sealed batches in the deque are always sendable. The linger/micro-linger
            // timer already determined readiness when it sealed the batch, so re-checking
            // linger here would double-count the wait (e.g., a batch sealed by micro-linger
            // after 1ms would wait another 5000ms with lingerMs=5000).
            // Only retry backoff (handled above) can delay a sealed batch.
            readyNodes.Add(leader.NodeId);

            // Track which partitions Ready() consumed for each node so Drain can
            // re-enqueue only these specific partitions on leader migration, avoiding
            // the O(n) full _partitionDeques scan (#577).
            if (!_readyPartitionsPerNode.TryGetValue(leader.NodeId, out List<TopicPartition>? nodePartitions))
            {
                // Count check is load-bearing: Stack<T>.Pop() throws on empty stack.
                nodePartitions = _partitionListPool.Count > 0
                    ? _partitionListPool.Pop()
                    : new List<TopicPartition>();
                _readyPartitionsPerNode[leader.NodeId] = nodePartitions;
            }

            if (_readyPartitionDedup.Add(tp))
            {
                nodePartitions.Add(tp);
            }
        }

        // Lost-notification backstop — see RecoverStrandedSealedBatches. A stranded batch
        // is recoverable only while deque-resident, so the gate short-circuits on that
        // count and fires only after a sustained idle window.
        if (readyNodes.Count == 0
            && Volatile.Read(ref _dispatchQueuedBatchCount) > 0
            && _readyPartitions.IsEmpty)
        {
            if (_dispatchIdleSinceTimestamp == 0)
            {
                _dispatchIdleSinceTimestamp = nowTimestamp;
            }
            else if (nowTimestamp - _dispatchIdleSinceTimestamp >= s_strandedBatchRescanIdleTicks)
            {
                _dispatchIdleSinceTimestamp = nowTimestamp;
                RecoverStrandedSealedBatches(metadataManager, nowTimestamp);
            }
        }
        else
        {
            _dispatchIdleSinceTimestamp = 0;
        }

        // With push-based notifications, the sender wakes on SignalWakeup() from batch
        // sealing or DeferReenqueue timer expiry. The 100ms fallback tick re-polls
        // _readyPartitions and, via the backstop above, rescans the deques themselves when
        // a notification appears to have been lost.
        return (100, unknownLeadersExist);
    }

    private bool IsDeliveryExpired(ReadyBatch batch, long nowTimestamp)
    {
        return nowTimestamp >= batch.StopwatchCreatedTicks + _options.DeliveryTimeoutTicks;
    }

    /// <summary>
    /// Fails the queued batches of a partition without a known leader whose delivery timeout
    /// ended. Only called from the sender thread, and only once the head batch has expired.
    /// </summary>
    /// <returns>True when the partition still has a queued batch.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool FailExpiredUnknownLeaderBatches(
        MetadataManager metadataManager,
        PartitionDeque pd,
        long nowTimestamp)
    {
        while (true)
        {
            ReadyBatch batch;
            {
                using var guard = new SpinLockGuard(ref pd.Lock);
                ReadyBatch? head = pd.PeekFirst();
                if (head is null)
                {
                    return false;
                }

                // A rotation owner or the pre-serialization worker may still use the batch. Both
                // finish on their own, so the next sender cycle fails it.
                if (pd.RotationInProgress || !head.IsPreSerialized || !IsDeliveryExpired(head, nowTimestamp))
                {
                    return true;
                }

                batch = pd.PollFirst()!;
                batch.IsFailingAfterQueueRemoval = true;
            }

            TopicPartition topicPartition = batch.TopicPartition;
            TimeSpan elapsed = Stopwatch.GetElapsedTime(batch.StopwatchCreatedTicks);
            var configured = TimeSpan.FromMilliseconds(_options.DeliveryTimeoutMs);
            string reason = DescribeUnknownLeader(metadataManager, topicPartition);

            // The only failure signal for FireAsync records without a delivery handler.
            LogUnsentBatchExpired(
                topicPartition.Topic, topicPartition.Partition, batch.RecordCount, _options.DeliveryTimeoutMs, reason);
            FailBatchAndCleanup(
                batch,
                new KafkaTimeoutException(
                    TimeoutKind.Delivery,
                    elapsed,
                    configured,
                    $"Delivery timeout exceeded for {topicPartition.Topic}-{topicPartition.Partition}: {reason}"),
                beforeFailure: null,
                removeFromPipeline: true,
                returnToPool: true);
        }
    }

    private static string DescribeUnknownLeader(MetadataManager metadataManager, TopicPartition topicPartition)
    {
        TopicInfo? topic = metadataManager.Metadata.GetTopic(topicPartition.Topic);
        if (topic is null || topic.PartitionCount == 0)
        {
            return $"no metadata is available for topic '{topicPartition.Topic}'.";
        }

        return metadataManager.Metadata.GetPartitionInfo(topicPartition.Topic, topicPartition.Partition) is null
            ? $"partition {topicPartition.Partition} of topic '{topicPartition.Topic}' does not exist " +
              $"(partition count: {topic.PartitionCount})."
            : $"partition {topicPartition.Partition} of topic '{topicPartition.Topic}' has no known leader.";
    }

    /// <summary>
    /// Re-publishes sealed batches whose ready notification was lost. _readyPartitions is
    /// the sender's only view of sealed batches, so a lost publish would otherwise strand
    /// its batch until close re-seals the partition (release-gate run 29612262949: a
    /// sealed first-wave batch sat invisible for the full MaxBlockMs against a healthy
    /// broker, freezing the partition because ShouldDeferPartialBatchSeal keeps the next
    /// batch open behind it). Runs only after a sustained idle window with deque-resident
    /// batches, so steady traffic never pays for the scan. Heads whose next publish has a
    /// live owner elsewhere (muted → unmute paths, retry backoff → DeferReenqueue timer,
    /// pre-serialization pending → worker completion publish) are not treated as stranded.
    /// The Warning captures the stranded state — it is the diagnostic for any
    /// notification-loss race, so a firing tripwire should be root-caused, not silenced.
    /// </summary>
    private void RecoverStrandedSealedBatches(MetadataManager metadataManager, long nowTimestamp)
    {
        foreach ((TopicPartition topicPartition, PartitionDeque? pd) in _partitionDeques)
        {
            if (IsMuted(pd))
            {
                continue;
            }

            ReadyBatch? head;
            int dequeDepth;
            {
                using var guard = new SpinLockGuard(ref pd.Lock);
                head = pd.PeekFirst();
                dequeDepth = pd.Count;
            }

            if (head is null)
            {
                continue;
            }

            if (head.IsRetry && head.RetryNotBefore > nowTimestamp)
            {
                continue;
            }

            if (!head.IsPreSerialized)
            {
                // The pre-serialization worker owns this head's next publish. Re-publish
                // defensively (Ready keeps unready heads alive) without the tripwire.
                LogUnserializedSealedBatchRepublished(topicPartition.Topic, topicPartition.Partition);
                _readyPartitions.Enqueue(topicPartition);
                continue;
            }

            bool leaderKnown = metadataManager.TryGetCachedPartitionLeader(
                topicPartition.Topic, topicPartition.Partition) is not null;
            LogStrandedSealedBatchRecovered(
                topicPartition.Topic,
                topicPartition.Partition,
                dequeDepth,
                leaderKnown);
            _readyPartitions.Enqueue(topicPartition);
        }
    }

    /// <summary>
    /// Drains one batch per partition for each ready broker, matching Java's RecordAccumulator.drain().
    /// Populates caller-owned <paramref name="result"/> with per-broker batch lists.
    /// Only called from the sender thread.
    /// </summary>
    /// <param name="metadataManager">Metadata manager for partition-to-broker mapping.</param>
    /// <param name="readyNodes">Broker IDs with sendable data (from <see cref="Ready"/>).</param>
    /// <param name="maxRequestSize">Maximum request size in bytes.</param>
    /// <param name="result">Caller-owned dictionary to populate. Must be empty on entry.</param>
    /// <param name="batchListPool">LIFO pool of reusable batch lists to avoid per-call allocations.</param>
    internal void Drain(
        MetadataManager metadataManager,
        HashSet<int> readyNodes,
        int maxRequestSize,
        Dictionary<int, List<ReadyBatch>> result,
        Stack<List<ReadyBatch>> batchListPool)
    {
        foreach (int nodeId in readyNodes)
        {
            // Get a list from the pool or create a new one
            List<ReadyBatch> batches = batchListPool.Count > 0
                ? batchListPool.Pop()
                : new List<ReadyBatch>();

            DrainBatchesForOneNode(metadataManager, nodeId, maxRequestSize, batches);
            if (batches.Count > 0)
            {
                result[nodeId] = batches;
            }
            else
            {
                // Return unused list to pool
                batchListPool.Push(batches);
            }
        }
    }

    private void DrainBatchesForOneNode(
        MetadataManager metadataManager,
        int nodeId,
        int maxRequestSize,
        List<ReadyBatch> ready)
    {
        bool usingTrackedPartitions = _readyPartitionsPerNode.TryGetValue(nodeId, out List<TopicPartition>? readyPartitionsForNode)
            && readyPartitionsForNode.Count > 0;
        IReadOnlyList<TopicPartition> partitions = usingTrackedPartitions
            ? readyPartitionsForNode!
            : metadataManager.GetPartitionsForNode(nodeId);
        if (partitions.Count == 0)
        {
            // Leader migrated between Ready() and Drain(). Re-enqueue only the specific
            // partitions that Ready() consumed for this node — O(k) where k is the number
            // of ready partitions for this node, not O(n) over all partition deques (#577).
            if (_readyPartitionsPerNode.TryGetValue(nodeId, out List<TopicPartition>? migratedPartitions))
            {
                for (int j = 0; j < migratedPartitions.Count; j++)
                {
                    _readyPartitions.Enqueue(migratedPartitions[j]);
                }
            }

            SignalWakeup();
            return;
        }

        if (!_drainIndex.TryGetValue(nodeId, out int startIndex))
        {
            startIndex = 0;
        }

        long size = 0L;
        int count = partitions.Count;
        long now = Stopwatch.GetTimestamp();
        int lastDrainIndex = startIndex;
        bool reenqueueLeaderChanges = false;

        for (int i = 0; i < count; i++)
        {
            int idx = (startIndex + i) % count;
            TopicPartition tp = partitions[idx];

            lastDrainIndex = (startIndex + i + 1) % count;

            if (usingTrackedPartitions)
            {
                BrokerNode? currentLeader = metadataManager.TryGetCachedPartitionLeader(tp.Topic, tp.Partition);
                if (currentLeader is null || currentLeader.NodeId != nodeId)
                {
                    // Ready() consumed this partition for nodeId, but leadership changed before
                    // Drain(). Re-enqueue it so the next Ready() resolves the current leader.
                    _readyPartitions.Enqueue(tp);
                    reenqueueLeaderChanges = true;
                    continue;
                }
            }

            PartitionDeque? pd = _partitionDeques.GetValueOrDefault(tp);
            if (pd is null || IsMuted(pd))
            {
                continue;
            }

            ReadyBatch? batch;
            int batchRequestSize = 0;
            bool oversizedBatch = false;
            {
                using var guard = new SpinLockGuard(ref pd.Lock);
                batch = pd.PeekFirst();
                if (batch is null)
                {
                    continue;
                }

                // Safety check: Ready() should have pre-serialized the head batch before
                // marking this node ready. If another path exposes an unready batch,
                // keep the consumed notification alive for the next sender cycle.
                if (!batch.IsPreSerialized)
                {
                    _readyPartitions.Enqueue(tp);
                    continue;
                }

                if (batch.IsRetry && batch.RetryNotBefore > 0
                    && now < batch.RetryNotBefore)
                {
                    continue;
                }

                batchRequestSize = ProduceRequestSizeCalculator.GetSingleBatchRequestBodySize(
                    pd.SingleBatchRequestFixedSize,
                    batch.EncodedSize);
                oversizedBatch = batchRequestSize > maxRequestSize;
                if (!oversizedBatch && ready.Count > 0 && size + batchRequestSize > maxRequestSize)
                {
                    // Ready() already consumed notifications for all partitions on this node.
                    // Re-enqueue this and remaining partitions so they aren't orphaned.
                    // No filtering needed: Ready()/Drain will re-validate on the next cycle,
                    // and duplicate entries in _readyPartitions are harmless (documented invariant).
                    ReenqueueSkippedPartitions(partitions, startIndex, i, count);
                    break;
                }

                batch = pd.PollFirst();

                // A batch with one record cannot be split, so it fails below. A larger one must
                // stay visible to an in-flight purge: its records are queued again after the split,
                // and its split only fails when another path has already completed it.
                if (oversizedBatch && batch!.RecordCount <= 1)
                {
                    batch.IsFailingAfterQueueRemoval = true;
                }

                // If more sealed batches remain, re-enqueue so they're drained on
                // the next cycle. Ready() already consumed the notification for this
                // partition. The mute/unmute cycle would eventually re-enqueue via
                // UnmutePartition, but there is a timing gap between drain and mute
                // where the sender could sleep with no pending notifications.
                if (pd.PeekFirst() is not null)
                {
                    _readyPartitions.Enqueue(tp);
                }
            }

            if (batch is not null)
            {
                if (oversizedBatch)
                {
                    if (!SplitAndReenqueue(batch, batch.Generation))
                    {
                        FailOversizedBatch(batch, batchRequestSize, maxRequestSize);
                    }

                    continue;
                }

                // Ready/Drain selected this exact broker after revalidating leadership.
                // Transfer the seal-time charge before handing the batch to its sender.
                ReattributeUnackedBudget(batch, nodeId);

                if (_options.EnableDeliveryDiagnostics)
                {
                    batch.AppendDiag('D');
                }

                size += batchRequestSize;
                ready.Add(batch);
            }
        }

        _drainIndex[nodeId] = lastDrainIndex;
        if (reenqueueLeaderChanges)
        {
            SignalWakeup();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FailOversizedBatch(ReadyBatch batch, int requestBodySize, int maxRequestSize)
    {
        TopicPartition topicPartition = batch.TopicPartition;
        var exception = new ProduceException(
            ErrorCode.MessageTooLarge,
            $"Encoded ProduceRequest body size {requestBodySize} bytes " +
            $"(record batch {batch.EncodedSize} bytes) exceeds MaxRequestSize of {maxRequestSize} bytes.")
        {
            Topic = topicPartition.Topic,
            Partition = topicPartition.Partition
        };

        FailBatchAndCleanup(
            batch,
            exception,
            beforeFailure: null,
            removeFromPipeline: true,
            returnToPool: true);
    }

    /// <summary>
    /// Re-enqueues notifications for partitions skipped by <see cref="DrainBatchesForOneNode"/>
    /// when the maxRequestSize limit is hit. Ready() already consumed their notifications, so
    /// without re-enqueue these partitions' sealed batches would be orphaned — never drained
    /// and never re-notified (they aren't muted, so UnmutePartition won't fire for them).
    /// Blind re-enqueue without locking: Ready()/Drain re-validate all conditions on the next
    /// cycle, and duplicate entries are harmless (documented ConcurrentQueue invariant).
    /// </summary>
    private void ReenqueueSkippedPartitions(
        IReadOnlyList<TopicPartition> partitions, int startIndex, int fromOffset, int count)
    {
        for (int j = fromOffset; j < count; j++)
        {
            _readyPartitions.Enqueue(partitions[(startIndex + j) % count]);
        }
    }

    /// <summary>
    /// Puts a failed batch back at the front of its partition deque for retry.
    /// Matches Java's RecordAccumulator.reenqueue() with addFirst.
    /// For idempotent producers, uses insertInSequenceOrder to maintain sequence ordering.
    /// </summary>
    internal void Reenqueue(ReadyBatch batch, long nowMs)
    {
        batch.Reenqueued(nowMs);
        PartitionDeque pd = GetOrCreateDeque(batch.TopicPartition);
        {
            using SpinLockGuard guard = EnterLiveDequeLock(ref pd);
            if (ProducerId >= 0)
            {
                pd.InsertInSequenceOrder(batch);
            }
            else
            {
                pd.AddFirst(batch);
            }
        }

        // Notify Ready() that this partition has a sendable batch.
        _readyPartitions.Enqueue(batch.TopicPartition);
        SignalWakeup();
    }

    /// <summary>
    /// KIP-126: replaces a broker-rejected compressed batch with smaller, ordered batches.
    /// The source delivery deadline and idempotent sequence range are retained.
    /// </summary>
    internal bool SplitAndReenqueue(ReadyBatch source, int expectedGeneration)
    {
        return SplitBatch(source, expectedGeneration, reenqueue: true, senderWakeup: null) is not null;
    }

    /// <summary>
    /// KIP-126 split used for a broker rejection. Returns the ordered children to the
    /// owning sender instead of publishing them through the accumulator, so they can
    /// enter the sender's retry deque ahead of newer in-flight retries.
    /// </summary>
    internal List<ReadyBatch>? SplitForSenderRetry(
        ReadyBatch source,
        int expectedGeneration,
        Action senderWakeup)
    {
        return SplitBatch(source, expectedGeneration, reenqueue: false, senderWakeup);
    }

    private List<ReadyBatch>? SplitBatch(
        ReadyBatch source,
        int expectedGeneration,
        bool reenqueue,
        Action? senderWakeup)
    {
        if (source.RecordCount <= 1 || !source.TryAcquireResourcePin(expectedGeneration))
        {
            return null;
        }

        var splitBatches = new List<ReadyBatch>();
        PartitionBatch? building = null;
        try
        {
            RecordBatch sourceRecordBatch = source.RecordBatch;
            IReadOnlyList<Record> records = sourceRecordBatch.GetRecordsForSplit();
            TopicPartition topicPartition = source.TopicPartition;
            int sourceBaseSequence = sourceRecordBatch.BaseSequence;
            int splitRecordsBudget = source.IsSplitBatch
                ? Math.Max(source.MaxRecordSize, Math.Max(1, source.DataSize / 2))
                : Math.Max(1, _options.BatchSize - RecordBatch.TotalBatchHeaderSize);
            int splitBatchSizeLimit = checked(RecordBatch.TotalBatchHeaderSize + splitRecordsBudget);

            _compressionRatioEstimator.ResetAfterSplit(
                topicPartition.Topic,
                _options.CompressionType,
                source.ObservedCompressionRatio);

            int recordIndex = 0;
            while (recordIndex < source.RecordCount)
            {
                int childStartIndex = recordIndex;
                int childMaxRecordSize = 0;
                building = _batchPool.Rent(topicPartition, partitionCount: 1);
                building.SetTransactionState(
                    sourceRecordBatch.ProducerId,
                    sourceRecordBatch.ProducerEpoch,
                    (sourceRecordBatch.Attributes & RecordBatchAttributes.IsTransactional) != 0);
                building.SetSplitBatchSizeLimit(splitBatchSizeLimit);
                // Split children hold arenas like any batch: count them (and charge them over
                // the allowance) so a rejected batch cannot fan out past the live-arena bound.
                // The charge moves to the child in Complete() and is released with its arena,
                // or by the discard below when the split fails.
                if (_accountsLiveArenas)
                {
                    ChargeLiveArena(building);
                }

                while (recordIndex < source.RecordCount)
                {
                    Record record = records[recordIndex];
                    RecordAppendResult result = building.TryAppendSplitRecord(
                        sourceRecordBatch.BaseTimestamp + record.TimestampDelta,
                        record,
                        source.GetCompletionSource(recordIndex),
                        source.GetCallback(recordIndex));
                    if (!result.Success)
                    {
                        break;
                    }

                    childMaxRecordSize = Math.Max(childMaxRecordSize, result.ActualSizeAdded);
                    recordIndex++;
                }

                if (recordIndex == childStartIndex)
                {
                    throw new InvalidOperationException("KIP-126 split could not fit its first record.");
                }

                ReadyBatch child = building.Complete()
                    ?? throw new InvalidOperationException("KIP-126 produced an empty split batch.");
                _batchPool.Return(building);
                building = null;

                if (sourceBaseSequence >= 0)
                {
                    child.RecordBatch.BaseSequence = AdvanceSequence(sourceBaseSequence, childStartIndex);
                }

                child.PreserveDeliveryTimeline(source);
                if (source.BrokerRejectionGeneration == expectedGeneration)
                {
                    child.BrokerRejectionGeneration = child.Generation;
                }

                child.MarkAsSplitBatch(childMaxRecordSize, isRetry: !reenqueue);
                if (_options.CompressionType == CompressionType.None)
                {
                    PrepareBatchForPublish(child, child.Generation);
                }
                else
                {
                    child.PreparePreSerialization(this, reenqueue ? null : senderWakeup!);
                }

                splitBatches.Add(child);
            }
        }
        catch
        {
            if (building is not null)
            {
                building.DiscardSplitBuild();
                _batchPool.Return(building);
            }

            DiscardUnpublishedSplitBatches(splitBatches);
            throw;
        }
        finally
        {
            source.ReleaseResourcePin();
        }

        // A first split may still produce one child when the broker's limit is below the
        // configured BatchSize. Re-enqueue it as a split batch so the next rejection halves it.
        if (splitBatches.Count == 0 || !source.TryAbandonForSplit(expectedGeneration))
        {
            DiscardUnpublishedSplitBatches(splitBatches);
            return null;
        }

        long splitBytes = 0L;
        int splitRecords = 0;
        foreach (ReadyBatch child in splitBatches)
        {
            splitBytes += child.DataSize;
            splitRecords += child.RecordCount;
        }

        Interlocked.Add(ref _bufferedBytes.Value, splitBytes);
        // The children carry the source's records: count them before the source's release below
        // returns its slots, so the record count never dips and lets waiters past the limit.
        if (_maxBufferedRecords != 0)
        {
            Interlocked.Add(ref _bufferedRecords, splitRecords);
        }

        PartitionDeque pd = GetOrCreateDeque(splitBatches[0].TopicPartition);
        using (SpinLockGuard guard = EnterLiveDequeLock(ref pd))
        {
            for (int i = splitBatches.Count - 1; i >= 0; i--)
            {
                ReadyBatch child = splitBatches[i];
                AttributeUntrackedBudget(
                    child,
                    ResolveAndCacheUnackedBudget(
                        pd,
                        child.TopicPartition.Topic,
                        child.TopicPartition.Partition));
                OnBatchEntersPipeline(pd, child, replaces: source);
                if (reenqueue)
                {
                    if (ProducerId >= 0)
                    {
                        pd.InsertInSequenceOrder(child);
                    }
                    else
                    {
                        pd.AddFirst(child);
                    }

                    ProducerDebugCounters.RecordBatchQueuedToReady();
                }
            }
        }

        // Publish replacement tracking before retiring the source. Flush/close waiters must
        // never observe an in-flight count of zero between the rejected batch and its children.
        OnBatchExitsPipeline(source);
        ReleaseBatchMemory(source);
        ReturnReadyBatch(source);

        // Read first: a child whose compression fails can be recycled once its task has started.
        string topic = splitBatches[0].TopicPartition.Topic;
        foreach (ReadyBatch child in splitBatches)
        {
            if (reenqueue)
            {
                StartPreSerialization(child);
            }
            else
            {
                StartSenderRetryPreSerialization(child, senderWakeup!);
            }
        }

        Diagnostics.DekafMetrics.RecordBatchSplit(topic);
        if (reenqueue)
        {
            SignalWakeup();
        }

        return splitBatches;
    }

    private void DiscardUnpublishedSplitBatches(List<ReadyBatch> batches)
    {
        foreach (ReadyBatch batch in batches)
        {
            batch.ClearUnstartedPreSerialization();
            batch.TrySetMemoryReleased();
            batch.TryAbandonForSplit(batch.Generation);
            ReturnReadyBatch(batch);
        }
    }

    internal void MutePartition(TopicPartition tp)
    {
        lock (_partitionMuteLock)
        {
            PartitionDeque pd = GetOrCreateDeque(tp);
            Volatile.Write(ref pd.MuteCount, pd.MuteCount + 1);
        }
    }

    /// <summary>
    /// Registers the batch's single crash-recovery mute reference without racing pool return.
    /// A temporary mute reservation is taken before the token CAS; the loser rolls its
    /// reservation back, and a winner that became stale releases only if ReturnReadyBatch
    /// did not already consume the token.
    /// </summary>
    internal bool TryRegisterLoopExitRecovery(ReadyBatch batch, int expectedGeneration)
    {
        if (!batch.TryAcquireResourcePin(expectedGeneration))
        {
            return false;
        }

        try
        {
            TopicPartition topicPartition = batch.TopicPartition;
            MutePartition(topicPartition);

            if (!batch.TryRegisterLoopExitRecovery())
            {
                UnmutePartition(topicPartition);
                return batch.IsCurrentIncarnation(expectedGeneration)
                    && batch.IsLoopExitRedelivery;
            }

            if (batch.IsCurrentIncarnation(expectedGeneration))
            {
                return true;
            }

            if (batch.TryCompleteLoopExitRecovery())
            {
                UnmutePartition(topicPartition);
            }

            return false;
        }
        finally
        {
            batch.ReleaseResourcePin();
        }
    }

    internal void UnmutePartition(TopicPartition tp)
    {
        if (!_partitionDeques.TryGetValue(tp, out PartitionDeque? pd))
        {
            return;
        }

        lock (_partitionMuteLock)
        {
            int count = pd.MuteCount;
            if (count == 0)
            {
                return;
            }

            // The count must reach zero before notification so Ready() cannot consume the
            // notification while the partition still appears muted.
            Volatile.Write(ref pd.MuteCount, count - 1);
            if (count > 1)
            {
                return;
            }
        }

        // Re-notify so Ready() picks up any sealed batches that were skipped while muted.
        if (HasQueuedBatches(pd))
        {
            _readyPartitions.Enqueue(tp);
        }

        ReactivateDeferredLinger(tp, pd);

        SignalWakeup(); // Wake sender loop so it can drain the newly-unmuted partition
    }

    internal bool IsMuted(TopicPartition tp)
    {
        return _partitionDeques.TryGetValue(tp, out PartitionDeque? pd) && IsMuted(pd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsMuted(PartitionDeque pd)
    {
        return Volatile.Read(ref pd.MuteCount) != 0;
    }

    internal bool HasQueuedBatches(TopicPartition tp)
    {
        return _partitionDeques.TryGetValue(tp, out PartitionDeque? pd) && HasQueuedBatches(pd);
    }

    private static bool HasQueuedBatches(PartitionDeque pd)
    {
        using var guard = new SpinLockGuard(ref pd.Lock);
        return pd.PeekFirst() is not null;
    }

    internal void SignalWakeup()
    {
        _wakeupSignal.Signal();
    }

    /// <summary>
    /// Schedules a partition to be re-enqueued into <see cref="_readyPartitions"/> after
    /// <paramref name="delayMs"/> milliseconds. Uses a fire-and-forget <see cref="Task.Delay(int, CancellationToken)"/>
    /// so the sender loop is not churning on partitions still in retry backoff.
    /// One allocation per retry batch (not per message) — acceptable per allocation guidelines.
    /// Respects <see cref="_disposalCts"/> so the timer cancels promptly on disposal,
    /// preventing reference leaks from captured state keeping the accumulator alive.
    /// </summary>
    private void DeferReenqueue(TopicPartition tp, int delayMs)
    {
        _ = Task.Delay(Math.Max(delayMs, 1), _disposalCts.Token).ContinueWith(static (t, state) =>
        {
            if (t.IsCanceled)
            {
                return;
            }

            (RecordAccumulator self, TopicPartition partition) = ((RecordAccumulator, TopicPartition))state!;
            self._readyPartitions.Enqueue(partition);
            self.SignalWakeup();
        }, (this, tp), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Drains the <see cref="_pendingAppends"/> queue, preserving per-partition FIFO while
    /// rotating budget-blocked partitions so healthy brokers can progress.
    /// </summary>
    /// <remarks>
    /// CAS on <c>_draining</c> ensures only one thread drains at a time. A caller that finds
    /// the guard busy increments a request version; after releasing the guard, the owner
    /// retries if that version changed. This prevents an unacked-budget release from being
    /// lost when the active owner just observed the old, blocked state.
    /// </remarks>
    /// <returns>
    /// <see langword="false"/> only when another thread already owns the drain guard;
    /// otherwise <see langword="true"/>.
    /// </returns>
    internal bool DrainPendingAppends()
    {
        // Re-entrant requests from the active owner's own scan must not publish a new
        // request version: every release the scan performs either restores exactly the
        // pre-attempt state (a failed reserve) or coincides with progress that already
        // forces another pass. Without this, a failed reserve's admission-slot release
        // re-requested the drain on every pass — a hot livelock (#2207, run 29612262949:
        // 2.8M passes at ~7.7k/ms; when the send loop owned the spin, the producer wedged
        // until max.block.ms because only the send loop could free memory). This is the
        // admission-side analog of ReleaseMemoryWithoutDrain.
        if (s_threadInPendingAppendDrainScan)
        {
            return true;
        }

        // The active owner temporarily moves every candidate out of the concurrent queue
        // while it evaluates admission. An empty queue is therefore conclusive only when
        // no drainer owns that private snapshot.
        if (_pendingAppends.IsEmpty && Volatile.Read(ref _draining) == 0)
        {
            return true;
        }

        // Publish the request before competing for ownership. If the current owner releases
        // between these operations, this caller takes over; otherwise that owner observes the
        // version change and rescans. Publishing after a failed CAS leaves a handoff window
        // where both callers can miss the wake.
        Interlocked.Increment(ref _pendingAppendDrainRequestVersion);
        if (Interlocked.CompareExchange(ref _draining, 1, 0) != 0)
        {
            return false;
        }

        Interlocked.Increment(ref _pendingAppendDrainEntryCount);
        bool ownsDrainGuard = true;
        int drainPassCount = 0;
        int drainSpinTripwire = 100_000;
        s_threadInPendingAppendDrainScan = true;
        try
        {
            while (true)
            {
                drainPassCount++;
                Interlocked.Increment(ref _pendingAppendDrainPassCount);
                // Livelock tripwire: with self-requests suppressed, pass counts are bounded
                // by real concurrent requests. A six-digit count means a feedback edge is
                // back — capture it instead of silently burning a core (#2207). Geometric
                // spacing keeps a live spin from flooding the log.
                if (drainPassCount == drainSpinTripwire)
                {
                    LogPendingAppendDrainSpinning(drainPassCount, _pendingAppends.Count, Volatile.Read(ref _bufferedBytes.Value));
                    drainSpinTripwire *= 10;
                }

                long drainRequestVersion = Volatile.Read(ref _pendingAppendDrainRequestVersion);

                // Bail if accumulator is being disposed — DisposeAsync will drain the queue.
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return true;
                }

                bool madeProgress = false;
                lock (_pendingAppendQueueLock)
                {
                    _pendingAppendScan.Clear();
                    _drainablePendingAppends.Clear();
                    _blockedPendingPartitions.Clear();

                    int remainingToInspect = _pendingAppends.Count;
                    while (remainingToInspect-- > 0 && _pendingAppends.TryDequeue(out QueuedPendingAppend candidate))
                    {
                        _pendingAppendScan.Add(candidate);
                    }

                    if (s_perRecordTestHooks)
                    {
                        AfterPendingAppendDrainSnapshotForTest?.Invoke();
                    }

                    bool memoryExhausted = false;
                    foreach (QueuedPendingAppend entry in _pendingAppendScan)
                    {
                        // Timeout/cancel/dispose already released this operation's FIFO count.
                        // A generation mismatch is a stale entry for an earlier rental of a pooled
                        // instance; the live rental has its own entry further back in the queue.
                        PendingAppend candidate = entry.Operation;
                        if (!candidate.IsPending(entry.Generation))
                        {
                            continue;
                        }

                        int recordSize = candidate.RecordSize;
                        ulong maxBufferMemory = (ulong)Volatile.Read(ref _maxBufferMemory);
                        if ((ulong)recordSize > maxBufferMemory)
                        {
                            (_oversizedPendingAppends ??= []).Add((entry,
                                CreateBufferMemoryExceededException(
                                    candidate.Topic, candidate.Partition, recordSize, maxBufferMemory)));
                            continue;
                        }

                        var topicPartition = new TopicPartition(candidate.Topic, candidate.Partition);
                        if (memoryExhausted)
                        {
                            _pendingAppends.Enqueue(entry);
                            continue;
                        }

                        if (_blockedPendingPartitions.Contains(topicPartition))
                        {
                            _pendingAppends.Enqueue(entry);
                            continue;
                        }

                        PartitionDeque candidateDeque = GetOrCreateDeque(candidate.Topic, candidate.Partition);
                        if (!TryReserveForAppend(
                                candidateDeque,
                                candidate.Topic,
                                candidate.Partition,
                                recordSize,
                                enforceFifo: false,
                                out AdmissionReservation admissionReservation,
                                out bool brokerBlocked))
                        {
                            _pendingAppends.Enqueue(entry);
                            if (brokerBlocked)
                            {
                                _blockedPendingPartitions.Add(topicPartition);
                            }
                            else
                            {
                                memoryExhausted = true;
                            }

                            continue;
                        }

                        _drainablePendingAppends.Add(new DrainablePendingAppend(
                            candidate,
                            entry.Generation,
                            recordSize,
                            candidateDeque,
                            admissionReservation));
                    }

                    _pendingAppendScan.Clear();
                    madeProgress = _drainablePendingAppends.Count > 0;
                }

                if (_oversizedPendingAppends is { } oversizedAppends)
                {
                    foreach ((QueuedPendingAppend Entry, ProduceException Exception) oversized in oversizedAppends)
                    {
                        oversized.Entry.Operation.TryFail(oversized.Exception, oversized.Entry.Generation);
                    }

                    oversizedAppends.Clear();
                }

                if (s_perRecordTestHooks && madeProgress)
                {
                    AfterPendingAppendDrainReservationForTest?.Invoke();
                }

                bool arenaWaitRequired = false;
                bool arenaChargesFilledBuffer = false;
                long arenaChargedAtPassStart = _accountsLiveArenas ? Volatile.Read(ref _arenaChargedBytes) : 0;
                foreach (DrainablePendingAppend drainable in _drainablePendingAppends)
                {
                    PendingAppend op = drainable.Operation;
                    // The pass reserved record bytes for every drainable up front, but each
                    // append that opens a batch over the live-arena allowance also charges a
                    // whole arena. Once arena charges made during this pass have pushed
                    // BufferMemory past its limit, stop renting arenas in this pass and keep the
                    // rest queued, in order, behind ordinary BufferMemory back-pressure: the
                    // charges' release drains them. This bounds the pass like any single
                    // appender (one arena past BufferMemory) instead of one arena per drained
                    // partition. Requiring charge growth keeps a pass whose own reservations
                    // exceed the limit (an oversized record, a lowered limit) from stalling.
                    if (!arenaWaitRequired
                        && !arenaChargesFilledBuffer
                        && _accountsLiveArenas
                        && Volatile.Read(ref _arenaChargedBytes) > arenaChargedAtPassStart
                        && Volatile.Read(ref _bufferedBytes.Value) > Volatile.Read(ref _maxBufferMemory))
                    {
                        arenaChargesFilledBuffer = true;
                    }

                    if (arenaChargesFilledBuffer)
                    {
                        ReleaseMemoryWithoutDrain(drainable.ReservedBytes);
                        ReleaseBufferedRecordsWithoutDrain(1);
                        ReleaseAdmissionReservation(drainable.AdmissionReservation);
                        (_arenaWaitRequeue ??= []).Add(new QueuedPendingAppend(op, drainable.Generation));
                        continue;
                    }

                    if (arenaWaitRequired)
                    {
                        // An earlier append could not get a batch arena. Keep the rest queued, in
                        // order, behind the arena debt instead of failing them the same way. Their
                        // reservations join the debt: releasing them would reopen BufferMemory and
                        // make this drain retry the failed allocation in a loop (#2207 pattern).
                        Interlocked.Add(ref _arenaDebtBytes, drainable.ReservedBytes);
                        // The record itself is re-queued and reserves its slot again when drained.
                        ReleaseBufferedRecordsWithoutDrain(1);
                        ReleaseAdmissionReservation(drainable.AdmissionReservation);
                        (_arenaWaitRequeue ??= []).Add(new QueuedPendingAppend(op, drainable.Generation));
                        continue;
                    }

                    // Claim the operation with CAS BEFORE touching resources.
                    // This prevents timeout/cancel from cleaning up key/value/headers
                    // while AppendPooledAfterReservationCore is using them. The claim names the
                    // rental reserved for: once it completes, the pooled instance can be re-rented
                    // for another partition and record size before this point (#3389).
                    if (!op.TryClaim(drainable.Generation))
                    {
                        // Timeout/cancel won the race and already cleaned up resources.
                        // Release both reservations made above, using the reserved size: the
                        // instance may already describe a later rental.
                        ReleaseMemoryWithoutDrain(drainable.ReservedBytes);
                        ReleaseBufferedRecordsWithoutDrain(1);
                        ReleaseAdmissionReservation(drainable.AdmissionReservation);
                        continue;
                    }

                    RecordAdmissionWaitForDrainedAppend(op, drainable.AdmissionReservation);

                    try
                    {
                        AppendCoreOutcome outcome = AppendPooledAfterReservationCore(
                            drainable.Deque,
                            op.Topic, op.Partition, op.Timestamp,
                            op.Key, op.Value, op.Headers, op.HeaderCount,
                            op.CompletionSource, op.Callback, drainable.ReservedBytes, op.PartitionCount,
                            drainable.AdmissionReservation, op.TransactionalGeneration);

                        if (outcome == AppendCoreOutcome.ArenaWaitRequired)
                        {
                            // The append moved its reservation into the arena debt and kept the
                            // record: wait again until an in-flight batch frees its arena.
                            arenaWaitRequired = true;
                            if (op.ReturnToPendingAfterClaim(drainable.Generation))
                            {
                                (_arenaWaitRequeue ??= []).Add(new QueuedPendingAppend(op, drainable.Generation));
                            }

                            continue;
                        }

                        op.ReleasePendingCountAfterClaim();
                        op.CompleteResult(outcome == AppendCoreOutcome.Appended);
                    }
                    catch (Exception ex)
                    {
                        // AppendPooledAfterReservationCore handles its own resource cleanup on throw
                        op.ReleasePendingCountAfterClaim();
                        op.CompleteException(ex);
                    }
                }

                _drainablePendingAppends.Clear();
                if (arenaChargesFilledBuffer && !arenaWaitRequired)
                {
                    RequeuePendingAppendsAtHead();
                }

                if (arenaWaitRequired)
                {
                    RequeuePendingAppendsAtHead();
                    // Same publish-then-recheck as TryConvertReservationToArenaDebt for the
                    // reservations added to the debt above.
                    if (Volatile.Read(ref _liveArenaCount) == 0)
                    {
                        ReleaseArenaDebt();
                    }
                }

                // The scan released the arena debt (an arena freed during it, or the recheck
                // above): rescan the re-queued appends, which nothing else would wake.
                if (_arenaDebtReleasedDuringDrainScan)
                {
                    _arenaDebtReleasedDuringDrainScan = false;
                    madeProgress = true;
                }

                // Release the drain lock before re-checking so a concurrent ReleaseMemory
                // can enter if we decide not to loop again. The release must be a full fence:
                // a requester publishes its version and then CASes the guard, and this owner
                // releases the guard and then reads the version. With a release-only write the
                // CPU may read the version before the release is visible, so the owner misses the
                // request while the requester still sees the guard held, and the append waits for
                // max.block.ms (#3858). One fence per drain pass, slow path only.
                ownsDrainGuard = false;
                Interlocked.Exchange(ref _draining, 0);
                bool drainRequested = Volatile.Read(ref _pendingAppendDrainRequestVersion)
                    != drainRequestVersion;

                // Re-check: a ReleaseMemory may have arrived while we held the drain lock,
                // and new pending items may have been enqueued. A changed request version
                // proves another caller observed us busy; otherwise only progress justifies
                // another pass (preventing a spin while admission remains blocked).
                if ((!madeProgress && !drainRequested)
                    || _pendingAppends.IsEmpty
                    || (ulong)Volatile.Read(ref _bufferedBytes.Value) >= (ulong)Volatile.Read(ref _maxBufferMemory)
                    || IsBufferedRecordLimitReached())
                {
                    return true;
                }

                // Re-acquire the drain lock for another pass
                if (Interlocked.CompareExchange(ref _draining, 1, 0) != 0)
                {
                    return true; // Another thread took over
                }

                ownsDrainGuard = true;
            }
        }
        finally
        {
            s_threadInPendingAppendDrainScan = false;
            if (ownsDrainGuard)
            {
                _blockedPendingPartitions.Clear();
                _pendingAppendScan.Clear();
                _drainablePendingAppends.Clear();
                _oversizedPendingAppends?.Clear();
                // Ensure drain lock is released on exception. Once ownership passes to
                // another drainer, its invocation owns both the guard and shared scratch.
                Volatile.Write(ref _draining, 0);
            }
        }
    }

    /// <summary>
    /// Rescans after a failed append only when it occupied the FIFO head. Tail failures
    /// cannot unblock another operation; suppressing their scans coalesces a timeout or
    /// cancellation storm into the single scan triggered by the head.
    /// </summary>
    internal void DrainPendingAppendsIfHead(PendingAppend completed)
    {
        lock (_pendingAppendQueueLock)
        {
            if (!_pendingAppends.TryPeek(out QueuedPendingAppend head)
                || !ReferenceEquals(head.Operation, completed))
            {
                return;
            }
        }

        DrainPendingAppends();
    }

    /// <summary>
    /// Feeds the wait a drained slow-path append actually paid into its broker budget's
    /// governed delay. Without this the window controller cannot see latency spent queueing
    /// outside the window, and a window that is exactly the bottleneck reads as on-target
    /// while callers block against it. The wait deliberately includes buffer-memory blocks,
    /// not just window rejections: from the leader's governed-delay perspective any slow-path
    /// wait is delay the caller paid, and the probe guards (goodput + delay-gain) prevent a
    /// non-window cause from driving descent that buys nothing. Slow path only.
    /// </summary>
    private void RecordAdmissionWaitForDrainedAppend(
        PendingAppend operation,
        in AdmissionReservation reservation)
    {
        BrokerUnackedByteBudget? budget = reservation.Budget;
        if (budget is null && reservation.Deque is { } deque)
        {
            budget = GetCachedAdmissionBudget(deque, operation.Topic, operation.Partition);
        }

        long waitMilliseconds = MonotonicClock.GetMilliseconds() - operation.StartTicks;
        budget?.RecordAdmissionWait(waitMilliseconds * Stopwatch.Frequency / 1_000);
    }

    /// <summary>
    /// Puts appends the drain could not serve for want of a batch arena back at the head of the
    /// queue, ahead of what arrived meanwhile, so per-partition order holds. Drain owner only;
    /// out-of-memory path only.
    /// </summary>
    private void RequeuePendingAppendsAtHead()
    {
        List<QueuedPendingAppend>? requeue = _arenaWaitRequeue;
        if (requeue is null || requeue.Count == 0)
        {
            return;
        }

        lock (_pendingAppendQueueLock)
        {
            _pendingAppendScan.Clear();
            while (_pendingAppends.TryDequeue(out QueuedPendingAppend queued))
            {
                _pendingAppendScan.Add(queued);
            }

            foreach (QueuedPendingAppend entry in requeue)
            {
                _pendingAppends.Enqueue(entry);
            }

            foreach (QueuedPendingAppend entry in _pendingAppendScan)
            {
                _pendingAppends.Enqueue(entry);
            }

            _pendingAppendScan.Clear();
        }

        requeue.Clear();
    }

    /// <summary>
    /// Broadcasts a buffer-space-available signal, waking ALL async waiters simultaneously.
    /// Completes the current TCS and swaps in a fresh one for future waiters.
    /// This is O(1) wake latency vs the O(N) serial convoy of SemaphoreSlim.
    /// Guarded by waiter count to avoid allocating a new TCS when nobody is waiting.
    /// </summary>
    private void SignalBufferSpaceAvailable()
    {
        if (Volatile.Read(ref _bufferSpaceWaiters) == 0)
        {
            return;
        }

        TaskCompletionSource prev = Interlocked.Exchange(
            ref _bufferSpaceSignal,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        prev.TrySetResult();
    }

    internal ValueTask<bool> WaitForWakeupAsync(int timeoutMs)
    {
        return _wakeupSignal.WaitAsync(timeoutMs);
    }

    internal ValueTask<bool> WaitForLingerWakeupAsync(int timeoutMs)
    {
        return _lingerWakeupSignal.WaitAsync(timeoutMs);
    }

    internal bool HasPendingLingerBatches => HasUnsealedBatches();

    /// <summary>
    /// Computes how long the linger loop may sleep before the earliest unsealed batch can
    /// reach its linger deadline. Based on the oldest-batch hint (a lower bound on the oldest
    /// unsealed batch's creation time), so the result can only wake the loop early, never late.
    /// When every expired batch is deferred, waits until the next orphan check or an explicit
    /// predecessor-exit signal instead of polling an already-expired deadline.
    /// Clamped to [1, <paramref name="maxWaitMs"/>]: the 1 ms floor prevents a busy spin when
    /// a deadline has already passed (e.g. a muted partition defers its seal past linger).
    /// </summary>
    internal int GetMillisUntilEarliestLingerDeadline(int maxWaitMs)
    {
        if (Volatile.Read(ref _lingerReactivationPending) != 0)
        {
            return 1;
        }

        // Any batch holding an awaited produce seals on the shorter awaited window,
        // so the wait horizon must shrink to it while such a batch is pending.
        double effectiveLingerMs = Volatile.Read(ref _pendingAwaitedProduceCount) > 0
            ? PartitionBatch.GetAwaitedLingerWindowMilliseconds(_options.LingerMs)
            : _options.LingerMs;

        long oldestTicks = Volatile.Read(ref _oldestBatchCreatedTicks);
        if (oldestTicks == long.MaxValue && HasUnsealedBatches())
        {
            return Math.Max(1, maxWaitMs);
        }

        double elapsedMs = oldestTicks == long.MaxValue
            ? 0.0
            : Stopwatch.GetElapsedTime(oldestTicks).TotalMilliseconds;

        double remainingMs = effectiveLingerMs - elapsedMs;
        return Math.Clamp((int)Math.Ceiling(remainingMs), 1, Math.Max(1, maxWaitMs));
    }

    /// <summary>
    /// Registers a shutdown token with the wakeup signal so cancellation wakes the sender loop
    /// without per-wait allocation. Must be called once before the sender loop starts waiting.
    /// </summary>
    internal void RegisterWakeupShutdownToken(CancellationToken cancellationToken)
    {
        _wakeupSignal.RegisterShutdownToken(cancellationToken);
    }

    internal void RegisterLingerWakeupShutdownToken(CancellationToken cancellationToken)
    {
        _lingerWakeupSignal.RegisterShutdownToken(cancellationToken);
    }

    internal int PartitionDequeCountForTest => _partitionDeques.Count;

    internal long GetPartitionQueueBytes(string topic, int partition)
    {
        return _partitionDeques.TryGetValue(new TopicPartition(topic, partition), out PartitionDeque? pd)
            ? Math.Max(0, Volatile.Read(ref pd.QueueBytes.Value))
            : 0;
    }

    // Called only when a metadata refresh would otherwise expire this producer's interest in the topic.
    internal bool HasPendingDelivery(string topicName, TopicInfo? topic)
    {
        if (topic is { Partitions.Count: > 0 })
        {
            foreach (PartitionInfo partition in topic.Partitions)
            {
                if (_partitionDeques.TryGetValue(new TopicPartition(topicName, partition.PartitionIndex), out PartitionDeque? deque)
                    && HasPendingDelivery(deque))
                {
                    return true;
                }
            }
        }
        else
        {
            // A broker can omit the topic or return an error without partitions while a batch still needs routing.
            foreach ((TopicPartition partition, PartitionDeque deque) in _partitionDeques)
            {
                if (partition.Topic == topicName && HasPendingDelivery(deque))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasPendingDelivery(PartitionDeque deque)
    {
        using var guard = new SpinLockGuard(ref deque.Lock);
        return deque.CurrentBatch is not null || deque.RotationInProgress || deque.Count != 0
            || Volatile.Read(ref deque.QueueBytes.Value) != 0 || Volatile.Read(ref deque.SlowPathAppendCount) != 0
            || Volatile.Read(ref deque.AppendWorkerItemCount) != 0;
    }

    internal void SetPartitionQueueBytesForTest(string topic, int partition, long bytes)
    {
        Volatile.Write(ref GetOrCreateDeque(topic, partition).QueueBytes.Value, bytes);
    }

    internal int GetOpenBatchRecordCountForTest(string topic, int partition)
    {
        return GetOrCreateDeque(topic, partition).CurrentBatch?.RecordCount ?? 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ResolvePartitionDequeForTest(string topic, int partition)
    {
        return GetOrCreateDeque(topic, partition).Partition + 1;
    }

    public RecordAccumulator(
        ProducerOptions options,
        CompressionCodecRegistry? compressionCodecs = null,
        ILogger? logger = null,
        Action<string, int>? onBatchComplete = null,
        Action<string, int, int, int>? onRecordAppended = null,
        Func<string, int, int>? resolveLeaderId = null)
    {
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _options = options;
#if NET
        BatchDeliveryTags = new(options.ClientId);
#endif
        _serializeBatchesPerPartition = options.MaxInFlightRequestsPerConnection <= 1;
        _compressionCodecs = compressionCodecs;
        _onBatchComplete = onBatchComplete;
        _onRecordAppended = onRecordAppended;
        _resolveLeaderId = resolveLeaderId;
        _unackedBudgetEnabled = options.DeliveryLatencyTargetMs > 0 && resolveLeaderId is not null;
        _admissionLeaseQuantumBytes = Math.Clamp(
            options.BatchSize,
            1,
            MaximumAdmissionLeaseQuantumBytes);
        _produceRequestDiagnosticsStartedAt = Stopwatch.GetTimestamp();
        if (options.EnableDeliveryDiagnostics)
        {
            _coalesceWidthCounts = new long[MaxTrackedCoalesceWidth + 2];
            _brokerProduceRequestCounters = new ConcurrentDictionary<int, ProducerRequestDiagnosticCounters>();
        }

        ProducerOptions.ValidateArenaCapacity(options.BatchSize, options.ArenaCapacity);
        if (!ProducerOptions.IsBufferMemoryAllocationStrategyDefined(
                options.BufferMemoryAllocationStrategy))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.BufferMemoryAllocationStrategy,
                "Unknown buffer memory allocation strategy.");
        }

        // Scale pool sizes with BufferMemory/BatchSize to prevent pool exhaustion.
        // Small batches (e.g., 16KB) create high batch churn (~6,250/sec at 100K msg/sec)
        // and need larger pools than the default 256 designed for 1MB batches.
        // Each size is bounded by what its pool actually keeps idle: pooled batches keep only
        // their completion arrays, and idle arenas live in the process-wide arena pool.
        long availableMemoryBytes = GetAvailableMemoryBytes();
        _accountsLiveArenas = options.BufferMemoryAllocationStrategy == BufferMemoryAllocationStrategy.Full;
        if (_accountsLiveArenas)
        {
            LiveArenaBudget.Shared.SetLimitFromAvailableMemory(availableMemoryBytes);
        }

        int arenaPoolSize = ComputePoolSize(options, availableMemoryBytes);
        int batchPoolSize = ComputeBatchPoolSize(options, options.BufferMemory, availableMemoryBytes);
        // Full-arena producers register with the process-wide arena pool last, once nothing
        // else in the constructor can throw, so a failed construction leaves no registration.
        if (options.BufferMemoryAllocationStrategy != BufferMemoryAllocationStrategy.Full)
        {
            IncrementalBatchBuffer.RatchetPoolSize(
                batchPoolSize * ReadyBatchPoolSizeRatio,
                options.BatchSize);
        }
        // ReadyBatch lifecycle spans seal→send→response→cleanup (longer than PartitionBatch),
        // so its pool needs to be larger to avoid exhaustion under sustained throughput.
        _readyBatchPool = new ReadyBatchPool(maxPoolSize: batchPoolSize * ReadyBatchPoolSizeRatio, failureObserver: this);
        _batchPool = new PartitionBatchPool(options, _compressionRatioEstimator, maxPoolSize: batchPoolSize);
        _batchPool.SetReadyBatchPool(_readyBatchPool); // Wire up pools
        _maxBufferMemory = (long)options.BufferMemory;
        _maxBufferedRecords = options.MaxBufferedRecords;

        // PendingAppend pool for the zero-allocation slow path.
        // Pool size scales with max connections × max in-flight.
        PoolSizing.ProducerPoolSizes producerPoolSizes = PoolSizing.ForProducer(options.BufferMemory, options.BatchSize,
            options.MaxInFlightRequestsPerConnection, options.MaxConnectionsPerBroker);
        _pendingAppendPool = new PendingAppendPool(producerPoolSizes.PendingAppends);
        _pendingAppendPool.PreWarm(Math.Min(producerPoolSizes.PendingAppends / 4, 32));

        // Pre-warm a small number of pool entries to cover initial burst without
        // excessive upfront memory usage. The pools grow lazily on demand after this.
        // ReadyBatch is lightweight (no arena), so warm more of those.
        // Each BatchArena is a ~BatchSize POH buffer, so pre-warm only a handful
        // (e.g., 8 × 1MB = 8MB for default settings).
        int arenaPreWarmCount = Math.Min(arenaPoolSize / 8, 16);
        _readyBatchPool.PreWarm(Math.Min(batchPoolSize, 32));
        _batchPool.PreWarm(Math.Min(batchPoolSize / 8, 16));
        if (options.BufferMemoryAllocationStrategy != BufferMemoryAllocationStrategy.Full)
        {
            IncrementalBatchBuffer.PreWarm(
                Math.Min(batchPoolSize * ReadyBatchPoolSizeRatio, 256),
                options.BatchSize);
        }

        // Create per-partition-affine append worker channels.
        // Each channel is SingleReader (one worker) but allows multiple writers (caller threads).
        _appendWorkerCount = Math.Clamp(Environment.ProcessorCount, 1, MaxAppendWorkers);
        _appendWorkerChannels = new Channel<AppendWorkItem>[_appendWorkerCount];
        for (int i = 0; i < _appendWorkerCount; i++)
        {
            _appendWorkerChannels[i] = Channel.CreateUnbounded<AppendWorkItem>(
                new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        }

        _appendWorkerQueuedSequences = new long[_appendWorkerCount * AppendWorkerSequenceStride];
        _appendWorkerProcessedSequences = new long[_appendWorkerCount * AppendWorkerSequenceStride];

        if (options.BufferMemoryAllocationStrategy == BufferMemoryAllocationStrategy.Full)
        {
            _arenaPoolRegistration = RegisterAndPreWarmArenas(options, arenaPoolSize, arenaPreWarmCount, availableMemoryBytes);
        }
    }

    private static BatchArena.ArenaPoolRegistration RegisterAndPreWarmArenas(
        ProducerOptions options,
        int poolSize,
        int preWarmCount,
        long availableMemoryBytes)
    {
        ArenaPoolLimit limit = CreateArenaPoolLimit(options, options.BufferMemory, poolSize, availableMemoryBytes);
        int arenaCapacity = ProducerOptions.GetEffectiveArenaCapacity(options.BatchSize, options.ArenaCapacity);
        // Pre-warming allocates pinned arenas and can run out of memory; the accumulator is then
        // never constructed, so DisposeAsync cannot release the registration.
        return RegisterThen(
            () => BatchArena.Register(limit),
            () => BatchArena.PreWarm(preWarmCount, arenaCapacity));
    }

    private static ArenaPoolLimit CreateArenaPoolLimit(
        ProducerOptions options,
        ulong bufferMemory,
        int poolSize,
        long availableMemoryBytes)
    {
        return new(
            poolSize,
            ComputeMemoryBoundedPoolSize(options, bufferMemory, availableMemoryBytes),
            ComputeRetainedArenaBytes(options, bufferMemory, availableMemoryBytes));
    }

    /// <summary>
    /// Registers, then runs <paramref name="afterRegistration"/>; disposes the registration and
    /// rethrows if it fails. Runs once per producer construction.
    /// </summary>
    internal static TRegistration RegisterThen<TRegistration>(
        Func<TRegistration> register,
        Action afterRegistration)
        where TRegistration : IDisposable
    {
        TRegistration registration = register();
        try
        {
            afterRegistration();
            return registration;
        }
        catch
        {
            registration.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Smallest pool size the memory bound can produce, so batch rotation still reuses storage.
    /// </summary>
    internal const int MinimumPoolSize = 1;

    /// <summary>
    /// Idle batch storage may use at most 1/<c>RetainedMemoryDivisor</c> of the memory
    /// available to the GC. In a container this is the GC heap limit (75% of the memory limit
    /// by default), so a 384Mi pod keeps at most ~29MB of idle arenas in the process-wide
    /// arena pool, and at most that much in completion arrays in each batch pool.
    /// </summary>
    internal const int RetainedMemoryDivisor = 10;

    /// <summary>
    /// Computes the arena pool slots this producer requests: the churn size (BufferMemory/BatchSize,
    /// clamped) bounded by how many arenas fit its retained-memory budget. At high throughput,
    /// batches cycle through: create → fill → seal → send → response → cleanup → pool, so the
    /// pool must cover peak in-flight batch count to avoid heap allocations.
    /// See <see cref="ComputeBatchPoolSize"/> for the batch pools.
    /// </summary>
    internal static int ComputePoolSize(ProducerOptions options)
    {
        return ComputePoolSize(options, GetAvailableMemoryBytes());
    }

    /// <inheritdoc cref="ComputePoolSize(ProducerOptions)"/>
    /// <param name="options">Producer options.</param>
    /// <param name="availableMemoryBytes">
    /// Memory available to the GC, or 0 when unknown. See <see cref="ComputeMemoryBoundedPoolSize(ProducerOptions, long)"/>.
    /// </param>
    internal static int ComputePoolSize(ProducerOptions options, long availableMemoryBytes)
    {
        return ComputePoolSize(options, options.BufferMemory, availableMemoryBytes);
    }

    /// <summary>
    /// Pool size for <paramref name="bufferMemory"/>, which differs from
    /// <see cref="ProducerOptions.BufferMemory"/> after an auto-tuned budget rebalance.
    /// </summary>
    internal static int ComputePoolSize(ProducerOptions options, ulong bufferMemory, long availableMemoryBytes)
    {
        // BufferMemory / BatchSize gives the max batch count the buffer can hold.
        // Divide by 4: most batches are either filling or in-flight, not all in the pool
        // simultaneously. The pool grows lazily on miss, so undersizing causes a few extra
        // allocations during ramp-up but avoids excessive steady-state POH retention.
        // With default 256MB/1MB = 256 batches, pool = max(64, 128) = 128 (DefaultPoolSize floor), ~140MB of arenas.
        int batchCapacity = (int)Math.Min(bufferMemory / (ulong)Math.Max(options.BatchSize, 1), int.MaxValue);
        int churnPoolSize = Math.Clamp(batchCapacity / 4, BatchArena.DefaultPoolSize, BatchArena.MaxPoolSizeCap);
        return Math.Min(churnPoolSize, ComputeMemoryBoundedPoolSize(options, bufferMemory, availableMemoryBytes));
    }

    /// <summary>
    /// Size of the <see cref="PartitionBatchPool"/> and ReadyBatch pool for
    /// <paramref name="bufferMemory"/>. Pooled batches keep no arena, only their completion
    /// array (at most <see cref="ProducerContainerPools.MaxRecordArrayLength"/> references,
    /// 256KB), so the churn size is bounded by how many of those arrays fit the retained-memory
    /// budget, not by arena size.
    /// </summary>
    internal static int ComputeBatchPoolSize(ProducerOptions options, ulong bufferMemory, long availableMemoryBytes)
    {
        int batchCapacity = (int)Math.Min(bufferMemory / (ulong)Math.Max(options.BatchSize, 1), int.MaxValue);
        int churnPoolSize = Math.Clamp(batchCapacity / 4, BatchArena.DefaultPoolSize, BatchArena.MaxPoolSizeCap);
        // Each slot can hold two arrays: one in a pooled batch and one in the batch pool's
        // reuse queue (awaited batches hand theirs back through it). No arena floor applies:
        // these pools hold no arenas, whatever the strategy.
        // Arrays grow with the records in a batch, and pools keep them up to MaxRecordArrayLength
        // (longer ones are dropped), so charge each retained array at that length.
        long completionArrayBytes = (long)ProducerContainerPools.MaxRecordArrayLength * IntPtr.Size;
        long fitting = ComputeRetainedBudgetBytes(bufferMemory, availableMemoryBytes)
            / (CompletionArraysPerBatchPoolSlot * completionArrayBytes);
        return (int)Math.Clamp(Math.Min(churnPoolSize, fitting), MinimumPoolSize, BatchArena.MaxPoolSizeCap);
    }

    /// <summary>Completion arrays one batch-pool slot can keep: its batch's and one queued for reuse.</summary>
    internal const int CompletionArraysPerBatchPoolSlot = 2;

    /// <summary>
    /// Largest pool size whose idle batch storage fits the producer's memory bound.
    /// </summary>
    /// <remarks>
    /// With <see cref="BufferMemoryAllocationStrategy.Full"/>, every idle arena is a full
    /// BatchSize + 12.5% (or ArenaCapacity) whether or not a batch ever filled it. Idle arenas
    /// live only in the process-wide arena pool, which holds them to
    /// <see cref="ComputeRetainedArenaBytes(ProducerOptions, long)"/> bytes; pooled batches rent
    /// theirs on reuse. Arenas are pinned and allocated without zeroing, so untouched pages are
    /// invisible to container RSS metrics while still counting against the GC heap limit. The bound is
    /// <see cref="ComputeRetainedArenaBytes(ProducerOptions, long)"/> divided by the arena size, and never below
    /// <see cref="MinimumPoolSize"/>. <see cref="BufferMemoryAllocationStrategy.Incremental"/>
    /// batches return their chunks before pooling, so no arena bound applies to them.
    /// </remarks>
    internal static int ComputeMemoryBoundedPoolSize(ProducerOptions options, long availableMemoryBytes)
    {
        return ComputeMemoryBoundedPoolSize(options, options.BufferMemory, availableMemoryBytes);
    }

    private static int ComputeMemoryBoundedPoolSize(
        ProducerOptions options,
        ulong bufferMemory,
        long availableMemoryBytes)
    {
        if (options.BufferMemoryAllocationStrategy != BufferMemoryAllocationStrategy.Full)
        {
            return BatchArena.MaxPoolSizeCap;
        }

        ulong batchCount = (ulong)ComputeRetainedArenaBytes(options, bufferMemory, availableMemoryBytes)
            / (ulong)GetPooledArenaCapacity(options);
        return (int)Math.Clamp(batchCount, (ulong)MinimumPoolSize, (ulong)BatchArena.MaxPoolSizeCap);
    }

    /// <summary>
    /// Idle arena bytes this producer lets the process-wide arena pool keep: the smaller of
    /// BufferMemory and 1/<see cref="RetainedMemoryDivisor"/> of
    /// <paramref name="availableMemoryBytes"/> (0 means unknown and applies only BufferMemory),
    /// but at least one arena so batch rotation can reuse storage.
    /// </summary>
    internal static long ComputeRetainedArenaBytes(ProducerOptions options, long availableMemoryBytes)
    {
        return ComputeRetainedArenaBytes(options, options.BufferMemory, availableMemoryBytes);
    }

    private static long ComputeRetainedArenaBytes(
        ProducerOptions options,
        ulong bufferMemory,
        long availableMemoryBytes)
    {
        return Math.Max(ComputeRetainedBudgetBytes(bufferMemory, availableMemoryBytes), GetPooledArenaCapacity(options));
    }

    /// <summary>
    /// Idle-storage budget: the smaller of <paramref name="bufferMemory"/> and
    /// 1/<see cref="RetainedMemoryDivisor"/> of <paramref name="availableMemoryBytes"/>
    /// (0 means unknown and applies only BufferMemory).
    /// </summary>
    internal static long ComputeRetainedBudgetBytes(ulong bufferMemory, long availableMemoryBytes)
    {
        long retainedBytes = (long)Math.Min(bufferMemory, long.MaxValue);
        if (availableMemoryBytes > 0)
        {
            retainedBytes = Math.Min(retainedBytes, availableMemoryBytes / RetainedMemoryDivisor);
        }

        return retainedBytes;
    }

    private static int GetPooledArenaCapacity(ProducerOptions options)
    {
        return ProducerOptions.GetEffectiveArenaCapacity(Math.Max(options.BatchSize, 1), options.ArenaCapacity);
    }

    private static long GetAvailableMemoryBytes()
    {
        return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
    }

    /// <summary>
    /// Drains one ReadyBatch from any non-empty partition deque.
    /// Used by tests to simulate sender loop draining without MetadataManager.
    /// </summary>
    internal bool TryDrainBatch([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ReadyBatch? batch)
    {
        foreach (KeyValuePair<TopicPartition, PartitionDeque> kvp in _partitionDeques)
        {
            if (TryDrainBatch(kvp.Key, out batch))
            {
                return true;
            }
        }

        batch = null;
        return false;
    }

    /// <summary>
    /// Drains one ReadyBatch from the given partition's deque. Like <see cref="TryDrainBatch(out ReadyBatch?)"/>
    /// this is a test-only sender-loop stand-in, but partition-targeted so strict allocation-gate
    /// tests can drain without the all-deques enumerator allocation on the measuring thread.
    /// </summary>
    internal bool TryDrainBatch(
        TopicPartition topicPartition,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ReadyBatch? batch)
    {
        if (_partitionDeques.TryGetValue(topicPartition, out PartitionDeque? pd))
        {
            using var guard = new SpinLockGuard(ref pd.Lock);
            batch = pd.PollFirst();
            return batch is not null;
        }

        batch = null;
        return false;
    }

    /// <summary>
    /// Test-only sender stand-in that observes the production publication order: a sealed batch
    /// is visible only through its <see cref="_readyPartitions"/> notification, which the sealing
    /// thread enqueues after its last touch of the <see cref="ReadyBatch"/>. The deque-polling
    /// <see cref="TryDrainBatch(out ReadyBatch?)"/> can hand a batch to a concurrent drainer before
    /// that publication, so recycling it races the sealer's <c>StartPreSerialization</c>. Single
    /// consumer, like <see cref="Ready"/>; notifications for partitions without a queued batch
    /// (duplicates) are dropped.
    /// </summary>
    internal bool TryDrainPublishedBatch([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ReadyBatch? batch)
    {
        while (_readyPartitions.TryDequeue(out TopicPartition topicPartition))
        {
            if (!_partitionDeques.TryGetValue(topicPartition, out PartitionDeque? pd))
            {
                continue;
            }

            using var guard = new SpinLockGuard(ref pd.Lock);
            if (pd.Count > 0)
            {
                batch = pd.PollFirst()!;
                return true;
            }
        }

        batch = null;
        return false;
    }

    /// <summary>
    /// Returns a ReadyBatch to the pool for reuse.
    /// Called by KafkaProducer after batch is processed.
    /// </summary>
    internal void ReturnReadyBatch(ReadyBatch batch)
    {
        if (!TryClaimReadyBatchReturn(batch))
        {
            ProducerDebugCounters.RecordReadyBatchDuplicateReturn();
            return;
        }

        CompleteClaimedReadyBatchReturn(batch);
    }

    /// <summary>
    /// Releases accounting and pool ownership for a sender-owned batch that failed during
    /// pre-serialization. The cleanup pin keeps the expected incarnation stable while this
    /// path claims the sole pool return.
    /// </summary>
    internal bool TryCleanupFailedPreSerializationBatch(ReadyBatch batch, int expectedGeneration)
    {
        if (!batch.TryAcquireCleanupPin(expectedGeneration))
        {
            return false;
        }

        bool returnClaimed = false;
        try
        {
            returnClaimed = batch.IsSendCompleted && TryClaimReadyBatchReturn(batch);
            if (returnClaimed)
            {
                try
                {
                    ReleaseBatchMemory(batch);
                }
                catch (Exception cleanupEx)
                {
                    LogBatchCleanupStepFailed(cleanupEx);
                }

                try
                {
                    OnBatchExitsPipeline(batch);
                }
                catch (Exception cleanupEx)
                {
                    LogBatchCleanupStepFailed(cleanupEx);
                }
            }
        }
        finally
        {
            batch.ReleaseResourcePin();
        }

        if (returnClaimed)
        {
            CompleteClaimedReadyBatchReturn(batch);
        }

        return returnClaimed;
    }

    /// <summary>
    /// Publishes completion of generation-safe terminal bookkeeping and returns the batch
    /// without touching it after a racing return owner can recycle it.
    /// </summary>
    internal void CompleteTerminalBookkeepingAndReturnReadyBatch(ReadyBatch batch)
    {
        // Claim before publishing completion. If another path already owns the return, it is
        // waiting on the bookkeeping flag and may recycle the object immediately after the
        // volatile write below, so this method must not access batch again in that case.
        bool returnClaimed = TryClaimReadyBatchReturn(batch);
        batch.CompleteTerminalBookkeeping();

        if (returnClaimed)
        {
            CompleteClaimedReadyBatchReturn(batch);
        }
    }

    private static bool TryClaimReadyBatchReturn(ReadyBatch batch)
    {
        // Atomic guard: only the first caller returns the batch to the pool.
        // Multiple paths may race during disposal; a double-return lets two renters share
        // the same object and causes silent data corruption.
        return Interlocked.Exchange(ref batch._returnedToPool, 1) == 0;
    }

    private void CompleteClaimedReadyBatchReturn(ReadyBatch batch)
    {
        batch.WaitForPreSerializationIfStarted();
        batch.WaitForResourcePins();
        batch.WaitForCleanupIfStarted();
        batch.WaitForMemoryReleaseIfStarted();
        batch.WaitForTerminalBookkeeping();

        // Registration is protected by a resource pin, so release recovery only after all
        // pins and terminal bookkeeping finish. This also keeps newer work fenced until the
        // recovered batch is fully disposed. Only the pool-return owner reaches this point.
        if (batch.TryCompleteLoopExitRecovery())
        {
            UnmutePartition(batch.TopicPartition);
        }

        _readyBatchPool.Return(batch);
    }

    /// <summary>
    /// Starts per-partition-affine append worker tasks.
    /// Each worker processes appends for partitions where (partition % workerCount == workerIndex),
    /// enabling cross-partition parallelism while preserving per-partition ordering.
    /// </summary>
    internal void StartAppendWorkers(CancellationToken cancellationToken)
    {
        // Store the token for lazy start. Workers are created on first EnqueueAppend call
        // to avoid allocating dedicated threads for fire-and-forget producers.
        // CancellationToken is a struct containing a single CancellationTokenSource reference;
        // its copy is a pointer-width write, atomic on all .NET platforms.
        // Volatile.Write on _appendWorkersReady provides a release fence, ensuring the token
        // store is visible to threads that read _appendWorkersReady via Volatile.Read (acquire).
        _appendWorkerCancellationToken = cancellationToken;
        Volatile.Write(ref _appendWorkersReady, 1);
    }

    private void EnsureAppendWorkersStarted()
    {
        if (Volatile.Read(ref _appendWorkersStarted) != 0)
        {
            return;
        }

        // Ensure StartAppendWorkers has been called (token is stored).
        // Without workers, items sit in the channel forever and the caller's
        // completion source never resolves, causing ProduceAsync to hang.
        // Skip check if disposed — the channel is closed and TryWrite will fail
        // with ObjectDisposedException, which is the expected post-disposal behavior.
        if (Volatile.Read(ref _appendWorkersReady) == 0)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return; // Let TryWrite fail with ObjectDisposedException
            }

            throw new InvalidOperationException("EnqueueAppend called before StartAppendWorkers");
        }

        if (Interlocked.CompareExchange(ref _appendWorkersStarted, 1, 0) != 0)
        {
            return;
        }

        // Other producers can already queue items here, before the tasks below are published.
        BeforeAppendWorkerTasksPublishedForTest?.Invoke();

        // Build the array locally, then publish atomically so DisposeAsync
        // never observes a partially-populated array with null Task entries.
        // The field is volatile, so the assignment is a release-fence store.
        var tasks = new Task[_appendWorkerCount];
        for (int i = 0; i < _appendWorkerCount; i++)
        {
            int workerIndex = i;
            tasks[i] = Task.Factory.StartNew(
                () => ProcessAppendWorkerAsync(workerIndex, _appendWorkerCancellationToken),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
        }

        _appendWorkerTasks = tasks;
    }

    /// <summary>
    /// Worker loop that processes append work items from its dedicated channel.
    /// Each worker handles a subset of partitions, so AppendAsync calls for the same
    /// partition are always serialized through a single worker — no contention.
    /// </summary>
    private async Task ProcessAppendWorkerAsync(int workerIndex, CancellationToken cancellationToken)
    {
        ChannelReader<AppendWorkItem> reader = _appendWorkerChannels[workerIndex].Reader;
        await foreach (AppendWorkItem workItem in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (workItem.DeferredAppend is { } deferredAppend)
            {
                try
                {
                    // Queued before a PurgeOptions.Queue purge, whose scan of the pending queue
                    // could not reach it here (#3723).
                    if (workItem.QueuePurgeEpoch != Volatile.Read(ref _queuePurgeEpoch))
                    {
                        Exception purgeException = Volatile.Read(ref _queuePurgeException)!;
                        if (deferredAppend.TryFail(purgeException, workItem.DeferredGeneration))
                        {
                            ReportFailedRecords(
                                new TopicPartition(workItem.Topic, workItem.Partition), recordCount: 1, purgeException);
                        }
                    }
                    else
                    {
                        EnqueuePendingAppend(deferredAppend, workItem.DeferredGeneration);
                    }
                }
                finally
                {
                    ReleaseAppendWorkItem(in workItem, workerIndex);
                }

                continue;
            }

            bool appendStarted = false;
            try
            {
                workItem.CancellationToken.ThrowIfCancellationRequested();

                // Admitted before a transaction abort that has since started: the record belongs
                // to the aborted transaction and must not join whatever follows it. This early
                // exit only saves the memory reservation; the append commit point validates the
                // generation again under the partition lock, which is what makes it binding.
                if (workItem.TransactionalGeneration != NoTransactionalGeneration
                    && workItem.TransactionalGeneration != Volatile.Read(ref _transactionalAppendGeneration))
                {
                    CleanupWorkItemResources(in workItem);
                    PooledCompletionSource.TrySetException(
                        workItem.Completion,
                        CreateStaleTransactionalAppendException());
                    continue;
                }

                // Queued before a PurgeOptions.Queue purge: the purge drops records buffered
                // locally, and this one sat in the channel where the purge's scan cannot reach.
                if (workItem.QueuePurgeEpoch != Volatile.Read(ref _queuePurgeEpoch))
                {
                    CleanupWorkItemResources(in workItem);
                    Exception purgeException = Volatile.Read(ref _queuePurgeException)!;
                    PooledCompletionSource.TrySetException(workItem.Completion, purgeException);
                    ReportFailedRecords(
                        new TopicPartition(workItem.Topic, workItem.Partition), recordCount: 1, purgeException);
                    continue;
                }

                BeforeAppendWorkerAppendForTest?.Invoke();
                appendStarted = true;
                ValueTask<bool> appendTask = AppendAsync(
                    workItem.Topic,
                    workItem.Partition,
                    workItem.Timestamp,
                    workItem.Key,
                    workItem.Value,
                    workItem.Headers,
                    workItem.HeaderCount,
                    workItem.Completion,
                    null,
                    workItem.CancellationToken,
                    partitionCount: workItem.PartitionCount,
                    transactionalGeneration: workItem.TransactionalGeneration);

                // AppendAsync has already returned the record's pooled resources.
                if (!await appendTask.ConfigureAwait(false))
                {
                    var disposedException = new ObjectDisposedException(nameof(RecordAccumulator));
                    PooledCompletionSource.TrySetException(workItem.Completion, disposedException);
                    ReportFailedRecords(
                        new TopicPartition(workItem.Topic, workItem.Partition), recordCount: 1, disposedException);
                }
            }
            catch (OperationCanceledException) when (workItem.CancellationToken.IsCancellationRequested)
            {
                if (!appendStarted)
                {
                    CleanupWorkItemResources(in workItem);
                }

                PooledCompletionSource.TrySetCanceled(workItem.Completion, workItem.CancellationToken);
            }
            catch (Exception ex)
            {
                OnTransactionalAppendFailed?.Invoke(ex, workItem.TransactionalGeneration);
                PooledCompletionSource.TrySetException(workItem.Completion, ex);
            }
            finally
            {
                ReleaseAppendWorkItem(in workItem, workerIndex);
            }
        }
    }

    /// <summary>
    /// Releases the per-partition counts and the flush checkpoint slot of a work item that the
    /// worker, a rejected channel write, or disposal has finished with.
    /// </summary>
    private void ReleaseAppendWorkItem(in AppendWorkItem workItem, int workerIndex)
    {
        PartitionDeque pd = GetOrCreateDeque(workItem.Topic, workItem.Partition);
        Interlocked.Decrement(ref pd.AppendWorkerItemCount);
        // A deferred pending append holds its own FIFO count until it completes.
        if (workItem.DeferredAppend is null)
        {
            Interlocked.Decrement(ref pd.SlowPathAppendCount);
        }

        MarkAppendWorkItemProcessed(workerIndex);
    }

    /// <summary>
    /// Returns pooled resources owned by a work item back to their respective ArrayPools.
    /// Called when the work item will NOT be processed by AppendAsync (exception, cancellation, disposal).
    /// On the success path, AppendAsync/TryAppend takes ownership of these resources.
    /// </summary>
    private static void CleanupWorkItemResources(in AppendWorkItem workItem)
    {
        workItem.Key.Return();
        workItem.Value.Return();
        ReturnPooledHeaders(workItem.Headers, workItem.HeaderCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ReturnPooledHeaders(Header[]? headers, int headerCount)
    {
        if (headers is null)
        {
            return;
        }

        // Headers keeps deferred tracing headers at the tail so cleanup remains O(1) without
        // clearing every live element in the rented array.
        int lastHeaderIndex = headerCount - 1;
        if ((uint)lastHeaderIndex < (uint)headers.Length)
        {
            if (headers[lastHeaderIndex].HasDeferredTraceparent)
            {
                headers[lastHeaderIndex] = default;
            }
            else if (lastHeaderIndex > 0 && headers[lastHeaderIndex - 1].HasDeferredTraceparent)
            {
                headers[lastHeaderIndex - 1] = default;
            }
        }

        ProducerContainerPools.Headers.Return(headers);
    }

    /// <summary>
    /// Enqueues a record for append by a per-partition-affine worker.
    /// Partition is used to route the work item to a specific worker channel,
    /// ensuring all appends for the same partition are processed sequentially.
    /// </summary>
    internal void EnqueueAppend(
        string topic,
        int partition,
        long timestamp,
        PooledMemory key,
        PooledMemory value,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata> completion,
        CancellationToken cancellationToken,
        int partitionCount = 0,
        int? transactionalGeneration = null)
    {
        EnsureAppendWorkersStarted();
        int workerIndex = (int)((uint)partition % (uint)_appendWorkerCount);
        var workItem = new AppendWorkItem(topic, partition, partitionCount, timestamp, key, value,
            headers, headerCount, completion,
            transactionalGeneration ?? NoTransactionalGeneration, Volatile.Read(ref _queuePurgeEpoch),
            cancellationToken);

        PartitionDeque pd = AcquireAppendReference(topic, partition, incrementWorkerCount: false);
        Interlocked.Increment(ref pd.AppendWorkerItemCount);

        // Counted before the write: a flush that reads this sequence after this call returned
        // then waits for this item (see WaitForAppendWorkerCheckpointAsync).
        Interlocked.Increment(ref _appendWorkerQueuedSequences[workerIndex * AppendWorkerSequenceStride]);
        if (!_appendWorkerChannels[workerIndex].Writer.TryWrite(workItem))
        {
            ReleaseAppendWorkItem(in workItem, workerIndex);
            CleanupWorkItemResources(in workItem);
            var disposedException = new ObjectDisposedException(nameof(RecordAccumulator));
            PooledCompletionSource.TrySetException(completion, disposedException);
            ReportFailedRecords(new TopicPartition(topic, partition), recordCount: 1, disposedException);
        }
    }

    /// <summary>
    /// Queues an already-serialized record for the slow-path append worker with the caller's
    /// completion source (the ProduceAsync backpressure handoff, issue #2444). Copies the spans
    /// to pooled memory before enqueueing. Owns cleanup of every passed resource from this call
    /// on, including when it throws synchronously, so callers never risk a double return.
    /// </summary>
    internal void EnqueueAppendFromSpans(
        string topic,
        int partition,
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata> completion,
        CancellationToken cancellationToken,
        int partitionCount = 0,
        int? transactionalGeneration = null)
    {
        PooledMemory key = PooledMemory.Null;
        PooledMemory value = PooledMemory.Null;

        try
        {
            if (key.IsNull && !keyIsNull)
            {
                key = CopySpanToPooledMemory(keyData);
            }

            if (value.IsNull && !valueIsNull)
            {
                value = CopySpanToPooledMemory(valueData);
            }

            EnqueueAppend(topic, partition, timestamp, key, value, headers, headerCount,
                completion, cancellationToken, partitionCount, transactionalGeneration);
        }
        catch
        {
            // EnqueueAppend owns cleanup once it accepts the work item; a synchronous
            // throw (disposal race in worker startup) leaves ownership here.
            key.Return();
            value.Return();
            ReturnPooledHeaders(headers, headerCount);
            throw;
        }
    }

    /// <summary>
    /// Rents a new PartitionBatch from the pool and configures it with current transaction state.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PartitionBatch RentBatch(TopicPartition topicPartition, int partitionCount)
    {
        PartitionBatch batch = _batchPool.Rent(topicPartition, partitionCount);
        batch.SetTransactionState(ProducerId, ProducerEpoch, IsTransactional);
        if (_accountsLiveArenas)
        {
            ChargeLiveArena(batch);
        }

        return batch;
    }

    /// <summary>
    /// Rents a batch for an append that needs one. Returns null with the failure when the
    /// batch's arena could not be allocated even after releasing idle arenas, so the append loop
    /// can hand back its rotation and sealed batch before failing or waiting. Per batch.
    /// </summary>
    private PartitionBatch? TryRentBatch(
        TopicPartition topicPartition,
        int partitionCount,
        out ProduceException? arenaFailure)
    {
        try
        {
            arenaFailure = null;
            PartitionBatch batch = RentBatch(topicPartition, partitionCount);
            if (s_perRecordTestHooks)
            {
                AfterRentBatchForTest?.Invoke();
            }

            return batch;
        }
        catch (OutOfMemoryException)
        {
            // Fall through to the single retry below.
        }
        catch (ProduceException ex) when (ex.Kind == ProduceErrorKind.ArenaAllocationFailed)
        {
            arenaFailure = ex;
            return null;
        }

        return RetryRentBatchAfterOutOfMemory(topicPartition, partitionCount, out arenaFailure);
    }

    /// <summary>
    /// The batch's arena allocation threw <see cref="OutOfMemoryException"/>: releases the idle
    /// pooled arenas and retries once, then reports the failure as
    /// <see cref="ProduceErrorKind.ArenaAllocationFailed"/>. Out-of-memory path only.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private PartitionBatch? RetryRentBatchAfterOutOfMemory(
        TopicPartition topicPartition,
        int partitionCount,
        out ProduceException? arenaFailure)
    {
        BatchArena.ReleaseIdleArenasAfterOutOfMemory();
        try
        {
            arenaFailure = null;
            return RentBatch(topicPartition, partitionCount);
        }
        catch (OutOfMemoryException ex)
        {
            arenaFailure = BatchArena.CreateAllocationFailedException(
                ProducerOptions.GetEffectiveArenaCapacity(_options.BatchSize, _options.ArenaCapacity),
                ex);
            return null;
        }
        catch (ProduceException ex) when (ex.Kind == ProduceErrorKind.ArenaAllocationFailed)
        {
            arenaFailure = ex;
            return null;
        }
    }

    /// <summary>
    /// Counts a newly rented batch's arena as live. When live arenas exceed the allowance, the
    /// arena's capacity is also charged against BufferMemory (possibly past the limit: the record
    /// that needed the batch is already reserved), so later appends back-pressure until arenas are
    /// released. Once per batch.
    /// </summary>
    private void ChargeLiveArena(PartitionBatch batch)
    {
        int capacity = batch.ArenaCapacity;
        if (capacity == 0)
        {
            return;
        }

        LiveArenaBudget budget = _liveArenaBudget;
        Interlocked.Increment(ref _liveArenaCount);
        batch.SetArenaCharge(this, budget, capacity, AcquireLiveArenaBytes(budget, capacity));
    }

    /// <summary>
    /// Counts <paramref name="bytes"/> of arena as live and, when live arenas now exceed the
    /// allowance, charges them against BufferMemory. Returns the BufferMemory bytes charged, which
    /// the batch passes back to <see cref="ReleaseLiveArena"/>. Per batch, or per arena growth.
    /// </summary>
    internal int AcquireLiveArenaBytes(LiveArenaBudget budget, int bytes)
    {
        if (budget.Acquire(bytes))
        {
            return 0;
        }

        Interlocked.Add(ref _bufferedBytes.Value, bytes);
        Interlocked.Add(ref _arenaChargedBytes, bytes);
        return bytes;
    }

    /// <summary>
    /// Releases what <see cref="ChargeLiveArena"/> counted, when the batch's arena is released:
    /// at ReadyBatch cleanup, or when a batch that never sealed is pooled or discarded. Exactly
    /// once per charged batch, from the same places that already release BufferMemory.
    /// </summary>
    /// <param name="drainInline">
    /// True for ReadyBatch cleanup (the sender's completion path), which drains pending appends
    /// inline like any BufferMemory release. False for a PartitionBatch that never sealed (an
    /// unused rental or a discarded batch): append and abort paths return those while they may
    /// hold a partition's rotation gate or run inside the drain owner's scan, where an inline
    /// drain could serve an append to that same partition and spin on the gate this thread holds.
    /// Those releases queue the drain instead. The released bytes are the same either way.
    /// </param>
    internal void ReleaseLiveArena(LiveArenaBudget budget, int liveBytes, int chargedBytes, bool drainInline)
    {
        budget.Release(liveBytes);
        // Callers run this after the arena is back in the pool (or dropped), so an append
        // retried by the debt release below can rent it.
        Interlocked.Decrement(ref _liveArenaCount);
        bool drainDeferred = false;
        if (chargedBytes != 0)
        {
            Interlocked.Add(ref _arenaChargedBytes, -chargedBytes);
            if (drainInline)
            {
                ReleaseMemory(chargedBytes);
            }
            else
            {
                ReleaseMemoryWithoutDrain(chargedBytes);
                drainDeferred = true;
            }
        }

        // An arena allocation that ran out of GC heap filled BufferMemory until a live arena
        // was released (TryConvertReservationToArenaDebt). Read after the decrement: the debt
        // is published before its owner re-reads the count, so one of the two releases it.
        // One read per batch; releases on that path only.
        if (Volatile.Read(ref _arenaDebtBytes) != 0)
        {
            drainDeferred |= ReleaseArenaDebt(drainInline);
        }

        if (drainDeferred)
        {
            QueueDeferredPendingAppendDrain();
        }
    }

    /// <summary>
    /// Drains pending appends on a thread-pool thread, for a release that must not drain
    /// inline (see <see cref="ReleaseLiveArena"/>). Coalesced: at most one queued at a time.
    /// Over-allowance and out-of-memory paths only.
    /// </summary>
    private void QueueDeferredPendingAppendDrain()
    {
        if (Interlocked.CompareExchange(ref _deferredPendingAppendDrainQueued, 1, 0) != 0)
        {
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(s_deferredPendingAppendDrain, this);
    }

    private static readonly WaitCallback s_deferredPendingAppendDrain = static state =>
    {
        var accumulator = (RecordAccumulator)state!;
        // Clear before draining: a release that lands during this drain queues another one.
        Volatile.Write(ref accumulator._deferredPendingAppendDrainQueued, 0);
        accumulator.DrainPendingAppends();
        accumulator.SignalBufferSpaceAvailable();
    };

    /// <summary>
    /// After an arena allocation ran out of GC heap: while arenas of this producer are live
    /// (open or in-flight batches), turns the record's BufferMemory reservation into a debt that
    /// fills BufferMemory, so the record (re-queued by the caller) and every later append
    /// back-pressure, bounded by max.block.ms and their cancellation tokens, until a batch
    /// releases its arena. Returns false, leaving the reservation alone, when no live arena can
    /// be released. Error path only.
    /// </summary>
    private bool TryConvertReservationToArenaDebt(int recordSize)
    {
        Interlocked.Increment(ref _arenaAllocationFailures);
        if (Volatile.Read(ref _liveArenaCount) == 0)
        {
            return false;
        }

        // Fill BufferMemory before publishing the debt, so a concurrent release never subtracts
        // bytes that were not added yet.
        long fill = Math.Max(0, Volatile.Read(ref _maxBufferMemory) - Volatile.Read(ref _bufferedBytes.Value));
        if (fill > 0)
        {
            Interlocked.Add(ref _bufferedBytes.Value, fill);
        }

        Interlocked.Add(ref _arenaDebtBytes, recordSize + fill);
        // The debt holds the bytes; the caller re-queues the record, which reserves its record
        // slot again when it is drained. The debt fills BufferMemory, so no drain is due here.
        ReleaseBufferedRecordsWithoutDrain(1);

        // ReleaseLiveArena decrements the live count before it reads the debt. If the last live
        // arena was released before the debt was published, nothing would release it.
        if (Volatile.Read(ref _liveArenaCount) == 0)
        {
            ReleaseArenaDebt();
        }

        return true;
    }

    /// <summary>Releases the BufferMemory held by <see cref="TryConvertReservationToArenaDebt"/>.</summary>
    /// <returns>True when debt was released but not drained (<paramref name="drain"/> false).</returns>
    private bool ReleaseArenaDebt(bool drain = true)
    {
        long debt = Interlocked.Exchange(ref _arenaDebtBytes, 0);
        if (debt <= 0)
        {
            return false;
        }

        Interlocked.Add(ref _bufferedBytes.Value, -debt);
        if (!drain)
        {
            return true;
        }

        // Inside the drain owner's scan the call below returns without requesting a pass
        // (#2207); the owner checks this flag and rescans the appends it re-queued.
        if (s_threadInPendingAppendDrainScan)
        {
            _arenaDebtReleasedDuringDrainScan = true;
        }

        DrainPendingAppends();
        SignalBufferSpaceAvailable();
        return false;
    }

    /// <summary>
    /// Test hook: runs on the appending thread after an append rented a new batch, before it
    /// installs the batch. Compiled out unless per-record test hooks are enabled.
    /// </summary>
    internal Action? AfterRentBatchForTest;

    /// <summary>Test seam: replaces the live-arena budget before the first append.</summary>
    internal void UseLiveArenaBudgetForTest(LiveArenaBudget budget)
    {
        _liveArenaBudget = budget;
    }

    /// <summary>BufferMemory bytes currently charged for arenas created over the allowance.</summary>
    internal long ArenaChargedBytes => Volatile.Read(ref _arenaChargedBytes);

    /// <summary>BufferMemory bytes filled until an in-flight batch frees its arena.</summary>
    internal long ArenaDebtBytes => Volatile.Read(ref _arenaDebtBytes);

    // The per-RecordAccumulator L1 makes producer switches O(1) on one thread. A weak per-thread
    // conflict cache keeps partition-affine producer threads isolated without retaining accumulator
    // graphs after disposal. Both are direct-mapped: round-robin partitions otherwise fall through
    // to the ConcurrentDictionary on every message. The slot mixes a topic hash into the
    // partition, since every topic numbers its partitions from 0: indexing by partition alone made
    // two topics, or more than DequeCacheSize partitions, evict each other on every message.
    private const int DequeCacheIndexBits = 6;
    private const int DequeCacheSize = 1 << DequeCacheIndexBits;
    private const int DequeCacheMask = DequeCacheSize - 1;
    private const int DequeThreadCacheWays = 2;
    private const int DequeThreadCacheSize = DequeCacheSize * DequeThreadCacheWays;

    [ThreadStatic]
    private static WeakReference<PartitionDeque>?[]? s_threadPartitionDequeCache;

    private readonly PartitionDeque?[] _partitionDequeCache = new PartitionDeque?[DequeCacheSize];

    /// <summary>
    /// Gets or creates the PartitionDeque for a topic-partition pair.
    /// Uses a direct-mapped L1 owned by this RecordAccumulator and a weak per-thread conflict cache
    /// to avoid ConcurrentDictionary lookup for partition-affine, round-robin, and multi-producer workers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private PartitionDeque GetOrCreateDeque(string topic, int partition)
    {
        int cacheIndex = GetDequeCacheIndex(topic, partition);
        PartitionDeque? cached = Volatile.Read(ref _partitionDequeCache[cacheIndex]);
        if (Volatile.Read(ref _disposed) == 0
            && cached is not null
            && IsDequeCacheMatch(cached, topic, partition))
        {
            return cached;
        }

        return GetOrCreateDequeCacheMiss(topic, partition, cacheIndex);
    }

    /// <summary>
    /// Direct-mapped cache slot for a topic-partition: a per-topic offset plus the partition.
    /// The offset reads only the length and the first and last characters, packed into one key
    /// and mixed by a single multiply whose top bits select the offset: O(1) per message, it
    /// separates the topic names a multi-topic producer typically uses, and equal strings that
    /// are not the same instance still share a slot. Adding the partition keeps any 64
    /// consecutive partitions of one topic in distinct slots. This runs on every lookup, so it
    /// stays to one multiply.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetDequeCacheIndex(string topic, int partition)
    {
        int length = topic.Length;
        uint topicKey = length == 0
            ? 0u
            : (uint)length ^ ((uint)topic[0] << 8) ^ ((uint)topic[length - 1] << 16);
        int topicOffset = (int)((topicKey * 0x9E3779B1u) >> (32 - DequeCacheIndexBits));
        return (topicOffset + partition) & DequeCacheMask;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private PartitionDeque GetOrCreateDequeCacheMiss(string topic, int partition, int cacheIndex)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            WeakReference<PartitionDeque>?[]? threadCache = s_threadPartitionDequeCache;
            if (TryGetThreadCacheMatch(threadCache, cacheIndex, topic, partition, out PartitionDeque cached))
            {
                return cached;
            }

            return GetOrCreateDequeSlow(topic, partition, cacheIndex, threadCache);
        }

        return GetOrCreateDequeSlow(topic, partition, cacheIndex, s_threadPartitionDequeCache);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetThreadCacheMatch(
        WeakReference<PartitionDeque>?[]? threadCache,
        int cacheIndex,
        string topic,
        int partition,
        out PartitionDeque cached)
    {
        if (threadCache is not null)
        {
            int firstIndex = cacheIndex << 1;
            if (IsThreadCacheEntryMatch(threadCache[firstIndex], topic, partition, out cached)
                || IsThreadCacheEntryMatch(threadCache[firstIndex + 1], topic, partition, out cached))
            {
                return true;
            }
        }

        cached = null!;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsThreadCacheEntryMatch(
        WeakReference<PartitionDeque>? weakEntry,
        string topic,
        int partition,
        out PartitionDeque cached)
    {
        if (weakEntry is not null
            && weakEntry.TryGetTarget(out cached!)
            && ReferenceEquals(cached.Owner, this)
            && IsDequeCacheMatch(cached, topic, partition))
        {
            return true;
        }

        cached = null!;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDequeCacheMatch(
        PartitionDeque cached,
        string topic,
        int partition)
    {
        return cached.Partition == partition
            && string.Equals(cached.Topic, topic, StringComparison.Ordinal)
            && Volatile.Read(ref cached.Retired) == 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CacheDequeForCurrentThread(
        WeakReference<PartitionDeque>?[]? threadCache,
        int cacheIndex,
        PartitionDeque deque)
    {
        if (threadCache is null)
        {
            threadCache = new WeakReference<PartitionDeque>?[DequeThreadCacheSize];
            s_threadPartitionDequeCache = threadCache;
        }

        int firstIndex = cacheIndex << 1;
        WeakReference<PartitionDeque>? firstEntry = threadCache[firstIndex];
        if (firstEntry is null)
        {
            threadCache[firstIndex] = new WeakReference<PartitionDeque>(deque);
            return;
        }

        if (!firstEntry.TryGetTarget(out PartitionDeque? firstCached))
        {
            firstEntry.SetTarget(deque);
            return;
        }

        if (ReferenceEquals(firstCached, deque))
        {
            return;
        }

        int secondIndex = firstIndex + 1;
        WeakReference<PartitionDeque>? secondEntry = threadCache[secondIndex];
        if (secondEntry is null)
        {
            threadCache[secondIndex] = new WeakReference<PartitionDeque>(deque);
        }
        else if (!secondEntry.TryGetTarget(out PartitionDeque? secondCached) || !ReferenceEquals(secondCached, deque))
        {
            secondEntry.SetTarget(deque);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private PartitionDeque GetOrCreateDequeSlow(
        string topic,
        int partition,
        int cacheIndex,
        WeakReference<PartitionDeque>?[]? threadCache)
    {
        var tp = new TopicPartition(topic, partition);
        while (true)
        {
            PartitionDeque deque = GetOrCreateDeque(tp);
            Interlocked.Exchange(ref _partitionDequeCache[cacheIndex], deque);
            if (Volatile.Read(ref deque.Retired) == 0)
            {
                CacheDequeForCurrentThread(threadCache, cacheIndex, deque);
                return deque;
            }

            // Retirement may have cleared this slot between dictionary lookup and publication.
            Interlocked.CompareExchange(ref _partitionDequeCache[cacheIndex], null, deque);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TrackCurrentBatchForLinger(PartitionDeque pd, TopicPartition topicPartition, PartitionBatch batch)
    {
        Volatile.Write(ref pd.LingerDeferred, 0);
        int observedSweepVersion = Volatile.Read(ref _lingerSweepVersion);
        bool shortensDeadline = TrackOldestBatchCreated(batch.CreatedAtStopwatchTimestamp);
        QueueLingerPartition(
            pd,
            topicPartition,
            signalLingerLoop: shortensDeadline,
            signalOnConcurrentSweep: true,
            observedSweepVersion);
    }

    private bool TrackOldestBatchCreated(long createdTicks)
    {
        long current = Volatile.Read(ref _oldestBatchCreatedTicks);
        while (createdTicks < current)
        {
            long original = Interlocked.CompareExchange(ref _oldestBatchCreatedTicks, createdTicks, current);
            if (original == current)
            {
                return true;
            }

            current = original;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void QueueLingerPartition(
        PartitionDeque pd,
        TopicPartition topicPartition,
        bool signalLingerLoop)
    {
        QueueLingerPartition(
            pd,
            topicPartition,
            signalLingerLoop,
            signalOnConcurrentSweep: false,
            observedSweepVersion: 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void QueueLingerPartition(
        PartitionDeque pd,
        TopicPartition topicPartition,
        bool signalLingerLoop,
        bool signalOnConcurrentSweep,
        int observedSweepVersion)
    {
        // Steady-state awaited appends land in a partition that is already queued, so a plain
        // read answers them; the exchange stays the single-enqueuer arbiter for the 0 -> 1
        // transition. Only dequeue clears the flag, so batch rotation cannot duplicate
        // an outstanding partition notification. An appender that reads 1 has its record
        // in a queued partition or in one the sweep is about to visit.
        if (Volatile.Read(ref pd.LingerQueued) == 0
            && Interlocked.Exchange(ref pd.LingerQueued, 1) == 0)
        {
            _lingerPartitions.Enqueue(topicPartition);
        }
        // A queued notification can cover a replacement batch. Its new deadline or
        // a concurrent sweep still requires a wakeup even when no enqueue is needed.
        if (signalLingerLoop
            || (signalOnConcurrentSweep
                && ((observedSweepVersion & 1) != 0
                    || Volatile.Read(ref _lingerSweepVersion) != observedSweepVersion)))
        {
            _lingerWakeupSignal.Signal();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MarkLingerPartitionDequeued(PartitionDeque pd)
    {
        Volatile.Write(ref pd.LingerQueued, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClearLingerPartitionTracking(PartitionDeque pd)
    {
        // Detaching a batch does not remove its outstanding partition notification.
        Volatile.Write(ref pd.LingerDeferred, 0);
    }

    private void ReactivateDeferredLinger(TopicPartition topicPartition, PartitionDeque pd)
    {
        if (Volatile.Read(ref pd.LingerDeferred) == 0
            || Volatile.Read(ref pd.QueueBytes.Value) > 0
            || IsMuted(pd)
            || Interlocked.CompareExchange(ref pd.LingerDeferred, 0, 1) != 1)
        {
            return;
        }

        QueueLingerPartition(pd, topicPartition, signalLingerLoop: false);
        Volatile.Write(ref _lingerReactivationPending, 1);
        _lingerWakeupSignal.Signal();
    }

    /// <summary>
    /// Async append method for all produce paths (fire-and-forget and awaitable).
    /// Hot path: if <see cref="TryReserveMemory"/> succeeds, completes synchronously with no async state machine.
    /// Cold path: awaits <see cref="ReserveMemoryAsync"/> when buffer memory is exhausted (backpressure).
    /// </summary>
    /// <returns>
    /// true if appended successfully, false if the accumulator is disposed. Takes ownership of the
    /// key, value and headers in every case.
    /// </returns>
    internal ValueTask<bool> AppendAsync(
        string topic,
        int partition,
        long timestamp,
        PooledMemory key,
        PooledMemory value,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        CancellationToken cancellationToken,
        int partitionCount = 0,
        int transactionalGeneration = NoTransactionalGeneration)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            key.Return();
            value.Return();
            ReturnPooledHeaders(headers, headerCount);
            return new ValueTask<bool>(false);
        }

        PartitionDeque pd = GetOrCreateDeque(topic, partition);
        int recordSize;
        try
        {
            recordSize = PartitionBatch.EstimateRecordSize(key.Length, value.Length, headers, headerCount);
            ThrowIfRecordExceedsMaxRequestSize(
                pd, topic, partition, key.IsNull, key.Length, value.IsNull, value.Length,
                headers is null ? ReadOnlySpan<Header>.Empty : headers.AsSpan(0, headerCount), recordSize);
        }
        catch
        {
            key.Return();
            value.Return();
            ReturnPooledHeaders(headers, headerCount);
            throw;
        }

        // Hot path: non-blocking gate check + CAS reservation — no async state machine
        // allocated. An over-budget broker applies the same backpressure as a full buffer.
        if (TryAdmitAndReserve(pd, topic, partition, recordSize, out AdmissionReservation admissionReservation))
        {
            AppendCoreOutcome outcome = AppendPooledAfterReservationCore(pd, topic, partition, timestamp, key, value,
                headers, headerCount, completionSource, callback, recordSize, partitionCount,
                admissionReservation, transactionalGeneration);
            // ArenaWaitRequired (no arena for a new batch while batches are in flight): the arena
            // debt fills BufferMemory, so the cold path below queues the record until one frees its arena.
            if (outcome != AppendCoreOutcome.ArenaWaitRequired)
            {
                return new ValueTask<bool>(outcome == AppendCoreOutcome.Appended);
            }
        }

        // Cold path: buffer full or broker over budget — enqueue pooled PendingAppend
        // (zero async state machine allocation)
        return AppendSlowPathPooled(topic, partition, timestamp, key, value,
            headers, headerCount, completionSource, callback, recordSize, cancellationToken, partitionCount,
            transactionalGeneration);
    }

    /// <summary>
    /// Result of the append cores. <see cref="ArenaWaitRequired"/> means the record's new batch
    /// could not get an arena while batches were in flight: the reservation moved into the arena
    /// debt, the caller still owns the record and queues it behind BufferMemory backpressure.
    /// </summary>
    private enum AppendCoreOutcome : byte
    {
        /// <summary>Not appended: the accumulator is disposed or appends are closed.</summary>
        Rejected,
        Appended,
        ArenaWaitRequired,
    }

    private AppendCoreOutcome AppendPooledAfterReservationCore(
        PartitionDeque pd,
        string topic,
        int partition,
        long timestamp,
        PooledMemory key,
        PooledMemory value,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        int recordSize,
        int partitionCount,
        AdmissionReservation admissionReservation,
        int transactionalGeneration = NoTransactionalGeneration)
    {
        var topicPartition = new TopicPartition(topic, partition);
        ReadyBatch? sealedBatchToEnqueue = null;
        int sealedBatchBytesToRelease = 0;
        PartitionBatch? rentedBatch = null;
        ProduceException? arenaFailure = null;
        bool ownsRotation = false;
        bool ownsReservation = true;
        bool ownsRecordResources = true;
        bool drainPendingAfterAppend = false;
        var spinner = new SpinWait();

        void ReleaseOwnedAppendState()
        {
            if (ownsReservation)
            {
                ReleaseMemoryAndRecords(recordSize, records: 1);
                ReleaseAdmissionReservation(admissionReservation);
                ownsReservation = false;
            }

            if (ownsRecordResources)
            {
                key.Return();
                value.Return();
                ReturnPooledHeaders(headers, headerCount);
                ownsRecordResources = false;
            }
        }

        void ReleaseDetachedBatchBytesIfSafe()
        {
            if (!ownsRotation && sealedBatchToEnqueue is null && sealedBatchBytesToRelease > 0)
            {
                int bytesToRelease = sealedBatchBytesToRelease;
                sealedBatchBytesToRelease = 0;
                ReleaseMemory(bytesToRelease);
            }
        }

        try
        {
            while (true)
            {
                PartitionBatch? batchToComplete = null;
                PartitionBatch? batchToReturn = null;
                ReadyBatch? batchToPublish = null;
                ReadyBatch? batchToFail = null;
                bool waitForRotation = false;
                bool needBatch = false;
                bool appendSucceeded = false;
                bool disposed = false;
                bool messageTooLarge = false;
                int actualBytesAdded = 0;
                bool releaseRotationAfterPublish = false;
                bool releaseRotationAfterFail = false;
                bool arenaUnavailable = false;

                {
                    using SpinLockGuard guard = EnterLiveDequeLock(ref pd);

                    // A queued produce admitted before an abort that has since started (or even
                    // finished and reopened appends) carries a stale generation and is rejected
                    // here, at the commit point, not only when the worker dequeued it. The abort
                    // advances the generation before its purge takes this lock, so the check and
                    // the commit cannot straddle an abort. Non-transactional appends pass
                    // NoTransactionalGeneration and skip it.
                    if (Volatile.Read(ref _disposed) != 0
                        || Volatile.Read(ref _transactionalAppendsClosed) != 0
                        || IsStaleTransactionalGeneration(transactionalGeneration))
                    {
                        batchToReturn = rentedBatch;
                        rentedBatch = null;
                        batchToFail = sealedBatchToEnqueue;
                        sealedBatchToEnqueue = null;
                        if (ownsRotation)
                        {
                            // A sealed batch still to be failed keeps the rotation gate until
                            // FailUnpublishedCompletedBatch has failed its records, so a purge
                            // (and the abort waiting on it) cannot finish ahead of them.
                            releaseRotationAfterFail =
                                ClearRotationUnlessPublishPendingUnderLock(pd, batchToFail);
                            ownsRotation = false;
                        }

                        disposed = true;
                    }
                    else if ((pd.RotationInProgress && !ownsRotation) || pd.AppendInProgress)
                    {
                        waitForRotation = true;
                    }
                    else
                    {
                        if (sealedBatchToEnqueue is not null)
                        {
                            EnqueueCompletedBatchUnderLock(pd, sealedBatchToEnqueue);
                            batchToPublish = sealedBatchToEnqueue;
                            sealedBatchToEnqueue = null;
                        }

                        if (pd.CurrentBatch is { } currentBatch)
                        {
                            if (TryAppendToBatch(currentBatch, timestamp, key, value, headers, headerCount,
                                completionSource, callback, recordSize, out int appendedBytes,
                                out bool firstAwaitedProduceInBatch))
                            {
                                actualBytesAdded = appendedBytes;
                                drainPendingAfterAppend = CommitAdmissionReservationUnderLock(
                                    currentBatch,
                                    admissionReservation);
                                ownsReservation = false;
                                ownsRecordResources = false;
                                if (firstAwaitedProduceInBatch)
                                {
                                    TrackPendingAwaitedProduceBatch();
                                }

                                if (ShouldSealAppendedBatch(pd, currentBatch, completionSource))
                                {
                                    batchToComplete = DetachCurrentBatchForSealUnderLock(pd, currentBatch);
                                    ownsRotation = true;
                                }
                                else if (completionSource is not null)
                                {
                                    QueueLingerPartition(pd, topicPartition, signalLingerLoop: false);
                                }

                                batchToReturn = rentedBatch;
                                rentedBatch = null;
                                appendSucceeded = true;
                            }
                            else
                            {
                                batchToComplete = DetachCurrentBatchForSealUnderLock(pd, currentBatch);
                                ownsRotation = true;
                                needBatch = true;
                            }
                        }
                        else if (rentedBatch is null)
                        {
                            if (arenaFailure is null)
                            {
                                needBatch = true;
                            }
                            else
                            {
                                // No arena for the next batch: publish the sealed batch and hand
                                // the rotation back so this partition's other appenders proceed.
                                if (ownsRotation)
                                {
                                    releaseRotationAfterPublish =
                                        ClearRotationUnlessPublishPendingUnderLock(pd, batchToPublish);
                                    ownsRotation = false;
                                }

                                arenaUnavailable = true;
                            }
                        }
                        else
                        {
                            PartitionBatch newBatch = rentedBatch;
                            rentedBatch = null;
                            pd.CurrentBatch = newBatch;
                            Interlocked.Increment(ref _unsealedBatchCount);

                            // An oversized first record can need a larger arena than the batch
                            // rented; when the heap has no room for it, give the batch back and take
                            // the same back-pressure path as a failed rental.
                            bool appendedToNewBatch;
                            int appendedBytes;
                            bool firstAwaitedProduceInBatch;
                            try
                            {
                                appendedToNewBatch = TryAppendToBatch(newBatch, timestamp, key, value, headers,
                                    headerCount, completionSource, callback, recordSize, out appendedBytes,
                                    out firstAwaitedProduceInBatch);
                            }
                            catch (ProduceException ex) when (ex.Kind == ProduceErrorKind.ArenaAllocationFailed)
                            {
                                arenaFailure = ex;
                                arenaUnavailable = true;
                                appendedToNewBatch = false;
                                appendedBytes = 0;
                                firstAwaitedProduceInBatch = false;
                            }

                            if (appendedToNewBatch)
                            {
                                actualBytesAdded = appendedBytes;
                                drainPendingAfterAppend = CommitAdmissionReservationUnderLock(
                                    newBatch,
                                    admissionReservation);
                                ownsReservation = false;
                                ownsRecordResources = false;
                                if (firstAwaitedProduceInBatch)
                                {
                                    TrackPendingAwaitedProduceBatch();
                                }

                                if (ShouldSealAppendedBatch(pd, newBatch, completionSource))
                                {
                                    batchToComplete = DetachCurrentBatchForSealUnderLock(pd, newBatch);
                                    ownsRotation = true;
                                }
                                else
                                {
                                    TrackCurrentBatchForLinger(pd, topicPartition, newBatch);
                                    releaseRotationAfterPublish =
                                        ClearRotationUnlessPublishPendingUnderLock(pd, batchToPublish);
                                    ownsRotation = false;
                                }

                                appendSucceeded = true;
                            }
                            else
                            {
                                pd.CurrentBatch = null;
                                ClearLingerPartitionTracking(pd);
                                Interlocked.Decrement(ref _unsealedBatchCount);
                                releaseRotationAfterPublish =
                                    ClearRotationUnlessPublishPendingUnderLock(pd, batchToPublish);
                                ownsRotation = false;
                                batchToReturn = newBatch;
                                messageTooLarge = !arenaUnavailable;
                            }
                        }
                    }
                }

                if (batchToPublish is not null)
                {
                    PublishEnqueuedBatch(pd, batchToPublish, releaseRotationAfterPublish);
                }

                if (batchToReturn is not null)
                {
                    _batchPool.Return(batchToReturn);
                }

                if (batchToFail is not null)
                {
                    try
                    {
                        FailUnpublishedCompletedBatch(batchToFail, CreateAppendRejectedException());
                    }
                    finally
                    {
                        if (releaseRotationAfterFail)
                        {
                            ReleaseRotationGate(pd);
                        }
                    }
                }

                ReleaseDetachedBatchBytesIfSafe();

                if (disposed)
                {
                    ReleaseOwnedAppendState();
                    ThrowIfTransactionalAppendRejected();
                    return AppendCoreOutcome.Rejected;
                }

                if (messageTooLarge)
                {
                    ReleaseOwnedAppendState();
                    throw new KafkaException(ErrorCode.MessageTooLarge,
                        $"Record of size {recordSize} exceeds maximum batch size of {_options.BatchSize}");
                }

                if (arenaUnavailable)
                {
                    if (TryConvertReservationToArenaDebt(recordSize))
                    {
                        // The debt now holds the reservation; the caller keeps the record.
                        ownsReservation = false;
                        ownsRecordResources = false;
                        ReleaseAdmissionReservation(admissionReservation);
                        return AppendCoreOutcome.ArenaWaitRequired;
                    }

                    ReleaseOwnedAppendState();
                    throw arenaFailure!;
                }

                if (appendSucceeded)
                {
                    NotifyRecordAppended(topic, partition, actualBytesAdded, partitionCount);
                    if (batchToComplete is not null)
                    {
                        CompleteDetachedBatchAndPublish(pd, batchToComplete);
                        ownsRotation = false;
                    }

                    // A rotation whose new batch sealed at once still holds the rotated batch's
                    // seal refund; release it now that the rotation has been handed off.
                    ReleaseDetachedBatchBytesIfSafe();
                    if (drainPendingAfterAppend)
                    {
                        DrainPendingAppends();
                    }

                    return AppendCoreOutcome.Appended;
                }

                if (waitForRotation)
                {
                    spinner.SpinOnce();
                    continue;
                }

                if (batchToComplete is not null)
                {
                    try
                    {
                        sealedBatchToEnqueue = CompleteDetachedBatch(
                            batchToComplete,
                            out sealedBatchBytesToRelease,
                            releaseMemoryOnFailure: false,
                            rotatingDeque: pd);
                        if (sealedBatchToEnqueue is not null)
                        {
                            AttributeUntrackedBudget(
                                sealedBatchToEnqueue,
                                ResolveAndCacheUnackedBudget(pd, topic, partition));
                            AfterTwoPhaseRotationCompletedForTest?.Invoke();
                        }
                    }
                    catch
                    {
                        ClearRotationAndReleaseDetachedBatchBytes(pd, ref sealedBatchBytesToRelease);
                        throw;
                    }
                }

                if (needBatch && rentedBatch is null)
                {
                    rentedBatch = TryRentBatch(topicPartition, partitionCount, out arenaFailure);
                }
            }
        }
        catch
        {
            ReleaseOwnedAppendState();
            throw;
        }
    }

    /// <summary>
    /// Zero-allocation slow path using pooled <see cref="PendingAppend"/>.
    /// Enqueues the operation and returns a <see cref="ValueTask{T}"/> backed by the pooled source.
    /// Drain serves it when <see cref="ReleaseMemory"/> frees buffer space.
    /// </summary>
    private ValueTask<bool> AppendSlowPathPooled(
        string topic,
        int partition,
        long timestamp,
        PooledMemory key,
        PooledMemory value,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        int recordSize,
        CancellationToken cancellationToken,
        int partitionCount = 0,
        int transactionalGeneration = NoTransactionalGeneration,
        bool checkAppendWorker = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            key.Return();
            value.Return();
            ReturnPooledHeaders(headers, headerCount);
            var alreadyDisposedException = new ObjectDisposedException(nameof(RecordAccumulator));
            ReportFailedRecords(new TopicPartition(topic, partition), recordCount: 1, alreadyDisposedException);
            return new ValueTask<bool>(Task.FromException<bool>(alreadyDisposedException));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            key.Return();
            value.Return();
            ReturnPooledHeaders(headers, headerCount);
            return new ValueTask<bool>(Task.FromException<bool>(new OperationCanceledException(cancellationToken)));
        }

        ulong maxBufferMemory = (ulong)Volatile.Read(ref _maxBufferMemory);
        if ((ulong)recordSize > maxBufferMemory)
        {
            key.Return();
            value.Return();
            ReturnPooledHeaders(headers, headerCount);
            return new ValueTask<bool>(Task.FromException<bool>(
                CreateBufferMemoryExceededException(topic, partition, recordSize, maxBufferMemory)));
        }

        (long startTicks, long deadline) = BeginReservationWait(recordSize);

        PendingAppend op = _pendingAppendPool.Rent();
        op.Initialize(topic, partition, partitionCount, timestamp, key, value, headers, headerCount,
            completionSource, callback, recordSize, startTicks, deadline,
            this, _pendingAppendPool, cancellationToken);
        op.TransactionalGeneration = transactionalGeneration;
        // Captured before enqueue: nobody can return this rental to the pool until the caller
        // receives the ValueTask below, so the generation still names it here.
        int generation = op.Generation;

        bool wasQueueEmpty = false;
        bool enqueueRejected;
        if (checkAppendWorker && Volatile.Read(ref GetOrCreateDeque(topic, partition).AppendWorkerItemCount) != 0)
        {
            // An append worker still holds earlier records for this partition. Queue this one
            // behind them in the same worker channel, which moves it into the pending queue only
            // after those records were appended (#3784). The caller's value task and the
            // max.block.ms deadline already run from here.
            enqueueRejected = !TryEnqueueBehindAppendWorker(topic, partition, op, generation);
        }
        else
        {
            lock (_pendingAppendQueueLock)
            {
                enqueueRejected = Volatile.Read(ref _disposed) != 0;
                if (!enqueueRejected)
                {
                    wasQueueEmpty = _pendingAppends.IsEmpty;
                    _pendingAppends.Enqueue(new QueuedPendingAppend(op, generation));
                }
            }
        }

        // DisposeAsync serializes its final drain with this check. Once disposal starts,
        // ownership cannot enter the queue after that drain has completed.
        if (enqueueRejected)
        {
            var disposedException = new ObjectDisposedException(nameof(RecordAccumulator));
            if (op.TryFail(disposedException))
            {
                // Caller gets a pre-built exception ValueTask, so nobody will call GetResult
                // on this op. Manually return it to the pool to avoid leaking.
                op.ReturnToPoolAfterTryFail();
                ReportFailedRecords(new TopicPartition(topic, partition), recordCount: 1, disposedException);
                return new ValueTask<bool>(Task.FromException<bool>(disposedException));
            }
        }

        // Close the release TOCTOU window for the first queued operation. Later waiters are
        // woken by terminal broker-byte or BufferMemory release, unless a release drained while
        // this append's failed reservation was still charged and nothing releases again.
        // A reclaim that released unassigned batch leases has drained the queue already.
        if (!enqueueRejected
            && !ReclaimBufferLeases()
            && (wasQueueEmpty || HasRoomForQueuedAppend()))
        {
            DrainPendingAppends();
        }

        return new ValueTask<bool>(op, op.Version);
    }

    private static ProduceException CreateBufferMemoryExceededException(
        string topic, int partition, int recordSize, ulong maxBufferMemory)
    {
        return new(ErrorCode.MessageTooLarge,
            $"Record reservation size {recordSize} bytes exceeds BufferMemory of {maxBufferMemory} bytes.")
        {
            Topic = topic,
            Partition = partition
        };
    }

    /// <summary>
    /// Writes a pending append to the worker channel that owns its partition, behind the
    /// partition's earlier worker items. Returns false when the channel is closed for disposal;
    /// the caller then still owns <paramref name="op"/>.
    /// </summary>
    private bool TryEnqueueBehindAppendWorker(string topic, int partition, PendingAppend op, int generation)
    {
        int workerIndex = (int)((uint)partition % (uint)_appendWorkerCount);
        var workItem = new AppendWorkItem(topic, partition, op, generation,
            Volatile.Read(ref _queuePurgeEpoch));
        AcquireAppendReference(topic, partition, incrementWorkerCount: true);
        Interlocked.Increment(ref _appendWorkerQueuedSequences[workerIndex * AppendWorkerSequenceStride]);
        if (_appendWorkerChannels[workerIndex].Writer.TryWrite(workItem))
        {
            return true;
        }

        ReleaseAppendWorkItem(in workItem, workerIndex);
        return false;
    }

    /// <summary>
    /// Moves a pending append that waited behind an append worker into the pending queue. The
    /// rental may have timed out or been cancelled meanwhile; its generation then no longer
    /// matches and the drain skips the entry.
    /// </summary>
    private void EnqueuePendingAppend(PendingAppend op, int generation)
    {
        if (!op.IsPending(generation))
        {
            return;
        }

        bool wasQueueEmpty = false;
        bool enqueueRejected;
        lock (_pendingAppendQueueLock)
        {
            enqueueRejected = Volatile.Read(ref _disposed) != 0;
            if (!enqueueRejected)
            {
                wasQueueEmpty = _pendingAppends.IsEmpty;
                _pendingAppends.Enqueue(new QueuedPendingAppend(op, generation));
            }
        }

        // Disposal's final drain may already have run; the caller still awaits this rental.
        if (enqueueRejected)
        {
            // Read first: the instance can be reused once it has failed.
            var topicPartition = new TopicPartition(op.Topic, op.Partition);
            var disposedException = new ObjectDisposedException(nameof(RecordAccumulator));
            if (op.TryFail(disposedException, generation))
            {
                ReportFailedRecords(topicPartition, recordCount: 1, disposedException);
            }
        }
        else if (!ReclaimBufferLeases() && (wasQueueEmpty || HasRoomForQueuedAppend()))
        {
            DrainPendingAppends();
        }
    }

    /// <summary>
    /// Non-blocking variant of Append for the ProduceAsync fast path.
    /// Returns false when buffer is full (caller falls back to async slow path)
    /// OR when the accumulator is disposed.
    /// Retained for pooled-memory append coverage; production ProduceAsync uses
    /// <see cref="TryAppendFromSpansWithCompletion(string, int, long, ReadOnlySpan{byte}, bool, ReadOnlySpan{byte}, bool, ReadOnlySpan{Header}, PooledValueTaskSource{RecordMetadata}, int, int)"/>
    /// to avoid per-message data-array rents.
    /// </summary>
    internal bool TryAppendWithCompletion(
        string topic,
        int partition,
        long timestamp,
        PooledMemory key,
        PooledMemory value,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata> completionSource,
        int partitionCount = 0)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        PartitionDeque pd = GetOrCreateDeque(topic, partition);
        int recordSize;
        try
        {
            recordSize = PartitionBatch.EstimateRecordSize(key.Length, value.Length, headers, headerCount);
            ThrowIfRecordExceedsMaxRequestSize(
                pd, topic, partition, key.IsNull, key.Length, value.IsNull, value.Length,
                headers is null ? ReadOnlySpan<Header>.Empty : headers.AsSpan(0, headerCount), recordSize);
        }
        catch
        {
            key.Return();
            value.Return();
            ReturnPooledHeaders(headers, headerCount);
            throw;
        }

        // Try the admission gate + non-blocking memory reservation. If the buffer is full
        // or the destination broker is over its unacked-byte budget, return false so the
        // caller (ProduceAsync fast path) falls back to the async path.
        if (!TryAdmitAndReserve(pd, topic, partition, recordSize, out AdmissionReservation admissionReservation))
        {
            return false;
        }

        // On ArenaWaitRequired the caller keeps the record and takes the async path, which waits
        // behind the arena debt.
        return AppendPooledAfterReservationCore(pd, topic, partition, timestamp, key, value, headers, headerCount,
            completionSource, callback: null, recordSize, partitionCount, admissionReservation)
            == AppendCoreOutcome.Appended;
    }

    /// <summary>
    /// Non-blocking span variant for the ProduceAsync fast path.
    /// Stores the completion source in the batch while copying serialized key/value bytes
    /// into the batch arena instead of renting per-message pooled arrays.
    /// </summary>
    internal bool TryAppendFromSpansWithCompletion(
        string topic,
        int partition,
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata> completionSource,
        int partitionCount = 0,
        int transactionalGeneration = NoTransactionalGeneration)
    {
        return TryAppendFromSpansWithCompletionCore(
            topic, partition, timestamp, keyData, keyIsNull, valueData, valueIsNull,
            headers is null ? ReadOnlySpan<Header>.Empty : headers.AsSpan(0, headerCount),
            pooledHeaders: headers, completionSource, partitionCount, transactionalGeneration);
    }

    /// <summary>
    /// <see cref="TryAppendFromSpansWithCompletion(string, int, long, ReadOnlySpan{byte}, bool, ReadOnlySpan{byte}, bool, Header[], int, PooledValueTaskSource{RecordMetadata}, int, int)"/>
    /// for headers the caller owns and keeps (a stack buffer, for example): the single-lock path
    /// encodes them in place, and only a record that misses it rents a pooled copy. On
    /// <see langword="false"/> the caller still owns the headers and the record.
    /// </summary>
    internal bool TryAppendFromSpansWithCompletion(
        string topic,
        int partition,
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        ReadOnlySpan<Header> borrowedHeaders,
        PooledValueTaskSource<RecordMetadata> completionSource,
        int partitionCount,
        int transactionalGeneration)
    {
        return TryAppendFromSpansWithCompletionCore(
            topic, partition, timestamp, keyData, keyIsNull, valueData, valueIsNull,
            borrowedHeaders, pooledHeaders: null, completionSource, partitionCount, transactionalGeneration);
    }

    /// <param name="headers">The record's headers.</param>
    /// <param name="pooledHeaders">
    /// The pooled array behind <paramref name="headers"/>, which the caller keeps on
    /// <see langword="false"/> and this method returns on success; <see langword="null"/> when
    /// the headers are borrowed.
    /// </param>
    private bool TryAppendFromSpansWithCompletionCore(
        string topic,
        int partition,
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        ReadOnlySpan<Header> headers,
        Header[]? pooledHeaders,
        PooledValueTaskSource<RecordMetadata> completionSource,
        int partitionCount,
        int transactionalGeneration)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        PartitionDeque pd = GetOrCreateDeque(topic, partition);
        int keyLength = keyIsNull ? 0 : keyData.Length;
        int valueLength = valueIsNull ? 0 : valueData.Length;
        int recordSize = PartitionBatch.EstimateRecordSize(
            keyLength, valueLength, headers, out int headersEncodedSize, out bool headersEncodeUnderLock);
        ThrowIfRecordExceedsMaxRequestSize(
            pd, topic, partition, keyIsNull, keyLength, valueIsNull, valueLength,
            headers, recordSize);

        // A MemoryManager-backed header value runs caller code to produce its span, which must not
        // run under the partition lock: those records encode outside it on the reservation path.
        if (headersEncodeUnderLock
            && TryAppendFromSpansSingleLock(pd, topic, partition, timestamp, keyData, keyIsNull,
                valueData, valueIsNull, headers, headersEncodedSize, completionSource, callback: null,
                recordSize, partitionCount, transactionalGeneration))
        {
            ReturnPooledHeaders(pooledHeaders, headers.Length);
            return true;
        }

        if (!TryAdmitAndReserve(pd, topic, partition, recordSize, out AdmissionReservation admissionReservation))
        {
            return false;
        }

        // The reservation path keeps the headers in a pooled array. Borrowed headers get a copy
        // that this call owns: the caller keeps its own headers whatever the outcome.
        bool ownsHeaderCopy = pooledHeaders is null && !headers.IsEmpty;
        Header[]? appendHeaders = ownsHeaderCopy ? RentPooledHeaders(headers) : pooledHeaders;

        // On ArenaWaitRequired the caller keeps the record and hands it to the slow path, which
        // waits behind the arena debt until an in-flight batch frees its arena.
        AppendCoreOutcome outcome = AppendFromSpansAfterReservationCore(pd, topic, partition, timestamp, keyData,
            keyIsNull, valueData, valueIsNull, appendHeaders, headers.Length, completionSource, callback: null,
            recordSize, partitionCount, returnHeadersOnFailure: ownsHeaderCopy, admissionReservation,
            transactionalGeneration);
        if (ownsHeaderCopy && outcome == AppendCoreOutcome.ArenaWaitRequired)
        {
            ReturnPooledHeaders(appendHeaders, headers.Length);
        }

        return outcome == AppendCoreOutcome.Appended;
    }

    /// <summary>
    /// Copies <paramref name="headers"/> into an array rented from the producer header pool, which
    /// <see cref="ReturnPooledHeaders"/> returns.
    /// </summary>
    internal static Header[] RentPooledHeaders(ReadOnlySpan<Header> headers)
    {
        Header[] pooled = ProducerContainerPools.Headers.Rent(headers.Length);
        headers.CopyTo(pooled);
        return pooled;
    }

    /// <summary>
    /// Synchronous append-under-lock logic for span-based append after memory has been reserved.
    /// </summary>
    private AppendCoreOutcome AppendFromSpansAfterReservationCore(
        PartitionDeque pd,
        string topic,
        int partition,
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        int recordSize,
        int partitionCount,
        bool returnHeadersOnFailure,
        AdmissionReservation admissionReservation,
        int transactionalGeneration)
    {
        // Records normally commit in TryAppendFromSpansSingleLock; this path runs after that
        // attempt yielded (a two-phase appender held the admission slot, rotation or an encode
        // was in progress, or the batch was full) or was skipped (a MemoryManager-backed header
        // value), and the caller took the admission reservation. When the current batch has room by now, encode and commit under one
        // partition-lock acquisition instead of publishing AppendInProgress and reacquiring
        // the lock after encoding. Rotation and header paths retain the two-phase protocol.
        if (headers is null && headerCount == 0)
        {
            bool appendCommitted = false;
            try
            {
                if (TryAppendFromSpansToCurrentBatchFast(
                    pd,
                    topic,
                    partition,
                    timestamp,
                    keyData,
                    keyIsNull,
                    valueData,
                    valueIsNull,
                    completionSource,
                    callback,
                    recordSize,
                    partitionCount,
                    admissionReservation,
                    transactionalGeneration,
                    out appendCommitted))
                {
                    return AppendCoreOutcome.Appended;
                }
            }
            catch
            {
                if (!appendCommitted)
                {
                    ReleaseMemoryAndRecords(recordSize, records: 1);
                    ReleaseAdmissionReservation(admissionReservation);
                }

                throw;
            }
        }

        var topicPartition = new TopicPartition(topic, partition);
        ReadyBatch? sealedBatchToEnqueue = null;
        int sealedBatchBytesToRelease = 0;
        PartitionBatch? rentedBatch = null;
        ProduceException? arenaFailure = null;
        bool ownsRotation = false;
        bool ownsReservation = true;
        bool ownsHeaderResources = returnHeadersOnFailure;
        bool drainPendingAfterAppend = false;
        var spinner = new SpinWait();

        void ReleaseOwnedAppendState()
        {
            if (ownsReservation)
            {
                ReleaseMemoryAndRecords(recordSize, records: 1);
                ReleaseAdmissionReservation(admissionReservation);
                ownsReservation = false;
            }

            if (ownsHeaderResources)
            {
                ReturnPooledHeaders(headers, headerCount);
                ownsHeaderResources = false;
            }
        }

        void ReleaseDetachedBatchBytesIfSafe()
        {
            if (!ownsRotation && sealedBatchToEnqueue is null && sealedBatchBytesToRelease > 0)
            {
                int bytesToRelease = sealedBatchBytesToRelease;
                sealedBatchBytesToRelease = 0;
                ReleaseMemory(bytesToRelease);
            }
        }

        void ClearAppendAndRotationInProgressUnderLock()
        {
            ClearAppendInProgressUnderLock(pd);
            if (ownsRotation)
            {
                ClearRotationInProgressUnderLock(pd);
                ownsRotation = false;
            }
        }

        try
        {
            while (true)
            {
                PartitionBatch? batchToComplete = null;
                PartitionBatch? batchToReturn = null;
                ReadyBatch? batchToPublish = null;
                ReadyBatch? batchToFail = null;
                PartitionBatch? reservedAppendBatch = null;
                PartitionBatch.ReservedRecordAppend reservedAppend = default;
                bool waitForRotation = false;
                bool needBatch = false;
                bool appendReserved = false;
                bool reservedAppendStartedNewBatch = false;
                bool disposed = false;
                bool messageTooLarge = false;
                int reservedActualBytesAdded = 0;
                bool reservedFirstAwaitedProduceInBatch = false;
                bool releaseRotationAfterPublish = false;
                bool releaseRotationAfterFail = false;
                bool arenaUnavailable = false;

                {
                    using SpinLockGuard guard = EnterLiveDequeLock(ref pd);

                    if (Volatile.Read(ref _disposed) != 0
                        || Volatile.Read(ref _transactionalAppendsClosed) != 0
                        || IsStaleTransactionalGeneration(transactionalGeneration))
                    {
                        batchToReturn = rentedBatch;
                        rentedBatch = null;
                        batchToFail = sealedBatchToEnqueue;
                        sealedBatchToEnqueue = null;
                        if (ownsRotation)
                        {
                            // A sealed batch still to be failed keeps the rotation gate until
                            // FailUnpublishedCompletedBatch has failed its records, so a purge
                            // (and the abort waiting on it) cannot finish ahead of them.
                            releaseRotationAfterFail =
                                ClearRotationUnlessPublishPendingUnderLock(pd, batchToFail);
                            ownsRotation = false;
                        }

                        disposed = true;
                    }
                    else if ((pd.RotationInProgress && !ownsRotation) || pd.AppendInProgress)
                    {
                        waitForRotation = true;
                    }
                    else
                    {
                        if (sealedBatchToEnqueue is not null)
                        {
                            EnqueueCompletedBatchUnderLock(pd, sealedBatchToEnqueue);
                            batchToPublish = sealedBatchToEnqueue;
                            sealedBatchToEnqueue = null;
                        }

                        if (pd.CurrentBatch is { } currentBatch)
                        {
                            if (TryReserveAppendFromSpansToBatch(currentBatch, timestamp, keyData, keyIsNull, valueData, valueIsNull,
                                headers, headerCount, completionSource, callback, recordSize, out reservedAppend,
                                out int actualBytesAdded, out bool firstAwaitedProduceInBatch))
                            {
                                pd.AppendInProgress = true;
                                reservedAppendBatch = currentBatch;
                                reservedActualBytesAdded = actualBytesAdded;
                                reservedFirstAwaitedProduceInBatch = firstAwaitedProduceInBatch;
                                batchToReturn = rentedBatch;
                                rentedBatch = null;
                                appendReserved = true;
                            }
                            else
                            {
                                batchToComplete = DetachCurrentBatchForSealUnderLock(pd, currentBatch);
                                ownsRotation = true;
                                needBatch = true;
                            }
                        }
                        else if (rentedBatch is null)
                        {
                            if (arenaFailure is null)
                            {
                                needBatch = true;
                            }
                            else
                            {
                                // No arena for the next batch: publish the sealed batch and hand
                                // the rotation back so this partition's other appenders proceed.
                                if (ownsRotation)
                                {
                                    releaseRotationAfterPublish =
                                        ClearRotationUnlessPublishPendingUnderLock(pd, batchToPublish);
                                    ownsRotation = false;
                                }

                                arenaUnavailable = true;
                            }
                        }
                        else
                        {
                            PartitionBatch newBatch = rentedBatch;
                            rentedBatch = null;
                            pd.CurrentBatch = newBatch;
                            Interlocked.Increment(ref _unsealedBatchCount);

                            // An oversized first record can need a larger arena than the batch
                            // rented; when the heap has no room for it, give the batch back and take
                            // the same back-pressure path as a failed rental.
                            bool reservedInNewBatch;
                            int actualBytesAdded;
                            bool firstAwaitedProduceInBatch;
                            try
                            {
                                reservedInNewBatch = TryReserveAppendFromSpansToBatch(newBatch, timestamp, keyData,
                                    keyIsNull, valueData, valueIsNull, headers, headerCount, completionSource, callback,
                                    recordSize, out reservedAppend, out actualBytesAdded, out firstAwaitedProduceInBatch);
                            }
                            catch (ProduceException ex) when (ex.Kind == ProduceErrorKind.ArenaAllocationFailed)
                            {
                                arenaFailure = ex;
                                arenaUnavailable = true;
                                reservedInNewBatch = false;
                                reservedAppend = default;
                                actualBytesAdded = 0;
                                firstAwaitedProduceInBatch = false;
                            }

                            if (reservedInNewBatch)
                            {
                                pd.AppendInProgress = true;
                                reservedAppendBatch = newBatch;
                                reservedAppendStartedNewBatch = true;
                                appendReserved = true;
                                reservedActualBytesAdded = actualBytesAdded;
                                reservedFirstAwaitedProduceInBatch = firstAwaitedProduceInBatch;
                            }
                            else
                            {
                                pd.CurrentBatch = null;
                                ClearLingerPartitionTracking(pd);
                                Interlocked.Decrement(ref _unsealedBatchCount);
                                releaseRotationAfterPublish =
                                    ClearRotationUnlessPublishPendingUnderLock(pd, batchToPublish);
                                ownsRotation = false;
                                batchToReturn = newBatch;
                                messageTooLarge = !arenaUnavailable;
                            }
                        }
                    }
                }

                if (batchToPublish is not null)
                {
                    PublishEnqueuedBatch(pd, batchToPublish, releaseRotationAfterPublish);
                }

                if (batchToReturn is not null)
                {
                    _batchPool.Return(batchToReturn);
                }

                if (batchToFail is not null)
                {
                    try
                    {
                        FailUnpublishedCompletedBatch(batchToFail, CreateAppendRejectedException());
                    }
                    finally
                    {
                        if (releaseRotationAfterFail)
                        {
                            ReleaseRotationGate(pd);
                        }
                    }
                }

                ReleaseDetachedBatchBytesIfSafe();

                if (appendReserved)
                {
                    bool committedReservedAppend = false;

                    try
                    {
                        PartitionBatch.EncodeReservedAppendFromSpans(
                            reservedAppend,
                            keyData,
                            keyIsNull,
                            valueData,
                            valueIsNull,
                            headers,
                            headerCount);
                        if (s_perRecordTestHooks)
                        {
                            AfterReservedAppendEncodedForTest?.Invoke();
                        }

                        bool disposedAfterReserve = false;
                        {
                            using var guard = new SpinLockGuard(ref pd.Lock);

                            // This lock hold publishes the record, so the transaction checks made
                            // at reservation are repeated here: encoding ran outside the lock, and
                            // an abort, or a BeginTransaction that advanced the generation, can
                            // have happened since.
                            if (Volatile.Read(ref _disposed) != 0
                                || Volatile.Read(ref _transactionalAppendsClosed) != 0
                                || IsStaleTransactionalGeneration(transactionalGeneration))
                            {
                                PartitionBatch.CancelReservedAppend(reservedAppend);
                                ClearAppendAndRotationInProgressUnderLock();
                                disposedAfterReserve = true;
                            }
                            else
                            {
                                reservedAppendBatch!.CommitReservedAppendFromSpans(
                                     reservedAppend,
                                     completionSource,
                                     callback,
                                     headers,
                                     headerCount,
                                     recordSize);
                                drainPendingAfterAppend = CommitAdmissionReservationUnderLock(
                                    reservedAppendBatch,
                                    admissionReservation);
                                committedReservedAppend = true;
                                ProducerDebugCounters.RecordMessageAppended(hasCompletionSource: completionSource is not null);
                                ClearAppendInProgressUnderLock(pd);
                                ownsReservation = false;
                                ownsHeaderResources = false;
                                if (reservedFirstAwaitedProduceInBatch)
                                {
                                    TrackPendingAwaitedProduceBatch();
                                }

                                if (ShouldSealAppendedBatch(pd, reservedAppendBatch, completionSource))
                                {
                                    batchToComplete = DetachCurrentBatchForSealUnderLock(pd, reservedAppendBatch);
                                    ownsRotation = true;
                                }
                                else if (reservedAppendStartedNewBatch)
                                {
                                    TrackCurrentBatchForLinger(pd, topicPartition, reservedAppendBatch);
                                    ClearRotationInProgressUnderLock(pd);
                                    ownsRotation = false;
                                }
                                else if (completionSource is not null)
                                {
                                    QueueLingerPartition(pd, topicPartition, signalLingerLoop: false);
                                }
                            }
                        }

                        if (disposedAfterReserve)
                        {
                            ReleaseOwnedAppendState();
                            ThrowIfTransactionalAppendRejected();
                            return AppendCoreOutcome.Rejected;
                        }

                        NotifyRecordAppended(topic, partition, reservedActualBytesAdded, partitionCount);
                        if (batchToComplete is not null)
                        {
                            CompleteDetachedBatchAndPublish(pd, batchToComplete);
                            ownsRotation = false;
                        }

                        ReleaseDetachedBatchBytesIfSafe();
                        if (drainPendingAfterAppend)
                        {
                            DrainPendingAppends();
                        }

                        return AppendCoreOutcome.Appended;
                    }
                    catch
                    {
                        if (!committedReservedAppend)
                        {
                            using var guard = new SpinLockGuard(ref pd.Lock);
                            PartitionBatch.CancelReservedAppend(reservedAppend);
                            ClearAppendAndRotationInProgressUnderLock();
                        }

                        throw;
                    }
                }

                if (disposed)
                {
                    ReleaseOwnedAppendState();
                    ThrowIfTransactionalAppendRejected();
                    return AppendCoreOutcome.Rejected;
                }

                if (messageTooLarge)
                {
                    ReleaseOwnedAppendState();
                    throw new KafkaException(ErrorCode.MessageTooLarge,
                        $"Record of size {recordSize} exceeds maximum batch size of {_options.BatchSize}");
                }

                if (arenaUnavailable)
                {
                    if (TryConvertReservationToArenaDebt(recordSize))
                    {
                        // The debt now holds the reservation; the caller keeps the record.
                        ownsReservation = false;
                        ownsHeaderResources = false;
                        ReleaseAdmissionReservation(admissionReservation);
                        return AppendCoreOutcome.ArenaWaitRequired;
                    }

                    ReleaseOwnedAppendState();
                    throw arenaFailure!;
                }

                if (waitForRotation)
                {
                    spinner.SpinOnce();
                    continue;
                }

                if (batchToComplete is not null)
                {
                    try
                    {
                        sealedBatchToEnqueue = CompleteDetachedBatch(
                            batchToComplete,
                            out sealedBatchBytesToRelease,
                            releaseMemoryOnFailure: false,
                            rotatingDeque: pd);
                        if (sealedBatchToEnqueue is not null)
                        {
                            AttributeUntrackedBudget(
                                sealedBatchToEnqueue,
                                ResolveAndCacheUnackedBudget(pd, topic, partition));
                            AfterTwoPhaseRotationCompletedForTest?.Invoke();
                        }
                    }
                    catch
                    {
                        ClearRotationAndReleaseDetachedBatchBytes(pd, ref sealedBatchBytesToRelease);
                        throw;
                    }
                }

                if (needBatch && rentedBatch is null)
                {
                    rentedBatch = TryRentBatch(topicPartition, partitionCount, out arenaFailure);
                }
            }
        }
        catch
        {
            ReleaseOwnedAppendState();
            throw;
        }
    }

    /// <summary>
    /// Helper: tries to append a record to the given batch.
    /// Called under the deque lock.
    /// </summary>
    private static bool TryAppendToBatch(
        PartitionBatch batch,
        long timestamp,
        PooledMemory key,
        PooledMemory value,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        int estimatedSize,
        out int actualBytesAdded,
        out bool firstAwaitedProduceInBatch)
    {
        actualBytesAdded = 0;
        firstAwaitedProduceInBatch = false;
        int estimatedSizeBefore = batch.EstimatedSize;
        RecordAppendResult result = batch.TryAppend(timestamp, key, value, headers, headerCount, completionSource, callback, estimatedSize);

        if (result.Success)
        {
            ProducerDebugCounters.RecordMessageAppended(hasCompletionSource: completionSource is not null);
            actualBytesAdded = batch.EstimatedSize - estimatedSizeBefore;
            firstAwaitedProduceInBatch = result.FirstCompletionSourceInBatch;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Async version of AppendFromSpans that handles backpressure without blocking.
    /// Hot path: non-blocking CAS reservation — no async state machine allocated.
    /// Cold path: copies span data to <see cref="PooledMemory"/> before awaiting memory reservation.
    /// </summary>
    /// <returns>true if appended successfully, false if the accumulator is disposed.</returns>
    internal ValueTask<bool> AppendFromSpansAsync(
        string topic,
        int partition,
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        Header[]? headers,
        int headerCount,
        Action<RecordMetadata, Exception?>? callback,
        CancellationToken cancellationToken,
        int partitionCount = 0,
        int transactionalGeneration = NoTransactionalGeneration)
    {
        return AppendFromSpansAsyncCore(
            topic, partition, timestamp, keyData, keyIsNull, valueData, valueIsNull,
            headers is null ? ReadOnlySpan<Header>.Empty : headers.AsSpan(0, headerCount),
            pooledHeaders: headers, callback, partitionCount, transactionalGeneration, cancellationToken);
    }

    /// <summary>
    /// <see cref="AppendFromSpansAsync(string, int, long, ReadOnlySpan{byte}, bool, ReadOnlySpan{byte}, bool, Header[], int, Action{RecordMetadata, Exception}, CancellationToken, int, int)"/>
    /// for headers the caller owns and keeps (a stack buffer, for example): the single-lock path
    /// encodes them in place, and only a record that misses it rents a pooled copy.
    /// </summary>
    internal ValueTask<bool> AppendFromSpansAsync(
        string topic,
        int partition,
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        ReadOnlySpan<Header> borrowedHeaders,
        Action<RecordMetadata, Exception?>? callback,
        int partitionCount,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        return AppendFromSpansAsyncCore(
            topic, partition, timestamp, keyData, keyIsNull, valueData, valueIsNull,
            borrowedHeaders, pooledHeaders: null, callback, partitionCount, transactionalGeneration, cancellationToken);
    }

    /// <param name="headers">The record's headers.</param>
    /// <param name="pooledHeaders">
    /// The pooled array behind <paramref name="headers"/>, which this method owns from the call
    /// on; <see langword="null"/> when the headers are borrowed.
    /// </param>
    private ValueTask<bool> AppendFromSpansAsyncCore(
        string topic,
        int partition,
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        ReadOnlySpan<Header> headers,
        Header[]? pooledHeaders,
        Action<RecordMetadata, Exception?>? callback,
        int partitionCount,
        int transactionalGeneration,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new ValueTask<bool>(false);
        }

        int headerCount = headers.Length;
        PartitionDeque pd = GetOrCreateDeque(topic, partition);
        int keyLength = keyIsNull ? 0 : keyData.Length;
        int valueLength = valueIsNull ? 0 : valueData.Length;
        int recordSize;
        int headersEncodedSize;
        bool headersEncodeUnderLock;
        try
        {
            recordSize = PartitionBatch.EstimateRecordSize(
                keyLength, valueLength, headers, out headersEncodedSize, out headersEncodeUnderLock);
            ThrowIfRecordExceedsMaxRequestSize(
                pd, topic, partition, keyIsNull, keyLength, valueIsNull, valueLength,
                headers, recordSize);
        }
        catch
        {
            ReturnPooledHeaders(pooledHeaders, headerCount);
            throw;
        }

        // Hot path: the record commits under a single partition-lock hold (lease decision,
        // encode, commit). Anything it cannot handle in place falls through to the
        // reservation-based path: non-blocking gate check + CAS reservation — no async state
        // machine allocated. An over-budget broker applies the same backpressure as a full buffer.
        // A MemoryManager-backed header value runs caller code to produce its span, which must not
        // run under the partition lock: those records encode outside it on the reservation path.
        if (headersEncodeUnderLock
            && TryAppendFromSpansSingleLock(pd, topic, partition, timestamp, keyData, keyIsNull,
                valueData, valueIsNull, headers, headersEncodedSize, completionSource: null, callback,
                recordSize, partitionCount, transactionalGeneration))
        {
            ReturnPooledHeaders(pooledHeaders, headerCount);
            return new ValueTask<bool>(true);
        }

        // The reservation path and the cold path own a pooled array from here on.
        if (pooledHeaders is null && headerCount != 0)
        {
            pooledHeaders = RentPooledHeaders(headers);
        }

        if (TryAdmitAndReserve(pd, topic, partition, recordSize, out AdmissionReservation admissionReservation))
        {
            AppendCoreOutcome outcome = AppendFromSpansAfterReservationCore(pd, topic, partition, timestamp,
                keyData, keyIsNull, valueData, valueIsNull, pooledHeaders, headerCount, completionSource: null,
                callback, recordSize, partitionCount, returnHeadersOnFailure: true, admissionReservation,
                transactionalGeneration);
            // ArenaWaitRequired (no arena for a new batch while batches are in flight): queue the
            // record on the cold path below, behind the arena debt that fills BufferMemory.
            if (outcome != AppendCoreOutcome.ArenaWaitRequired)
            {
                return new ValueTask<bool>(outcome == AppendCoreOutcome.Appended);
            }
        }

        // Cold path: buffer full. Copy spans to PooledMemory BEFORE the await boundary
        // (ReadOnlySpan<byte> cannot survive across async suspension points).
        PooledMemory keyPooled = keyIsNull ? PooledMemory.Null : CopySpanToPooledMemory(keyData);
        PooledMemory valuePooled = valueIsNull ? PooledMemory.Null : CopySpanToPooledMemory(valueData);

        return AppendSlowPathPooled(topic, partition, timestamp, keyPooled, valuePooled,
            pooledHeaders, headerCount, completionSource: null, callback, recordSize, cancellationToken,
            partitionCount, transactionalGeneration,
            checkAppendWorker: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfRecordExceedsMaxRequestSize(
        PartitionDeque pd,
        string topic,
        int partition,
        bool keyIsNull,
        int keyLength,
        bool valueIsNull,
        int valueLength,
        ReadOnlySpan<Header> headers,
        int estimatedRecordSize)
    {
        int maxRequestSize = _options.MaxRequestSize > 0
            ? _options.MaxRequestSize
            : ProduceRequestSizeCalculator.DefaultMaxRequestSize;
        int fixedSize = pd.SingleBatchRequestFixedSize;
        long estimatedBatchSize = (long)RecordBatch.TotalBatchHeaderSize + estimatedRecordSize;
        if (estimatedBatchSize <= int.MaxValue)
        {
            long estimatedRequestBodySize = fixedSize +
                ProduceRequestSizeCalculator.CompactBytesLengthSize((int)estimatedBatchSize) +
                estimatedBatchSize;
            if (estimatedRequestBodySize <= maxRequestSize)
            {
                return;
            }
        }

        ThrowIfRecordExceedsMaxRequestSizeSlow(
            topic, partition, keyIsNull, keyLength, valueIsNull, valueLength,
            headers, maxRequestSize, fixedSize);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowIfRecordExceedsMaxRequestSizeSlow(
        string topic,
        int partition,
        bool keyIsNull,
        int keyLength,
        bool valueIsNull,
        int valueLength,
        ReadOnlySpan<Header> headers,
        int maxRequestSize,
        int singleBatchFixedSize)
    {
        int bodySize = Record.ComputeBodySize(
            timestampDelta: 0,
            offsetDelta: 0,
            keyIsNull,
            keyLength,
            valueIsNull,
            valueLength,
            headers.Length,
            Record.CalculateHeadersSize(headers));
        int encodedRecordSize = checked(Record.VarIntSize(bodySize) + bodySize);
        int encodedBatchSize = checked(RecordBatch.TotalBatchHeaderSize + encodedRecordSize);
        int encodedRequestBodySize = ProduceRequestSizeCalculator.GetSingleBatchRequestBodySize(
            singleBatchFixedSize,
            encodedBatchSize);
        if (encodedRequestBodySize <= maxRequestSize)
        {
            return;
        }

        throw new ProduceException(
            ErrorCode.MessageTooLarge,
            $"Encoded ProduceRequest body size {encodedRequestBodySize} bytes " +
            $"(record batch {encodedBatchSize} bytes) exceeds MaxRequestSize of {maxRequestSize} bytes.")
        {
            Topic = topic,
            Partition = partition
        };
    }

    /// <summary>
    /// Single-lock fast path for span appends. With the admission window enabled
    /// (the default), a record previously paid two partition-lock acquisitions: one inside
    /// <see cref="TryReserveForAppend"/> for the lease decision, guarded by the
    /// <see cref="PartitionDeque.AdmissionInProgress"/> CAS handoff so the batch could not
    /// rotate before the commit, and a second in <see cref="TryAppendFromSpansToCurrentBatchFast"/>
    /// for the encode and commit. Here the lease decision, the encode and the commit all run
    /// under one hold of the partition lock, so the batch is stable by construction and the
    /// handoff slot is not needed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="TryReserveMemory"/> is a contended accumulator-wide atomic: taking it per record
    /// under the partition lock made four threads on four distinct partitions ~55% slower per
    /// record (AccumulatorAdmissionAppendBenchmarks 4T-split, 64 ns to 100 ns) even though nothing
    /// else contends for those locks. Without MaxBufferedRecords the batch therefore leases
    /// BufferMemory in chunks (<see cref="ReserveBufferLeaseUnderLock"/>): most records consume
    /// the batch's lease under the lock they already hold, the atomic runs once per chunk, and the
    /// seal-time overestimate refund returns what the batch did not use. With MaxBufferedRecords
    /// each record needs its own record slot, so the exact reservation is still taken before the
    /// lock, as the reservation path does.
    /// </para>
    /// <para>
    /// The headers are borrowed: they are encoded under the lock and not retained, so a caller
    /// can pass headers it has not copied into a pooled array. On <see langword="false"/> they are
    /// untouched and the caller hands the same headers to the reservation-based path. Callers pass
    /// only headers whose encoding runs no caller code (no <see cref="MemoryManager{T}"/>-backed
    /// value): the reservation-based path encodes those outside the lock.
    /// </para>
    /// <para>
    /// Every early exit returns whatever it reserved (BufferMemory, and the broker lease when one
    /// was taken) before the caller continues with the unchanged reservation-based protocol,
    /// which owns batch rotation, blocked or re-routed admission,
    /// BufferMemory backpressure and FIFO behind queued slow-path appends. The two paths
    /// therefore never double-account a record. Those exits are per batch (rotation) or cold
    /// (blocked admission, exhausted BufferMemory), so the full <see cref="ReleaseMemory"/>,
    /// which also drains pending appends, is the right undo.
    /// </para>
    /// </remarks>
    /// <returns>
    /// <see langword="true"/> when the record was committed to the current batch;
    /// <see langword="false"/> when the caller must take the reservation-based path.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryAppendFromSpansSingleLock(
        PartitionDeque pd,
        string topic,
        int partition,
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        ReadOnlySpan<Header> headers,
        int headersEncodedSize,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        int recordSize,
        int partitionCount,
        int transactionalGeneration)
    {
        // Queued slow-path appends own the partition until they drain (FIFO). The reservation
        // path also records the admission block and requests a flush when the broker is over
        // budget, so leave that bookkeeping to it.
        if (Volatile.Read(ref pd.SlowPathAppendCount) != 0)
        {
            return false;
        }

        // Without MaxBufferedRecords, BufferMemory is leased to the batch under the partition
        // lock below, so most records take no accumulator-wide atomic. MaxBufferedRecords needs
        // a record slot per record, so that mode keeps the exact per-record reservation, taken
        // before the lock for the reason in the remarks.
        bool leaseBufferMemory = _maxBufferedRecords == 0;
        int bufferBytesToUndo = 0;
        if (!leaseBufferMemory)
        {
            // BufferMemory exhausted: the reservation path queues the record behind the same
            // backpressure.
            if (!TryReserveMemory(recordSize))
            {
                return false;
            }

            bufferBytesToUndo = recordSize;
        }

        PartitionBatch? batchToComplete = null;
        BrokerUnackedByteBudget? leaseBudget = null;
        int leaseBytes = 0;
        long leaseGeneration = 0;
        bool committed = false;
        bool consumeBufferLease = false;
        int actualBytesAdded = 0;

        try
        {
            using var guard = new SpinLockGuard(ref pd.Lock);

            // A two-phase appender holding the admission slot has made a lease decision it has
            // not committed yet; appending ahead of it would invalidate that decision.
            if (Volatile.Read(ref _disposed) != 0
                || Volatile.Read(ref _transactionalAppendsClosed) != 0
                || IsStaleTransactionalGeneration(transactionalGeneration)
                || pd.RotationInProgress
                || pd.AppendInProgress
                || Volatile.Read(ref pd.AdmissionInProgress) != 0
                || pd.CurrentBatch is not { } currentBatch
                || !currentBatch.CanFitEstimatedRecord(recordSize))
            {
                return false;
            }

            if (leaseBufferMemory)
            {
                if (currentBatch.BufferLeaseBytes >= recordSize)
                {
                    consumeBufferLease = true;
                }
                else
                {
                    // Once per lease chunk, not per record. BufferMemory exhausted: the
                    // reservation path queues the record behind the same backpressure.
                    bufferBytesToUndo = ReserveBufferLeaseUnderLock(currentBatch, recordSize);
                    if (bufferBytesToUndo == 0)
                    {
                        return false;
                    }
                }
            }

            if (_unackedBudgetEnabled)
            {
                BrokerUnackedByteBudget? budget = GetCachedAdmissionBudget(pd, topic, partition);
                if (budget is not null && !currentBatch.HasAdmissionCapacity(budget, recordSize))
                {
                    // The batch's local credit is exhausted: replenish one fixed-size lease so
                    // most records keep consuming local credit without touching the broker
                    // window. A rejected lease (over budget, or a leader that moved) needs the
                    // refresh and flush-request bookkeeping of the reservation path.
                    leaseBytes = GetAdmissionLeaseBytes(recordSize);
                    if (!budget.TryReserve(leaseBytes, out leaseGeneration))
                    {
                        return false;
                    }

                    leaseBudget = budget;
                }
            }

            RecordAppendResult result = currentBatch.TryAppendFromSpansWithBorrowedHeaders(
                timestamp,
                keyData,
                keyIsNull,
                valueData,
                valueIsNull,
                headers,
                headersEncodedSize,
                completionSource,
                callback,
                estimatedSize: recordSize);

            // The estimate fit but the arena could not take the encoded record: rotation belongs
            // to the two-phase path.
            if (!result.Success)
            {
                return false;
            }

            if (leaseBudget is not null)
            {
                currentBatch.AddAdmissionLease(leaseBudget, leaseGeneration, leaseBytes);
            }

            if (consumeBufferLease)
            {
                currentBatch.ConsumeBufferLease(recordSize);
            }
            else if (leaseBufferMemory)
            {
                // The record took recordSize of the new chunk; the batch keeps the rest.
                currentBatch.AddBufferLease(bufferBytesToUndo - recordSize);
            }

            committed = true;
            actualBytesAdded = result.ActualSizeAdded;
            ProducerDebugCounters.RecordMessageAppended(hasCompletionSource: completionSource is not null);

            if (result.FirstCompletionSourceInBatch)
            {
                TrackPendingAwaitedProduceBatch();
            }

            if (ShouldSealAppendedBatch(pd, currentBatch, completionSource))
            {
                batchToComplete = DetachCurrentBatchForSealUnderLock(pd, currentBatch);
            }
        }
        finally
        {
            // Runs after the guard released the lock (ReleaseMemory drains pending appends and
            // must never run under pd.Lock). Nothing to undo on the committed path: the batch
            // now owns the record's BufferMemory, any BufferMemory lease, and the admission
            // lease credit. A record that would have consumed an existing BufferMemory lease
            // took nothing from it, so only bytes reserved by this call are returned.
            if (!committed)
            {
                // Lease first: the drain may need that credit.
                leaseBudget?.Release(leaseBytes);
                if (bufferBytesToUndo != 0)
                {
                    ReleaseMemoryAndRecords(bufferBytesToUndo, records: leaseBufferMemory ? 0 : 1);
                }
            }
        }

        if (!committed)
        {
            return false;
        }

        NotifyRecordAppended(topic, partition, actualBytesAdded, partitionCount);
        if (batchToComplete is not null)
        {
            CompleteDetachedBatchAndPublish(pd, batchToComplete);
        }
        else if (completionSource is not null)
        {
            QueueLingerPartition(pd, new TopicPartition(topic, partition), signalLingerLoop: false);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryAppendFromSpansToCurrentBatchFast(
        PartitionDeque pd,
        string topic,
        int partition,
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        int recordSize,
        int partitionCount,
        AdmissionReservation admissionReservation,
        int transactionalGeneration,
        out bool appendCommitted)
    {
        appendCommitted = false;
        PartitionBatch? batchToComplete = null;
        int actualBytesAdded;
        bool drainPendingAfterAppend = false;

        {
            using var guard = new SpinLockGuard(ref pd.Lock);

            if (Volatile.Read(ref _disposed) != 0
                || Volatile.Read(ref _transactionalAppendsClosed) != 0
                || IsStaleTransactionalGeneration(transactionalGeneration)
                || pd.RotationInProgress
                || pd.AppendInProgress
                || pd.CurrentBatch is not { } currentBatch)
            {
                return false;
            }

            RecordAppendResult result = currentBatch.TryAppendFromSpans(
                timestamp,
                keyData,
                keyIsNull,
                valueData,
                valueIsNull,
                headers: null,
                headerCount: 0,
                completionSource,
                callback,
                estimatedSize: recordSize);

            if (!result.Success)
            {
                return false;
            }

            drainPendingAfterAppend = CommitAdmissionReservationUnderLock(
                currentBatch,
                admissionReservation);
            appendCommitted = true;
            actualBytesAdded = result.ActualSizeAdded;
            ProducerDebugCounters.RecordMessageAppended(hasCompletionSource: completionSource is not null);

            if (result.FirstCompletionSourceInBatch)
            {
                TrackPendingAwaitedProduceBatch();
            }

            if (ShouldSealAppendedBatch(pd, currentBatch, completionSource))
            {
                batchToComplete = DetachCurrentBatchForSealUnderLock(pd, currentBatch);
            }
        }

        NotifyRecordAppended(topic, partition, actualBytesAdded, partitionCount);
        if (batchToComplete is not null)
        {
            CompleteDetachedBatchAndPublish(pd, batchToComplete);
        }
        else if (completionSource is not null)
        {
            QueueLingerPartition(pd, new TopicPartition(topic, partition), signalLingerLoop: false);
        }

        if (drainPendingAfterAppend)
        {
            DrainPendingAppends();
        }

        return true;
    }

    /// <summary>
    /// Copies a ReadOnlySpan to a PooledMemory backed by ArrayPool.
    /// Used on the cold path to preserve span data across async boundaries.
    /// </summary>
    private static PooledMemory CopySpanToPooledMemory(ReadOnlySpan<byte> data)
    {
        byte[] array = ProducerDataPool.BytePool.Rent(data.Length);
        data.CopyTo(array);
        return new PooledMemory(array, data.Length);
    }

    /// <summary>
    /// Helper: reserves space for a span-backed record using arena zero-copy.
    /// Called under the deque lock.
    /// </summary>
    private static bool TryReserveAppendFromSpansToBatch(
        PartitionBatch batch,
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        int estimatedSize,
        out PartitionBatch.ReservedRecordAppend reservedAppend,
        out int actualBytesAdded,
        out bool firstAwaitedProduceInBatch)
    {
        actualBytesAdded = 0;
        firstAwaitedProduceInBatch = false;
        RecordAppendResult result = batch.TryReserveAppendFromSpans(timestamp, keyData, keyIsNull, valueData, valueIsNull,
            headers, headerCount, completionSource, callback, out reservedAppend);

        if (result.Success)
        {
            actualBytesAdded = result.ActualSizeAdded;
            firstAwaitedProduceInBatch = result.FirstCompletionSourceInBatch;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Detaches the current batch from a partition deque for completion outside the SpinLock.
    /// MUST be called under pd.Lock.
    /// </summary>
    private PartitionBatch DetachCurrentBatchForSealUnderLock(PartitionDeque pd, PartitionBatch currentBatch)
    {
        pd.CurrentBatch = null;
        pd.RotatingRecordCount = currentBatch.RecordCount;
        pd.RotatingBytes = currentBatch.EstimatedSize;
        ClearLingerPartitionTracking(pd);
        // Count the gate before uncounting the open batch, so the flush fast path always sees
        // the batch through one of the two counters until it is counted in flight. An owner
        // that detaches again while it still holds the gate is already counted.
        if (!pd.RotationInProgress)
        {
            pd.RotationInProgress = true;
            Interlocked.Increment(ref _rotatingPartitionCount);
        }

        Interlocked.Decrement(ref _unsealedBatchCount);
        return currentBatch;
    }

    /// <summary>
    /// Completes and returns a batch removed from the active append path.
    /// The caller must release <paramref name="bytesToRelease"/> after the partition
    /// rotation gate is cleared. On success this is the seal-time overestimate refund.
    /// On failure this is the whole reserved batch size unless released here.
    /// A rotation owner passes its <paramref name="rotatingDeque"/>, so that records which fail here
    /// are no longer pending when their callbacks run. A purge passes
    /// <paramref name="rotationToReleaseOnFailure"/> instead: those callbacks can purge again, and a
    /// purge waits for the rotation gate.
    /// </summary>
    private ReadyBatch? CompleteDetachedBatch(
        PartitionBatch currentBatch,
        out int bytesToRelease,
        bool preSerialize = true,
        bool releaseMemoryOnFailure = true,
        PartitionDeque? rotatingDeque = null,
        PartitionDeque? rotationToReleaseOnFailure = null)
    {
        bytesToRelease = currentBatch.OverestimatedBytes;
        int completionSourcesCount = currentBatch.CompletionSourcesCount;
        bool pendingAwaitedProduceBatchReleased = false;
        try
        {
            ReadyBatch? readyBatch = currentBatch.Complete();
            if (readyBatch is not null)
            {
                ReleasePendingAwaitedProduceBatch(completionSourcesCount, ref pendingAwaitedProduceBatchReleased);
                ProducerDebugCounters.RecordBatchCompleted(readyBatch.CompletionSourcesCount);
                if (currentBatch.PartitionCount > 1)
                {
                    _onBatchComplete?.Invoke(readyBatch.TopicPartition.Topic, currentBatch.PartitionCount);
                }

                if (preSerialize)
                {
                    if (_options.CompressionType == CompressionType.None)
                    {
                        PrepareBatchForPublish(readyBatch, readyBatch.Generation);
                    }
                    else
                    {
                        readyBatch.PreparePreSerialization(this, senderWakeup: null);
                    }
                }
            }

            _batchPool.Return(currentBatch);
            return readyBatch;
        }
        catch (Exception ex)
        {
            ReleasePendingAwaitedProduceBatch(completionSourcesCount, ref pendingAwaitedProduceBatchReleased);
            if (rotatingDeque is not null)
            {
                ClearRotatingBacklog(rotatingDeque);
            }

            if (rotationToReleaseOnFailure is not null)
            {
                ClearRotationInProgress(rotationToReleaseOnFailure);
            }

            bytesToRelease = currentBatch.FailCompleteFailure(ex, out int recordsToRelease);
            // Record slots go now; the bytes follow (here or from the caller, once the rotation
            // gate is clear) through ReleaseMemory, whose drain then sees both.
            ReleaseBufferedRecordsWithoutDrain(recordsToRelease);
            try
            {
                _batchPool.Return(currentBatch);
            }
            catch (Exception returnEx)
            {
                LogBatchCleanupStepFailed(returnEx);
            }

            if (releaseMemoryOnFailure)
            {
                ReleaseDetachedBatchBytes(ref bytesToRelease);
            }

            throw;
        }
    }

    private void ReleasePendingAwaitedProduceBatch(int completionSourcesCount, ref bool released)
    {
        if (released || completionSourcesCount <= 0)
        {
            return;
        }

        Interlocked.Decrement(ref _pendingAwaitedProduceCount);
        released = true;
    }

    /// <summary>
    /// Tracks the first awaited produce landing in an unsealed batch. That shortens the
    /// batch's effective linger to the awaited window, so if the linger loop is parked on
    /// a full-LingerMs deadline wait it must wake and re-arm with the shorter one. Only the
    /// 0→1 transition signals: while the count stays positive the loop already waits on the
    /// awaited window.
    /// </summary>
    private void TrackPendingAwaitedProduceBatch()
    {
        if (Interlocked.Increment(ref _pendingAwaitedProduceCount) == 1)
        {
            _lingerWakeupSignal.Signal();
        }
    }

    private bool TryCompleteDetachedBatchForCleanup(
        PartitionBatch currentBatch,
        out ReadyBatch? readyBatch,
        out int bytesToRelease,
        PartitionDeque? rotationToReleaseOnFailure = null)
    {
        try
        {
            readyBatch = CompleteDetachedBatch(
                currentBatch,
                out bytesToRelease,
                preSerialize: false,
                rotationToReleaseOnFailure: rotationToReleaseOnFailure);
            return true;
        }
        catch (Exception completeEx)
        {
            LogBatchCleanupStepFailed(completeEx);
            readyBatch = null;
            bytesToRelease = 0;
            return false;
        }
    }

    private void NotifyRecordAppended(string topic, int partition, int actualBytesAdded, int partitionCount)
    {
        if (partitionCount > 1 && actualBytesAdded > 0)
        {
            _onRecordAppended?.Invoke(topic, partition, actualBytesAdded, partitionCount);
        }
    }

    private static long SaturatingAdd(long current, int value)
    {
        long result = current + value;
        return result < current ? long.MaxValue : result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddPartitionQueueBytes(PartitionDeque pd, int bytes)
    {
        long current = Volatile.Read(ref pd.QueueBytes.Value);
        while (true)
        {
            long updated = SaturatingAdd(current, bytes);
            long observed = Interlocked.CompareExchange(ref pd.QueueBytes.Value, updated, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool RemovePartitionQueueBytes(PartitionDeque pd, int bytes)
    {
        long current = Volatile.Read(ref pd.QueueBytes.Value);
        while (true)
        {
            long updated = Math.Max(0, current - bytes);
            long observed = Interlocked.CompareExchange(ref pd.QueueBytes.Value, updated, current);
            if (observed == current)
            {
                return updated == 0;
            }

            current = observed;
        }
    }

    // No ShouldFlush conjunct: every call site runs on the appending thread immediately
    // after a successful append, so RecordCount >= 1 and ShouldFlush(now, 0) is true on
    // both the awaited (lingerMs == 0 => true) and fire-and-forget (elapsed >= 0) branches —
    // calling it would only spend a Stopwatch.GetTimestamp() per append for a constant.
    //
    // The bypass branch checks only the mute set, not ShouldDeferPartialBatchSeal: with
    // zero undelivered batches producer-wide (a gate condition), a non-zero
    // QueueBytes is bookkeeping lag from the previous delivery
    // (decremented in OnBatchExitsPipeline, after CompleteSend resumed the caller),
    // never a real pipeline batch.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ShouldSealAppendedBatch(
        PartitionDeque pd,
        PartitionBatch batch,
        PooledValueTaskSource<RecordMetadata>? completionSource)
    {
        if (batch.IsExactlyAtSizeLimit || batch.IsAtRecordCountLimit)
        {
            return true;
        }

        if (_options.LingerMs == 0)
        {
            return !ShouldDeferPartialBatchSeal(pd, batch);
        }

        return IsAppLimitedAwaitedAppend(batch, completionSource)
            && !IsMuted(pd)
            && !TryConsumeTransactionStartBypassDeferral();
    }

    /// <summary>
    /// Lets the first app-limited append of a transaction linger instead of sealing alone (#5071).
    /// A transaction that pipelines its records appends the first one before the caller has
    /// registered the rest, so the app-limited gate cannot tell it from a serial caller. Sealing it
    /// alone would send a 1-record request and hold the partition's next partial batch behind it
    /// for another round trip. Lingering once per transaction costs a serial caller at most the
    /// awaited linger window on that one record. Every later record still seals at append.
    /// Called once per transaction, before it accepts appends.
    /// </summary>
    internal void DeferAppLimitedBypassForTransactionStart()
    {
        Volatile.Write(ref _transactionStartBypassDeferred, 1);
    }

    // Reached only when the app-limited gate would seal: a non-transactional producer pays one
    // field read there, a transaction one exchange on its first such append.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryConsumeTransactionStartBypassDeferral()
    {
        return Volatile.Read(ref _transactionStartBypassDeferred) != 0
            && Interlocked.Exchange(ref _transactionStartBypassDeferred, 0) != 0;
    }

    /// <summary>
    /// App-limited awaited produce detection (#2510): a caller that serially awaits each
    /// message can never coalesce anything into the open batch while it waits, so the
    /// awaited linger window (min(2ms, LingerMs/2)) buys no batching — only latency and
    /// linger-throttled throughput. When the appended message is provably the only demand
    /// in the whole producer, seal and dispatch immediately instead of waiting.
    ///
    /// Every condition is required so batching under load is untouched (protected metric):
    /// - completion source present: fire-and-forget appends keep full linger batching;
    /// - sole record in this batch: nothing has coalesced, and no fire-and-forget records
    ///   would ship early (with the just-appended record being the only one and carrying
    ///   the completion source, it is also the batch's sole completion source);
    /// - sole awaited batch producer-wide, sole unsealed batch, zero undelivered sealed
    ///   batches: no concurrent demand exists that this batch could ride along with in a
    ///   multi-partition produce request (undelivered — not _inFlightBatchCount, whose
    ///   post-CompleteSend decrement loses the race against a serial caller's next append);
    /// - no bulk produce scope open: ProduceAllAsync demand must batch normally, not
    ///   ship 1-record requests.
    /// Racy counter reads only make the gate conservative (skip bypass) or fire it at the
    /// instant load begins (one small request) — the seal itself runs under the deque lock
    /// on the existing LingerMs==0 machinery.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsAppLimitedAwaitedAppend(PartitionBatch batch, PooledValueTaskSource<RecordMetadata>? completionSource)
    {
        return completionSource is not null
            && batch.RecordCount == 1
            && Volatile.Read(ref _pendingAwaitedProduceCount) == 1
            && Volatile.Read(ref _unsealedBatchCount) == 1
            && Volatile.Read(ref _undeliveredRecordCount) == 0
            && Volatile.Read(ref _bulkProduceScopeCount) == 0;
    }

    /// <summary>
    /// Opens a bulk produce scope so aggregate-awaited registrations (ProduceAllAsync) are
    /// not mistaken for app-limited serial awaited produce. The scope must stay open until
    /// the aggregate completes: metadata-miss and backpressure appends land after the
    /// registration loop, and pending bulk delivery is still aggregate demand. See
    /// <see cref="IsAppLimitedAwaitedAppend"/>.
    /// </summary>
    internal BulkProduceScope EnterBulkProduceScope()
    {
        Interlocked.Increment(ref _bulkProduceScopeCount);
        return new BulkProduceScope(this);
    }

    /// <summary>Counter guard returned by <see cref="EnterBulkProduceScope"/>.</summary>
    internal readonly struct BulkProduceScope(RecordAccumulator accumulator) : IDisposable
    {
        public void Dispose()
        {
            int count = Interlocked.Decrement(ref accumulator._bulkProduceScopeCount);
            Debug.Assert(count >= 0, "Bulk produce scope disposed more times than entered; a negative count silently disables the app-limited bypass.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ShouldDeferPartialBatchSeal(PartitionDeque pd, PartitionBatch batch)
    {
        bool hasPipelineBatch = Volatile.Read(ref pd.QueueBytes.Value) > 0;
        return ShouldDeferPartialBatchSeal(
            IsMuted(pd),
            _serializeBatchesPerPartition,
            hasPipelineBatch,
            batch.EstimatedSize,
            batch.EffectiveBatchSizeLimit);
    }

    // An earlier pipeline batch provides a short delivery clock under load. Keep the next
    // partial batch open until it fills; if traffic becomes sparse, the predecessor exits,
    // queued bytes reach zero, and the next linger pass seals normally. Size-full batches
    // bypass this method in ShouldSealAppendedBatch and continue pipelining immediately.
    internal static bool ShouldDeferPartialBatchSeal(
        bool isMuted,
        bool serializeBatchesPerPartition,
        bool hasPipelineBatch,
        int currentBatchSize,
        int maximumBatchSize)
    {
        return isMuted
        || (hasPipelineBatch
            && (serializeBatchesPerPartition
                || currentBatchSize < maximumBatchSize));
    }

    /// <summary>
    /// Completes a detached batch, enqueues it and publishes it (<see cref="StartPreSerialization"/>).
    /// The rotation gate (<see cref="PartitionDeque.RotationInProgress"/>) stays set until the
    /// publication has finished touching the batch: a purge waits for the gate, so it cannot take
    /// the enqueued batch, fail it and return it to the pool while this thread still dereferences
    /// it. The gate is cleared by moving its existing write after the publication (a release
    /// write outside the lock; no thread sets it while it is set), so the path gains no lock and
    /// no extra write. Returns false when no batch was published.
    /// </summary>
    private bool CompleteDetachedBatchAndPublish(PartitionDeque pd, PartitionBatch batchToComplete, bool signalWakeup = true)
    {
        ReadyBatch? readyBatch;
        ReadyBatch? rejectedBatch = null;
        int bytesToRelease = 0;
        try
        {
            readyBatch = CompleteDetachedBatch(
                batchToComplete,
                out bytesToRelease,
                releaseMemoryOnFailure: false,
                rotatingDeque: pd);
        }
        catch
        {
            ClearRotationAndReleaseDetachedBatchBytes(pd, ref bytesToRelease);
            throw;
        }

        if (readyBatch is not null)
        {
            AttributeUntrackedBudget(
                readyBatch,
                ResolveAndCacheUnackedBudget(
                    pd,
                    readyBatch.TopicPartition.Topic,
                    readyBatch.TopicPartition.Partition));

            BeforeCompletedBatchEnqueueForTest?.Invoke();
        }

        {
            using var guard = new SpinLockGuard(ref pd.Lock);
            if (readyBatch is not null)
            {
                // Disposal's final deque drain takes this same lock. Either publication wins
                // first and that drain owns the batch, or disposal wins and we fail it here.
                if (Volatile.Read(ref _disposed) != 0)
                {
                    rejectedBatch = readyBatch;
                    readyBatch = null;
                }
                else
                {
                    EnqueueCompletedBatchUnderLock(pd, readyBatch);
                }
            }

            if (readyBatch is null)
            {
                ClearRotationInProgressUnderLock(pd);
            }
            else
            {
                ClearAdmissionFlushRequestUnderLock(pd);
            }
        }

        if (readyBatch is not null)
        {
            PublishEnqueuedBatch(pd, readyBatch, releaseRotation: true, signalWakeup);
        }

        if (rejectedBatch is not null)
        {
            FailUnpublishedCompletedBatch(rejectedBatch, new ObjectDisposedException(nameof(RecordAccumulator)));
        }

        if (bytesToRelease > 0)
        {
            ReleaseMemory(bytesToRelease);
        }

        return readyBatch is not null;
    }

    /// <summary>
    /// Publishes a batch this thread enqueued while holding the rotation gate. With
    /// <paramref name="releaseRotation"/>, clears the gate only after the publication's last
    /// touch of the batch (see <see cref="CompleteDetachedBatchAndPublish"/>).
    /// </summary>
    private void PublishEnqueuedBatch(PartitionDeque pd, ReadyBatch batch, bool releaseRotation, bool signalWakeup = true)
    {
        try
        {
            BeforeCompletedBatchPublishForTest?.Invoke();
            StartPreSerialization(batch, signalWakeup);
        }
        finally
        {
            if (releaseRotation)
            {
                ReleaseRotationGate(pd);
            }
        }
    }

    /// <summary>
    /// A rotation owner is done with the gate. When it enqueued a sealed batch under this same
    /// lock hold and publishes it after the lock, only the admission-flush request is cleared here
    /// and the gate is released by <see cref="PublishEnqueuedBatch"/>, so a purge cannot fail and
    /// pool that batch before the publication touches it. Returns true when the release is deferred.
    /// MUST be called under pd.Lock.
    /// </summary>
    private bool ClearRotationUnlessPublishPendingUnderLock(PartitionDeque pd, ReadyBatch? batchToPublish)
    {
        if (batchToPublish is null)
        {
            ClearRotationInProgressUnderLock(pd);
            return false;
        }

        ClearAdmissionFlushRequestUnderLock(pd);
        // Already zero for an enqueued batch. A rejected batch is failed before the gate is
        // released, and its callbacks must not still see its records as pending.
        ClearRotatingBacklog(pd);
        return true;
    }

    /// <summary>
    /// The detached batch is enqueued or about to fail. Only the rotation gate's owner calls this.
    /// </summary>
    private static void ClearRotatingBacklog(PartitionDeque pd)
    {
        pd.RotatingRecordCount = 0;
        pd.RotatingBytes = 0;
    }

    /// <summary>
    /// Fails a batch that was completed (sealed) but never enqueued or published, because disposal
    /// or a transaction abort rejected it first. With compression on, completion prepared its
    /// pre-serialization but only publication queues it; <c>Fail</c> waits for pre-serialization it
    /// believes started, so the unqueued work is cleared first or the wait never ends. The batch
    /// was never handed to anyone, so it goes back to the pool. Error paths only.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FailUnpublishedCompletedBatch(ReadyBatch batch, Exception exception)
    {
        BeforeFailUnpublishedCompletedBatchForTest?.Invoke();
        batch.ClearUnstartedPreSerialization();
        ReleaseUntrackedBudget(batch);
        FailBatchAndCleanup(
            batch,
            exception,
            beforeFailure: null,
            removeFromPipeline: false,
            returnToPool: true);
    }

    /// <summary>
    /// Enqueues a completed ready batch into the partition deque.
    /// MUST be called under pd.Lock.
    /// </summary>
    private void EnqueueCompletedBatchUnderLock(PartitionDeque pd, ReadyBatch readyBatch)
    {
        OnBatchEntersPipeline(pd, readyBatch);
        ClearRotatingBacklog(pd);
        pd.AddLast(readyBatch);
        ProducerDebugCounters.RecordBatchQueuedToReady();
    }

    /// <summary>
    /// Clears a stuck rotation gate if completion fails before the normal install/enqueue phase.
    /// </summary>
    private void ClearRotationInProgressUnderLock(PartitionDeque pd)
    {
        ClearAdmissionFlushRequestUnderLock(pd);
        ReleaseRotationGate(pd);
    }

    /// <summary>
    /// Clears the rotation gate and uncounts it from <see cref="_rotatingPartitionCount"/>.
    /// Only the gate's owner calls this (under pd.Lock or, after publication, outside it):
    /// nothing sets the gate while it is set, so the read-then-clear cannot lose a set. Once
    /// per rotation, not per record.
    /// </summary>
    private void ReleaseRotationGate(PartitionDeque pd)
    {
        if (!pd.RotationInProgress)
        {
            return;
        }

        // Already zero unless the detached batch failed instead of being enqueued.
        ClearRotatingBacklog(pd);
        Volatile.Write(ref pd.RotationInProgress, false);
        Interlocked.Decrement(ref _rotatingPartitionCount);
    }

    private static void ClearAdmissionFlushRequestUnderLock(PartitionDeque pd)
    {
        BrokerUnackedByteBudget? budget = pd.AdmissionFlushBudget;
        long claim = pd.AdmissionFlushClaim;
        pd.AdmissionFlushBudget = null;
        pd.AdmissionFlushClaim = 0;
        Volatile.Write(ref pd.AdmissionFlushRequested, 0);
        budget?.ReleaseAdmissionFlushClaim(claim);
    }

    private void ClearRotationInProgress(PartitionDeque pd)
    {
        using var guard = new SpinLockGuard(ref pd.Lock);
        ClearRotationInProgressUnderLock(pd);
    }

    private void ClearRotationAndReleaseDetachedBatchBytes(PartitionDeque pd, ref int bytesToRelease)
    {
        ClearRotationInProgress(pd);
        ReleaseDetachedBatchBytes(ref bytesToRelease);
    }

    private void ReleaseDetachedBatchBytes(ref int bytesToRelease)
    {
        if (bytesToRelease <= 0)
        {
            return;
        }

        int bytes = bytesToRelease;
        bytesToRelease = 0;
        ReleaseMemory(bytes);
    }

    private static void ClearAppendInProgressUnderLock(PartitionDeque pd)
    {
        pd.AppendInProgress = false;
    }

    /// <summary>
    /// Publishes a sealed, wire-ready batch to the sender loop.
    /// </summary>
    private void PublishSealedBatch(ReadyBatch readyBatch, bool signalWakeup = true)
    {
        _readyPartitions.Enqueue(readyBatch.TopicPartition);
        if (signalWakeup)
        {
            SignalWakeup();
        }
    }

    /// <summary>
    /// Starts pre-serialization after the batch is visible in its partition deque, so the
    /// worker cannot publish a notification before the sender can observe the batch.
    /// </summary>
    private void StartPreSerialization(ReadyBatch readyBatch, bool signalWakeup = true)
    {
        if (readyBatch.IsPreSerialized)
        {
            PublishSealedBatch(readyBatch, signalWakeup);
            return;
        }

        readyBatch.StartPreSerialization();
    }

    private static void StartSenderRetryPreSerialization(ReadyBatch readyBatch, Action senderWakeup)
    {
        if (readyBatch.IsPreSerialized)
        {
            senderWakeup();
            return;
        }

        readyBatch.StartPreSerialization();
    }

    internal void PreSerializeAndPublishBatch(ReadyBatch readyBatch, int generation)
    {
        if (PrepareBatchForPublish(readyBatch, generation, queueFailure: true)
            && readyBatch.IsCurrentIncarnation(generation))
        {
            PublishSealedBatch(readyBatch);
        }
    }

    /// <summary>
    /// Fails a queued batch from a separate thread-pool work item, after its compression failed.
    /// Delivery handlers must not run on the pre-serialization worker while the batch is queued:
    /// a purge takes the batch and waits for that worker, so a handler that purges would wait for
    /// itself (#4682). Called by the worker while it holds a resource pin. Failure path only.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void QueuePreSerializationFailure(ReadyBatch readyBatch, int generation, Exception exception)
    {
        ThreadPool.UnsafeQueueUserWorkItem(
            static state =>
            {
                var failure = ((RecordAccumulator Accumulator, TopicPartition TopicPartition, ReadyBatch Batch, int Generation, Exception Exception))state!;
                failure.Accumulator.FailQueuedBatch(
                    failure.TopicPartition, failure.Batch, failure.Generation, failure.Exception);
            },
            (this, readyBatch.TopicPartition, readyBatch, generation, exception));
    }

    /// <summary>
    /// Takes the batch out of its partition queue, then fails it, so that a purge from a delivery
    /// handler cannot find it. The batch leaves the pipeline after its handlers have run, so
    /// <see cref="FlushAsync"/> still waits for them; an in-flight purge skips it until then
    /// (<see cref="ReadyBatch.IsFailingAfterQueueRemoval"/>). Does nothing when a purge or disposal took
    /// the batch first: that path fails it.
    /// </summary>
    private void FailQueuedBatch(
        TopicPartition topicPartition,
        ReadyBatch batch,
        int generation,
        Exception exception)
    {
        if (!_partitionDeques.TryGetValue(topicPartition, out PartitionDeque? pd))
        {
            return;
        }

        bool hasQueuedBatch;
        {
            using var guard = new SpinLockGuard(ref pd.Lock);
            if (!batch.IsCurrentIncarnation(generation) || !pd.Remove(batch))
            {
                return;
            }

            batch.IsFailingAfterQueueRemoval = true;
            hasQueuedBatch = pd.Count > 0;
        }

        // The sender skipped the batches behind this one. Publish them before user code runs.
        if (hasQueuedBatch)
        {
            _readyPartitions.Enqueue(topicPartition);
            SignalWakeup();
        }

        FailBatchAndCleanup(
            batch,
            exception,
            beforeFailure: null,
            removeFromPipeline: true,
            returnToPool: true);
    }

    internal void PreSerializeSenderRetryBatch(ReadyBatch readyBatch, int generation, Action senderWakeup)
    {
        if (PrepareBatchForPublish(readyBatch, generation) && readyBatch.IsCurrentIncarnation(generation))
        {
            senderWakeup();
        }
    }

    /// <summary>
    /// Prepares a sealed batch's records for send, compressing when configured. Runs on a
    /// worker after the batch is enqueued, outside producer caller threads and outside the
    /// partition rotation gate. Record bytes are already encoded at append time, so this step
    /// either leaves the arena-backed records in place or compresses those encoded bytes.
    ///
    /// Thread safety: the batch is already sealed and detached from its mutable
    /// <see cref="PartitionBatch"/>, so no append thread can modify it. The drain loop skips
    /// batches where <see cref="ReadyBatch.IsPreSerialized"/> is false, so the sender only
    /// picks up wire-ready batches.
    /// </summary>
    /// <param name="readyBatch">The sealed batch.</param>
    /// <param name="generation">The incarnation of the batch to prepare.</param>
    /// <param name="queueFailure">
    /// True when the batch is in its partition queue: a failure is then handled by
    /// <see cref="QueuePreSerializationFailure"/> instead of on this thread.
    /// </param>
    private bool PrepareBatchForPublish(ReadyBatch readyBatch, int generation, bool queueFailure = false)
    {
        if (!readyBatch.TryAcquireResourcePin(generation))
        {
            return false;
        }

        try
        {
            Exception? failure = null;
            try
            {
                double estimatedRatio = _compressionRatioEstimator.Get(
                    readyBatch.TopicPartition.Topic,
                    _options.CompressionType);
                readyBatch.RecordBatch.PreCompress(_options.CompressionType, _compressionCodecs, estimatedRatio);
                readyBatch.SetEncodedSize(readyBatch.RecordBatch.GetEncodedSize(_options.CompressionType));
                if (_options.CompressionType != CompressionType.None
                    && readyBatch.RecordBatch.PreEncodedRecordsLength > 0)
                {
                    double observedRatio = (double)readyBatch.RecordBatch.PreCompressedLength
                        / readyBatch.RecordBatch.PreEncodedRecordsLength;
                    readyBatch.ObservedCompressionRatio = observedRatio;
                    _compressionRatioEstimator.Update(
                        readyBatch.TopicPartition.Topic,
                        _options.CompressionType,
                        observedRatio);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            if (!readyBatch.IsCurrentIncarnation(generation))
            {
                return false;
            }

            if (failure is not null && queueFailure)
            {
                // Not marked as pre-serialized, so the sender cannot take the batch first.
                QueuePreSerializationFailure(readyBatch, generation, failure);
                return false;
            }

            // Mark pre-serialization complete so the drain loop can pick up this batch.
            readyBatch.MarkPreSerialized();
            if (failure is null)
            {
                return !readyBatch.IsSendCompleted && readyBatch.IsCurrentIncarnation(generation);
            }

            if (!readyBatch.IsCurrentIncarnation(generation)
                || readyBatch.FailFromPreSerialization(failure) is not { } deliveredException)
            {
                return false;
            }

            // The resource pin keeps the batch from being recycled while its fields are read.
            QueueFailedRecordsReport(
                readyBatch.TopicPartition, readyBatch.RecordCount, deliveredException);
            return true;
        }
        finally
        {
            readyBatch.ReleaseResourcePin();
        }
    }

    /// <summary>
    /// Gets the current buffered memory usage in bytes.
    /// </summary>
    public long BufferedBytes => Volatile.Read(ref _bufferedBytes.Value);

    internal void SetBufferedBytesForTest(long value)
    {
        Volatile.Write(ref _bufferedBytes.Value, value);
    }

    /// <summary>
    /// Gets the maximum buffer memory limit in bytes.
    /// </summary>
    public ulong MaxBufferMemory => (ulong)Volatile.Read(ref _maxBufferMemory);

    /// <summary>
    /// The configured max.block.ms value. Exposed for <see cref="PendingAppend"/> timeout diagnostics.
    /// </summary>
    internal int MaxBlockMsOption => _options.MaxBlockMs;

    /// <summary>
    /// Batches currently handed to broker senders. Exposed for <see cref="PendingAppend"/>
    /// timeout diagnostics: a full buffer with zero in-flight and zero unsealed batches means
    /// reservations were orphaned (a refund leak), not that the network is slow.
    /// </summary>
    internal long InFlightBatchCount => Volatile.Read(ref _inFlightBatchCount);

    /// <summary>
    /// Records appended and not yet delivered or failed. Computed on demand from the open batches
    /// and the per-batch undelivered count, so appends pay nothing for it; costs one short lock per
    /// partition. Open batches are read first: a batch sealed meanwhile is counted twice for that
    /// one reading, never missed, so zero means that nothing appended before the call is pending.
    /// </summary>
    internal long GetPendingRecordCount()
    {
        long openRecords = 0;
        foreach (KeyValuePair<TopicPartition, PartitionDeque> entry in _partitionDeques)
        {
            openRecords += ReadOpenBacklog(entry.Value).Records;
        }

        return openRecords + Volatile.Read(ref _undeliveredRecordCount);
    }

    /// <summary>
    /// Backlog of every partition the producer currently tracks, for the per-partition gauges.
    /// Runs when metrics are collected: copies the in-flight list under its lock and aggregates
    /// outside it.
    /// </summary>
    internal Dictionary<TopicPartition, ProducerPartitionBacklog> GetPartitionBacklogs()
    {
        var backlogs = new Dictionary<TopicPartition, ProducerPartitionBacklog>();
        foreach (KeyValuePair<TopicPartition, PartitionDeque> entry in _partitionDeques)
        {
            (int records, int bytes) = ReadOpenBacklog(entry.Value);
            backlogs[entry.Key] = new ProducerPartitionBacklog(records, bytes, InFlightRecords: 0);
        }

        // Sized before the lock, with room for batches sealed meanwhile.
        var sealedBatches = new List<SealedBatchBacklog>((int)InFlightBatchCount + 64);
        CopySealedBacklog(sealedBatches);
        foreach (SealedBatchBacklog batch in sealedBatches)
        {
            backlogs.TryGetValue(batch.TopicPartition, out ProducerPartitionBacklog backlog);
            backlogs[batch.TopicPartition] = batch.AwaitingResponse
                ? new ProducerPartitionBacklog(
                    backlog.QueuedRecords, backlog.QueuedBytes, backlog.InFlightRecords + batch.Records)
                : new ProducerPartitionBacklog(
                    backlog.QueuedRecords + batch.Records, backlog.QueuedBytes + batch.Bytes, backlog.InFlightRecords);
        }

        return backlogs;
    }

    /// <summary>Topic partitions the producer currently tracks. Metric collection only.</summary>
    internal IEnumerable<TopicPartition> GetTrackedPartitions()
    {
        foreach (KeyValuePair<TopicPartition, PartitionDeque> entry in _partitionDeques)
        {
            yield return entry.Key;
        }
    }

    private static (int Records, int Bytes) ReadOpenBacklog(PartitionDeque pd)
    {
        using var guard = new SpinLockGuard(ref pd.Lock);
        int records = pd.RotatingRecordCount;
        int bytes = pd.RotatingBytes;
        if (pd.CurrentBatch is { } currentBatch)
        {
            records += currentBatch.RecordCount;
            bytes += currentBatch.EstimatedSize;
        }

        return (records, bytes);
    }

    private void CopySealedBacklog(List<SealedBatchBacklog> target)
    {
        bool lockTaken = false;
        try
        {
            _inFlightBatchLock.Enter(ref lockTaken);

            for (ReadyBatch? current = _inFlightBatchHead; current is not null; current = current.InFlightNext)
            {
                // A delivered or failed batch stays linked until its cleanup finishes.
                if (Volatile.Read(ref current.DeliveryAccountingArmed) == 0)
                {
                    continue;
                }

                target.Add(new SealedBatchBacklog(
                    current.TopicPartition, current.RecordCount, current.DataSize, current.AwaitingResponse));
            }
        }
        finally
        {
            if (lockTaken)
            {
                _inFlightBatchLock.Exit();
            }
        }
    }

    private readonly record struct SealedBatchBacklog(
        TopicPartition TopicPartition, int Records, int Bytes, bool AwaitingResponse);

    /// <summary>Open (not yet sealed) batches. See <see cref="InFlightBatchCount"/>.</summary>
    internal int UnsealedBatchCount => Volatile.Read(ref _unsealedBatchCount);

    /// <summary>
    /// Atomically updates the maximum buffer memory limit. Used by the global
    /// memory budget for dynamic rebalancing.
    /// Growing the limit signals waiting producers so they re-check immediately.
    /// Shrinking the limit takes effect on the next reservation attempt — in-flight
    /// reservations are not revoked.
    /// </summary>
    internal void SetMaxBufferMemory(ulong newLimit)
    {
        // Concurrent calls from overlapping budget rebalances race on this write —
        // whichever Interlocked.Exchange runs last wins. That is safe: each rebalance
        // is computed under DekafMemoryBudget._lock against the latest registry state,
        // so the last-writer-wins outcome still matches the latest logical budget, and
        // the next Register/Unregister will rebalance again if the state changes.
        // Do NOT add "only apply if newer" logic — there is no monotonic version here.
        ulong previous = (ulong)Volatile.Read(ref _maxBufferMemory);
        if (previous == newLimit)
        {
            return;
        }

        Interlocked.Exchange(ref _maxBufferMemory, (long)newLimit);

        // Growing: wake any waiters so they retry their reservation immediately.
        if (newLimit > previous)
        {
            SignalBufferSpaceAvailable();
        }

        ResizeBatchStorage();
    }

    /// <summary>
    /// Releases this producer's arena pool registration. Called by disposal, and by an owner
    /// whose construction fails after creating the accumulator (it will never be disposed).
    /// Idempotent; a later budget rebalance does not register again.
    /// </summary>
    internal void ReleaseArenaPoolRegistration()
    {
        lock (_arenaPoolRegistrationLock)
        {
            _arenaPoolReleased = true;
            _arenaPoolRegistration?.Dispose();
        }
    }

    /// <summary>
    /// Re-sizes idle batch storage for a rebalanced BufferMemory: the batch pool's retention
    /// limit and, for Full arenas, this producer's arena pool registration. Runs once per budget
    /// rebalance (producer or consumer construction and disposal), never on the append path.
    /// </summary>
    private void ResizeBatchStorage()
    {
        long availableMemoryBytes = GetAvailableMemoryBytes();
        lock (_arenaPoolRegistrationLock)
        {
            // Overlapping rebalances can finish out of order. Every writer of _maxBufferMemory
            // enters this lock after its write, so reading it here makes the last resize use
            // the latest BufferMemory instead of whichever notification arrived last.
            ulong bufferMemory = (ulong)Volatile.Read(ref _maxBufferMemory);
            int batchPoolSize = ComputeBatchPoolSize(_options, bufferMemory, availableMemoryBytes);
            _batchPool.SetRetentionLimit(batchPoolSize);
            // ReadyBatch objects hold no batch storage, so their pool only grows with the batch
            // pool; the same goes for the incremental chunk pools, which size themselves.
            int readyBatchPoolSize = batchPoolSize * ReadyBatchPoolSizeRatio;
            if (readyBatchPoolSize > _readyBatchPool.MaxPoolSize)
            {
                _readyBatchPool.RatchetMaxPoolSize(readyBatchPoolSize);
            }

            if (_options.BufferMemoryAllocationStrategy != BufferMemoryAllocationStrategy.Full)
            {
                IncrementalBatchBuffer.RatchetPoolSize(readyBatchPoolSize, _options.BatchSize);
            }

            int poolSize = ComputePoolSize(_options, bufferMemory, availableMemoryBytes);

            if (_options.BufferMemoryAllocationStrategy != BufferMemoryAllocationStrategy.Full)
            {
                return;
            }

            BatchArena.ArenaPoolRegistration? previous = _arenaPoolRegistration;
            if (previous is null || _arenaPoolReleased)
            {
                return;
            }

            // Register before releasing the old request, so the effective limit never dips
            // below this producer's need in between (a dip would release pooled arenas).
            ArenaPoolLimit limit = CreateArenaPoolLimit(_options, bufferMemory, poolSize, availableMemoryBytes);
            Volatile.Write(ref _arenaPoolRegistration, BatchArena.Register(limit));
            previous.Dispose();
        }
    }

    /// <summary>Test-only synchronous reservation helper.</summary>
    internal bool TryReserveMemoryForTest(int size)
    {
        return TryReserveMemory(size);
    }

    /// <summary>
    /// Gets the cumulative count of buffer pressure events (slow-path entries in memory reservation).
    /// Used by adaptive connection scaling to detect sustained backpressure.
    /// </summary>
    internal long BufferPressureEvents => Volatile.Read(ref _bufferPressureEvents);

    internal int PendingAppendCountForTest => _pendingAppends.Count;

    internal PendingAppend? PeekPendingAppendForTest()
    {
        return _pendingAppends.TryPeek(out QueuedPendingAppend head) ? head.Operation : null;
    }

    internal long PendingAppendDrainEntryCountForTest =>
        Volatile.Read(ref _pendingAppendDrainEntryCount);

    internal long PendingAppendDrainPassCountForTest =>
        Volatile.Read(ref _pendingAppendDrainPassCount);

    /// <summary>Sealed batches resident in partition deques (enqueued, not yet drained).</summary>
    internal long DispatchQueuedBatchCount => Volatile.Read(ref _dispatchQueuedBatchCount);

    /// <summary>
    /// Gets the current buffer utilization as a ratio (0.0 to 1.0+).
    /// Used by adaptive connection scaling to confirm buffer is actually full.
    /// </summary>
    internal double BufferUtilization => (double)Volatile.Read(ref _bufferedBytes.Value) / (double)(ulong)Volatile.Read(ref _maxBufferMemory);

    /// <summary>
    /// Attempts to reserve buffer memory for a record without blocking.
    /// Uses atomic add with rollback so contention cannot be misreported as exhaustion.
    /// </summary>
    /// <param name="recordSize">Size in bytes to reserve</param>
    /// <returns>True if memory was reserved; false if BufferMemory limit would be exceeded</returns>
    /// <remarks>
    /// This method must be internal so KafkaProducer can check BufferMemory before arena allocation.
    /// If this returns false, the caller should fall back to the slow path with blocking.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReserveMemory(int recordSize)
    {
        // Hoisted once per call — rebalancing is rare and one-cycle staleness is acceptable
        // (matches the snapshot semantics already used for _bufferedBytes.Value).
        ulong max = (ulong)Volatile.Read(ref _maxBufferMemory);
        long newValue = Interlocked.Add(ref _bufferedBytes.Value, recordSize);

        if ((ulong)newValue <= max)
        {
            // MaxBufferedRecords: one field read per record when it is unset. The record slot is
            // taken last and never rolled back here: a slot that a failed reservation held for a
            // moment could make a concurrent release's drain skip a waiter, and that rollback
            // would not drain again.
            if (_maxBufferedRecords == 0 || TryReserveBufferedRecord())
            {
                return true;
            }
        }

        if (s_perRecordTestHooks)
        {
            BeforeFailedReservationRollbackForTest?.Invoke();
        }

        // The rollback does not drain: a release that drained while this charge was visible may
        // have left a queued append that now fits. The enqueue paths close that window
        // (HasRoomForQueuedAppend).
        Interlocked.Add(ref _bufferedBytes.Value, -recordSize);
        return false;
    }

    /// <summary>
    /// True when BufferMemory has free bytes and, when it is enabled, a
    /// <see cref="ProducerOptions.MaxBufferedRecords"/> slot is free. An append that failed its
    /// reservation checks this after it queued: a release can drain while that failed
    /// reservation's rolled-back charge was still visible, skip a queued append that fits once
    /// the charge is gone, and nothing else drains until the next release. The skipped append can
    /// be smaller than the one that failed, so any free room requests a drain, which admits
    /// whatever fits in FIFO order. Slow path only.
    /// </summary>
    private bool HasRoomForQueuedAppend()
    {
        return !IsBufferedRecordLimitReached()
            && (ulong)Volatile.Read(ref _bufferedBytes.Value) < (ulong)Volatile.Read(ref _maxBufferMemory);
    }

    /// <summary>
    /// Reserves one record against <see cref="ProducerOptions.MaxBufferedRecords"/>. Unlike the
    /// byte reservation it never publishes a count above the limit, so a reservation that fails
    /// cannot hide a freed slot from a concurrent drain. Only called while the limit is enabled.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryReserveBufferedRecord()
    {
        long current = Volatile.Read(ref _bufferedRecords);
        while (current < _maxBufferedRecords)
        {
            long observed = Interlocked.CompareExchange(ref _bufferedRecords, current + 1, current);
            if (observed == current)
            {
                return true;
            }

            current = observed;
        }

        return false;
    }

    /// <summary>
    /// True when <see cref="ProducerOptions.MaxBufferedRecords"/> is enabled and every record slot
    /// is reserved. Wait and drain re-checks use it next to the BufferMemory comparison, so a
    /// waiter blocked only by the record count neither spins nor misses a release.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsBufferedRecordLimitReached()
    {
        return _maxBufferedRecords != 0 && Volatile.Read(ref _bufferedRecords) >= _maxBufferedRecords;
    }

    /// <summary>
    /// Returns <paramref name="records"/> record slots without draining pending appends. Callers
    /// either follow with a BufferMemory release that drains (the slot is then visible to that
    /// drain), run inside the drain scan, or move the reservation into arena debt whose release
    /// drains. No-op while <see cref="ProducerOptions.MaxBufferedRecords"/> is unset.
    /// </summary>
    private void ReleaseBufferedRecordsWithoutDrain(int records)
    {
        if (_maxBufferedRecords == 0 || records <= 0)
        {
            return;
        }

        long newValue = Interlocked.Add(ref _bufferedRecords, -records);
        if (newValue < 0)
        {
#if DEBUG
            throw new InvalidOperationException(
                $"MaxBufferedRecords accounting bug: released {records} records " +
                $"but resulted in negative value {newValue}.");
#else
            System.Diagnostics.Debug.Fail(
                $"MaxBufferedRecords accounting error: released {records} records " +
                $"but resulted in negative value {newValue}.");
#endif
        }
    }

    /// <summary>Records currently counted against <see cref="ProducerOptions.MaxBufferedRecords"/>.</summary>
    internal long BufferedRecords => Volatile.Read(ref _bufferedRecords);

    /// <summary>The configured <see cref="ProducerOptions.MaxBufferedRecords"/>, or 0 when unset.</summary>
    internal int MaxBufferedRecords => _maxBufferedRecords;

    /// <summary>
    /// Prepares for an async reservation wait: tracks pressure for adaptive connection scaling,
    /// triggers pool ratcheting if needed, and computes the deadline for max.block.ms timeout.
    /// Returns the start ticks and deadline for use in the reservation loop.
    /// </summary>
    private (long StartTicks, long Deadline) BeginReservationWait(int recordSize)
    {
        // Track for adaptive connection scaling
        long pressureCount = Interlocked.Increment(ref _bufferPressureEvents);

        // Dynamic pool ratchet: when sustained cold-path pressure is detected, increase
        // ProducerDataPool bucket capacity to reduce pool misses.
        MaybeRatchetPoolCapacity(pressureCount);

        long currentBufferedBytes = Volatile.Read(ref _bufferedBytes.Value);
        ulong currentMaxBufferMemory = (ulong)Volatile.Read(ref _maxBufferMemory);
        LogBufferMemoryWaiting(recordSize, currentBufferedBytes, currentMaxBufferMemory);
        long currentTicks = Dekaf.MonotonicClock.GetMilliseconds();
        long deadline = (long.MaxValue - currentTicks > _options.MaxBlockMs)
            ? currentTicks + _options.MaxBlockMs
            : long.MaxValue;

        return (currentTicks, deadline);
    }

    /// <summary>
    /// Executes the reservation wait loop: spins on <see cref="TryReserveMemory"/> with async
    /// semaphore-based wake-ups from <see cref="ReleaseMemory"/>, respecting disposal, cancellation,
    /// and the max.block.ms deadline. Must be called after <see cref="BeginReservationWait"/>.
    /// </summary>
    /// <remarks>
    /// Used by <see cref="ReserveMemoryAsync"/> (called from tests).
    /// The production slow paths now use the pooled <see cref="PendingAppend"/> mechanism
    /// instead of inlining this loop.
    /// </remarks>
    private async ValueTask WaitForReservationAsync(int recordSize, long startTicks, long deadline,
        CancellationToken cancellationToken)
    {
        // Avoid CreateLinkedTokenSource allocation by using the caller's token directly
        // and checking disposal manually on each wake-up.
        while (!TryReserveMemory(recordSize))
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(RecordAccumulator));
            }

            cancellationToken.ThrowIfCancellationRequested();

            long remainingMs = deadline - Dekaf.MonotonicClock.GetMilliseconds();
            if (remainingMs <= 0)
            {
                ThrowBufferMemoryTimeout(recordSize, startTicks);
            }

            Interlocked.Increment(ref _bufferSpaceWaiters);

            // Re-check AFTER incrementing to close the missed-signal window.
            // Without this, ReleaseMemory can see waiters=0 and skip the signal.
            if ((ulong)Volatile.Read(ref _bufferedBytes.Value) < (ulong)Volatile.Read(ref _maxBufferMemory)
                && !IsBufferedRecordLimitReached())
            {
                Interlocked.Decrement(ref _bufferSpaceWaiters);
                continue; // space likely available, re-evaluate TryReserveMemory
            }

            try
            {
                await _bufferSpaceSignal.Task.WaitAsync(
                    TimeSpan.FromMilliseconds(Math.Min(remainingMs, int.MaxValue)),
                    cancellationToken
                ).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Timed out waiting for signal — loop back and re-check.
            }
            catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(RecordAccumulator));
            }
            finally
            {
                Interlocked.Decrement(ref _bufferSpaceWaiters);
            }
        }
    }

    /// <summary>
    /// Public-facing reservation method for direct callers (including tests).
    /// Delegates to <see cref="BeginReservationWait"/> + <see cref="WaitForReservationAsync"/>.
    /// Internal slow paths inline the loop body to avoid a nested async state machine.
    /// </summary>
    internal ValueTask ReserveMemoryAsync(int recordSize, CancellationToken cancellationToken)
    {
        if (TryReserveMemory(recordSize))
        {
            return default;
        }

        (long startTicks, long deadline) = BeginReservationWait(recordSize);
        return WaitForReservationAsync(recordSize, startTicks, deadline, cancellationToken);
    }

    /// <summary>
    /// Ratchets the <see cref="ProducerDataPool.BytePool"/> bucket capacity when sustained
    /// cold-path pressure is detected. Fires after every 1,000 pressure events, doubling
    /// the capacity each time up to 4,096. This ensures the pool adapts to workloads where
    /// Acks.All or slow brokers cause the buffer to stay full, forcing every message through
    /// the cold path that rents PooledMemory arrays.
    /// </summary>
    private void MaybeRatchetPoolCapacity(long pressureCount)
    {
        const int RatchetThreshold = 1_000;
        const int MaxRatchetCapacity = 4096;

        long lastRatchet = Volatile.Read(ref _lastPoolRatchetPressure);
        if (pressureCount - lastRatchet < RatchetThreshold)
        {
            return;
        }

        // CAS to claim this ratchet event (only one thread ratchets per threshold crossing)
        if (Interlocked.CompareExchange(ref _lastPoolRatchetPressure, pressureCount, lastRatchet) != lastRatchet)
        {
            return;
        }

        int currentCapacity = ProducerDataPool.CurrentArraysPerBucket;
        int newCapacity = Math.Min(currentCapacity * 2, MaxRatchetCapacity);
        if (newCapacity > currentCapacity)
        {
            ProducerDataPool.RatchetBucketCapacity(newCapacity);
        }
    }

    private void ThrowBufferMemoryTimeout(int recordSize, long startTicks)
    {
        var configured = TimeSpan.FromMilliseconds(_options.MaxBlockMs);
        var elapsed = TimeSpan.FromMilliseconds(Dekaf.MonotonicClock.GetMilliseconds() - startTicks);
        throw new KafkaTimeoutException(
            TimeoutKind.MaxBlock,
            elapsed,
            configured,
            BuildBufferTimeoutMessage(recordSize));
    }

    /// <summary>
    /// Builds the buffer-allocation timeout message from live accumulator state. Shared with
    /// <see cref="PendingAppend"/> so both timeout sites report identical diagnostics.
    /// In-flight/unsealed counts distinguish genuine backpressure (batches in the pipeline
    /// still hold memory) from orphaned reservations (buffer full with nothing in flight —
    /// a refund leak, run 29594249742). Dispatch-queued vs ready-notification counts
    /// distinguish a batch stranded in the accumulator (queued &gt; 0 with no notification —
    /// a lost publish, run 29612262949) from one stuck at a broker sender (queued == 0).
    /// </summary>
    internal string BuildBufferTimeoutMessage(int recordSize)
    {
        return $"Failed to allocate buffer within max.block.ms ({_options.MaxBlockMs}ms). " +
        $"Requested {recordSize} bytes, current usage: {BufferedBytes}/{MaxBufferMemory} bytes, " +
        BuildBufferedRecordsMessage() +
        $"in-flight batches: {InFlightBatchCount}, unsealed batches: {UnsealedBatchCount}, " +
        $"dispatch-queued batches: {DispatchQueuedBatchCount}, ready notifications: {_readyPartitions.Count}. " +
        BuildArenaBackpressureMessage() +
        $"Producer is generating messages faster than the network can send them. " +
        $"Consider: increasing BufferMemory, increasing MaxBlockMs, reducing production rate, or checking network connectivity.";
    }

    /// <summary>
    /// Reports the buffered record count when <see cref="ProducerOptions.MaxBufferedRecords"/> is
    /// set, naming it as the limit that is full when it is. Timeout path only.
    /// </summary>
    private string BuildBufferedRecordsMessage()
    {
        if (_maxBufferedRecords == 0)
        {
            return string.Empty;
        }

        long bufferedRecords = BufferedRecords;
        return bufferedRecords >= _maxBufferedRecords
            ? $"buffered records: {bufferedRecords}/{_maxBufferedRecords} (MaxBufferedRecords is full), "
            : $"buffered records: {bufferedRecords}/{_maxBufferedRecords}, ";
    }

    /// <summary>
    /// Explains BufferMemory held for batch arenas rather than records, or empty when none is.
    /// Timeout path only.
    /// </summary>
    private string BuildArenaBackpressureMessage()
    {
        long chargedBytes = ArenaChargedBytes;
        long debtBytes = ArenaDebtBytes;
        long allocationFailures = Volatile.Read(ref _arenaAllocationFailures);
        if (chargedBytes == 0 && debtBytes == 0 && allocationFailures == 0)
        {
            return string.Empty;
        }

        LiveArenaBudget budget = _liveArenaBudget;
        string message =
            $"Batch arenas hold {budget.LiveBytes} bytes against a live-arena limit of {budget.Limit} bytes " +
            $"(1/{LiveArenaBudget.AvailableMemoryDivisor} of the GC heap limit, " +
            $"{GetAvailableMemoryBytes()} bytes); {chargedBytes} bytes of BufferMemory are charged for arenas " +
            $"created over that limit. ";
        if (debtBytes > 0 || allocationFailures > 0)
        {
            message +=
                $"Batch arena allocation failed {allocationFailures} time(s) because the GC heap limit was reached; " +
                $"{debtBytes} bytes of BufferMemory are held until an in-flight batch frees its arena. ";
        }

        return message;
    }

    /// <summary>
    /// Releases reserved buffer memory when a batch is completed/sent.
    /// </summary>
    internal void ReleaseMemory(int batchSize)
    {
        ReleaseMemoryAndRecords(batchSize, records: 0);
    }

    /// <summary>
    /// Releases reserved buffer memory together with <paramref name="records"/> record slots
    /// counted against <see cref="ProducerOptions.MaxBufferedRecords"/>, then drains pending
    /// appends once for both.
    /// </summary>
    internal void ReleaseMemoryAndRecords(int batchSize, int records)
    {
        ReleaseBufferedRecordsWithoutDrain(records);
        long newValue = Interlocked.Add(ref _bufferedBytes.Value, -batchSize);
        LogBufferMemoryReleased(batchSize, newValue);

        // DEFENSIVE: Detect accounting bugs early
        if (newValue < 0)
        {
#if DEBUG
            throw new InvalidOperationException(
                $"BufferMemory accounting bug: released {batchSize} bytes " +
                $"but resulted in negative value {newValue}. This indicates a " +
                $"reservation/release mismatch bug.");
#else
            // In release builds, log to System.Diagnostics but don't crash
            System.Diagnostics.Debug.Fail(
                $"BufferMemory accounting error: released {batchSize} bytes " +
                $"but resulted in negative value {newValue}. This indicates a " +
                $"reservation/release mismatch bug.");
#endif
        }

        // First try to serve queued PendingAppend operations with the freed space.
        // This avoids the TCS allocation + async wakeup overhead when pending ops exist.
        DrainPendingAppends();

        // Signal that space is available — wake async waiters via semaphore.
        SignalBufferSpaceAvailable();
    }

    /// <summary>
    /// Releases a batch's BufferMemory reservation exactly once. Pool reset waits for this
    /// operation to finish, so the winning thread cannot observe a cleared or reused DataSize.
    /// </summary>
    internal void ReleaseBatchMemory(ReadyBatch batch)
    {
        if (!batch.TryBeginMemoryRelease(out int dataSize, out int recordCount))
        {
            // MaxBufferedRecords: a batch whose bytes were released after its TCP write still
            // holds its record slots until delivery or failure (one field read when unset).
            if (_maxBufferedRecords != 0)
            {
                ReleaseHeldBatchRecords(batch);
            }

            return;
        }

        try
        {
            ReleaseMemoryAndRecords(dataSize, recordCount);
        }
        finally
        {
            batch.CompleteMemoryRelease();
        }
    }

    /// <summary>
    /// Releases a batch's BufferMemory bytes once its request is written to the socket, before
    /// the broker responds. Its <see cref="ProducerOptions.MaxBufferedRecords"/> slots stay held
    /// until <see cref="ReleaseBatchMemory"/> runs at delivery or failure, because the records can
    /// still be retried or lost. Without a record limit this is <see cref="ReleaseBatchMemory"/>.
    /// </summary>
    internal void ReleaseBatchBytesAfterWrite(ReadyBatch batch)
    {
        if (_maxBufferedRecords == 0)
        {
            ReleaseBatchMemory(batch);
            return;
        }

        if (!batch.TryBeginMemoryRelease(out int dataSize, out _))
        {
            return;
        }

        try
        {
            ReleaseMemory(dataSize);
        }
        finally
        {
            batch.CompleteByteReleaseHoldingRecords();
        }
    }

    /// <summary>
    /// Releases the record slots of a batch whose bytes <see cref="ReleaseBatchBytesAfterWrite"/>
    /// already released, exactly once. When that byte release is still running on another
    /// thread, waits for it so the slots are not skipped. Terminal paths only, and only while
    /// <see cref="ProducerOptions.MaxBufferedRecords"/> is set.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReleaseHeldBatchRecords(ReadyBatch batch)
    {
        var spinWait = new SpinWait();
        while (true)
        {
            if (batch.TryBeginHeldRecordRelease(out int recordCount))
            {
                try
                {
                    ReleaseMemoryAndRecords(0, recordCount);
                }
                finally
                {
                    batch.CompleteMemoryRelease();
                }

                return;
            }

            // A failed claim is final only once no release is running and none left slots held.
            // Check both states in one read: a byte release that completes after the failed
            // claim leaves MemoryReleaseBytesOnly, and its slots must be claimed on the retry.
            if (!batch.MayStillHoldRecords)
            {
                return;
            }

            spinWait.SpinOnce();
        }
    }

    /// <summary>
    /// Releases reserved buffer memory without triggering <see cref="DrainPendingAppends"/>.
    /// Used inside <see cref="DrainPendingAppends"/> when a claimed operation was already
    /// completed by timeout/cancel and the memory reservation must be returned.
    /// Avoids infinite recursion: ReleaseMemory → DrainPendingAppends → ReleaseMemoryWithoutDrain.
    /// </summary>
    private void ReleaseMemoryWithoutDrain(int size)
    {
        Interlocked.Add(ref _bufferedBytes.Value, -size);
        // No drain or signal — we're already inside the drain loop.
    }

    /// <summary>
    /// Tries to get an existing batch for the given topic-partition.
    /// Used by tests for batch introspection.
    /// </summary>
    /// <param name="topic">The topic to look up.</param>
    /// <param name="partition">The partition to look up.</param>
    /// <param name="batch">The batch if found, null otherwise.</param>
    internal bool TryGetBatch(string topic, int partition, out PartitionBatch? batch)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            batch = null;
            return false;
        }

        if (_partitionDeques.TryGetValue(new TopicPartition(topic, partition), out PartitionDeque? pd))
        {
            batch = pd.CurrentBatch;
            return batch is not null;
        }

        batch = null;
        return false;
    }

    /// <summary>
    /// Clears the current unsealed batch for the given partition, preventing double-release
    /// during disposal. Used by tests that manually call <see cref="ReleaseMemory"/>.
    /// </summary>
    internal void ClearCurrentBatch(string topic, int partition)
    {
        if (_partitionDeques.TryGetValue(new TopicPartition(topic, partition), out PartitionDeque? pd))
        {
            using var guard = new SpinLockGuard(ref pd.Lock);
            if (pd.CurrentBatch is not null)
            {
                Interlocked.Decrement(ref _unsealedBatchCount);
                pd.CurrentBatch = null;
                ClearLingerPartitionTracking(pd);
                ClearAdmissionFlushRequestUnderLock(pd);
            }
        }
    }

    /// <summary>
    /// Checks active partitions for batches that have reached their linger deadline
    /// and seals eligible current batches. Each sweep processes at most the captured
    /// <c>_lingerPartitions</c> count, leaving later notifications queued for the next pass.
    /// Eligible batches are detached while holding each partition lock.
    /// </summary>
    /// <remarks>
    /// Optimized with multiple fast paths:
    /// 1. No-unsealed-batch check avoids linger work entirely.
    /// 2. Oldest batch age check skips active queue draining if no fire-and-forget batch can be ready.
    /// 3. Active linger queue avoids scanning all historical partition deques under awaited load.
    /// Also uses synchronous TryWrite when possible to avoid async overhead.
    /// </remarks>
    public ValueTask ExpireLingerAsync(CancellationToken cancellationToken)
    {
        // Cheap per-wake clock check (two volatile reads); runs before the fast paths so
        // budget samples keep flowing while sealed batches drain (no unsealed work to do).
        // The deadline-based linger wait bounds the call rate, so this is no longer per-tick.
        MaybeRecordBrokerBudgetDiagnosticSample();

        // Fast path 1: no unsealed batches to check - avoid queue draining and async overhead entirely
        if (!HasUnsealedBatches())
        {
            // Reset oldest batch tracking since there are no batches
            Volatile.Write(ref _oldestBatchCreatedTicks, long.MaxValue);
            return default;
        }

        // Fast path 2: if the oldest batch hasn't reached linger time yet AND there are no
        // pending awaited produces or reactivated deferred batches, skip active queue checks.
        // Awaited produces (ProduceAsync) use a short linger (min(2ms, LingerMs/2)).
        // Reactivated batches may already be expired but absent from the oldest-batch hint.
        if (Volatile.Read(ref _pendingAwaitedProduceCount) == 0
            && Volatile.Read(ref _lingerReactivationPending) == 0)
        {
            long oldestTicks = Volatile.Read(ref _oldestBatchCreatedTicks);
            if (oldestTicks == long.MaxValue && _lingerPartitions.IsEmpty)
            {
                return default;
            }

            if (oldestTicks != long.MaxValue)
            {
                long millisSinceOldest = (long)Stopwatch.GetElapsedTime(oldestTicks).TotalMilliseconds;
                if (millisSinceOldest < _options.LingerMs)
                {
                    // No batch is old enough to flush yet.
                    return default;
                }
            }
        }

        return ExpireLingerAsyncCore(cancellationToken);
    }

    /// <summary>
    /// Checks if any work remains: unsealed batches, sealed batches in deques, or
    /// in-flight batches still being sent by BrokerSenders.
    /// Used by the sender loop to decide when to exit after close.
    /// </summary>
    internal bool HasPendingWork()
    {
        if (Volatile.Read(ref _inFlightBatchCount) > 0)
        {
            return true;
        }

        if (Volatile.Read(ref _unsealedBatchCount) > 0)
        {
            return true;
        }

        // Fast path: if the ready notification queue is non-empty, there are sealed batches
        // waiting to be drained — skip the O(n) partition scan below.
        if (!_readyPartitions.IsEmpty)
        {
            return true;
        }

        // Still need O(n) scan for sealed-but-not-yet-sent batches (pd.Count > 0)
        foreach (KeyValuePair<TopicPartition, PartitionDeque> kvp in _partitionDeques)
        {
            if (kvp.Value.Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks if any partition deque has an unsealed current batch.
    /// O(1) via atomic counter instead of O(n) enumeration.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasUnsealedBatches()
    {
        return Volatile.Read(ref _unsealedBatchCount) > 0;
    }

    /// <summary>
    /// Unified batch-sealing method used by both linger timer and flush.
    /// </summary>
    /// <param name="sealAll">
    /// true = flush mode: seals ALL batches (Keys.ToArray snapshot, blocking lock).
    /// false = linger mode: seals expired batches from the active linger notification queue.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask SealBatchesAsync(bool sealAll, CancellationToken cancellationToken)
    {
        if (sealAll)
        {
            // Flush mode: blocking acquire — wait for any in-progress linger iteration to complete
            await _flushLingerLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Linger mode: non-blocking acquire — skip this tick if FlushAsync holds the lock
            // FlushAsync will seal everything, so there's no work lost.
            if (!_flushLingerLock.Wait(0, CancellationToken.None))
            {
                return;
            }
        }

        Interlocked.Increment(ref _lingerSweepVersion);

        bool anySealed = false;
        try
        {
            // Consume only after acquiring the sweep lock and before taking its snapshot.
            // A reactivation queued later must remain pending for the following pass.
            if (Volatile.Read(ref _lingerReactivationPending) != 0)
            {
                Interlocked.Exchange(ref _lingerReactivationPending, 0);
            }

            long now = Stopwatch.GetTimestamp();
            long newOldestTicks = long.MaxValue;
            long observedOldestTicks = Volatile.Read(ref _oldestBatchCreatedTicks);
            bool sawUnknownDeadline = false;

            if (sealAll)
            {
                foreach (KeyValuePair<TopicPartition, PartitionDeque> kvp in _partitionDeques)
                {
                    if (TrySealCurrentBatch(kvp.Key, kvp.Value, now, sealAll: true, cancellationToken, ref newOldestTicks, ref sawUnknownDeadline))
                    {
                        anySealed = true;
                    }

                    AfterFlushPartitionVisitedForTest?.Invoke(kvp.Key);
                }
            }
            else
            {
                int count = _lingerPartitions.Count;
                // Wake once after a small transactional sweep so the sender can drain sibling
                // partitions together. Bound the wait for the first batch on larger topics.
                const int MaxCoalescedPartitions = 8;
                bool deferWakeup = count is > 1 and <= MaxCoalescedPartitions && IsTransactional;
                AfterLingerQueueSnapshotForTest?.Invoke();
                for (int i = 0; i < count; i++)
                {
                    if (!_lingerPartitions.TryDequeue(out TopicPartition topicPartition))
                    {
                        break;
                    }

                    if (!_partitionDeques.TryGetValue(topicPartition, out PartitionDeque? pd))
                    {
                        continue;
                    }

                    MarkLingerPartitionDequeued(pd);
                    if (TrySealCurrentBatch(topicPartition, pd, now, sealAll: false, cancellationToken, ref newOldestTicks, ref sawUnknownDeadline, deferWakeup))
                    {
                        anySealed = true;
                    }
                }
            }

            if (!sealAll)
            {
                // The sweep visited every queued partition, so newOldestTicks is the creation
                // time of the oldest surviving batch in the snapshot (long.MaxValue when all
                // sealed). Raise the hint to it so the linger loop's deadline wait tracks live
                // batches instead of long-sealed ones. Two guards keep raising safe:
                // - CAS from the value observed at sweep start: a concurrent lower (an append
                //   racing this sweep) must win, or its batch could wait a full extra linger.
                // - Skip the raise when a partition was requeued mid-rotation: its batch's
                //   creation time is unknown, and the stale hint keeps the next wait at the
                //   1 ms floor until the following sweep observes it.
                // A batch created after the snapshot is never delayed by the raise: queueing
                // its partition signals the linger wakeup, which re-arms the deadline wait.
                if (sawUnknownDeadline
                    || Interlocked.CompareExchange(ref _oldestBatchCreatedTicks, newOldestTicks, observedOldestTicks) != observedOldestTicks)
                {
                    // Fall back to lower-only maintenance of the hint.
                    if (newOldestTicks != long.MaxValue)
                    {
                        TrackOldestBatchCreated(newOldestTicks);
                    }
                }
            }
            else
            {
                // A concurrent append may have lowered the hint while this sweep was
                // visiting another partition. Preserve that value; its version check
                // also wakes the linger loop when the flush snapshot missed its batch.
                Interlocked.CompareExchange(ref _oldestBatchCreatedTicks, long.MaxValue, observedOldestTicks);
            }
        }
        finally
        {
            Interlocked.Increment(ref _lingerSweepVersion);
            _flushLingerLock.Release();

            // Even a failed sweep must publish the wake for earlier sealed batches.
            if (anySealed)
            {
                SignalWakeup();
            }
        }
    }

    private ValueTask ExpireLingerAsyncCore(CancellationToken cancellationToken)
    {
        return SealBatchesAsync(sealAll: false, cancellationToken);
    }

    private bool TrySealCurrentBatch(
        TopicPartition topicPartition,
        PartitionDeque pd,
        long now,
        bool sealAll,
        CancellationToken cancellationToken,
        ref long newOldestTicks,
        ref bool sawUnknownDeadline,
        bool deferWakeup = false)
    {
        PartitionBatch? batchToComplete = null;
        bool lingerDeferred = false;
        var spinner = new SpinWait();

        while (true)
        {
            bool waitForRotation = false;

            {
                using var guard = new SpinLockGuard(ref pd.Lock);

                if (pd.RotationInProgress
                    || pd.AppendInProgress
                    || Volatile.Read(ref pd.AdmissionInProgress) != 0)
                {
                    waitForRotation = true;
                }
                else if (pd.CurrentBatch is null)
                {
                    Volatile.Write(ref pd.LingerDeferred, 0);
                    ClearAdmissionFlushRequestUnderLock(pd);
                    break;
                }
                // A muted or serialized busy partition already has an earlier batch to send.
                // Keep its partial arena open so zero-linger appends coalesce instead of
                // allocating one BatchSize arena per record while they wait. Size-full batches
                // still seal in the append path, and FlushAsync must always seal.
                else
                {
                    PartitionBatch currentBatch = pd.CurrentBatch;
                    bool shouldDefer = !sealAll && ShouldDeferPartialBatchSeal(pd, currentBatch);
                    bool forceSeal = sealAll || IsAdmissionFlushRequiredUnderLock(pd);
                    bool shouldFlush = forceSeal || currentBatch.ShouldFlush(now, _options.LingerMs);

                    if (forceSeal || (shouldFlush && !shouldDefer))
                    {
                        ProducerDebugCounters.RecordBatchFlushedFromDictionary();
                        batchToComplete = DetachCurrentBatchForSealUnderLock(pd, currentBatch);
                    }
                    else if (shouldFlush)
                    {
                        Volatile.Write(ref pd.LingerDeferred, 1);
                        lingerDeferred = true;
                    }
                    else
                    {
                        Volatile.Write(ref pd.LingerDeferred, 0);
                        long batchCreatedTicks = currentBatch.CreatedAtStopwatchTimestamp;
                        if (batchCreatedTicks < newOldestTicks)
                        {
                            newOldestTicks = batchCreatedTicks;
                        }

                        if (!sealAll)
                        {
                            QueueLingerPartition(pd, topicPartition, signalLingerLoop: false);
                        }
                    }

                    break;
                }
            }

            if (!waitForRotation)
            {
                break;
            }

            if (!sealAll)
            {
                // Rotation/append in progress: the surviving batch's creation time cannot be
                // read safely, so the sweep's newOldestTicks does not cover it.
                sawUnknownDeadline = true;
                QueueLingerPartition(pd, topicPartition, signalLingerLoop: false);
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            spinner.SpinOnce();
        }

        if (lingerDeferred)
        {
            ReactivateDeferredLinger(topicPartition, pd);
        }

        if (batchToComplete is null)
        {
            return false;
        }

        return CompleteDetachedBatchAndPublish(pd, batchToComplete, signalWakeup: !deferWakeup);
    }

    private static bool IsAdmissionFlushRequiredUnderLock(PartitionDeque pd)
    {
        if (Volatile.Read(ref pd.AdmissionFlushRequested) == 0)
        {
            return false;
        }

        if (pd.AdmissionFlushBudget is { } budget
            && budget.IsAdmissionFlushClaimActive(pd.AdmissionFlushClaim))
        {
            return true;
        }

        ClearAdmissionFlushRequestUnderLock(pd);
        return false;
    }

    /// <summary>
    /// Tracks a batch entering the pipeline: increments counter and adds to reference-tracking dictionary.
    /// Called when a batch is completed and enqueued to a partition deque.
    /// </summary>
    /// <param name="replaces">
    /// A KIP-126 split source that <paramref name="batch"/> replaces. The child takes the
    /// source's place in the in-flight entry order, so a flush checkpoint that covered the
    /// source keeps waiting for the child.
    /// </param>
    private void OnBatchEntersPipeline(PartitionDeque pd, ReadyBatch batch, ReadyBatch? replaces = null)
    {
        if (_unackedBudgetEnabled)
        {
            ChargeUnackedBudget(batch);
        }

        if (batch.UnackedBudget is { } unackedBudget)
        {
            unackedBudget.RecordPipelineBatchEntered();
            Volatile.Write(ref batch.UnackedBudgetPipelineTracked, 1);
        }

        pd.IdleAtLastSweep = false;
        AddPartitionQueueBytes(pd, batch.DataSize);

        if (_options.EnableDeliveryDiagnostics)
        {
            batch.EnableDeliveryDiagnostics();
            batch.AppendDiag('E');
        }

        batch.DeliveryAccountingArmed = 1;
        Interlocked.Add(ref _undeliveredRecordCount, batch.RecordCount);
        // Links the batch and counts it in _inFlightBatchCount in one critical section.
        InFlightBatchListAdd(batch, replaces);
        AfterBatchCountedInFlightForTest?.Invoke();
    }

    /// <summary>
    /// Marks a pipeline batch's delivery as complete for the app-limited bypass gate
    /// (#2510) and the pending record count (#4713). Idempotent per flight: only the call that disarms
    /// <see cref="ReadyBatch.DeliveryAccountingArmed"/> decrements, and batches that never
    /// entered the pipeline are unarmed no-ops. The sender calls this immediately before
    /// CompleteSend on the ack path so a serial awaited caller's next append sees zero
    /// undelivered records, and <see cref="ReportBatchFailure"/> calls it before failed records
    /// complete; OnBatchExitsPipeline calls it as the fallback covering every other path.
    /// </summary>
    internal void MarkBatchDeliveryComplete(ReadyBatch batch)
    {
        int recordCount = batch.RecordCount;
        if (Interlocked.Exchange(ref batch.DeliveryAccountingArmed, 0) != 1)
        {
            return;
        }

        long count = Interlocked.Add(ref _undeliveredRecordCount, -recordCount);
        Debug.Assert(count >= 0, $"Undelivered record count went negative ({count}) — mismatched enter/complete accounting");
    }

    /// <summary>
    /// Removes a batch from the pipeline: decrements counter and removes from reference-tracking dictionary.
    /// Called after a batch is sent (CompleteSend) or failed (Fail).
    /// Must be called by KafkaProducer's SenderLoopAsync after processing each batch.
    /// </summary>
    /// <returns>true if the batch was successfully removed from tracking; false if it was already removed by another thread.</returns>
    internal bool OnBatchExitsPipeline(ReadyBatch batch)
    {
        // InFlightBatchListRemove acts as a natural atomic guard: only the first thread to
        // remove the batch proceeds with the decrement. This prevents double-decrement from
        // concurrent cleanup paths (e.g., DisposeAsync racing with SendLoopAsync's finally block).
        if (!InFlightBatchListRemove(batch, ownsExit: false, out long newHeadEntrySequence))
        {
            return false;
        }

        ReleasePipelineAccounting(batch);
        CountPipelineExit(newHeadEntrySequence);
        return true;
    }

    /// <summary>
    /// Claims a batch that a sender may still hold, so that the caller can fail it: wins its completion
    /// (<see cref="ReadyBatch.TryClaimSendCompletion"/>) and its pipeline exit. The batch stays in the
    /// in-flight list, so a flush waits for its delivery handlers, until the caller calls
    /// <see cref="FailClaimedInFlightBatch"/>. Returns false when another path completed the batch or
    /// owns its exit; that path removes it. Failure paths only.
    /// </summary>
    private bool TryClaimInFlightBatchToFail(ReadyBatch batch, int expectedGeneration)
    {
        bool lockTaken = false;
        try
        {
            _inFlightBatchLock.Enter(ref lockTaken);

            // A linked batch is not recycled: each path removes it under this lock before it returns
            // it to the pool. That makes the completion claim safe without a resource pin.
            if (!batch.InFlightLinked
                || batch.InFlightExitClaimed
                || !batch.TryClaimSendCompletion(expectedGeneration))
            {
                return false;
            }

            batch.InFlightExitClaimed = true;
            return true;
        }
        finally
        {
            if (lockTaken)
            {
                _inFlightBatchLock.Exit();
            }
        }
    }

    /// <summary>
    /// Fails a batch claimed with <see cref="TryClaimInFlightBatchToFail"/>, then removes it from the
    /// in-flight list. Its pipeline accounting is released first, so a slow delivery handler does not
    /// hold back the partition's newer batches. Does not return it to the pool: a sender that still holds it does, and that
    /// return waits for the terminal bookkeeping completed here. Does not throw.
    /// </summary>
    private void FailClaimedInFlightBatch(ReadyBatch batch, Exception exception, Action<ReadyBatch>? beforeFailure)
    {
        try
        {
            ReleasePipelineAccounting(batch);
        }
        catch (Exception accountingEx)
        {
            LogBatchCleanupStepFailed(accountingEx);
        }

        FailBatchAndCleanup(
            batch,
            exception,
            beforeFailure,
            removeFromPipeline: true,
            returnToPool: false,
            sendCompletionClaimed: true,
            ownsPipelineExit: true);
        batch.CompleteTerminalBookkeeping();
    }

    /// <summary>
    /// Removes a batch whose exit the caller owns (<see cref="ReadyBatch.InFlightExitClaimed"/>) and
    /// whose pipeline accounting is already released, or was never charged.
    /// </summary>
    private void CompleteClaimedPipelineExit(ReadyBatch batch)
    {
        if (InFlightBatchListRemove(batch, ownsExit: true, out long newHeadEntrySequence))
        {
            CountPipelineExit(newHeadEntrySequence);
        }
    }

    private void ReleasePipelineAccounting(ReadyBatch batch)
    {
        // Fallback for paths that neither delivered nor failed the records (for example a split
        // source, whose children now carry them). No-op when already marked.
        MarkBatchDeliveryComplete(batch);

        if (Interlocked.Exchange(ref batch.UnackedBudget, null) is { } unackedBudget)
        {
            if (Interlocked.Exchange(ref batch.UnackedBudgetPipelineTracked, 0) != 0)
            {
                unackedBudget.RecordPipelineBatchExited();
            }

            int reservedBytes = batch.UnackedReservedBytes;
            batch.UnackedReservedBytes = 0;
            batch.AdmissionGeneration = 0;
            unackedBudget.Release(reservedBytes);
            // Freed unacked headroom can unblock appenders gated on this broker's budget —
            // wake them through the same machinery BufferMemory releases use.
            DrainPendingAppends();
            SignalBufferSpaceAvailable();
        }

        if (_partitionDeques.TryGetValue(batch.TopicPartition, out PartitionDeque? pd)
            && RemovePartitionQueueBytes(pd, batch.DataSize))
        {
            ReactivateDeferredLinger(batch.TopicPartition, pd);
        }

        if (_options.EnableDeliveryDiagnostics)
        {
            batch.AppendDiag('X');
        }
    }

    private void CountPipelineExit(long newHeadEntrySequence)
    {
        long count = Interlocked.Decrement(ref _inFlightBatchCount);
        Debug.Assert(count >= 0, $"In-flight batch count went negative ({count}) — mismatched Enter/Exit calls");

        if (count <= 0)
        {
            // All batches processed - complete any waiting flush and clear the TCS. Also clears
            // the checkpoint registration, so the next flush registers its own checkpoint.
            SignalFlushCheckpointWaiters();

            // Wake the sender loop after the last in-flight batch exits, so it doesn't
            // re-enter WaitForWakeupAsync and sleep up to 100ms before discovering all
            // work is done.
            if (Volatile.Read(ref _closed) != 0)
            {
                SignalWakeup();
            }
        }
        else if (newHeadEntrySequence > Volatile.Read(ref _flushCheckpointWakeSequence))
        {
            // One field read per batch exit. A waiting flush registers the oldest checkpoint
            // it needs; wake it once this exit moved the in-flight list head past that
            // checkpoint, even while newer batches keep the count above zero (#3386).
            SignalFlushCheckpointWaiters();
        }
    }

    /// <summary>
    /// Reconciles a sealed batch when some bytes could not be reserved at append time (for
    /// example, metadata was temporarily unavailable). Normally the exact record reservations
    /// already equal <see cref="ReadyBatch.DataSize"/> after seal-time estimate refund.
    /// </summary>
    private static void ChargeUnackedBudget(ReadyBatch batch)
    {
        if (batch.UnackedBudget is not { } budget)
        {
            return;
        }

        int missingBytes = batch.DataSize - batch.UnackedReservedBytes;
        if (missingBytes <= 0)
        {
            return;
        }

        budget.Charge(missingBytes);
        if (batch.UnackedReservedBytes != 0)
        {
            batch.AdmissionGeneration = 0;
        }
        else
        {
            batch.AdmissionGeneration = budget.CurrentGeneration;
        }

        batch.UnackedReservedBytes = batch.DataSize;
    }

    private static void AttributeUntrackedBudget(
        ReadyBatch batch,
        BrokerUnackedByteBudget? newBudget)
    {
        if (newBudget is null || ReferenceEquals(batch.UnackedBudget, newBudget))
        {
            return;
        }

        int reservedBytes = batch.UnackedReservedBytes;
        if (reservedBytes > 0)
        {
            newBudget.Charge(reservedBytes);
            batch.UnackedBudget?.Release(reservedBytes);
            batch.AdmissionGeneration = 0;
        }
        else
        {
            batch.AdmissionGeneration = newBudget.CurrentGeneration;
        }

        batch.UnackedBudget = newBudget;
    }

    private static void ReleaseUntrackedBudget(ReadyBatch batch)
    {
        BrokerUnackedByteBudget? budget = Interlocked.Exchange(ref batch.UnackedBudget, null);
        Debug.Assert(
            Volatile.Read(ref batch.UnackedBudgetPipelineTracked) == 0,
            "An untracked budget release cannot own a pipeline batch.");
        int reservedBytes = batch.UnackedReservedBytes;
        batch.UnackedReservedBytes = 0;
        batch.AdmissionGeneration = 0;
        budget?.Release(reservedBytes);
    }

    /// <summary>Transfers a live batch's charge when drain or retry routing selects another broker.</summary>
    internal void ReattributeUnackedBudget(ReadyBatch batch, int brokerId)
    {
        if (GetBrokerUnackedBudget(brokerId) is not { } newBudget)
        {
            return;
        }

        if (_partitionDeques.TryGetValue(batch.TopicPartition, out PartitionDeque? partitionDeque))
        {
            Volatile.Write(ref partitionDeque.AdmissionBudget, newBudget);
            Volatile.Write(ref partitionDeque.AdmissionBudgetInitialized, 1);
        }

        bool lockTaken = false;
        try
        {
            _inFlightBatchLock.Enter(ref lockTaken);

            // Terminal cleanup removes the batch, or claims its exit, under this lock before
            // releasing its charge. Checking both prevents installing a new charge after that.
            if (!batch.InFlightLinked
                || batch.InFlightExitClaimed
                || ReferenceEquals(batch.UnackedBudget, newBudget))
            {
                return;
            }

            int reservedBytes = batch.UnackedReservedBytes;
            newBudget.Charge(reservedBytes);
            BrokerUnackedByteBudget? oldBudget = batch.UnackedBudget;
            batch.UnackedBudget = newBudget;
            batch.AdmissionGeneration = 0;
            newBudget.RecordPipelineBatchEntered();
            if (Volatile.Read(ref batch.UnackedBudgetPipelineTracked) != 0)
            {
                oldBudget?.RecordPipelineBatchExited();
            }
            else
            {
                Volatile.Write(ref batch.UnackedBudgetPipelineTracked, 1);
            }

            oldBudget?.Release(reservedBytes);
        }
        finally
        {
            if (lockTaken)
            {
                _inFlightBatchLock.Exit();
            }
        }

        DrainPendingAppends();
        SignalBufferSpaceAvailable();
    }

    /// <summary>
    /// Returns the unacked-byte budget for a broker, creating it on first use.
    /// Null when the bound is disabled (<see cref="ProducerOptions.DeliveryLatencyTargetMs"/> = 0
    /// or no leader resolver was wired).
    /// </summary>
    internal BrokerUnackedByteBudget? GetBrokerUnackedBudget(int brokerId)
    {
        if (!_unackedBudgetEnabled)
        {
            return null;
        }

        return _brokerUnackedBudgets.GetOrAdd(
            brokerId,
            static (_, accumulator) => accumulator.CreateBrokerUnackedBudget(),
            this);
    }

    private BrokerUnackedByteBudget CreateBrokerUnackedBudget()
    {
        long cap = _options.UnackedByteBudgetCapOverride
            ?? BrokerUnackedByteBudget.ComputeCap(_options.BatchSize, _options.ConnectionsPerBroker);
        long requestWaveBytes = BrokerUnackedByteBudget.ComputeColdStartBudget(
            _options.BatchSize,
            _options.ConnectionsPerBroker);
        // Bound only the unsampled startup burst. Acknowledgements then open the controller's
        // adaptive window by ack-clocked doubling (slow start) instead of in one unlearned
        // step. Explicit cap overrides retain their existing controller semantics for tests
        // and advanced callers.
        //
        // The controller quantum is one batch regardless of connection count: connections are
        // parallelism for draining the window, not license for more standing bytes. Scaling
        // the quantum by routing width multiplied every floor and the slow-start ceiling by
        // the connection count, which tripled standing queue at 3 connections per broker and
        // put the descent floor itself above the delivery-latency target (run 29541359283).
        // Only the cap, the pre-ack cold-start wave and the on-target down-probe floor span
        // the routing width; that floor is a few quanta per connection, and over-target
        // descent may still go beneath it.
        //
        // The governed window is also bounded by what the wire carries: MaxInFlight requests
        // per connection plus one sealing and one filling (#5065). Requests are sized by
        // MaxRequestSize when it exceeds the batch quantum, since a request coalesces batches.
        // The window charges uncompressed record bytes, while that ceiling counts encoded
        // request bytes. A compressed batch holds BatchSize / ratio logical bytes, a ratio
        // learned per topic after the budget exists, so compressed producers keep the
        // batch-quantum cap instead of a wire ceiling that would starve their pipeline.
        return new BrokerUnackedByteBudget(
            _options.DeliveryLatencyTargetMs / 1000.0,
            floorBytes: 1,
            initialCapBytes: cap,
            lingerSeconds: _options.LingerMs / 1000.0,
            enableDiagnostics: _options.EnableDeliveryDiagnostics,
            initialRequestBytes: _options.BatchSize,
            coldStartBudgetBytes: _options.UnackedByteBudgetCapOverride is null
                && _options.Acks != Acks.None
                ? requestWaveBytes
                : null,
            connectionCount: _options.ConnectionsPerBroker,
            maxInFlightRequestsPerConnection: _options.CompressionType == CompressionType.None
                ? _options.MaxInFlightRequestsPerConnection
                : 0,
            wireRequestBytes: _options.MaxRequestSize > 0
                ? _options.MaxRequestSize
                : ProduceRequestSizeCalculator.DefaultMaxRequestSize);
    }

    /// <summary>
    /// Reserves accumulator memory and replenishes a batch-local broker lease only when its
    /// fixed-size credit is exhausted. Most records consume local credit without contending
    /// on the broker-wide CAS, while unused credit per open batch stays tightly bounded.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryAdmitAndReserve(
        PartitionDeque partitionDeque,
        string topic,
        int partition,
        int recordSize,
        out AdmissionReservation admissionReservation)
    {
        return TryReserveForAppend(
            partitionDeque,
            topic,
            partition,
            recordSize,
            enforceFifo: true,
            out admissionReservation,
            out _);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryReserveForAppend(
        PartitionDeque partitionDeque,
        string topic,
        int partition,
        int recordSize,
        bool enforceFifo,
        out AdmissionReservation admissionReservation,
        out bool brokerBlocked)
    {
        admissionReservation = default;
        brokerBlocked = false;

        if (enforceFifo && Volatile.Read(ref partitionDeque.SlowPathAppendCount) != 0)
        {
            if (_unackedBudgetEnabled
                && GetCachedAdmissionBudget(partitionDeque, topic, partition) is { } queuedBudget
                && queuedBudget.IsOverBudget())
            {
                brokerBlocked = true;
                queuedBudget.RecordAdmissionBlock();
                RequestAdmissionFlush(partitionDeque, topic, partition, queuedBudget);
            }

            return false;
        }

        // With admission disabled, preserve FIFO and BufferMemory semantics without paying
        // for the per-partition admission CAS on every producer hot-path append.
        if (!_unackedBudgetEnabled)
        {
            return TryReserveMemory(recordSize);
        }

        // Serialize the short admission-to-append handoff for this partition. Without this
        // slot, another appender or linger seal could rotate the batch after the lease decision
        // and force an append into a new batch without owning its capacity.
        var admissionSpinner = new SpinWait();
        while (Interlocked.CompareExchange(ref partitionDeque.AdmissionInProgress, 1, 0) != 0)
        {
            // A pending-drain scan reserves several candidates before it appends any of
            // them, so it must never wait on a slot held by an earlier candidate in that
            // same scan. Direct callers already serialize on the partition lock and may
            // wait for the short admission-to-commit handoff without changing semantics.
            if (!enforceFifo || Volatile.Read(ref _disposed) != 0)
            {
                brokerBlocked = true;
                return false;
            }

            admissionSpinner.SpinOnce();
        }

        BrokerUnackedByteBudget? reservedBudget = null;
        long generation = 0;
        int leaseBytes = 0;
        BrokerUnackedByteBudget? blockedBudget = null;
        try
        {
            using (var guard = new SpinLockGuard(ref partitionDeque.Lock))
            {
                // The lookup may predate retirement. Acquiring the admission slot only
                // pins a live deque once it has been validated under its lock.
                if (partitionDeque.Retired != 0)
                {
                    Volatile.Write(ref partitionDeque.AdmissionInProgress, 0);
                    return false;
                }

                PartitionBatch? currentBatch = partitionDeque.CurrentBatch;
                BrokerUnackedByteBudget? budget = GetCachedAdmissionBudget(partitionDeque, topic, partition);
                if (NeedsAdmissionLease(currentBatch, budget, recordSize))
                {
                    leaseBytes = GetAdmissionLeaseBytes(recordSize);
                    if (!budget!.TryReserve(leaseBytes, out generation))
                    {
                        // Metadata can move a partition while the cached leader is pressured.
                        // Refresh only on rejection, keeping the normal path dictionary-free.
                        BrokerUnackedByteBudget? refreshedBudget = ResolveAndCacheUnackedBudget(
                            partitionDeque,
                            topic,
                            partition);
                        if (refreshedBudget is null
                            || ReferenceEquals(refreshedBudget, budget))
                        {
                            blockedBudget = budget;
                        }
                        else if (!NeedsAdmissionLease(currentBatch, refreshedBudget, recordSize))
                        {
                            leaseBytes = 0;
                        }
                        else if (refreshedBudget.TryReserve(leaseBytes, out generation))
                        {
                            reservedBudget = refreshedBudget;
                        }
                        else
                        {
                            blockedBudget = refreshedBudget;
                        }
                    }
                    else
                    {
                        reservedBudget = budget;
                    }
                }
            }

            if (blockedBudget is not null)
            {
                brokerBlocked = true;
                blockedBudget.RecordAdmissionBlock();
                Volatile.Write(ref partitionDeque.AdmissionInProgress, 0);
                RequestAdmissionFlush(partitionDeque, topic, partition, blockedBudget);
                return false;
            }

            admissionReservation = new AdmissionReservation(
                partitionDeque,
                reservedBudget,
                generation,
                leaseBytes);
            if (TryReserveMemory(recordSize))
            {
                return true;
            }

            // Transfer cleanup ownership before draining waiters: their append can throw,
            // and the outer catch must not release this reservation a second time.
            reservedBudget = null;
            leaseBytes = 0;
            ReleaseAdmissionReservation(admissionReservation);
            admissionReservation = default;
            return false;
        }
        catch
        {
            if (reservedBudget is not null && leaseBytes > 0)
            {
                reservedBudget.Release(leaseBytes);
            }

            Volatile.Write(ref partitionDeque.AdmissionInProgress, 0);
            try
            {
                if (Volatile.Read(ref partitionDeque.SlowPathAppendCount) != 0)
                {
                    DrainPendingAppends();
                }
            }
            catch
            {
                // Preserve the original admission failure; a sender wake supplies another
                // drain opportunity if the immediate recovery scan also failed.
                SignalWakeup();
            }

            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NeedsAdmissionLease(
        PartitionBatch? currentBatch,
        BrokerUnackedByteBudget? budget,
        int recordSize)
    {
        return budget is not null
        && (currentBatch is null
            || !currentBatch.CanFitEstimatedRecord(recordSize)
            || !currentBatch.HasAdmissionCapacity(budget, recordSize));
    }

    /// <summary>
    /// Reserves BufferMemory for <paramref name="batch"/> when its lease cannot cover the next
    /// record: one chunk shared by the following records, or exactly <paramref name="recordSize"/>
    /// when the chunk does not fit, so a nearly full BufferMemory still admits every record that
    /// fits on its own. Returns the bytes reserved, or 0 when BufferMemory is exhausted.
    /// </summary>
    /// <remarks>
    /// Called under the partition lock, once per chunk rather than once per record. The chunk is
    /// capped at <see cref="MaximumBufferLeaseBytes"/>, at the batch's remaining capacity (twice
    /// it, since each record reserves its worst-case size), and at
    /// BufferMemory / max(16, 4 * open batches), so unassigned leases hold about a quarter of
    /// BufferMemory at most. The batch returns what it did not assign when it seals, or earlier
    /// when an append queues for BufferMemory (<see cref="ReclaimBufferLeases"/>). No chunk is
    /// granted while appends are queued.
    /// </remarks>
    private int ReserveBufferLeaseUnderLock(PartitionBatch batch, int recordSize)
    {
        ulong maxBufferMemory = (ulong)Volatile.Read(ref _maxBufferMemory);
        ulong shareDivisor = (ulong)Math.Max(MinimumBufferLeaseShareDivisor, 4L * Volatile.Read(ref _unsealedBatchCount));
        long remainingCapacity = Math.Max(
            0L,
            (long)batch.EffectiveBatchSizeLimit - RecordBatch.TotalBatchHeaderSize - batch.EstimatedSize);
        int chunk = (int)Math.Min(
            Math.Min(MaximumBufferLeaseBytes, 2 * remainingCapacity),
            (long)Math.Min(maxBufferMemory / shareDivisor, MaximumBufferLeaseBytes));
        // Appends queued for BufferMemory come first: a chunk would take bytes they wait for.
        if (chunk > recordSize && !HasAppendsWaitingForBufferMemory())
        {
            // Publish the flag before the final queue check and the charge. An append that
            // queues after that check then reads the flag in ReclaimBufferLeases and scans this
            // partition, waiting for its lock until this batch has taken the chunk; publishing
            // after the charge let it skip the scan and wait for the batch to seal. The exchange
            // fences the flag store from the queue read; the enqueue side fences with its own
            // exchange. A flag left set by a chunk not granted costs one extra scan. A drain owner
            // that holds the queued appends in its private snapshot also counts as queued: it
            // requeues what does not fit without reclaiming, so a chunk granted meanwhile would
            // hold those appends until the batch seals.
            if (Volatile.Read(ref _bufferLeasesMayBeOutstanding) == 0)
            {
                Interlocked.Exchange(ref _bufferLeasesMayBeOutstanding, 1);
            }

            if (!HasAppendsWaitingForBufferMemory() && TryReserveMemory(chunk))
            {
                if (s_perRecordTestHooks)
                {
                    AfterBufferLeaseChunkReservedForTest?.Invoke();
                }

                return chunk;
            }
        }

        return TryReserveMemory(recordSize) ? recordSize : 0;
    }

    /// <summary>
    /// True while appends wait for BufferMemory: queued, or held in the snapshot of the drain
    /// owner (<see cref="DrainPendingAppends"/> empties the queue while it evaluates them, and
    /// sets <c>_draining</c> before it dequeues, so an empty queue read first and an idle guard
    /// read second mean nothing is waiting). Read once per lease chunk.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasAppendsWaitingForBufferMemory()
    {
        return !_pendingAppends.IsEmpty || Volatile.Read(ref _draining) != 0;
    }

    /// <summary>
    /// Returns the unassigned BufferMemory leases of every open batch, so an append that queued
    /// for BufferMemory is not held back by credit that no record uses until those batches seal.
    /// Returns <see langword="true"/> when it released bytes, which also drained the queue.
    /// </summary>
    /// <remarks>
    /// Slow path only: runs when an append queues for BufferMemory, and scans only when a chunk
    /// was granted since the last scan. Chunks are not granted while appends are queued
    /// (<see cref="ReserveBufferLeaseUnderLock"/>), so sustained backpressure does not rescan.
    /// Must not run under a partition lock or inside the pending-append drain.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ReclaimBufferLeases()
    {
        // A full-fence exchange, not a read first: it orders the caller's enqueue before this
        // read of the flag (ReserveBufferLeaseUnderLock fences the other side).
        if (Interlocked.Exchange(ref _bufferLeasesMayBeOutstanding, 0) == 0)
        {
            return false;
        }

        long reclaimed = 0;
        foreach (KeyValuePair<TopicPartition, PartitionDeque> entry in _partitionDeques)
        {
            PartitionDeque pd = entry.Value;
            int leaseBytes;
            using (var guard = new SpinLockGuard(ref pd.Lock))
            {
                leaseBytes = pd.CurrentBatch?.TakeBufferLease() ?? 0;
            }

            if (leaseBytes != 0)
            {
                ReleaseMemoryWithoutDrain(leaseBytes);
                reclaimed += leaseBytes;
            }
        }

        if (reclaimed == 0)
        {
            return false;
        }

        DrainPendingAppends();
        SignalBufferSpaceAvailable();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetAdmissionLeaseBytes(int recordSize)
    {
        return Math.Max(_admissionLeaseQuantumBytes, recordSize);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReleaseAdmissionReservation(in AdmissionReservation reservation)
    {
        if (reservation.HasBrokerReservation)
        {
            reservation.Budget!.Release(reservation.Bytes);
        }

        if (!reservation.HasAdmissionSlot)
        {
            return;
        }

        Volatile.Write(ref reservation.Deque!.AdmissionInProgress, 0);
        if (Volatile.Read(ref reservation.Deque.SlowPathAppendCount) != 0)
        {
            DrainPendingAppends();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CommitAdmissionReservationUnderLock(
        PartitionBatch batch,
        in AdmissionReservation reservation)
    {
        if (reservation.HasBrokerReservation)
        {
            batch.AddAdmissionLease(
                reservation.Budget!,
                reservation.Generation,
                reservation.Bytes);
        }

        if (!reservation.HasAdmissionSlot)
        {
            return false;
        }

        Volatile.Write(ref reservation.Deque!.AdmissionInProgress, 0);
        return Volatile.Read(ref reservation.Deque.SlowPathAppendCount) != 0;
    }

    private void RequestAdmissionFlush(
        PartitionDeque partitionDeque,
        string topic,
        int partition,
        BrokerUnackedByteBudget budget)
    {
        using (var guard = new SpinLockGuard(ref partitionDeque.Lock))
        {
            if (partitionDeque.CurrentBatch is null
                || Volatile.Read(ref partitionDeque.AdmissionFlushRequested) != 0
                || !budget.TryClaimAdmissionFlush(out long claim))
            {
                return;
            }

            partitionDeque.AdmissionFlushBudget = budget;
            partitionDeque.AdmissionFlushClaim = claim;
            Volatile.Write(ref partitionDeque.AdmissionFlushRequested, 1);
        }

        QueueLingerPartition(
            partitionDeque,
            new TopicPartition(topic, partition),
            signalLingerLoop: false);
        _lingerWakeupSignal.Signal();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private BrokerUnackedByteBudget? GetCachedAdmissionBudget(
        PartitionDeque partitionDeque,
        string topic,
        int partition)
    {
        if (Volatile.Read(ref partitionDeque.AdmissionBudgetInitialized) == 0)
        {
            return ResolveAndCacheUnackedBudget(partitionDeque, topic, partition);
        }

        return Volatile.Read(ref partitionDeque.AdmissionBudget);
    }

    private BrokerUnackedByteBudget? ResolveAndCacheUnackedBudget(
        PartitionDeque partitionDeque,
        string topic,
        int partition)
    {
        BrokerUnackedByteBudget? budget = ResolveUnackedBudget(topic, partition);
        Volatile.Write(ref partitionDeque.AdmissionBudget, budget);
        Volatile.Write(ref partitionDeque.AdmissionBudgetInitialized, 1);
        return budget;
    }

    private BrokerUnackedByteBudget? ResolveUnackedBudget(string topic, int partition)
    {
        if (!_unackedBudgetEnabled)
        {
            return null;
        }

        int leaderId = _resolveLeaderId!(topic, partition);
        return leaderId >= 0 ? GetBrokerUnackedBudget(leaderId) : null;
    }

    internal void IncrementSlowPathAppendCount(string topic, int partition)
    {
        AcquireAppendReference(topic, partition, incrementWorkerCount: false);
    }

    private PartitionDeque AcquireAppendReference(string topic, int partition, bool incrementWorkerCount)
    {
        while (true)
        {
            PartitionDeque pd = GetOrCreateDeque(topic, partition);
            ref int count = ref (incrementWorkerCount ? ref pd.AppendWorkerItemCount : ref pd.SlowPathAppendCount);
            Interlocked.Increment(ref count);
            if (Volatile.Read(ref pd.Retired) == 0)
            {
                return pd;
            }

            Interlocked.Decrement(ref count);
        }
    }

    internal void DecrementSlowPathAppendCount(string topic, int partition)
    {
        int remaining = Interlocked.Decrement(
            ref GetOrCreateDeque(topic, partition).SlowPathAppendCount);
        Debug.Assert(remaining >= 0, "Slow-path append count went negative.");
    }

    /// <summary>
    /// Adds a batch to the in-flight tracking list (intrusive doubly-linked list) and counts
    /// it in <see cref="_inFlightBatchCount"/>. Zero-allocation: uses embedded prev/next
    /// pointers in ReadyBatch.
    /// </summary>
    /// <remarks>
    /// The count is incremented after the entry sequence is written and before the lock is
    /// released, so a reader that sees the count include this batch also sees a checkpoint
    /// (<see cref="CaptureFlushCheckpoint"/>) that covers it (#3386), and no exit can remove
    /// the batch before it is counted.
    /// </remarks>
    private void InFlightBatchListAdd(ReadyBatch batch, ReadyBatch? replaces)
    {
        bool lockTaken = false;
        try
        {
            _inFlightBatchLock.Enter(ref lockTaken);

            batch.InFlightLinked = true;

            if (replaces is { InFlightLinked: true })
            {
                // Split child: link directly after its source with the source's entry
                // sequence, keeping the list sorted by entry sequence.
                batch.InFlightEntrySequence = replaces.InFlightEntrySequence;
                batch.InFlightPrev = replaces;
                batch.InFlightNext = replaces.InFlightNext;

                if (replaces.InFlightNext is not null)
                {
                    replaces.InFlightNext.InFlightPrev = batch;
                }
                else
                {
                    _inFlightBatchTail = batch;
                }

                replaces.InFlightNext = batch;
                Interlocked.Increment(ref _inFlightBatchCount);
                return;
            }

            long entrySequence = _inFlightEntrySequence + 1;
            Volatile.Write(ref _inFlightEntrySequence, entrySequence);
            batch.InFlightEntrySequence = entrySequence;
            batch.InFlightPrev = _inFlightBatchTail;
            batch.InFlightNext = null;

            if (_inFlightBatchTail is not null)
            {
                _inFlightBatchTail.InFlightNext = batch;
            }
            else
            {
                _inFlightBatchHead = batch;
            }

            _inFlightBatchTail = batch;
            Interlocked.Increment(ref _inFlightBatchCount);
        }
        finally
        {
            if (lockTaken)
            {
                _inFlightBatchLock.Exit();
            }
        }
    }

    /// <summary>
    /// Removes a batch from the in-flight tracking list.
    /// Returns true if the batch was successfully removed (first caller wins).
    /// Returns false if the batch was already removed by another thread, or if another thread claimed
    /// its exit (<see cref="ReadyBatch.InFlightExitClaimed"/>; that owner passes <paramref name="ownsExit"/>).
    /// <paramref name="newHeadEntrySequence"/> is the entry sequence of the new list head when
    /// the batch was the head (long.MaxValue when the list is now empty), otherwise long.MinValue.
    /// </summary>
    private bool InFlightBatchListRemove(ReadyBatch batch, bool ownsExit, out long newHeadEntrySequence)
    {
        newHeadEntrySequence = long.MinValue;
        bool lockTaken = false;
        try
        {
            _inFlightBatchLock.Enter(ref lockTaken);

            if (!batch.InFlightLinked || batch.InFlightExitClaimed != ownsExit)
            {
                return false;
            }

            batch.InFlightLinked = false;

            if (batch.InFlightPrev is not null)
            {
                batch.InFlightPrev.InFlightNext = batch.InFlightNext;
            }
            else
            {
                _inFlightBatchHead = batch.InFlightNext;
                newHeadEntrySequence = batch.InFlightNext?.InFlightEntrySequence ?? long.MaxValue;
            }

            if (batch.InFlightNext is not null)
            {
                batch.InFlightNext.InFlightPrev = batch.InFlightPrev;
            }
            else
            {
                _inFlightBatchTail = batch.InFlightPrev;
            }

            batch.InFlightPrev = null;
            batch.InFlightNext = null;

            return true;
        }
        finally
        {
            if (lockTaken)
            {
                _inFlightBatchLock.Exit();
            }
        }
    }

    /// <summary>
    /// Snapshots the in-flight batch list into the provided list for iteration outside the lock.
    /// Used by sweep and disposal to avoid holding the lock during expensive per-batch operations.
    /// </summary>
    private void InFlightBatchListSnapshot(List<ReadyBatch> target)
    {
        bool lockTaken = false;
        try
        {
            _inFlightBatchLock.Enter(ref lockTaken);

            ReadyBatch? current = _inFlightBatchHead;
            while (current is not null)
            {
                target.Add(current);
                current = current.InFlightNext;
            }
        }
        finally
        {
            if (lockTaken)
            {
                _inFlightBatchLock.Exit();
            }
        }
    }

    private void InFlightBatchDiagnosticSnapshot(List<DiagnosticBatchReference> target)
    {
        bool lockTaken = false;
        try
        {
            _inFlightBatchLock.Enter(ref lockTaken);

            ReadyBatch? current = _inFlightBatchHead;
            while (current is not null)
            {
                target.Add(new DiagnosticBatchReference(current, current.Generation, current.TopicPartition));
                current = current.InFlightNext;
            }
        }
        finally
        {
            if (lockTaken)
            {
                _inFlightBatchLock.Exit();
            }
        }
    }

    private readonly struct DiagnosticBatchReference(ReadyBatch batch, int generation, TopicPartition topicPartition)
    {
        public ReadyBatch Batch
        {
            get;
        } = batch;
        public int Generation
        {
            get;
        } = generation;
        public TopicPartition TopicPartition
        {
            get;
        } = topicPartition;
    }

    internal ProducerDeliveryDiagnosticsSnapshot GetDeliveryDiagnosticsSnapshot()
    {
        if (!_options.EnableDeliveryDiagnostics)
        {
            long measurementStartedAt = Volatile.Read(ref _produceRequestDiagnosticsStartedAt);
            long requestCount = Interlocked.Read(ref _produceRequestCount);
            double elapsedSeconds = Math.Max(
                0,
                (Stopwatch.GetTimestamp() - measurementStartedAt) / (double)Stopwatch.Frequency);
            return new ProducerDeliveryDiagnosticsSnapshot
            {
                CapturedAtUtc = DateTimeOffset.UtcNow,
                DiagnosticsEnabled = false,
                ProduceRequestCount = requestCount,
                ProduceRequestElapsedSeconds = elapsedSeconds,
                ProduceRequestsPerSecond = elapsedSeconds > 0
                    ? requestCount / elapsedSeconds
                    : 0
            };
        }

        var batches = new List<DiagnosticBatchReference>();
        InFlightBatchDiagnosticSnapshot(batches);

        long startedAt = Volatile.Read(ref _produceRequestDiagnosticsStartedAt);
        long produceRequestCount = Interlocked.Read(ref _produceRequestCount);
        double produceRequestElapsedSeconds = Math.Max(
            0,
            (Stopwatch.GetTimestamp() - startedAt) / (double)Stopwatch.Frequency);
        var snapshot = new ProducerDeliveryDiagnosticsSnapshot
        {
            DiagnosticsEnabled = true,
            CapturedAtUtc = DateTimeOffset.UtcNow,
            InFlightBatchCount = Volatile.Read(ref _inFlightBatchCount),
            ProduceRequestCount = produceRequestCount,
            ProduceRequestElapsedSeconds = produceRequestElapsedSeconds,
            ProduceRequestsPerSecond = produceRequestElapsedSeconds > 0
                ? produceRequestCount / produceRequestElapsedSeconds
                : 0,
            BatchArenaPoolMisses = BatchArena.Misses,
            BatchArenaPoolDrops = BatchArena.Drops,
            BatchArenaPoolCapacity = BatchArena.PoolCapacity
        };

        long[] widthCounts = _coalesceWidthCounts!;
        for (int width = 1; width <= MaxTrackedCoalesceWidth; width++)
        {
            long requestCount = Interlocked.Read(ref widthCounts[width]);
            if (requestCount > 0)
            {
                snapshot.CoalesceWidthHistogram.Add(new ProducerCoalesceWidthDiagnostic
                {
                    MinimumWidth = width,
                    MaximumWidth = width,
                    RequestCount = requestCount
                });
            }
        }

        long overflowCount = Interlocked.Read(ref widthCounts[MaxTrackedCoalesceWidth + 1]);
        if (overflowCount > 0)
        {
            snapshot.CoalesceWidthHistogram.Add(new ProducerCoalesceWidthDiagnostic
            {
                MinimumWidth = MaxTrackedCoalesceWidth + 1,
                MaximumWidth = null,
                RequestCount = overflowCount
            });
        }

        foreach ((int brokerId, ProducerRequestDiagnosticCounters? counters) in _brokerProduceRequestCounters!.OrderBy(entry => entry.Key))
        {
            long requestCount = Interlocked.Read(ref counters.RequestCount);
            if (requestCount == 0)
            {
                continue;
            }

            long requestBytes = Interlocked.Read(ref counters.RequestBytes);
            snapshot.BrokerProduceRequests.Add(new ProducerBrokerRequestDiagnostic
            {
                BrokerId = brokerId,
                RequestCount = requestCount,
                RequestsPerSecond = produceRequestElapsedSeconds > 0
                    ? requestCount / produceRequestElapsedSeconds
                    : 0,
                AverageRequestBytes = requestBytes / (double)requestCount
            });
        }

        DateTimeOffset capturedAtUtc = snapshot.CapturedAtUtc;
        foreach ((int brokerId, BrokerUnackedByteBudget? budget) in _brokerUnackedBudgets)
        {
            snapshot.BrokerBudgets.Add(CreateBrokerBudgetDiagnostic(brokerId, budget, capturedAtUtc, includeHistograms: true));
            foreach (BrokerBudgetProbeEvent probeEvent in budget.CopyProbeEvents())
            {
                snapshot.BudgetProbeEvents.Add(new ProducerBudgetProbeDiagnostic
                {
                    OccurredAtUtc = probeEvent.OccurredAtUtc,
                    BrokerId = brokerId,
                    ProbeType = probeEvent.ProbeType == BrokerBudgetProbeType.MinimumRtt
                        ? "min-rtt"
                        : "capacity",
                    Outcome = probeEvent.Outcome.ToString().ToLowerInvariant(),
                    DurationMilliseconds = probeEvent.DurationMilliseconds,
                    BudgetBytes = probeEvent.BudgetBytes,
                    UnackedBytes = probeEvent.UnackedBytes
                });
            }
        }

        snapshot.BudgetProbeEvents.Sort(static (left, right) =>
            left.OccurredAtUtc.CompareTo(right.OccurredAtUtc));

        lock (_deliveryDiagnosticsLock)
        {
            snapshot.ConnectionScaleEvents.AddRange(_connectionScaleEvents);
            snapshot.BrokerBudgetSamples.AddRange(_brokerBudgetSamples);
        }

        foreach (DiagnosticBatchReference batch in batches)
        {
            snapshot.Batches.Add(batch.Batch.CreateDeliveryDiagnostic(batch.Generation, batch.TopicPartition));
        }

        return snapshot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RecordProduceRequest(int brokerId, int coalesceWidth, int requestBytes)
    {
        Interlocked.Increment(ref _produceRequestCount);
        long[]? widthCounts = _coalesceWidthCounts;
        if (widthCounts is null)
        {
            return;
        }

        Interlocked.Increment(ref widthCounts[Math.Min(coalesceWidth, MaxTrackedCoalesceWidth + 1)]);
        ProducerRequestDiagnosticCounters counters = _brokerProduceRequestCounters!.GetOrAdd(
            brokerId,
            static _ => new ProducerRequestDiagnosticCounters());
        Interlocked.Increment(ref counters.RequestCount);
        Interlocked.Add(ref counters.RequestBytes, requestBytes);
    }

    internal void ResetProduceRequestDiagnostics()
    {
        Interlocked.Exchange(ref _produceRequestCount, 0);
        Volatile.Write(ref _produceRequestDiagnosticsStartedAt, Stopwatch.GetTimestamp());
        long[]? widthCounts = _coalesceWidthCounts;
        if (widthCounts is null)
        {
            return;
        }

        for (int width = 1; width < widthCounts.Length; width++)
        {
            Interlocked.Exchange(ref widthCounts[width], 0);
        }

        foreach (ProducerRequestDiagnosticCounters counters in _brokerProduceRequestCounters!.Values)
        {
            Interlocked.Exchange(ref counters.RequestCount, 0);
            Interlocked.Exchange(ref counters.RequestBytes, 0);
        }

        foreach (BrokerUnackedByteBudget budget in _brokerUnackedBudgets.Values)
        {
            budget.ResetDiagnostics();
        }
    }

    private sealed class ProducerRequestDiagnosticCounters
    {
        public long RequestCount;
        public long RequestBytes;
    }

    internal void RecordConnectionScaleEvent(
        int brokerId,
        int oldConnectionCount,
        int newConnectionCount,
        double bufferUtilization,
        long bufferPressureDelta,
        long sendLoopPressureDelta,
        bool partitionLimited = false,
        long observationCount = 1,
        long observedDurationMs = 0)
    {
        if (!_options.EnableDeliveryDiagnostics)
        {
            return;
        }

        lock (_deliveryDiagnosticsLock)
        {
            if (_connectionScaleEvents.Count >= MaxConnectionScaleDiagnosticEvents)
            {
                return;
            }

            _connectionScaleEvents.Add(new ProducerConnectionScaleDiagnostic
            {
                OccurredAtUtc = DateTimeOffset.UtcNow,
                BrokerId = brokerId,
                OldConnectionCount = oldConnectionCount,
                NewConnectionCount = newConnectionCount,
                BufferUtilization = bufferUtilization,
                BufferPressureDelta = bufferPressureDelta,
                SendLoopPressureDelta = sendLoopPressureDelta,
                PartitionLimited = partitionLimited,
                ObservationCount = observationCount,
                ObservedDurationMs = observedDurationMs
            });
        }
    }

    private void MaybeRecordBrokerBudgetDiagnosticSample()
    {
        if (!_options.EnableDeliveryDiagnostics || !_unackedBudgetEnabled)
        {
            return;
        }

        long now = Dekaf.MonotonicClock.GetMilliseconds();
        long next = Volatile.Read(ref _nextBrokerBudgetDiagnosticTimestampMs);
        if (now < next
            || Interlocked.CompareExchange(
                ref _nextBrokerBudgetDiagnosticTimestampMs,
                now + BrokerBudgetDiagnosticIntervalMs,
                next) != next)
        {
            return;
        }

        RecordBrokerBudgetDiagnosticSample();
    }

    internal void RecordBrokerBudgetDiagnosticSample()
    {
        if (!_options.EnableDeliveryDiagnostics || !_unackedBudgetEnabled)
        {
            return;
        }

        DateTimeOffset capturedAtUtc = DateTimeOffset.UtcNow;
        lock (_deliveryDiagnosticsLock)
        {
            foreach ((int brokerId, BrokerUnackedByteBudget? budget) in _brokerUnackedBudgets)
            {
                if (_brokerBudgetSamples.Count >= MaxBrokerBudgetDiagnosticSamples)
                {
                    _brokerBudgetSamples.RemoveAt(0);
                }

                _brokerBudgetSamples.Add(CreateBrokerBudgetDiagnostic(brokerId, budget, capturedAtUtc, includeHistograms: false));
            }
        }
    }

    // Keep this stat set in sync with the per-broker budget gauges in
    // DekafMetrics — both export the same BrokerUnackedByteBudget accessors.
    private static ProducerBrokerBudgetDiagnostic CreateBrokerBudgetDiagnostic(
        int brokerId,
        BrokerUnackedByteBudget budget,
        DateTimeOffset capturedAtUtc,
        bool includeHistograms)
    {
        return new()
        {
            CapturedAtUtc = capturedAtUtc,
            BrokerId = brokerId,
            BudgetBytes = budget.BudgetBytes,
            UnackedBytes = budget.UnackedBytes,
            MinRttMicros = budget.MinimumRttMicros,
            MaxRateBytesPerSec = budget.MaxRateBytesPerSecond,
            AdmissionBlockCount = budget.AdmissionBlockEvents,
            CapacityProbeSuccessCount = budget.CapacityProbeSuccessCount,
            CapacityProbeFailureCount = budget.CapacityProbeFailureCount,
            DeliveryLatencyEwmaMicros = budget.DeliveryLatencyEwmaMicros,
            LatencyBudgetScale = budget.LatencyBudgetScale,
            RequestSizeLog2Histogram = includeHistograms ? budget.CopyRequestSizeHistogram() : null,
            RequestRttMicrosLog2Histogram = includeHistograms ? budget.CopyRequestRttMicrosHistogram() : null,
            AdmissionBlockMicrosLog2Histogram = includeHistograms
            ? budget.CopyAdmissionBlockMicrosHistogram()
            : null,
            CurrentAdmissionBlockMicros = budget.GetCurrentAdmissionBlockDurationMicros(
                Stopwatch.GetTimestamp())
        };
    }

    /// <summary>
    /// Sweeps the in-flight batch list for batches whose delivery timeout has expired
    /// and fails them. Called periodically from the linger loop as defense-in-depth against
    /// batches whose references are lost from BrokerSender data structures (orphans).
    /// Without this sweep, orphaned batches cause ProduceAsync to hang indefinitely because
    /// their completion sources are never signaled.
    /// Uses 3x delivery timeout to avoid interfering with normal delivery timeout handling
    /// in BrokerSender.ProcessCompletedResponses (which runs at 1x). The sweep is only
    /// for truly orphaned batches that fell out of all BrokerSender data structures.
    /// </summary>
    /// <returns>The number of expired batches that were failed.</returns>
    internal int SweepExpiredInFlightBatches()
    {
        if (Volatile.Read(ref _inFlightBatchCount) <= 0)
        {
            return 0;
        }

        long now = Stopwatch.GetTimestamp();
        // Use 3x delivery timeout for the sweep. BrokerSender.ProcessCompletedResponses
        // handles normal delivery timeout (1x) for batches still tracked in _pendingResponses.
        // The sweep only catches truly orphaned batches — those not in any data structure.
        long deliveryTimeoutTicks = _options.DeliveryTimeoutTicks * 3;
        var configured = TimeSpan.FromMilliseconds(_options.DeliveryTimeoutMs * 3);
        int expiredCount = 0;

        // Snapshot the list to avoid holding the lock during per-batch operations.
        // One List<ReadyBatch> allocation per sweep is acceptable — sweeps run at linger
        // interval (1-100ms), not per-message.
        var snapshot = new List<ReadyBatch>();
        InFlightBatchListSnapshot(snapshot);

        foreach (ReadyBatch batch in snapshot)
        {
            long deadlineTicks = batch.StopwatchCreatedTicks + deliveryTimeoutTicks;
            if (now < deadlineTicks)
            {
                continue; // Not yet expired
            }

            // Only the first thread to claim or remove the batch proceeds. A claimed batch stays
            // in the list until its delivery handlers return. The claim fails for a batch that was
            // completed and never cleaned up; OnBatchExitsPipeline still removes that one. A queued
            // batch is not claimed: a queue purge from an interceptor would take it and wait for this
            // thread to finish with it.
            int generation = batch.Generation;
            bool claimed = !IsBatchQueuedOrFailing(batch) && TryClaimInFlightBatchToFail(batch, generation);
            if (!claimed && !OnBatchExitsPipeline(batch))
            {
                continue; // Another thread already handled this batch
            }

            expiredCount++;
            TimeSpan elapsed = Stopwatch.GetElapsedTime(batch.StopwatchCreatedTicks);

            // Diagnostic: capture partition state to help identify why batch was orphaned
            bool isMuted = IsMuted(batch.TopicPartition);
            bool inDeque = false;
            int dequeCount = 0;
            if (_partitionDeques.TryGetValue(batch.TopicPartition, out PartitionDeque? pd))
            {
                using var guard = new SpinLockGuard(ref pd.Lock);
                dequeCount = pd.Count;
                inDeque = pd.Contains(batch);
            }

            var timeout = new KafkaTimeoutException(
                TimeoutKind.Delivery,
                elapsed,
                configured,
                $"Delivery timeout exceeded for orphaned batch {batch.TopicPartition} " +
                $"(elapsed: {elapsed.TotalSeconds:F1}s/{configured.TotalSeconds:F0}s, " +
                $"muted={isMuted}, inDeque={inDeque}, dequeCount={dequeCount}, " +
                $"trace={batch.DiagTrace})");
            if (claimed)
            {
                FailClaimedInFlightBatch(batch, timeout, beforeFailure: null);
            }
            else
            {
                FailAndRelease(batch, timeout, generation);
            }

            // Do NOT return to pool here. BrokerSender may still reference this batch
            // in _pendingResponses. BrokerSender.CleanupBatch will return it when it
            // processes the response. For truly orphaned batches (no BrokerSender reference),
            // ForceFailAllInFlightBatches during disposal handles pool return.
        }

        if (expiredCount > 0)
        {
            LogOrphanedBatchesSweep(expiredCount);
        }

        return expiredCount;
    }

    /// <summary>
    /// Fails all remaining in-flight batches tracked in the in-flight batch list.
    /// Used as a defense-in-depth sweep after BrokerSender disposal to catch batches
    /// whose references were lost from BrokerSender data structures.
    /// Safe to call multiple times — idempotent due to InFlightLinked guard.
    /// </summary>
    /// <param name="returnToPool">
    /// When true, batches are returned to the pool after failing (calls Reset which nulls fields).
    /// Must only be true when all BrokerSenders are stopped — otherwise the send loop may still
    /// hold references to these batches and access their fields, causing NullReferenceException.
    /// When false, only completion sources are resolved and memory is released; pool return is
    /// deferred to a later sweep (after BrokerSenders are disposed).
    /// </param>
    internal void ForceFailAllInFlightBatches(bool returnToPool = true)
    {
        if (Volatile.Read(ref _inFlightBatchCount) <= 0)
        {
            return;
        }

        // Snapshot the list to iterate outside the lock
        var snapshot = new List<ReadyBatch>();
        InFlightBatchListSnapshot(snapshot);

        if (snapshot.Count == 0)
        {
            return;
        }

        LogOrphanedBatchesDuringDisposal(snapshot.Count);
        var disposedException = new ObjectDisposedException(nameof(RecordAccumulator));

        foreach (ReadyBatch orphanedBatch in snapshot)
        {
            int generation = orphanedBatch.Generation;

            // OnBatchExitsPipeline uses InFlightBatchListRemove as atomic guard and decrements counter.
            if (!OnBatchExitsPipeline(orphanedBatch))
            {
                continue; // Another thread already handled this batch
            }

            if (!FailAndRelease(orphanedBatch, disposedException, generation))
            {
                continue; // Returned to the pool by its sender, possibly already reused
            }

            if (returnToPool)
            {
                // Only safe when BrokerSenders are stopped — their send loops no longer
                // reference these batches, so Reset() won't cause use-after-free.
                try
                {
                    ReturnReadyBatch(orphanedBatch);
                }
                catch (Exception returnEx)
                {
                    LogBatchCleanupStepFailed(returnEx);
                }
            }
        }
    }

    /// <summary>
    /// Purges queued and/or in-flight batches with a caller-provided exception.
    /// </summary>
    /// <returns>
    /// Diagnostic count of purged work. Queued purge counts pending append operations plus
    /// current/ready batches; in-flight purge counts batches.
    /// </returns>
    internal int Purge(PurgeOptions options, Exception exception, Action<ReadyBatch>? onPurgingBatch = null)
    {
        ArgumentNullException.ThrowIfNull(exception);

        int purgedCount = 0;

        if ((options & PurgeOptions.Queue) != 0)
        {
            purgedCount += PurgeQueuedBatches(exception, onPurgingBatch);
        }

        if ((options & PurgeOptions.InFlight) != 0)
        {
            purgedCount += PurgeInFlightBatches(exception, onPurgingBatch);
        }

        if (purgedCount > 0)
        {
            SignalWakeup();
        }

        return purgedCount;
    }

    /// <summary>
    /// Stops every append from committing a record until <see cref="ReopenTransactionalAppends"/>:
    /// the record fails with <see cref="ProduceErrorKind.TransactionAborted"/> instead. A transaction
    /// abort calls this before its <see cref="Purge"/>. Each append commits under its partition
    /// lock and checks this flag there (a fast path yields to the two-phase path, which rejects),
    /// while the purge takes the same lock and waits for appends and rotations in progress, so the
    /// purge is a barrier: a record committed before it is purged, and none commits after it. That
    /// covers produces that passed their state check before the abort began, appends waiting for
    /// buffer memory and appends queued to the async serializer workers. The full fence orders the
    /// write before the purge's scan of the partitions.
    /// <para>
    /// It also advances <see cref="TransactionalAppendGeneration"/>, which fences what the flag
    /// cannot: a produce admitted before the abort that is still awaiting (serializer preparation,
    /// topic metadata, an async serializer, a retry delay, a queued append worker item) when the
    /// abort ends and the flag is cleared. Such a produce carries the generation it was admitted
    /// in and is rejected with the same error once it resumes. Abort path only.
    /// </para>
    /// </summary>
    internal void CloseTransactionalAppends()
    {
        Interlocked.Increment(ref _transactionalAppendGeneration);
        Interlocked.Exchange(ref _transactionalAppendsClosed, 1);
    }

    /// <summary>
    /// Gives a new transaction its own generation (called by BeginTransaction before the state
    /// becomes InTransaction), so a generation read before the transaction began, including
    /// one read during the previous transaction's abort, is stale for it. A commit also calls it
    /// after its first flush, and a prepare after it moves to PreparedTransaction, so a produce
    /// admitted before the commit or prepare that has not appended yet is rejected instead of
    /// being sent after EndTxn or joining a prepared transaction. A few times per transaction at most.
    /// </summary>
    internal void AdvanceTransactionalAppendGeneration()
    {
        Interlocked.Increment(ref _transactionalAppendGeneration);
    }

    /// <summary>True while a transaction abort has the accumulator closed to appends.</summary>
    internal bool TransactionalAppendsClosed => Volatile.Read(ref _transactionalAppendsClosed) != 0;

    /// <summary>Ends <see cref="CloseTransactionalAppends"/>.</summary>
    internal void ReopenTransactionalAppends()
    {
        Volatile.Write(ref _transactionalAppendsClosed, 0);
    }

    /// <summary>
    /// Advances once per transaction begin, prepare, commit and abort (<see cref="CloseTransactionalAppends"/>,
    /// <see cref="AdvanceTransactionalAppendGeneration"/>). A produce that leaves the synchronous
    /// path captures it, and its append is rejected with
    /// <see cref="ProduceErrorKind.TransactionAborted"/> when the value has changed by the time
    /// the produce resumes. Never changes for a non-transactional producer.
    /// </summary>
    internal int TransactionalAppendGeneration => Volatile.Read(ref _transactionalAppendGeneration);

    /// <summary>
    /// True when an append admitted in <paramref name="transactionalGeneration"/> must be rejected
    /// because a transaction abort has started since. Checked at every append commit point under
    /// the partition lock, next to the append-closed flag. A non-transactional append passes
    /// <see cref="NoTransactionalGeneration"/>: one constant comparison and no shared read.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsStaleTransactionalGeneration(int transactionalGeneration)
    {
        return transactionalGeneration != NoTransactionalGeneration
        && transactionalGeneration != Volatile.Read(ref _transactionalAppendGeneration);
    }

    internal static ProduceException CreateStaleTransactionalAppendException()
    {
        return CreateTransactionAbortedException(
            "The transaction ended (it was aborted, or committed without this record) while this record was waiting to be appended.");
    }

    internal static ProduceException CreateTransactionAbortedException(string message)
    {
        return new(ProduceErrorKind.TransactionAborted, message);
    }

    /// <summary>
    /// The failure of a sealed batch that an append commit point rejected: disposal wins over a
    /// transaction abort.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Exception CreateAppendRejectedException()
    {
        return Volatile.Read(ref _disposed) != 0
            ? new ObjectDisposedException(nameof(RecordAccumulator))
            : CreateTransactionAbortedException("The transaction was aborted before this record's batch was sent.");
    }

    /// <summary>
    /// An append commit point rejected the record: disposal reports it by returning false, a
    /// transaction abort (<see cref="CloseTransactionalAppends"/>) by this exception.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowIfTransactionalAppendRejected()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            throw CreateTransactionAbortedException(
                "The transaction was aborted before this record was appended.");
        }
    }

    private int PurgeQueuedBatches(Exception exception, Action<ReadyBatch>? onPurgingBatch)
    {
        // Fails the items already queued to append workers when a worker dequeues them; they are
        // not counted here. The exception is published before the epoch, so a worker that reads
        // the new epoch reads this exception or a later purge's.
        Volatile.Write(ref _queuePurgeException, exception);
        Interlocked.Increment(ref _queuePurgeEpoch);

        int purgedCount = FailPendingAppendsForPurge(exception);
        List<(ReadyBatch? Batch, int BytesToRelease)>? openBatches = null;
        List<ReadyBatch>? readyBatches = null;
        bool appendWaitObserved = false;

        foreach (KeyValuePair<TopicPartition, PartitionDeque> kvp in _partitionDeques)
        {
            PartitionDeque pd = kvp.Value;
            var spinner = new SpinWait();
            while (true)
            {
                bool waitForAppend = false;
                PartitionBatch? detachedBatch = null;
                {
                    using var guard = new SpinLockGuard(ref pd.Lock);

                    // A rotation has detached the current batch and enqueues it once sealed;
                    // wait for it so the sealed batch is purged too.
                    if (pd.AppendInProgress
                        || pd.RotationInProgress
                        || Volatile.Read(ref pd.AdmissionInProgress) != 0)
                    {
                        waitForAppend = true;
                        if (!appendWaitObserved)
                        {
                            appendWaitObserved = true;
                            PurgeAppendWaitObservedForTest?.Invoke();
                        }
                    }
                    else
                    {
                        if (pd.CurrentBatch is { } currentBatch)
                        {
                            // Holds the rotation gate until the batch is in the in-flight list, so a
                            // concurrent flush always sees it.
                            detachedBatch = DetachCurrentBatchForSealUnderLock(pd, currentBatch);
                        }

                        if (pd.Count > 0)
                        {
                            DetachQueuedBatchesUnderLock(pd, readyBatches ??= []);
                        }
                    }
                }

                if (waitForAppend)
                {
                    spinner.SpinOnce();
                    continue;
                }

                if (detachedBatch is not null)
                {
                    if (TryCompleteDetachedBatchForPurge(
                        pd, detachedBatch, out ReadyBatch? openBatch, out int bytesToRelease))
                    {
                        (openBatches ??= []).Add((openBatch, bytesToRelease));
                    }
                    else
                    {
                        purgedCount++;
                    }
                }

                break;
            }
        }

        if (openBatches is not null)
        {
            // After the scan: released memory lets waiting appends open new batches.
            foreach ((ReadyBatch? openBatch, int bytesToRelease) in openBatches)
            {
                if (bytesToRelease > 0)
                {
                    ReleaseMemory(bytesToRelease);
                }

                if (openBatch is not null)
                {
                    // Linked without pipeline accounting, so its exit does not release this charge.
                    ReleaseUntrackedBudget(openBatch);
                }
            }
        }

        if (readyBatches is not null)
        {
            foreach (ReadyBatch batch in readyBatches)
            {
                FailBatchAndCleanup(
                    batch,
                    exception,
                    onPurgingBatch,
                    removeFromPipeline: true,
                    returnToPool: true);
                purgedCount++;
            }
        }

        if (openBatches is not null)
        {
            foreach ((ReadyBatch? openBatch, _) in openBatches)
            {
                if (openBatch is null)
                {
                    continue;
                }

                FailBatchAndCleanup(
                    openBatch,
                    exception,
                    onPurgingBatch,
                    removeFromPipeline: true,
                    returnToPool: true,
                    ownsPipelineExit: true);
                purgedCount++;
            }
        }

        return purgedCount;
    }

    /// <summary>
    /// Completes an open batch that a purge detached while taking the rotation gate, links it into the
    /// in-flight list so that a flush waits for its delivery handlers, and releases the gate. The purge
    /// owns the batch's exit, and the batch gets no pipeline accounting: it is never sent. Returns
    /// false when completion failed; the records have then failed already, after the gate was released.
    /// </summary>
    private bool TryCompleteDetachedBatchForPurge(
        PartitionDeque pd,
        PartitionBatch detachedBatch,
        out ReadyBatch? openBatch,
        out int bytesToRelease)
    {
        if (!TryCompleteDetachedBatchForCleanup(
            detachedBatch, out openBatch, out bytesToRelease, rotationToReleaseOnFailure: pd))
        {
            return false;
        }

        if (openBatch is not null)
        {
            openBatch.InFlightExitClaimed = true;
            InFlightBatchListAdd(openBatch, replaces: null);
        }

        ClearRotationInProgress(pd);
        return true;
    }

    private int FailPendingAppendsForPurge(Exception exception)
    {
        var spinWait = new SpinWait();
        while (Interlocked.CompareExchange(ref _draining, 1, 0) != 0)
        {
            spinWait.SpinOnce();
        }

        // An append that queues while this purge holds the drain guard publishes a drain request
        // and leaves (DrainPendingAppends lost the guard to us). Honor that request after the
        // guard is released, as a drain owner does, or the append waits for an unrelated memory
        // release or max.block.ms. The drain runs outside this scan, so it is never a
        // self-request (#2207); it commits or rejects the append at its commit point.
        long drainRequestVersion = Volatile.Read(ref _pendingAppendDrainRequestVersion);
        int failedCount = 0;
        List<TopicPartition>? failedRecords = null;
        try
        {
            while (_pendingAppends.TryDequeue(out QueuedPendingAppend entry))
            {
                if (TryFailPendingAppend(entry, exception, ref failedRecords))
                {
                    failedCount++;
                }
            }

            PurgePendingAppendsGuardHeldForTest?.Invoke();
        }
        finally
        {
            // Full fence before the version read below, as at the end of a drain pass (#3858).
            Interlocked.Exchange(ref _draining, 0);
        }

        if (Volatile.Read(ref _pendingAppendDrainRequestVersion) != drainRequestVersion
            && !_pendingAppends.IsEmpty)
        {
            DrainPendingAppends();
        }

        ReportFailedPendingAppends(failedRecords, exception);
        return failedCount;
    }

    /// <summary>
    /// Fails a queued append and notes its partition for <see cref="ReportFailedPendingAppends"/>.
    /// Returns false when another path completed the append first.
    /// </summary>
    private bool TryFailPendingAppend(
        QueuedPendingAppend entry, Exception exception, ref List<TopicPartition>? failedRecords)
    {
        // Read first: the instance can be reused once it has failed.
        PendingAppend operation = entry.Operation;
        string topic = operation.Topic;
        int partition = operation.Partition;
        if (!operation.TryFail(exception, entry.Generation))
        {
            return false;
        }

        if (OnRecordsFailed is not null)
        {
            (failedRecords ??= []).Add(new TopicPartition(topic, partition));
        }

        return true;
    }

    /// <summary>Call after the drain guard is released: an interceptor is user code.</summary>
    private void ReportFailedPendingAppends(List<TopicPartition>? failedRecords, Exception exception)
    {
        if (failedRecords is null)
        {
            return;
        }

        foreach (TopicPartition topicPartition in failedRecords)
        {
            ReportFailedRecords(topicPartition, recordCount: 1, exception);
        }
    }

    private int PurgeInFlightBatches(Exception exception, Action<ReadyBatch>? onPurgingBatch)
    {
        if (Volatile.Read(ref _inFlightBatchCount) <= 0)
        {
            return 0;
        }

        var snapshot = new List<ReadyBatch>();
        InFlightBatchListSnapshot(snapshot);

        int purgedCount = 0;
        foreach (ReadyBatch batch in snapshot)
        {
            // Read before the queue check, so a batch recycled after it is not claimed.
            int generation = batch.Generation;
            if (IsBatchQueuedOrFailing(batch) || !TryClaimInFlightBatchToFail(batch, generation))
            {
                continue;
            }

            FailClaimedInFlightBatch(batch, exception, onPurgingBatch);
            purgedCount++;
        }

        return purgedCount;
    }

    /// <summary>
    /// True when the batch is in its partition queue, or the path that took it from there is failing
    /// it and owns its cleanup (<see cref="ReadyBatch.IsFailingAfterQueueRemoval"/>). One lock covers
    /// both, so a purge cannot see it between the two.
    /// </summary>
    private bool IsBatchQueuedOrFailing(ReadyBatch batch)
    {
        if (!_partitionDeques.TryGetValue(batch.TopicPartition, out PartitionDeque? pd))
        {
            return false;
        }

        using var guard = new SpinLockGuard(ref pd.Lock);
        return batch.IsFailingAfterQueueRemoval || pd.Contains(batch);
    }

    /// <summary>
    /// Fails the batch and reports its records to the interceptors, unless another path
    /// completed the batch first. Does not throw.
    /// </summary>
    /// <param name="batch">The batch to fail.</param>
    /// <param name="exception">The exception to fail the records with.</param>
    /// <param name="sendCompletionClaimed">
    /// True when the caller already won <see cref="ReadyBatch.TryClaimSendCompletion"/>.
    /// </param>
    internal void FailBatchAndReport(ReadyBatch batch, Exception exception, bool sendCompletionClaimed)
    {
        // Read first: once the batch has failed, a BrokerSender that still holds it can recycle it.
        TopicPartition topicPartition = batch.TopicPartition;
        int recordCount = batch.RecordCount;
        Exception? deliveredException = exception;
        try
        {
            deliveredException = sendCompletionClaimed
                ? batch.FailAfterSendCompletionClaimed(exception)
                : batch.TryFail(exception);
        }
        catch (Exception failEx)
        {
            LogBatchCleanupStepFailed(failEx);
        }

        if (deliveredException is not null)
        {
            ReportFailedRecords(topicPartition, recordCount, deliveredException);
        }
    }

    private void ReportFailedRecords(TopicPartition topicPartition, int recordCount, Exception exception)
    {
        try
        {
            OnRecordsFailed?.Invoke(topicPartition, -1, DateTimeOffset.UtcNow, recordCount, exception);
        }
        catch (Exception ackEx)
        {
            LogBatchCleanupStepFailed(ackEx);
        }
    }

    /// <summary>
    /// <see cref="ReportFailedRecords"/> on a thread-pool thread, for the pre-serialization worker.
    /// A purge that takes the batch waits for that worker and its resource pin, so an interceptor
    /// that purges from the worker would wait for itself. Failure path only.
    /// </summary>
    private void QueueFailedRecordsReport(TopicPartition topicPartition, int recordCount, Exception exception)
    {
        if (OnRecordsFailed is null)
        {
            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(
            static state =>
            {
                var report = ((RecordAccumulator Accumulator, TopicPartition TopicPartition, int RecordCount, Exception Exception))state!;
                report.Accumulator.ReportFailedRecords(report.TopicPartition, report.RecordCount, report.Exception);
            },
            (this, topicPartition, recordCount, exception));
    }

    private void FailBatchAndCleanup(
        ReadyBatch batch,
        Exception exception,
        Action<ReadyBatch>? beforeFailure,
        bool removeFromPipeline,
        bool returnToPool,
        bool sendCompletionClaimed = false,
        bool ownsPipelineExit = false)
    {
        try
        {
            beforeFailure?.Invoke(batch);
        }
        catch (Exception cleanupEx)
        {
            LogBatchCleanupStepFailed(cleanupEx);
        }

        FailBatchAndReport(batch, exception, sendCompletionClaimed);

        try
        {
            ReleaseBatchMemory(batch);
        }
        catch (Exception memEx)
        {
            LogBatchCleanupStepFailed(memEx);
        }

        if (removeFromPipeline)
        {
            try
            {
                if (ownsPipelineExit)
                {
                    CompleteClaimedPipelineExit(batch);
                }
                else
                {
                    OnBatchExitsPipeline(batch);
                }
            }
            catch (Exception exitEx)
            {
                LogBatchCleanupStepFailed(exitEx);
            }
        }

        if (returnToPool)
        {
            try
            {
                ReturnReadyBatch(batch);
            }
            catch (Exception returnEx)
            {
                LogBatchCleanupStepFailed(returnEx);
            }
        }
    }

    /// <summary>
    /// Fails a batch and releases its memory. Does NOT return the batch to the pool.
    /// For sweep: BrokerSender still holds a reference in _pendingResponses — returning
    /// to pool would cause use-after-free when the response arrives and BrokerSender
    /// operates on a batch that has been reused for a different partition.
    /// For disposal: caller adds explicit ReturnReadyBatch after this method.
    /// Each step is individually guarded to ensure subsequent steps always run.
    /// The release runs under a cleanup pin on <paramref name="expectedGeneration"/>, which keeps
    /// the batch out of the pool until it finishes: a sender that returns the batch meanwhile
    /// cannot have it reused and its BufferMemory bytes or held MaxBufferedRecords slots released
    /// here. The pin is not held while failing, because the failure report runs
    /// <see cref="OnRecordsFailed"/>, and a purge from there waits for resource pins.
    /// </summary>
    /// <returns>False when the batch was returned to the pool before its release.</returns>
    private bool FailAndRelease(ReadyBatch batch, Exception exception, int expectedGeneration)
    {
        FailBatchAndReport(batch, exception, sendCompletionClaimed: false);

        if (!batch.TryAcquireCleanupPin(expectedGeneration))
        {
            return false;
        }

        try
        {
            ReleaseBatchMemory(batch);
        }
        catch (Exception memEx)
        {
            LogBatchCleanupStepFailed(memEx);
        }
        finally
        {
            batch.ReleaseResourcePin();
        }

        return true;
    }

    /// <summary>
    /// Flushes all batches and waits for them to be delivered to Kafka.
    /// </summary>
    /// <remarks>
    /// Optimized to avoid async state machine allocation when there are no batches to flush.
    /// Respects caller's cancellation token - if no timeout is provided, will wait indefinitely.
    /// Waits for a checkpoint, not for global quiescence: it completes once every batch that
    /// entered the pipeline up to the end of its seal has left it, even while concurrent
    /// producers keep adding newer batches (#3386). Each check reads only the in-flight list head.
    /// </remarks>
    public ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        // Check cancellation upfront - must throw immediately if already cancelled
        cancellationToken.ThrowIfCancellationRequested();

        // Fast path: no append-worker backlog, no unsealed batches, no batch being rotated into
        // the pipeline and no in-flight batches - avoid async overhead entirely. The reads
        // follow a record's path (handoff, open batch, rotation, in flight) and each stage is
        // counted before the previous one is uncounted, so a record moving on between two
        // reads is still seen by the later one.
        bool hasAppendWorkerBacklog = HasAppendWorkerBacklog();
        AfterFlushAppendWorkerBacklogCheckedForTest?.Invoke();
        if (!hasAppendWorkerBacklog
            && !HasUnsealedBatches()
            && Volatile.Read(ref _rotatingPartitionCount) == 0
            && Volatile.Read(ref _inFlightBatchCount) == 0)
        {
            return default;
        }

        return FlushAsyncCore(cancellationToken);
    }

    private ValueTask FlushAsyncCore(CancellationToken cancellationToken)
    {
        long inFlightCount = Volatile.Read(ref _inFlightBatchCount);
        LogFlushStarted(0, inFlightCount);
        ProducerDebugCounters.RecordFlushCall();

        // A backpressured ProduceAsync returns once its record is handed to an append worker,
        // before the record is appended. Snapshot every worker's handoff sequence before any
        // wait: records handed off after the flush began must not extend it, whichever worker
        // they land on. With no backlog now, every earlier handoff is already in a batch and the
        // seal covers it. Only a flush that starts with a backlog carries the snapshot: it is
        // 64 bytes, and holding it across the waits would enlarge every flush's state machine.
        return HasAppendWorkerBacklog()
            ? FlushWithAppendWorkerBacklogAsync(CaptureAppendWorkerTargets(), cancellationToken)
            : FlushAtCheckpointAsync(cancellationToken);
    }

    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask FlushAtCheckpointAsync(CancellationToken cancellationToken)
    {
        await WaitForPipelineBeforeSealAsync(cancellationToken).ConfigureAwait(false);
        await SealBatchesAsync(sealAll: true, cancellationToken).ConfigureAwait(false);
        await WaitForFlushCheckpointAsync(CaptureFinalFlushCheckpoint(), cancellationToken).ConfigureAwait(false);
        LogFlushCompleted();
    }

    private async ValueTask FlushWithAppendWorkerBacklogAsync(AppendWorkerTargets appendWorkerTargets, CancellationToken cancellationToken)
    {
        await WaitForPipelineBeforeSealAsync(cancellationToken).ConfigureAwait(false);

        // Wait for the handoffs in the snapshot to reach a batch, so the final seal covers them.
        // Seal the open batches first: a worker can be waiting for BufferMemory that only their
        // delivery releases, and nothing else seals them before linger expires.
        if (HasAppendWorkerBacklog(in appendWorkerTargets))
        {
            await SealBatchesAsync(sealAll: true, cancellationToken).ConfigureAwait(false);
            await WaitForAppendWorkerCheckpointAsync(appendWorkerTargets, cancellationToken).ConfigureAwait(false);
        }

        await SealBatchesAsync(sealAll: true, cancellationToken).ConfigureAwait(false);
        await WaitForFlushCheckpointAsync(CaptureFinalFlushCheckpoint(), cancellationToken).ConfigureAwait(false);
        LogFlushCompleted();
    }

    /// <summary>
    /// Waits, before a flush seals its partial batches, for the batches already in the pipeline.
    /// </summary>
    /// <remarks>
    /// A final partial batch must not enter the sender behind older sealed batches that are
    /// still queued or carried over. Under a deep admission budget, publishing the partial batch
    /// into that active pipeline can let it overtake one or more full same-partition batches
    /// during the flush boundary. Drain the batches already in the pipeline first, then seal the
    /// current batches into a fresh ordered wave. The wait stops at a checkpoint, not at global
    /// quiescence (#3386): batches that concurrent producers seal after it do not hold the flush
    /// open.
    /// <para>
    /// A batch mid-rotation at flush entry is detached but not yet in flight, so a checkpoint
    /// captured then would not cover it, and the seal could publish the partition's newer partial
    /// batch while it is still in the pipeline. Those rotations finish entering the pipeline
    /// before the checkpoint is captured.
    /// </para>
    /// <para>
    /// The ordering covers batches in the pipeline, or mid-rotation, when this runs. A rotation
    /// that starts after it is concurrent production: the flush does not hold appends back, so
    /// that batch can enter the pipeline before the seal reaches its partition, as it could when
    /// this wait was for quiescence. Closing that window would mean blocking appends on every
    /// partition from here to the seal.
    /// </para>
    /// </remarks>
    private ValueTask WaitForPipelineBeforeSealAsync(CancellationToken cancellationToken)
    {
        WaitForRotationsInProgress(cancellationToken);
        return Volatile.Read(ref _inFlightBatchCount) > 0
            ? WaitForFlushCheckpointAsync(CaptureFlushCheckpoint(), cancellationToken)
            : default;
    }

    /// <summary>
    /// Captures the checkpoint a flush waits for after its final seal. Every record appended
    /// before the flush started is then in a batch that has entered the in-flight list (the
    /// seal waited out rotations and appends in progress), so the newest entry sequence covers
    /// them. The seal has released its lock, so the linger timer can resume for new batches.
    /// </summary>
    private long CaptureFinalFlushCheckpoint()
    {
        long checkpoint = CaptureFlushCheckpoint();
        AfterFlushCheckpointCapturedForTest?.Invoke(checkpoint);
        return checkpoint;
    }

    /// <summary>
    /// Spins until every partition that holds its rotation gate has released it. A rotation
    /// owner counts its batch in flight before it releases the gate, so once this returns every
    /// batch that was mid-rotation when it was called is covered by <see cref="CaptureFlushCheckpoint"/>.
    /// The gate covers only the short detach-complete-enqueue step, and the flush's own seal
    /// already spins on it the same way. Per flush, and only while a rotation is counted.
    /// </summary>
    private void WaitForRotationsInProgress(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _rotatingPartitionCount) == 0)
        {
            return;
        }

        BeforeFlushWaitsForRotationsForTest?.Invoke();
        foreach (KeyValuePair<TopicPartition, PartitionDeque> kvp in _partitionDeques)
        {
            PartitionDeque pd = kvp.Value;
            var spinner = new SpinWait();
            while (Volatile.Read(ref pd.RotationInProgress))
            {
                cancellationToken.ThrowIfCancellationRequested();
                spinner.SpinOnce();
            }
        }
    }

    /// <summary>
    /// Returns the entry sequence of the newest batch in the in-flight list. Every batch that
    /// entered the pipeline before this call has an entry sequence at or below it.
    /// </summary>
    private long CaptureFlushCheckpoint()
    {
        return Volatile.Read(ref _inFlightEntrySequence);
    }

    internal long CaptureFlushCheckpointForTest()
    {
        return CaptureFlushCheckpoint();
    }

    internal long FlushCheckpointWakeSequenceForTest => Volatile.Read(ref _flushCheckpointWakeSequence);

    internal int RotatingPartitionCountForTest => Volatile.Read(ref _rotatingPartitionCount);

    /// <summary>
    /// True once every batch whose entry sequence is at or below <paramref name="checkpoint"/>
    /// has left the in-flight list. The list is sorted by entry sequence, so this reads only
    /// its head.
    /// </summary>
    internal bool IsFlushCheckpointReached(long checkpoint)
    {
        bool lockTaken = false;
        try
        {
            _inFlightBatchLock.Enter(ref lockTaken);
            ReadyBatch? head = _inFlightBatchHead;
            return head is null || head.InFlightEntrySequence > checkpoint;
        }
        finally
        {
            if (lockTaken)
            {
                _inFlightBatchLock.Exit();
            }
        }
    }

    /// <summary>
    /// Waits until every batch that entered the pipeline at or before
    /// <paramref name="checkpoint"/> has left it, ignoring batches that enter later.
    /// </summary>
    [RuntimeAsyncMethodGeneration(false)]
    private async ValueTask WaitForFlushCheckpointAsync(long checkpoint, CancellationToken cancellationToken)
    {
        while (!IsFlushCheckpointReached(checkpoint))
        {
            // Take the TCS before registering the checkpoint. SignalFlushCheckpointWaiters
            // clears the registration before completing the current TCS, so a registration it
            // clears always belongs to a waiter holding the TCS it then completes.
            TaskCompletionSource<bool>? tcs = Volatile.Read(ref _flushTcs);
            if (tcs == null)
            {
                var newTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                tcs = Interlocked.CompareExchange(ref _flushTcs, newTcs, null) ?? newTcs;
            }

            RegisterFlushCheckpointWake(checkpoint);

            // Double-check after registering: an exit that moved the head before the
            // registration was visible did not signal.
            if (IsFlushCheckpointReached(checkpoint))
            {
                RetireFlushCheckpointWake(checkpoint);
                return;
            }

            try
            {
                await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A canceled flush leaves too; its checkpoint must not keep a later flush's
                // higher checkpoint from registering.
                RetireFlushCheckpointWake(checkpoint);
                throw;
            }
        }
    }

    /// <summary>
    /// Retires a checkpoint registration that is still this waiter's when it stops waiting, or
    /// it would wake a later flush with a higher checkpoint on the next head move. Signalling
    /// (not resetting) keeps it safe for another waiter registered at the same checkpoint: it
    /// wakes and re-registers. Once per flush exit, not per batch.
    /// </summary>
    private void RetireFlushCheckpointWake(long checkpoint)
    {
        if (Volatile.Read(ref _flushCheckpointWakeSequence) == checkpoint)
        {
            SignalFlushCheckpointWaiters();
        }
    }

    private void RegisterFlushCheckpointWake(long checkpoint)
    {
        long current = Volatile.Read(ref _flushCheckpointWakeSequence);
        while (checkpoint < current)
        {
            long observed = Interlocked.CompareExchange(ref _flushCheckpointWakeSequence, checkpoint, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }

    /// <summary>
    /// True when an append worker has queued items it has not finished processing.
    /// Reads two counters per worker (at most eight workers); false before any handoff.
    /// </summary>
    private bool HasAppendWorkerBacklog()
    {
        // Not _appendWorkerTasks: EnqueueAppend can queue an item after the start flag is set
        // and before the task array is published.
        if (Volatile.Read(ref _appendWorkersStarted) == 0)
        {
            return false;
        }

        for (int i = 0; i < _appendWorkerCount; i++)
        {
            int slot = i * AppendWorkerSequenceStride;
            if (Volatile.Read(ref _appendWorkerProcessedSequences[slot]) < Volatile.Read(ref _appendWorkerQueuedSequences[slot]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads every append worker's queued sequence at once. All zero before any handoff.
    /// </summary>
    private AppendWorkerTargets CaptureAppendWorkerTargets()
    {
        var targets = default(AppendWorkerTargets);
        if (Volatile.Read(ref _appendWorkersStarted) == 0)
        {
            return targets;
        }

        for (int i = 0; i < _appendWorkerCount; i++)
        {
            targets[i] = Volatile.Read(ref _appendWorkerQueuedSequences[i * AppendWorkerSequenceStride]);
        }

        return targets;
    }

    /// <summary>
    /// True when an append worker has not yet processed every item in <paramref name="targets"/>.
    /// </summary>
    private bool HasAppendWorkerBacklog(in AppendWorkerTargets targets)
    {
        for (int i = 0; i < _appendWorkerCount; i++)
        {
            if (Volatile.Read(ref _appendWorkerProcessedSequences[i * AppendWorkerSequenceStride]) < targets[i])
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Waits until each append worker has processed (appended, failed or cancelled) every item
    /// queued when the flush started (<paramref name="targets"/>). Items queued afterwards do
    /// not hold the flush open, so continuous backpressured production cannot stall it. Every
    /// worker's progress is re-checked on each wake, so the workers are waited for together.
    /// Returns once the accumulator is disposed: disposal fails the items still queued.
    /// </summary>
    private async ValueTask WaitForAppendWorkerCheckpointAsync(AppendWorkerTargets targets, CancellationToken cancellationToken)
    {
        // Announce the waiter before checking: MarkAppendWorkItemProcessed increments its
        // sequence before reading this count, so one side always sees the other.
        Interlocked.Increment(ref _appendWorkerFlushWaiters);
        try
        {
            while (true)
            {
                TaskCompletionSource<bool>? tcs = Volatile.Read(ref _flushTcs);
                if (tcs == null)
                {
                    var newTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    tcs = Interlocked.CompareExchange(ref _flushTcs, newTcs, null) ?? newTcs;
                }

                // Check after taking the TCS: MarkAppendWorkItemProcessed and DisposeAsync
                // update their state before completing the current TCS.
                if (Volatile.Read(ref _disposed) != 0 || !HasAppendWorkerBacklog(in targets))
                {
                    return;
                }

                await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _appendWorkerFlushWaiters);
        }
    }

    /// <summary>
    /// Per-worker queued sequences captured by a flush, held inline (at most eight workers) so
    /// the snapshot does not allocate and survives the flush's awaits.
    /// </summary>
    private struct AppendWorkerTargets
    {
        private long _w0, _w1, _w2, _w3, _w4, _w5, _w6, _w7;

        public long this[int index]
        {
            readonly get
            {
                return index switch
                {
                    0 => _w0,
                    1 => _w1,
                    2 => _w2,
                    3 => _w3,
                    4 => _w4,
                    5 => _w5,
                    6 => _w6,
                    7 => _w7,
                    _ => throw new ArgumentOutOfRangeException(nameof(index))
                };
            }
            set
            {
                switch (index)
                {
                    case 0:
                        _w0 = value;
                        break;
                    case 1:
                        _w1 = value;
                        break;
                    case 2:
                        _w2 = value;
                        break;
                    case 3:
                        _w3 = value;
                        break;
                    case 4:
                        _w4 = value;
                        break;
                    case 5:
                        _w5 = value;
                        break;
                    case 6:
                        _w6 = value;
                        break;
                    case 7:
                        _w7 = value;
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(index));
                }
            }
        }
    }

    /// <summary>
    /// Records that an append worker item left its queue. Slow path only (backpressure
    /// handoff); wakes flush waiters only while one is waiting on the workers.
    /// </summary>
    private void MarkAppendWorkItemProcessed(int workerIndex)
    {
        Interlocked.Increment(ref _appendWorkerProcessedSequences[workerIndex * AppendWorkerSequenceStride]);
        if (Volatile.Read(ref _appendWorkerFlushWaiters) != 0)
        {
            Interlocked.Exchange(ref _flushTcs, null)?.TrySetResult(true);
        }
    }

    private void SignalFlushCheckpointWaiters()
    {
        // The pipeline-empty exit calls this per batch when batches go out one at a time;
        // skip the interlocked write when no checkpoint is registered.
        if (Volatile.Read(ref _flushCheckpointWakeSequence) != long.MaxValue)
        {
            Interlocked.Exchange(ref _flushCheckpointWakeSequence, long.MaxValue);
        }

        Interlocked.Exchange(ref _flushTcs, null)?.TrySetResult(true);
    }

    /// <summary>
    /// Waits until every sealed batch has left the pipeline. Unlike <see cref="FlushAsync"/> it
    /// does not seal open batches: a transaction abort fails those first (<see cref="Purge"/>)
    /// and then waits here for the batches already handed to the senders.
    /// </summary>
    internal ValueTask WaitForInFlightBatchesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Volatile.Read(ref _inFlightBatchCount) == 0
            ? default
            : WaitForAllBatchesCompleteAsync(cancellationToken);
    }

    /// <summary>
    /// Waits for all in-flight batches to complete.
    /// Uses TaskCompletionSource for true async waiting without polling or ThreadPool starvation.
    /// </summary>
    private async ValueTask WaitForAllBatchesCompleteAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            // Fast path: already complete
            if (Volatile.Read(ref _inFlightBatchCount) == 0)
            {
                return;
            }

            // Get or create TCS for waiting
            TaskCompletionSource<bool>? tcs = Volatile.Read(ref _flushTcs);
            if (tcs == null)
            {
                // Create new TCS - RunContinuationsAsynchronously prevents stack dives
                var newTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                tcs = Interlocked.CompareExchange(ref _flushTcs, newTcs, null) ?? newTcs;
            }

            // Double-check after TCS setup (counter may have hit 0 while we were setting up)
            if (Volatile.Read(ref _inFlightBatchCount) == 0)
            {
                return;
            }

            // Wait on the TCS with cancellation support
            await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Completes all append worker channels. Safe to call multiple times.
    /// </summary>
    private void CompleteAppendWorkerChannels()
    {
        foreach (Channel<AppendWorkItem> channel in _appendWorkerChannels)
        {
            channel.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Flushes all pending batches and completes the ready channel for graceful shutdown.
    /// The sender loop will process remaining batches and exit when the channel is empty.
    /// </summary>
    public async ValueTask CloseAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        LogCloseStarted(_partitionDeques.Count);

        // Complete append worker channels so workers drain remaining items and exit.
        // Don't await workers here — they may be blocked in ReserveMemoryAsync which
        // needs the disposal event (set later in DisposeAsync) to unblock.
        CompleteAppendWorkerChannels();

        // Flush all pending batches to the partition deques
        await FlushAsync(cancellationToken).ConfigureAwait(false);

        // Signal the sender loop to wake up and exit
        SignalWakeup();
        LogClosedChannelCompleted();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            // A disposal step that throws must not leave this producer's arena pool allowance
            // registered: _disposed is already set, so a retry returns immediately.
            ReleaseArenaPoolRegistration();
        }
    }

    /// <summary>Test hook: runs first in disposal, to simulate a failing disposal step.</summary>
    internal Action? DisposeStepHookForTest
    {
        get; set;
    }

    private async ValueTask DisposeCoreAsync()
    {
        DisposeStepHookForTest?.Invoke();

        // Wake a flush waiting on the append workers: it stops waiting once disposed, since a
        // worker can stay blocked until the drain below fails its queued items.
        Interlocked.Exchange(ref _flushTcs, null)?.TrySetResult(true);

        long inFlightBatches = Volatile.Read(ref _inFlightBatchCount);
        LogDisposeStarted(_partitionDeques.Count, inFlightBatches);
        // Note: BatchArena.Misses is process-scoped (shared across all producers),
        // while _batchPool and _readyBatchPool misses are per-producer-instance.
        LogPoolMisses(_batchPool.Misses, _readyBatchPool.Misses, BatchArena.Misses);

        // FIRST: Try graceful shutdown (send remaining batches) with timeout
        // This matches Confluent.Kafka behavior and prevents data loss
        // We do this BEFORE failing batches to give them a chance to be sent
        if (Volatile.Read(ref _closed) == 0)
        {
            try
            {
                // 5-second grace period to flush and send remaining batches
                using var cts = new CancellationTokenSource(5000);
                await CloseAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Timeout or cancellation - proceed with immediate shutdown
                CompleteAppendWorkerChannels();
            }
            catch
            {
                // Other exceptions (e.g., no connection) - proceed with immediate shutdown
                CompleteAppendWorkerChannels();
            }
        }

        // Ensure append worker channels are completed even if CloseAsync early-returned
        // (CloseAsync checks _disposed and returns immediately, so channels may not be completed)
        CompleteAppendWorkerChannels();

        // Wake async waiters blocked in ReserveMemoryAsync so they recheck _disposed.
        SignalBufferSpaceAvailable();

        // Acquire the drain lock to prevent concurrent DrainPendingAppends from
        // dequeuing ops while we're clearing the queue (avoids TryPeek/TryDequeue mismatch).
        var spinWait = new SpinWait();
        while (Interlocked.CompareExchange(ref _draining, 1, 0) != 0)
        {
            spinWait.SpinOnce();
        }

        var disposedException = new ObjectDisposedException(nameof(RecordAccumulator));
        List<TopicPartition>? failedRecords = null;
        try
        {
            lock (_pendingAppendQueueLock)
            {
                while (_pendingAppends.TryDequeue(out QueuedPendingAppend op))
                {
                    _pendingAppendScan.Add(op);
                }
            }

            // TryFail disposes cancellation registrations. Complete outside the queue lock:
            // an in-flight cancellation callback may be waiting to inspect this queue.
            foreach (QueuedPendingAppend entry in _pendingAppendScan)
            {
                TryFailPendingAppend(entry, disposedException, ref failedRecords);
            }
        }
        finally
        {
            _pendingAppendScan.Clear();
            Volatile.Write(ref _draining, 0);
        }

        ReportFailedPendingAppends(failedRecords, disposedException);

        // Cancel the disposal token to interrupt any remaining blocked operations
        // (e.g., append workers, metadata waits). Do this AFTER graceful shutdown attempt
        // so FlushAsync can complete normally.
        try
        {
            _disposalCts.Cancel();
        }
        catch
        {
            // Ignore exceptions during cancellation
        }

        // Wait for append workers to exit now that disposal token has been cancelled.
        // Workers blocked in ReserveMemoryAsync will be woken by the semaphore
        // releases above and exit via the _disposed check.
        if (_appendWorkerTasks is not null)
        {
            try
            {
                await Task.WhenAll(_appendWorkerTasks)
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
            catch
            {
                // Timeout or cancellation — proceed with disposal
            }
        }

        // Drain append worker channels and fail any unprocessed work items
        for (int workerIndex = 0; workerIndex < _appendWorkerChannels.Length; workerIndex++)
        {
            while (_appendWorkerChannels[workerIndex].Reader.TryRead(out AppendWorkItem workItem))
            {
                bool failed = true;
                try
                {
                    if (workItem.DeferredAppend is { } deferredAppend)
                    {
                        failed = deferredAppend.TryFail(disposedException, workItem.DeferredGeneration);
                    }
                    else
                    {
                        CleanupWorkItemResources(in workItem);
                        PooledCompletionSource.TrySetException(workItem.Completion, disposedException);
                    }
                }
                finally
                {
                    ReleaseAppendWorkItem(in workItem, workerIndex);
                }

                if (failed)
                {
                    ReportFailedRecords(
                        new TopicPartition(workItem.Topic, workItem.Partition), recordCount: 1, disposedException);
                }
            }
        }

        // Fail unsealed current batches and drain sealed batches from partition deques. Batches are
        // only detached under the partition lock: failing one runs delivery handlers and
        // interceptors, which are user code.
        var queuedBatches = new List<ReadyBatch>();
        foreach (KeyValuePair<TopicPartition, PartitionDeque> kvp in _partitionDeques)
        {
            PartitionDeque pd = kvp.Value;
            long appendWaitStartTicks = Stopwatch.GetTimestamp();
            var spinner = new SpinWait();

            while (true)
            {
                bool waitForAppend = false;
                bool appendWaitTimedOut = false;
                PartitionBatch? currentBatch = null;

                {
                    using var guard = new SpinLockGuard(ref pd.Lock);

                    if (pd.AppendInProgress
                        || Volatile.Read(ref pd.AdmissionInProgress) != 0)
                    {
                        appendWaitTimedOut = DisposeAppendInProgressWaitTimedOut(appendWaitStartTicks);
                        waitForAppend = !appendWaitTimedOut;
                    }

                    if (!waitForAppend)
                    {
                        // After a timeout, an append may still be writing to the current batch.
                        if (!appendWaitTimedOut && pd.CurrentBatch is { } current)
                        {
                            currentBatch = current;
                            pd.CurrentBatch = null;
                            ClearLingerPartitionTracking(pd);
                            ClearAdmissionFlushRequestUnderLock(pd);
                            Interlocked.Decrement(ref _unsealedBatchCount);
                        }

                        DetachQueuedBatchesUnderLock(pd, queuedBatches);
                    }
                }

                if (waitForAppend)
                {
                    spinner.SpinOnce();
                    continue;
                }

                if (appendWaitTimedOut)
                {
                    LogAppendInProgressDisposalTimeout(kvp.Key.Topic, kvp.Key.Partition);
                }

                FailDetachedBatchesForDispose(queuedBatches, currentBatch, disposedException);
                break;
            }
        }

        // Wait for all in-flight batches to complete with a timeout using counter-based tracking
        // After failing all batches above, their DoneTasks should complete quickly
        if (Volatile.Read(ref _inFlightBatchCount) > 0)
        {
            try
            {
                // Wait for all batches with a 5-second timeout to prevent hanging during disposal
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await WaitForAllBatchesCompleteAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Some batches didn't complete in time - proceed with disposal anyway
            }
            catch (TimeoutException)
            {
                // Some batches didn't complete in time - proceed with disposal anyway
            }
        }

        // Final drain: catch any batches that may have been added during our cleanup
        foreach (KeyValuePair<TopicPartition, PartitionDeque> kvp in _partitionDeques)
        {
            PartitionDeque pd = kvp.Value;
            {
                using var guard = new SpinLockGuard(ref pd.Lock);
                DetachQueuedBatchesUnderLock(pd, queuedBatches);
            }

            FailDetachedBatchesForDispose(queuedBatches, currentBatch: null, disposedException);
        }

        // Signal wakeup so the sender loop can exit if still waiting
        SignalWakeup();
        _lingerWakeupSignal.Signal();

        // Sweep for orphaned batches whose references were lost from BrokerSender data structures.
        // This is the last line of defense: if a batch was tracked via OnBatchEntersPipeline but
        // never cleaned up via OnBatchExitsPipeline (due to a dropped reference), fail it here.
        ForceFailAllInFlightBatches();

        // Clear the batch pool
        _batchPool.Clear();

        // Dispose resources to prevent leaks
        _wakeupSignal?.Dispose();
        _lingerWakeupSignal.Dispose();
        _disposalCts?.Dispose();
        // _bufferSpaceSignal is a TaskCompletionSource — no Dispose needed.
        // Signal any remaining waiters so they can observe disposal.
        _bufferSpaceSignal.TrySetResult();
        _flushLingerLock.Dispose();
        // _flushTcs doesn't need disposal - it's a TaskCompletionSource
    }

    private static bool DisposeAppendInProgressWaitTimedOut(long startTicks)
    {
        return Stopwatch.GetTimestamp() - startTicks >= s_disposeAppendInProgressWaitTicks;
    }

    /// <summary>
    /// Takes every queued batch for the caller to fail after it releases the partition lock. An
    /// in-flight purge skips them (<see cref="ReadyBatch.IsFailingAfterQueueRemoval"/>).
    /// </summary>
    private static void DetachQueuedBatchesUnderLock(PartitionDeque pd, List<ReadyBatch> queuedBatches)
    {
        while (pd.Count > 0)
        {
            ReadyBatch queuedBatch = pd.PollFirst()!;
            queuedBatch.IsFailingAfterQueueRemoval = true;
            queuedBatches.Add(queuedBatch);
        }
    }

    /// <summary>
    /// Fails and reports the batches that disposal detached from one partition, oldest first, and
    /// clears <paramref name="queuedBatches"/>. Runs delivery handlers and interceptors inline, so it
    /// must not be called under the partition lock: one that reads the client status takes that lock.
    /// </summary>
    private void FailDetachedBatchesForDispose(
        List<ReadyBatch> queuedBatches, PartitionBatch? currentBatch, Exception disposedException)
    {
        foreach (ReadyBatch batch in queuedBatches)
        {
            FailBatchAndCleanup(
                batch,
                disposedException,
                beforeFailure: null,
                removeFromPipeline: true,
                returnToPool: false);
        }

        queuedBatches.Clear();

        if (currentBatch is null
            || !TryCompleteDetachedBatchForCleanup(
                currentBatch,
                out ReadyBatch? readyBatch,
                out int bytesToRelease))
        {
            return;
        }

        if (readyBatch is not null)
        {
            // This batch never entered the in-flight list, so it has no pipeline entry to remove.
            ReleaseUntrackedBudget(readyBatch);
            FailBatchAndCleanup(
                readyBatch,
                disposedException,
                beforeFailure: null,
                removeFromPipeline: false,
                returnToPool: false);
        }

        if (bytesToRelease > 0)
        {
            ReleaseMemory(bytesToRelease);
        }
    }

    #region Logging

    [LoggerMessage(Level = LogLevel.Debug, Message = "Buffer memory backpressure: waiting for {RequestedBytes} bytes (current: {CurrentBytes}/{MaxBytes})")]
    private partial void LogBufferMemoryWaiting(int requestedBytes, long currentBytes, ulong maxBytes);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Released {ReleasedBytes} bytes of buffer memory (remaining: {RemainingBytes})")]
    private partial void LogBufferMemoryReleased(int releasedBytes, long remainingBytes);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Batch sealed for {Topic}-{Partition}: {RecordCount} records, {DataSize} bytes")]
    private partial void LogBatchSealed(string topic, int partition, int recordCount, int dataSize);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Flush started: {PendingBatchCount} pending batches, {InFlightCount} in-flight")]
    private partial void LogFlushStarted(int pendingBatchCount, long inFlightCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Flush completed: all batches delivered")]
    private partial void LogFlushCompleted();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Disposal sweep found {Count} orphaned in-flight batches — failing them to prevent hangs")]
    private partial void LogOrphanedBatchesDuringDisposal(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Periodic sweep found {Count} orphaned in-flight batches past delivery timeout — failing them to prevent hangs")]
    private partial void LogOrphanedBatchesSweep(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delivery timeout ({DeliveryTimeoutMs} ms) exceeded for {Topic}-{Partition}, failing {RecordCount} records: {Reason}")]
    private partial void LogUnsentBatchExpired(string topic, int partition, int recordCount, int deliveryTimeoutMs, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Closing accumulator: {PendingBatchCount} pending batches")]
    private partial void LogCloseStarted(int pendingBatchCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Accumulator closed: ready channel completed")]
    private partial void LogClosedChannelCompleted();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Disposing accumulator: {PendingBatchCount} pending batches, {InFlightCount} in-flight")]
    private partial void LogDisposeStarted(int pendingBatchCount, long inFlightCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Pool misses during lifetime: PartitionBatch={PartitionBatchMisses}, ReadyBatch={ReadyBatchMisses}, BatchArena={ArenaMisses}")]
    private partial void LogPoolMisses(long partitionBatchMisses, long readyBatchMisses, long arenaMisses);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failing {RemainingBatchCount} batches during disposal")]
    private partial void LogDisposalFailingRemainingBatches(int remainingBatchCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Non-fatal exception during batch cleanup step (suppressed)")]
    private partial void LogBatchCleanupStepFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unexpected exception in background batch pre-serialization")]
    private partial void LogPreSerializationWorkFailed(Exception exception);

    /// <summary>Reports an exception that escaped a batch's background pre-serialization. Failure path only.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void ReportPreSerializationWorkFailure(Exception exception)
    {
        try
        {
            LogPreSerializationWorkFailed(exception);
        }
        catch
        {
            // A logging failure must not escape the thread-pool work item.
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Recovered stranded sealed batch for {Topic}-{Partition}: ready notification was lost (deque depth {DequeDepth}, leaderKnown={LeaderKnown}). Re-published to the sender. This state is the diagnostic for a notification-loss race — root-cause it, do not silence it.")]
    private partial void LogStrandedSealedBatchRecovered(string topic, int partition, int dequeDepth, bool leaderKnown);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Re-published sealed batch for {Topic}-{Partition} still awaiting pre-serialization")]
    private partial void LogUnserializedSealedBatchRepublished(string topic, int partition);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pending-append drain owner has run {PassCount} scan passes without exiting (queue depth {QueueDepth}, buffered {BufferedBytes} bytes) — a drain-request feedback edge is livelocking the scan (#2207 family). Root-cause the requester; do not silence this.")]
    private partial void LogPendingAppendDrainSpinning(int passCount, int queueDepth, long bufferedBytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Timed out waiting for in-progress append during accumulator disposal for {Topic}-{Partition}; skipping current batch cleanup")]
    private partial void LogAppendInProgressDisposalTimeout(string topic, int partition);

    #endregion
}

/// <summary>
/// Pool for reusing PartitionBatch instances to avoid ~40KB allocation per batch rotation.
/// Extends <see cref="ObjectPool{T}"/> for pre-warm support and miss tracking.
/// </summary>
/// <remarks>
/// Pooled batches keep no arena (they rent one in Reset), but they keep their completion array
/// (up to 128KB), so retention stays within the memory-bounded
/// <see cref="ObjectPool{T}.MaxPoolSize"/>.
/// </remarks>
internal sealed class PartitionBatchPool
{
    // Composition, not inheritance: every way into the pooled storage goes through this class's
    // retention accounting. Deriving from ObjectPool<T> let base members (PreWarm) pool batches
    // straight into Reservoir, bypassing RetentionLimit.
    private readonly BatchStorage _pool;
    private readonly ProducerOptions _options;
    private readonly CompressionRatioEstimator _compressionRatioEstimator;
    private ReadyBatchPool? _readyBatchPool;
    private readonly BatchArrayReuseQueue _arrayReuseQueue;
    private int _retentionLimit;
    // Batches admitted by Return and not yet rented or destroyed. The slot is reserved before
    // pooling, so concurrent returns cannot exceed RetentionLimit.
    private int _retainedCount;
    // Changes each time a lowered limit releases the pooled batches. A return that spans a
    // change may have been admitted under the old limit, so it releases the pool again.
    private int _releaseEpoch;

    /// <summary>
    /// Creates a new PartitionBatchPool.
    /// </summary>
    /// <param name="options">Producer options for configuring new batches.</param>
    /// <param name="compressionRatioEstimator">Estimator shared with the owning accumulator.</param>
    /// <param name="maxPoolSize">Maximum number of batches to keep pooled.</param>
    public PartitionBatchPool(
        ProducerOptions options,
        CompressionRatioEstimator? compressionRatioEstimator = null,
        int maxPoolSize = BatchArena.DefaultPoolSize)
    {
        _retentionLimit = maxPoolSize;
        _options = options;
        _compressionRatioEstimator = compressionRatioEstimator ?? new CompressionRatioEstimator();
        // Capacity at the cap (512 references) so the queue can follow a growing retention limit.
        _arrayReuseQueue = new BatchArrayReuseQueue(maxSize: BatchArena.MaxPoolSizeCap);
        _arrayReuseQueue.SetRetentionLimit(maxPoolSize);
        _pool = new BatchStorage(this, maxPoolSize);
    }

    /// <summary>Capacity of the underlying storage; it only grows. See <see cref="RetentionLimit"/>.</summary>
    public int MaxPoolSize => _pool.MaxPoolSize;

    /// <summary>Number of rents that found the pool empty and created a batch.</summary>
    public long Misses => _pool.Misses;

    /// <summary>
    /// Sets the ReadyBatchPool to use for PartitionBatch.Complete() calls.
    /// Must be called after construction.
    /// </summary>
    public void SetReadyBatchPool(ReadyBatchPool pool)
    {
        _readyBatchPool = pool;
    }

    /// <summary>
    /// Most batches the pool keeps. Starts at the constructor's pool size and follows
    /// BufferMemory rebalances; <see cref="MaxPoolSize"/> can only grow.
    /// </summary>
    public int RetentionLimit => Volatile.Read(ref _retentionLimit);

    /// <summary>
    /// Changes <see cref="RetentionLimit"/>. Lowering it releases every pooled batch;
    /// later returns are kept only while fewer than the new limit are pooled.
    /// </summary>
    public void SetRetentionLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        int previous = Interlocked.Exchange(ref _retentionLimit, limit);
        _arrayReuseQueue.SetRetentionLimit(limit);
        if (limit > MaxPoolSize)
        {
            _pool.RatchetMaxPoolSize(limit);
        }
        else if (limit < previous)
        {
            // Order matters for Return: limit, then epoch, then release.
            Interlocked.Increment(ref _releaseEpoch);
            _pool.Clear();
        }
    }

    internal BatchArrayReuseQueue ArrayReuseQueueForTest => _arrayReuseQueue;

    /// <summary>Test hook: runs before each pooling reset, to simulate a failing reset.</summary>
    internal Action<PartitionBatch>? PoolingResetHookForTest
    {
        get; set;
    }

    /// <summary>Batches currently retained through <see cref="Return"/>.</summary>
    internal int RetainedCount => Volatile.Read(ref _retainedCount);

    /// <summary>Number of limit reductions that released the pooled batches.</summary>
    internal int ReleaseEpoch => Volatile.Read(ref _releaseEpoch);

    /// <summary>
    /// Creates batches into the pool up to <paramref name="count"/> (within
    /// <see cref="RetentionLimit"/>), admitting each through <see cref="Return"/> so pre-warmed
    /// batches hold retention slots like any other pooled batch.
    /// </summary>
    public void PreWarm(int count)
    {
        int missing = Math.Min(count, RetentionLimit) - RetainedCount;
        for (int i = 0; i < missing; i++)
        {
            Return(CreateBatch());
        }
    }

    /// <summary>Rents a batch, releasing its retention slot when it came from the pool.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PartitionBatch Rent()
    {
        PartitionBatch batch = _pool.Rent();
        if (batch.ClearPoolRetention())
        {
            Interlocked.Decrement(ref _retainedCount);
        }

        return batch;
    }

    /// <summary>
    /// Gets a batch from the pool or creates a new one, configured for the given partition.
    /// </summary>
    public PartitionBatch Rent(TopicPartition topicPartition, int partitionCount)
    {
        PartitionBatch batch = Rent();
        batch.Reset(topicPartition, partitionCount);
        return batch;
    }

    /// <summary>
    /// Returns a batch to the pool, or discards it when the pool already holds
    /// <see cref="RetentionLimit"/> batches. The slot is reserved atomically before pooling, so
    /// concurrent returns after a lowered limit cannot fill the pool's larger historical
    /// capacity. A discarded batch releases its storage and admission lease instead of pooling.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Return(PartitionBatch item)
    {
        int epoch = Volatile.Read(ref _releaseEpoch);
        if (Interlocked.Increment(ref _retainedCount) > Volatile.Read(ref _retentionLimit))
        {
            Interlocked.Decrement(ref _retainedCount);
            // Not pooled, so PrepareForPooling never runs: release what it would have.
            item.ReleaseForDiscard();
            return;
        }

        item.MarkPoolRetention();
        try
        {
            _pool.Return(item);
        }
        catch
        {
            // The pooling reset (PrepareForPooling) threw, so the batch never reached the pool:
            // give back its slot and storage, or the slot would count against the limit forever.
            if (item.ClearPoolRetention())
            {
                Interlocked.Decrement(ref _retainedCount);
            }

            item.ReleaseForDiscard();
            throw;
        }

        // A lowered limit may have been published while this return was between admission
        // and pooling; its release ran before the batch arrived, so release again.
        if (Volatile.Read(ref _releaseEpoch) != epoch)
        {
            _pool.Clear();
        }
    }

    /// <summary>Releases every pooled batch and queued completion array.</summary>
    public void Clear()
    {
        _pool.Clear();
        _arrayReuseQueue.Clear();
    }

    private PartitionBatch CreateBatch()
    {
        var batch = new PartitionBatch(default, _options, _compressionRatioEstimator, allocateAppendBuffer: false);
        batch.SetReadyBatchPool(_readyBatchPool);
        batch.SetArrayReuseQueue(_arrayReuseQueue);
        return batch;
    }

    private void DestroyBatch(PartitionBatch item)
    {
        // Rejected returns and Clear destroy retained batches.
        if (item.ClearPoolRetention())
        {
            Interlocked.Decrement(ref _retainedCount);
        }

        // Pooled batches already released their storage and lease; hand back the completion array.
        item.ReleaseForDiscard();
    }

    /// <summary>
    /// Storage for pooled batches. Private, so only <see cref="PartitionBatchPool"/>'s
    /// accounted members can put batches into it.
    /// </summary>
    private sealed class BatchStorage(PartitionBatchPool owner, int maxPoolSize)
        : ObjectPool<PartitionBatch>(maxPoolSize)
    {
        protected override PartitionBatch Create()
        {
            return owner.CreateBatch();
        }

        protected override void Reset(PartitionBatch item)
        {
            owner.PoolingResetHookForTest?.Invoke(item);
            item.PrepareForPooling(owner._options, owner._arrayReuseQueue);
        }

        protected override void Destroy(PartitionBatch item)
        {
            owner.DestroyBatch(item);
        }
    }
}

/// <summary>
/// A batch of records for a single partition.
/// Tracks pooled arrays that are returned when the batch completes.
/// Uses ArrayPool-backed arrays instead of List to eliminate allocations.
///
/// Thread-safety: All access is serialized by the per-partition deque lock (Partition_deque.Lock).
/// No internal synchronization is needed.
/// </summary>
internal sealed class PartitionBatch
{
    private const double AwaitedLingerFraction = 0.5;
    private const double MaximumAwaitedLingerMilliseconds = 2.0;

    /// <summary>
    /// The shortened linger window applied to a batch once it holds an awaited produce:
    /// min(2ms, LingerMs/2). Shared with the linger loop's deadline-wait computation.
    /// </summary>
    internal static double GetAwaitedLingerWindowMilliseconds(int lingerMs)
    {
        return Math.Min(MaximumAwaitedLingerMilliseconds, lingerMs * AwaitedLingerFraction);
    }

    private TopicPartition _topicPartition;
    private int _partitionCount;
    private ProducerOptions _options;
    private readonly CompressionRatioEstimator _compressionRatioEstimator;
    private readonly int _initialRecordCapacity;
    private ReadyBatchPool? _readyBatchPool; // Pool for renting ReadyBatch objects
    private BatchArrayReuseQueue? _arrayReuseQueue; // Reuse queue for working arrays

    // Arena holding the encoded record bytes - all records in one contiguous buffer
    private BatchArena? _arena;
    private IncrementalBatchBuffer? _incrementalBuffer;
    internal bool HasAppendBufferForTest => _arena is not null || _incrementalBuffer is not null;

    // Live-arena accounting set by RecordAccumulator.ChargeLiveArena when an append rents this
    // batch. Moves to the ReadyBatch with the arena in Complete(); released by ReleaseArena
    // when the batch is pooled or discarded without handing it over.
    private RecordAccumulator? _arenaChargeOwner;
    private LiveArenaBudget? _arenaChargeBudget;
    private int _arenaLiveBytes;
    private int _arenaChargedBytes;

    // Set while the batch holds a PartitionBatchPool retention slot. Only the pool touches it,
    // and a pooled batch has a single owner at a time.
    private bool _poolRetained;

    internal void MarkPoolRetention()
    {
        _poolRetained = true;
    }

    internal bool ClearPoolRetention()
    {
        bool retained = _poolRetained;
        _poolRetained = false;
        return retained;
    }

    private int _recordCount;

    // Zero-allocation array management: use pooled arrays instead of List<T>
    private PooledValueTaskSource<RecordMetadata>[]? _completionSources;
    private int _completionSourceCount;
    // Dense prefixes need no index array; only delivery records after the first gap are tracked.
    private int _completionSourceDenseCount;
    private int[]? _completionSourceIndexes;
    private int _completionSourceIndexCount;

    // Callbacks for Send(message, callback) - stored directly in batch for inline invocation
    private DeliveryCallback[]? _callbacks;
    private int _callbackCount;
    private int _callbackDenseCount;
    private int[]? _callbackIndexes;
    private int _callbackIndexCount;

    private long _baseTimestamp;
    private long _maxTimestamp;
    private int _encodedRecordsStart;
    private int _encodedRecordsLength;
    private int _estimatedSize;
    private int _reservedSize;
    // BufferMemory the single-lock append path reserved for this batch ahead of its records and
    // has not yet assigned to one. Counted in OverestimatedBytes, so the seal-time refund (or a
    // failed completion) returns it with the per-record overestimate.
    private int _bufferLeaseBytes;
    private BrokerUnackedByteBudget? _admissionBudget;
    private long _admissionGeneration;
    private int _admissionReservedBytes;
    private int _effectiveBatchSizeLimit;
    // ProducerOptions.MaxRecordsPerBatch, or int.MaxValue when unset; never below 1.
    private int _maxRecordCount = int.MaxValue;
    // Note: _offsetDelta removed - it always equals _recordCount at assignment time
    private long _createdStopwatchTimestamp;
    private int _isCompleted; // 0 = not completed, 1 = completed (Interlocked guard for idempotent Complete)
    private ReadyBatch? _completedBatch; // Cached result to ensure Complete() is idempotent

    // Transaction support: set by RecordAccumulator when batch is rented
    private long _producerId = -1;
    private short _producerEpoch = -1;
    private bool _isTransactional;

    /// <summary>
    /// Returns the effective arena capacity: BatchSize + 12.5% margin, or an explicit
    /// ArenaCapacity. Records encode directly into the arena, so explicit values below
    /// the BatchSize-derived minimum are rejected during producer construction.
    /// </summary>
    private static int GetNormalArenaCapacity(ProducerOptions options)
    {
        return ProducerOptions.GetEffectiveArenaCapacity(options.BatchSize, options.ArenaCapacity);
    }

    private static int GetEffectiveArenaCapacity(ProducerOptions options, int effectiveBatchSizeLimit)
    {
        return Math.Max(
            GetNormalArenaCapacity(options),
            Math.Max(1, effectiveBatchSizeLimit - RecordBatch.TotalBatchHeaderSize));
    }

    public PartitionBatch(TopicPartition topicPartition, ProducerOptions options)
        : this(topicPartition, options, compressionRatioEstimator: null)
    {
    }

    internal PartitionBatch(
        TopicPartition topicPartition,
        ProducerOptions options,
        CompressionRatioEstimator? compressionRatioEstimator,
        bool allocateAppendBuffer = true)
    {
        _topicPartition = topicPartition;
        _options = options;
        _compressionRatioEstimator = compressionRatioEstimator ?? new CompressionRatioEstimator();
        _effectiveBatchSizeLimit = GetEffectiveBatchSizeLimit(topicPartition, options, _compressionRatioEstimator);
        _maxRecordCount = GetMaxRecordCount(options);
        _createdStopwatchTimestamp = Stopwatch.GetTimestamp();

        _initialRecordCapacity = GetInitialRecordCapacity(options);

        // Pool-created batches rent their storage in Reset, like every pooled batch.
        if (allocateAppendBuffer)
        {
            CreateAppendBuffer(options, rentFullArenaFromPool: false);
        }

        _recordCount = 0;

        // Rent arrays from pool - eliminates List allocations.
        _completionSources = ProducerContainerPools.CompletionSources.Rent(_initialRecordCapacity);
        _completionSourceCount = 0;
    }

    /// <summary>Initial completion-array length for a batch with these options.</summary>
    internal static int GetInitialRecordCapacity(ProducerOptions options)
    {
        return options.InitialBatchRecordCapacity > 0
            ? Math.Clamp(options.InitialBatchRecordCapacity, 16, 16384)
            : ComputeInitialRecordCapacity(options.BatchSize);
    }

    private static int ComputeInitialRecordCapacity(int batchSize)
    {
        // Minimum record wire overhead ~64 bytes (conservative for small messages)
        const int MinRecordOverhead = 64;
        uint estimated = (uint)Math.Max(batchSize / MinRecordOverhead, 64);
        return (int)Math.Min(BitOperations.RoundUpToPowerOf2(estimated), 16384);
    }

    /// <summary>
    /// Sets the ReadyBatchPool to use for renting ReadyBatch objects in Complete().
    /// Must be called after construction or when renting from pool.
    /// </summary>
    internal void SetReadyBatchPool(ReadyBatchPool? pool)
    {
        _readyBatchPool = pool;
    }

    /// <summary>
    /// Sets the array reuse queue for recycling working arrays through ReadyBatch.
    /// Called when constructing a new batch outside the pool path.
    /// </summary>
    internal void SetArrayReuseQueue(BatchArrayReuseQueue? queue)
    {
        _arrayReuseQueue = queue;
    }

    /// <summary>
    /// Sets the transaction state for this batch. Called by RecordAccumulator after renting.
    /// </summary>
    internal void SetTransactionState(long producerId, short producerEpoch, bool isTransactional)
    {
        _producerId = producerId;
        _producerEpoch = producerEpoch;
        _isTransactional = isTransactional;
    }

    /// <summary>
    /// Resets the batch for reuse with a new topic-partition.
    /// Called when renting from the pool.
    /// </summary>
    /// <remarks>
    /// IMPORTANT: _isCompleted must ONLY be reset here, NOT in PrepareForPooling().
    /// Resetting it in PrepareForPooling() creates a race condition where a stale reference from
    /// another thread could successfully append to the pooled batch (since _isCompleted would be 0),
    /// and those messages would be lost when Reset() is later called. By only resetting this flag
    /// at rent time, we ensure that any stale references fail the _isCompleted check in TryAppend().
    /// </remarks>
    internal void Reset(TopicPartition topicPartition, int partitionCount)
    {
        _topicPartition = topicPartition;
        _partitionCount = partitionCount;
        _effectiveBatchSizeLimit = GetEffectiveBatchSizeLimit(
            topicPartition,
            _options,
            _compressionRatioEstimator);
        _maxRecordCount = GetMaxRecordCount(_options);
        if (_arena is null && _incrementalBuffer is null)
        {
            CreateAppendBuffer(_options);
        }

        EnsureNormalArenaCapacity();
        _createdStopwatchTimestamp = Stopwatch.GetTimestamp();
        _recordCount = 0;
        _completionSourceCount = 0;
        _completionSourceDenseCount = 0;
        _completionSourceIndexCount = 0;
        _callbackCount = 0;
        _callbackDenseCount = 0;
        _callbackIndexCount = 0;
        _baseTimestamp = 0;
        _maxTimestamp = 0;
        _encodedRecordsStart = 0;
        _encodedRecordsLength = 0;
        _estimatedSize = 0;
        _reservedSize = 0;
        _bufferLeaseBytes = 0;
        ReleaseAdmissionReservation();
        _isCompleted = 0;  // Only reset here - see remarks
        _completedBatch = null;
    }

    /// <summary>
    /// Releases the batch's arena. Complete() hands an arena to a ReadyBatch only when the batch
    /// holds records, so an arena of a batch with no records is unshared and goes back to the
    /// byte-bounded arena pool: batches rented but never used (rotation races, a rejected first
    /// append, disposal) no longer turn into fresh POH allocations. Otherwise the buffer is
    /// dropped, as before, in case a failed Complete() left it referenced by a ReadyBatch.
    /// </summary>
    private void ReleaseArena()
    {
        BatchArena? arena = _arena;
        _arena = null;
        if (arena is not null)
        {
            if (_recordCount == 0)
            {
                BatchArena.ReturnToPool(arena);
            }
            else
            {
                arena.Return();
            }
        }

        // After the arena is back in the pool: releasing the charge can release arena debt and
        // retry appends that need an arena.
        ReleaseArenaCharge();
    }

    /// <summary>
    /// Releases what <see cref="PrepareForPooling"/> would, for a batch the pool discards:
    /// append storage (with the same failure-safety semantics), its completion array, and any
    /// admission lease still held. Called once, with the pool's exclusive ownership.
    /// </summary>
    internal void ReleaseForDiscard()
    {
        ReleaseArena();
        if (_incrementalBuffer is not null)
        {
            IncrementalBatchBuffer.ReturnToPool(_incrementalBuffer);
        }

        _incrementalBuffer = null;

        // Fire-only batches keep their array after Complete; awaited batches handed theirs to
        // the ReadyBatch. Either way, what is left here is owned by this batch alone.
        PooledValueTaskSource<RecordMetadata>[]? completionSources = _completionSources;
        _completionSources = null;
        if (completionSources is not null)
        {
            ProducerContainerPools.CompletionSources.Return(completionSources, clearArray: false);
        }

        ReleaseAdmissionReservation();
    }

    /// <summary>
    /// Prepares the batch for returning to the pool.
    /// Recreates transferred append storage while retaining fire-only completion storage.
    /// IMPORTANT: This must only be called after Complete() which transfers arrays to ReadyBatch.
    /// </summary>
    internal void PrepareForPooling(ProducerOptions options, BatchArrayReuseQueue? arrayReuseQueue = null)
    {
        _options = options;
        _arrayReuseQueue = arrayReuseQueue;

        // Append storage was transferred to ReadyBatch by Complete(). These are no-ops
        // in the normal path but retained for failure safety.
        ReleaseArena();
        if (_incrementalBuffer is not null)
        {
            IncrementalBatchBuffer.ReturnToPool(_incrementalBuffer);
        }

        // A pooled batch keeps no append storage: Reset rents it when the batch is next used.
        // Idle arenas then live only in the byte-bounded process-wide arena pool, instead of
        // also sitting in every pooled batch.
        _incrementalBuffer = null;

        // Awaited batches transfer completion storage to ReadyBatch. Fire-only batches
        // retain their array across pool rotations and skip this cross-thread handoff, unless
        // it grew past what the pool budgets for; the dedicated ArrayPool drops such arrays.
        if (_completionSources is { Length: > ProducerContainerPools.MaxRecordArrayLength } oversized)
        {
            _completionSources = null;
            ProducerContainerPools.CompletionSources.Return(oversized, clearArray: false);
        }

        if (_completionSources is null)
        {
            if (_arrayReuseQueue is not null && _arrayReuseQueue.TryDequeue(out PooledValueTaskSource<RecordMetadata>[]? reusable))
            {
                _completionSources = reusable;
            }
            else
            {
                _completionSources = ProducerContainerPools.CompletionSources.Rent(_initialRecordCapacity);
            }
        }

        // Reset counters and state for reuse.
        // IMPORTANT: Do NOT reset _isCompleted here!
        // It must only be reset in Reset() when the batch is actually rented.
        // If we reset _isCompleted here, a stale reference from another thread could
        // successfully append to this pooled batch (since _isCompleted would be 0),
        // and those messages would be lost when Reset() is later called.
        _recordCount = 0;
        _completionSourceCount = 0;
        _completionSourceDenseCount = 0;
        _completionSourceIndexCount = 0;
        _callbackCount = 0;
        _callbackDenseCount = 0;
        _callbackIndexCount = 0;
        _baseTimestamp = 0;
        _maxTimestamp = 0;
        _encodedRecordsStart = 0;
        _encodedRecordsLength = 0;
        _estimatedSize = 0;
        _reservedSize = 0;
        _bufferLeaseBytes = 0;
        ReleaseAdmissionReservation();
        // _isCompleted stays at 1 - batch is "completed" while in pool
        _completedBatch = null;
    }

    /// <summary>
    /// Gets the batch's arena for direct serialization.
    /// Returns null if arena is not available (batch completed or arena full).
    /// </summary>
    public BatchArena? Arena => Volatile.Read(ref _isCompleted) == 0 ? _arena : null;

    internal int RetainedBatchBufferCapacity =>
        _arena?.Capacity ?? _incrementalBuffer?.RetainedCapacity ?? 0;

    /// <summary>Capacity of the batch's arena; 0 for incremental storage.</summary>
    internal int ArenaCapacity => _arena?.Capacity ?? 0;

    /// <summary>
    /// Records the live-arena accounting for this batch's arena. Called once after renting.
    /// </summary>
    internal void SetArenaCharge(RecordAccumulator owner, LiveArenaBudget budget, int liveBytes, int chargedBytes)
    {
        _arenaChargeOwner = owner;
        _arenaChargeBudget = budget;
        _arenaLiveBytes = liveBytes;
        _arenaChargedBytes = chargedBytes;
    }

    /// <summary>
    /// Re-counts the live-arena accounting after the batch's arena was grown or replaced, so the
    /// release at cleanup matches the arena actually held. Arena growth and swaps only.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SyncArenaCharge()
    {
        RecordAccumulator? owner = _arenaChargeOwner;
        if (owner is null)
        {
            return;
        }

        int capacity = _arena?.Capacity ?? 0;
        int delta = capacity - _arenaLiveBytes;
        if (delta > 0)
        {
            _arenaChargedBytes += owner.AcquireLiveArenaBytes(_arenaChargeBudget!, delta);
        }
        else if (delta < 0)
        {
            _arenaChargeBudget!.Release(-delta);
        }

        _arenaLiveBytes = capacity;
    }

    private void ReleaseArenaCharge()
    {
        RecordAccumulator? owner = _arenaChargeOwner;
        if (owner is null)
        {
            return;
        }

        LiveArenaBudget budget = _arenaChargeBudget!;
        int liveBytes = _arenaLiveBytes;
        int chargedBytes = _arenaChargedBytes;
        ClearArenaCharge();
        owner.ReleaseLiveArena(budget, liveBytes, chargedBytes, drainInline: false);
    }

    private void ClearArenaCharge()
    {
        _arenaChargeOwner = null;
        _arenaChargeBudget = null;
        _arenaLiveBytes = 0;
        _arenaChargedBytes = 0;
    }

    public TopicPartition TopicPartition => _topicPartition;
    public int PartitionCount => _partitionCount;
    public int RecordCount => _recordCount;
    public int EstimatedSize => _estimatedSize;
    public int ReservedSize => _reservedSize;
    public int OverestimatedBytes => Math.Max(0, _reservedSize - _estimatedSize) + _bufferLeaseBytes;

    /// <summary>Unassigned BufferMemory lease held by this batch. Read and changed under the partition lock.</summary>
    internal int BufferLeaseBytes => _bufferLeaseBytes;

    /// <summary>Assigns <paramref name="bytes"/> of the batch's BufferMemory lease to a committed record.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ConsumeBufferLease(int bytes)
    {
        Debug.Assert(bytes <= _bufferLeaseBytes);
        _bufferLeaseBytes -= bytes;
    }

    /// <summary>
    /// Removes the batch's unassigned BufferMemory lease and returns its size, which the caller
    /// releases. Under the partition lock, while the batch is the partition's current batch.
    /// </summary>
    internal int TakeBufferLease()
    {
        int bytes = _bufferLeaseBytes;
        _bufferLeaseBytes = 0;
        return bytes;
    }

    /// <summary>Adds reserved BufferMemory that later records of this batch may consume.</summary>
    internal void AddBufferLease(int bytes)
    {
        // Never above one lease chunk plus less than one record, so this cannot overflow, and
        // it runs after the record committed, where an exception would orphan its accounting.
        _bufferLeaseBytes += bytes;
    }
    public int CompletionSourcesCount => _completionSourceCount;
    public bool IsExactlyAtSizeLimit =>
        (long)RecordBatch.TotalBatchHeaderSize + _encodedRecordsLength == EffectiveBatchSizeLimit;

    /// <summary>True when the batch holds <see cref="ProducerOptions.MaxRecordsPerBatch"/> records.</summary>
    public bool IsAtRecordCountLimit => _recordCount >= _maxRecordCount;

    private static int GetMaxRecordCount(ProducerOptions options)
    {
        return options.MaxRecordsPerBatch > 0 ? options.MaxRecordsPerBatch : int.MaxValue;
    }

    internal int EffectiveBatchSizeLimit => _effectiveBatchSizeLimit;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool CanFitEstimatedRecord(int estimatedSize)
    {
        if (Volatile.Read(ref _isCompleted) != 0)
        {
            return false;
        }

        if (_recordCount == 0)
        {
            return true;
        }

        if (IsAtRecordCountLimit)
        {
            return false;
        }

        int maximumRecordsSize = Math.Max(
            0,
            EffectiveBatchSizeLimit - RecordBatch.TotalBatchHeaderSize);
        return (long)_estimatedSize + estimatedSize <= maximumRecordsSize;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool HasAdmissionCapacity(
        BrokerUnackedByteBudget budget,
        int estimatedRecordSize)
    {
        return ReferenceEquals(_admissionBudget, budget)
        && (long)_admissionReservedBytes - _estimatedSize >= estimatedRecordSize;
    }

    /// <summary>
    /// Adds fixed broker-window credit to this batch. A leader change transfers existing
    /// credit before adding the newly reserved chunk; already-admitted data cannot be rejected.
    /// </summary>
    internal void AddAdmissionLease(
        BrokerUnackedByteBudget budget,
        long generation,
        int bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        if (_admissionBudget is null)
        {
            _admissionBudget = budget;
            _admissionGeneration = generation;
        }
        else if (!ReferenceEquals(_admissionBudget, budget))
        {
            budget.Charge(_admissionReservedBytes);
            _admissionBudget.Release(_admissionReservedBytes);
            _admissionBudget = budget;
            _admissionGeneration = 0;
        }
        else if (_admissionGeneration != generation)
        {
            _admissionGeneration = 0;
        }

        _admissionReservedBytes = checked(_admissionReservedBytes + bytes);
    }

    private static int GetEffectiveBatchSizeLimit(
        TopicPartition topicPartition,
        ProducerOptions options,
        CompressionRatioEstimator compressionRatioEstimator)
    {
        int maxRequestSize = options.MaxRequestSize > 0
            ? options.MaxRequestSize
            : ProduceRequestSizeCalculator.DefaultMaxRequestSize;
        int maxEncodedBatchSize = ProduceRequestSizeCalculator.GetMaxEncodedBatchSize(
            maxRequestSize,
            options.TransactionalId,
            topicPartition.Topic ?? string.Empty);
        int wireBatchSizeLimit = Math.Min(options.BatchSize, maxEncodedBatchSize);
        if (options.CompressionType == CompressionType.None)
        {
            return wireBatchSizeLimit;
        }

        double estimatedRatio = compressionRatioEstimator.Get(
            topicPartition.Topic ?? string.Empty,
            options.CompressionType);
        int compressedRecordsBudget = Math.Max(
            1,
            wireBatchSizeLimit - RecordBatch.TotalBatchHeaderSize);
        long maximumUncompressedRecordsBudget = Math.Max(
            1,
            Math.Min(
                int.MaxValue - RecordBatch.TotalBatchHeaderSize,
                (long)Math.Min(options.BufferMemory, (ulong)long.MaxValue)));
        double estimatedUncompressedRecordsBudget = compressedRecordsBudget
            / Math.Max(double.Epsilon, estimatedRatio * CompressionRatioEstimator.EstimationFactor);
        long uncompressedRecordsBudget = (long)Math.Clamp(
            estimatedUncompressedRecordsBudget,
            1.0,
            maximumUncompressedRecordsBudget);
        return checked(RecordBatch.TotalBatchHeaderSize + (int)uncompressedRecordsBudget);
    }

    internal void SetSplitBatchSizeLimit(int encodedBatchSizeLimit)
    {
        _effectiveBatchSizeLimit = Math.Max(
            RecordBatch.TotalBatchHeaderSize + 1,
            encodedBatchSizeLimit);
        EnsureNormalArenaCapacity();
    }

    private void EnsureNormalArenaCapacity()
    {
        if (_incrementalBuffer is not null)
        {
            return;
        }

        int requiredCapacity = GetNormalArenaCapacity(_options);
        if (_arena is not null && _arena.Capacity >= requiredCapacity)
        {
            _arena.SetMaxPooledCapacity(requiredCapacity);
            return;
        }

        // Rent before returning: if renting throws (e.g. OutOfMemoryException), _arena must
        // still be an arena this batch owns, not one the return pooled or stripped of its buffer.
        BatchArena? previous = _arena;
        _arena = BatchArena.RentOrCreateWithFallback(requiredCapacity, requiredCapacity);
        if (previous is not null)
        {
            BatchArena.ReturnToPool(previous);
        }

        SyncArenaCharge();
    }

    internal readonly record struct ReservedRecordAppend(
        BatchArena? Arena,
        IncrementalBatchBuffer? IncrementalBuffer,
        byte[] Buffer,
        int RecordIndex,
        long Timestamp,
        long BaseTimestamp,
        long TimestampDelta,
        int BodySize,
        int EncodedRecordSize,
        int EncodedOffset,
        int LogicalOffset);

    /// <summary>
    /// Returns the batch creation timestamp from Stopwatch for efficient age comparisons.
    /// Used by ExpireLingerAsync to track the oldest batch without enumeration.
    /// </summary>
    public long CreatedAtStopwatchTimestamp => _createdStopwatchTimestamp;

    /// <summary>
    /// Appends a record to the batch. Handles all three record types:
    /// completion-tracked (ProduceAsync), callback (Send with handler), and fire-and-forget (Send).
    /// Caller must hold the per-partition deque lock.
    /// </summary>
    public RecordAppendResult TryAppend(
        long timestamp,
        PooledMemory key,
        PooledMemory value,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        int estimatedSize)
    {
        RecordAppendResult result = TryAppendEncoded(
            timestamp,
            key.Span,
            key.IsNull,
            key.Length,
            value.Span,
            value.IsNull,
            value.Length,
            headers,
            headerCount,
            completionSource,
            callback,
            estimatedSize);

        if (result.Success)
        {
            key.Return();
            value.Return();
            RecordAccumulator.ReturnPooledHeaders(headers, headerCount);
        }

        return result;
    }

    /// <summary>
    /// Appends a record from raw span data, encoding directly into the batch arena.
    /// Caller must hold the per-partition deque lock.
    /// </summary>
    public RecordAppendResult TryAppendFromSpans(
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        int estimatedSize)
    {
        RecordAppendResult result = TryReserveAppendFromSpans(
            timestamp,
            keyData,
            keyIsNull,
            valueData,
            valueIsNull,
            headers,
            headerCount,
            completionSource,
            callback,
            out ReservedRecordAppend reservedAppend);

        if (result.Success)
        {
            try
            {
                EncodeReservedAppendFromSpans(
                    reservedAppend,
                    keyData,
                    keyIsNull,
                    valueData,
                    valueIsNull,
                    headers,
                    headerCount);
            }
            catch
            {
                CancelReservedAppend(reservedAppend);
                throw;
            }

            CommitReservedAppendFromSpans(
                reservedAppend,
                completionSource,
                callback,
                headers,
                headerCount,
                estimatedSize);
        }

        return result;
    }

    /// <summary>
    /// Appends a record whose headers the caller still owns, encoding them directly into the
    /// batch arena. Unlike <see cref="TryAppendFromSpans"/> it returns nothing to the header
    /// pool, and it takes the headers' encoded size the caller already computed for the record
    /// estimate. Caller must hold the per-partition deque lock.
    /// </summary>
    internal RecordAppendResult TryAppendFromSpansWithBorrowedHeaders(
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        ReadOnlySpan<Header> headers,
        int headersEncodedSize,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        int estimatedSize)
    {
        RecordAppendResult result = TryReserveAppend(
            timestamp,
            keyIsNull,
            keyIsNull ? 0 : keyData.Length,
            valueIsNull,
            valueIsNull ? 0 : valueData.Length,
            headers.Length,
            headersEncodedSize,
            completionSource is not null,
            callback is not null,
            out ReservedRecordAppend reservedAppend);

        if (!result.Success)
        {
            return result;
        }

        try
        {
            Record.Encode(
                reservedAppend.Buffer.AsSpan(reservedAppend.EncodedOffset, reservedAppend.EncodedRecordSize),
                reservedAppend.BodySize,
                reservedAppend.TimestampDelta,
                reservedAppend.RecordIndex,
                keyData,
                keyIsNull,
                valueData,
                valueIsNull,
                headers);
        }
        catch
        {
            CancelReservedAppend(reservedAppend);
            throw;
        }

        CommitReservedAppend(reservedAppend, completionSource, callback, estimatedSize);
        return result;
    }

    private static int CalculateHeadersSize(Header[]? headers, int headerCount)
    {
        return headers is null ? 0 : Record.CalculateHeadersSize(headers.AsSpan(0, headerCount));
    }

    internal RecordAppendResult TryReserveAppendFromSpans(
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        out ReservedRecordAppend reservedAppend)
    {
        int keyLength = keyIsNull ? 0 : keyData.Length;
        int valueLength = valueIsNull ? 0 : valueData.Length;

        return TryReserveAppend(
            timestamp,
            keyIsNull,
            keyLength,
            valueIsNull,
            valueLength,
            headerCount,
            CalculateHeadersSize(headers, headerCount),
            completionSource is not null,
            callback is not null,
            out reservedAppend);
    }

    private RecordAppendResult TryAppendEncoded(
        long timestamp,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        int keyLength,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        int valueLength,
        Header[]? headers,
        int headerCount,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        int estimatedSize)
    {
        RecordAppendResult result = TryReserveAppend(
            timestamp,
            keyIsNull,
            keyLength,
            valueIsNull,
            valueLength,
            headerCount,
            CalculateHeadersSize(headers, headerCount),
            completionSource is not null,
            callback is not null,
            out ReservedRecordAppend reservedAppend);

        if (!result.Success)
        {
            return result;
        }

        try
        {
            EncodeReservedAppend(
                reservedAppend,
                keyData,
                keyIsNull,
                valueData,
                valueIsNull,
                headers,
                headerCount);
        }
        catch
        {
            CancelReservedAppend(reservedAppend);
            throw;
        }

        CommitReservedAppend(reservedAppend, completionSource, callback, estimatedSize);
        return result;
    }

    private RecordAppendResult TryReserveAppend(
        long timestamp,
        bool keyIsNull,
        int keyLength,
        bool valueIsNull,
        int valueLength,
        int headerCount,
        int headersEncodedSize,
        bool hasCompletionSource,
        bool hasCallback,
        out ReservedRecordAppend reservedAppend)
    {
        // Check if batch was completed
        if (Volatile.Read(ref _isCompleted) != 0)
        {
            reservedAppend = default;
            return new RecordAppendResult(false);
        }

        // A completed awaited batch transfers this array before returning to the pool.
        if (_completionSources is null)
        {
            reservedAppend = default;
            return new RecordAppendResult(false);
        }

        int recordIndex = _recordCount;
        long baseTimestamp = recordIndex == 0 ? timestamp : _baseTimestamp;
        long timestampDelta = timestamp - baseTimestamp;
        int bodySize = Record.ComputeBodySize(
            timestampDelta,
            recordIndex,
            keyIsNull,
            keyLength,
            valueIsNull,
            valueLength,
            headerCount,
            headersEncodedSize);
        int encodedRecordSize = checked(Record.VarIntSize(bodySize) + bodySize);

        // BatchSize and MaxRequestSize are full wire-batch budgets, so records must
        // leave room for the fixed RecordBatch header. A first record may exceed
        // BatchSize via the documented expanded-arena path, but never MaxRequestSize.
        int maxRecordsSize = Math.Max(0, EffectiveBatchSizeLimit - RecordBatch.TotalBatchHeaderSize);
        // MaxRecordsPerBatch is at least 1, so a first record always passes the count check.
        if (recordIndex > 0
            && ((long)_estimatedSize + encodedRecordSize > maxRecordsSize || recordIndex >= _maxRecordCount))
        {
            reservedAppend = default;
            return new RecordAppendResult(false);
        }

        if (recordIndex == 0 && _incrementalBuffer is null)
        {
            EnsureArenaCanFitFirstRecord(encodedRecordSize);
        }
        else
        {
            EnsureArenaCanFitNextRecord(encodedRecordSize);
        }

        // Delivery arrays are record-aligned so a rejected batch can be split without
        // losing callback/future ownership or returning incorrect record offsets.
        if (recordIndex >= _completionSources.Length)
        {
            GrowArray(
                ref _completionSources,
                _recordCount,
                recordIndex + 1,
                ProducerContainerPools.CompletionSources);
        }

        if (hasCallback || _callbacks is not null)
        {
            if (_callbacks is null)
            {
                _callbacks = ProducerContainerPools.Callbacks.Rent(_initialRecordCapacity);
                // A callback array can have been returned uncleared by GrowArray. Records
                // appended before this batch's first callback never wrote their slots.
                Array.Clear(_callbacks, 0, Math.Min(recordIndex, _callbacks.Length));
            }

            if (recordIndex >= _callbacks.Length)
            {
                GrowArray(
                    ref _callbacks!,
                    _recordCount,
                    recordIndex + 1,
                    ProducerContainerPools.Callbacks,
                    clearExpandedGap: true);
            }
        }

        byte[] encodedBuffer;
        int encodedOffset;
        int logicalOffset;
        if (_incrementalBuffer is not null)
        {
            _incrementalBuffer.Allocate(
                encodedRecordSize,
                out encodedBuffer,
                out encodedOffset,
                out logicalOffset);
        }
        else if (_arena is not null
                 && _arena.TryAllocate(encodedRecordSize, out _, out encodedOffset))
        {
            encodedBuffer = _arena.Buffer;
            logicalOffset = encodedOffset;
        }
        else
        {
            reservedAppend = default;
            return new RecordAppendResult(false);
        }

        reservedAppend = new ReservedRecordAppend(
            _arena,
            _incrementalBuffer,
            encodedBuffer,
            recordIndex,
            timestamp,
            baseTimestamp,
            timestampDelta,
            bodySize,
            encodedRecordSize,
            encodedOffset,
            logicalOffset);

        bool firstCompletionSourceInBatch = hasCompletionSource && _completionSourceCount == 0;
        return new RecordAppendResult(
            Success: true,
            ActualSizeAdded: encodedRecordSize,
            FirstCompletionSourceInBatch: firstCompletionSourceInBatch);
    }

    internal static void EncodeReservedAppendFromSpans(
        in ReservedRecordAppend reservedAppend,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        Header[]? headers,
        int headerCount)
    {
        EncodeReservedAppend(reservedAppend, keyData, keyIsNull, valueData, valueIsNull, headers, headerCount);
    }

    private static void EncodeReservedAppend(
        in ReservedRecordAppend reservedAppend,
        ReadOnlySpan<byte> keyData,
        bool keyIsNull,
        ReadOnlySpan<byte> valueData,
        bool valueIsNull,
        Header[]? headers,
        int headerCount)
    {
        Span<byte> encodedRecord = reservedAppend.Buffer.AsSpan(
            reservedAppend.EncodedOffset,
            reservedAppend.EncodedRecordSize);

        Record.Encode(
            encodedRecord,
            reservedAppend.BodySize,
            reservedAppend.TimestampDelta,
            reservedAppend.RecordIndex,
            keyData,
            keyIsNull,
            valueData,
            valueIsNull,
            headers,
            headerCount);
    }

    internal void CommitReservedAppendFromSpans(
        in ReservedRecordAppend reservedAppend,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        Header[]? headers,
        int headerCount,
        int estimatedSize)
    {
        CommitReservedAppend(reservedAppend, completionSource, callback, estimatedSize);
        RecordAccumulator.ReturnPooledHeaders(headers, headerCount);
    }

    private void CommitReservedAppend(
        in ReservedRecordAppend reservedAppend,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback,
        int estimatedSize)
    {
        int recordIndex = reservedAppend.RecordIndex;

        if (recordIndex == 0)
        {
            _baseTimestamp = reservedAppend.BaseTimestamp;
            _encodedRecordsStart = reservedAppend.LogicalOffset;
        }

        Debug.Assert(reservedAppend.LogicalOffset == _encodedRecordsStart + _encodedRecordsLength);
        _encodedRecordsLength += reservedAppend.EncodedRecordSize;
        _maxTimestamp = recordIndex == 0 ? reservedAppend.Timestamp : Math.Max(_maxTimestamp, reservedAppend.Timestamp);

        if (completionSource is not null)
        {
            Debug.Assert(_completionSources is not null);
            completionSource.RecordTimestampMs = reservedAppend.Timestamp;
            _completionSources![recordIndex] = completionSource;
            TrackDeliveryIndex(
                recordIndex,
                _completionSourceCount,
                ref _completionSourceDenseCount,
                ref _completionSourceIndexes,
                ref _completionSourceIndexCount);
            _completionSourceCount++;
            ProducerDebugCounters.RecordCompletionSourceStoredInBatch();
        }

        if (_callbacks is not null)
        {
            _callbacks[recordIndex] = new DeliveryCallback(callback, reservedAppend.Timestamp);
        }

        if (callback is not null)
        {
            TrackDeliveryIndex(
                recordIndex,
                _callbackCount,
                ref _callbackDenseCount,
                ref _callbackIndexes,
                ref _callbackIndexCount);
            _callbackCount++;
        }

        _recordCount = recordIndex + 1;
        _estimatedSize += reservedAppend.EncodedRecordSize;
        _reservedSize += estimatedSize;
    }

    internal static void CancelReservedAppend(in ReservedRecordAppend reservedAppend)
    {
        if (reservedAppend.Arena is not null)
        {
            reservedAppend.Arena.TryRewindLastAllocation(
                reservedAppend.EncodedOffset,
                reservedAppend.EncodedRecordSize);
        }
        else
        {
            reservedAppend.IncrementalBuffer?.TryRewindLastAllocation(
                reservedAppend.LogicalOffset,
                reservedAppend.EncodedRecordSize);
        }
    }

    private void CreateAppendBuffer(ProducerOptions options, bool rentFullArenaFromPool = true)
    {
        if (options.BufferMemoryAllocationStrategy == BufferMemoryAllocationStrategy.Incremental)
        {
            _arena = null;
            _incrementalBuffer = IncrementalBatchBuffer.Rent(options.BatchSize);
        }
        else
        {
            _incrementalBuffer = null;
            // Compression-based expansion grows lazily only after the batch fills,
            // keeping idle partitions bounded by BatchSize.
            int normalCapacity = GetNormalArenaCapacity(options);
            _arena = rentFullArenaFromPool
                ? BatchArena.RentOrCreate(normalCapacity)
                : new BatchArena(normalCapacity);
        }
    }

    internal RecordAppendResult TryAppendSplitRecord(
        long timestamp,
        in Record record,
        PooledValueTaskSource<RecordMetadata>? completionSource,
        Action<RecordMetadata, Exception?>? callback)
    {
        RecordAppendResult result = TryReserveAppend(
            timestamp,
            record.IsKeyNull,
            record.Key.Length,
            record.IsValueNull,
            record.Value.Length,
            record.EffectiveHeaderCount,
            CalculateHeadersSize(record.Headers, record.EffectiveHeaderCount),
            completionSource is not null,
            callback is not null,
            out ReservedRecordAppend reservedAppend);
        if (!result.Success)
        {
            return result;
        }

        try
        {
            EncodeReservedAppend(
                reservedAppend,
                record.Key.Span,
                record.IsKeyNull,
                record.Value.Span,
                record.IsValueNull,
                record.Headers,
                record.EffectiveHeaderCount);
        }
        catch
        {
            CancelReservedAppend(reservedAppend);
            throw;
        }

        CommitReservedAppend(
            reservedAppend,
            completionSource,
            callback,
            reservedAppend.EncodedRecordSize);
        return result;
    }

    private void EnsureArenaCanFitFirstRecord(int encodedRecordSize)
    {
        BatchArena? arena = _arena;
        if (arena is not null && encodedRecordSize <= arena.RemainingCapacity)
        {
            return;
        }

        int normalCapacity = GetNormalArenaCapacity(_options);
        int capacity = Math.Max(normalCapacity, encodedRecordSize);

        // Rent before returning, as in EnsureNormalArenaCapacity: a failed rent leaves the
        // batch holding its own arena rather than one another batch can rent.
        _arena = BatchArena.RentOrCreateWithFallback(capacity, normalCapacity);
        if (arena is not null)
        {
            BatchArena.ReturnToPool(arena);
        }

        SyncArenaCharge();
    }

    private void EnsureArenaCanFitNextRecord(int encodedRecordSize)
    {
        BatchArena? arena = _arena;
        if (arena is null || encodedRecordSize <= arena.RemainingCapacity)
        {
            return;
        }

        int maximumCapacity = GetEffectiveArenaCapacity(_options, _effectiveBatchSizeLimit);
        int requiredCapacity = checked(arena.Position + encodedRecordSize);
        if (requiredCapacity > maximumCapacity)
        {
            return;
        }

        int doubledCapacity = (int)Math.Min((long)arena.Capacity * 2, maximumCapacity);
        GrowArena(arena, Math.Max(requiredCapacity, doubledCapacity));
    }

    /// <summary>
    /// Grows the arena of a batch that already holds records. Growing is optional: when the GC
    /// heap has no room for the larger arena, the arena keeps its size, so this append finds the
    /// batch full, seals it and rents a new batch, whose arena failure (if any) takes the
    /// back-pressure path in the append loop. Arena growth only.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowArena(BatchArena arena, int capacity)
    {
        try
        {
            arena.Grow(capacity, GetNormalArenaCapacity(_options));
        }
        catch (ProduceException ex) when (ex.Kind == ProduceErrorKind.ArenaAllocationFailed)
        {
            return;
        }

        SyncArenaCharge();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GrowArray<T>(
        ref T[] array,
        int count,
        int requiredCapacity,
        ArrayPool<T> pool,
        bool clearExpandedGap = false)
    {
        int newSize = Math.Max(checked(array.Length * 2), requiredCapacity);
        T[] newArray = pool.Rent(newSize);
        int copiedCount = Math.Min(count, array.Length);
        Array.Copy(array, newArray, copiedCount);
        if (clearExpandedGap && requiredCapacity > copiedCount)
        {
            Array.Clear(newArray, copiedCount, requiredCapacity - copiedCount);
        }

        pool.Return(array, clearArray: false);
        array = newArray;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TrackDeliveryIndex(
        int recordIndex,
        int deliveryCount,
        ref int denseCount,
        ref int[]? sparseIndexes,
        ref int sparseCount)
    {
        if (recordIndex == deliveryCount)
        {
            return;
        }

        if (sparseIndexes is null)
        {
            denseCount = deliveryCount;
            sparseIndexes = ProducerContainerPools.DeliveryIndexes.Rent(16);
        }
        else if (sparseCount >= sparseIndexes.Length)
        {
            GrowArray(
                ref sparseIndexes,
                sparseCount,
                sparseCount + 1,
                ProducerContainerPools.DeliveryIndexes);
        }

        sparseIndexes[sparseCount++] = recordIndex;
    }

    /// <summary>
    /// Checks if this batch should be flushed based on linger time and pending completions.
    /// Uses volatile read instead of locking since this is a read-only check.
    /// The worst case of a stale read is harmless - we'll catch it on the next check.
    ///
    /// Smart batching strategy:
    /// - If there are completion sources waiting (awaited produces), use a short linger
    ///   of min(2ms, LingerMs/2) to let co-temporal messages batch together
    /// - When LingerMs == 0, awaited produces still flush immediately
    /// - Fire-and-forget messages wait for full linger time
    /// This balances low latency for awaited produces with efficient batching.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ShouldFlush(long nowStopwatchTimestamp, int lingerMs)
    {
        // Volatile read for thread-safe access without locking.
        // A stale read that returns 0 when there are records just delays flush to next cycle.
        // A stale read that returns non-zero for an empty batch results in a no-op Complete().
        if (Volatile.Read(ref _recordCount) == 0)
        {
            return false;
        }

        double elapsedMs = Stopwatch.GetElapsedTime(_createdStopwatchTimestamp, nowStopwatchTimestamp).TotalMilliseconds;

        // Awaited produces: use a short linger instead of immediate flush. A sub-millisecond
        // threshold seals on the first 1 ms timer tick, making request size depend on host timer
        // coalescing. Waiting min(2ms, LingerMs/2) keeps batching stable across timer granularity.
        // When LingerMs == 0, flush immediately.
        // Fire-and-forget messages (Send) don't add completion sources, so they
        // still benefit from full linger time batching.
        if (Volatile.Read(ref _completionSourceCount) > 0)
        {
            if (lingerMs == 0)
            {
                return true;
            }

            return elapsedMs >= GetAwaitedLingerWindowMilliseconds(lingerMs);
        }

        return elapsedMs >= lingerMs;
    }

    public ReadyBatch? Complete()
    {
        // Atomically mark as completed - only first caller proceeds
        if (Interlocked.Exchange(ref _isCompleted, 1) != 0)
        {
            // Idempotency: If already completed, return the cached batch
            // This prevents creating multiple ReadyBatch objects with duplicate pooled arrays.
            return _completedBatch;
        }

        // Called under deque lock - no concurrent access is possible.

        if (_recordCount == 0)
        {
            // Empty batch - return arrays to pool immediately
            ReleaseAdmissionReservation();
            ReturnBatchArraysToPool();
            return null;
        }

        RecordBatchAttributes attributes = RecordBatchAttributes.None;
        if (_isTransactional)
        {
            attributes |= RecordBatchAttributes.IsTransactional;
        }

        // Sequences are assigned by BrokerSender.SendCoalescedAsync at send time.
        // This eliminates a race between the accumulator's seal thread and the
        // send loop's epoch bump recovery (ResetSequenceNumbers) that caused
        // OutOfOrderSequenceNumber errors when both threads called
        // GetAndIncrementSequence on the same shared counter.
        int baseSequence = -1;

        RecordBatch? batch = null;
        ReadyBatch? readyBatch = null;
        try
        {
            // Rent from pool to eliminate per-batch RecordBatch class allocation.
            // The batch lives through the send pipeline (1-10ms) and would otherwise
            // survive Gen0 collection, contributing to high Gen1/Gen0 promotion rate.
            batch = RecordBatch.RentFromPool();
            batch.BaseOffset = 0;
            batch.BaseTimestamp = _baseTimestamp;
            batch.MaxTimestamp = _maxTimestamp;
            batch.LastOffsetDelta = _recordCount - 1;
            batch.ProducerId = _producerId;
            batch.ProducerEpoch = _producerEpoch;
            batch.BaseSequence = baseSequence;
            batch.Attributes = attributes;
            // A compressed batch's wire CRC covers the compressed bytes, which PreCompress checksums.
            bool computeEncodedRecordsCrc = _options.CompressionType == CompressionType.None;
            if (_incrementalBuffer is not null)
            {
                batch.SetPreEncodedRecords(_incrementalBuffer.AsReadOnlySequence(), computeEncodedRecordsCrc);
                batch.Records = ProducerRecordCountList.Rent(_recordCount);
            }
            else
            {
                ReadOnlyMemory<byte> encodedRecords = _arena!.GetMemory(_encodedRecordsStart, _encodedRecordsLength);
                batch.SetPreEncodedRecords(encodedRecords, computeEncodedRecordsCrc);
                batch.Records = LazyRecordList.Create(encodedRecords, _recordCount);
            }

            // Rent ReadyBatch from pool or create new if no pool available
            // This eliminates per-batch class allocations at high throughput
            readyBatch = _readyBatchPool?.Rent() ?? new ReadyBatch();

            // Initialize with batch data. Fire-only batches retain their unused completion
            // array locally; awaited batches transfer ownership to ReadyBatch.
            // PooledValueTaskSource auto-returns to its pool when GetResult() is called
            bool transfersCompletionSources = _completionSourceCount > 0;
            readyBatch.Initialize(
                _topicPartition,
                batch,
                transfersCompletionSources ? _completionSources : null,
                _completionSourceCount,
                _recordCount,
                _estimatedSize,
                _arena,
                _callbacks,
                _callbackCount,
                _arrayReuseQueue,
                _createdStopwatchTimestamp,
                _options.LingerMs * Stopwatch.Frequency / 1_000,
                _incrementalBuffer,
                completionSourceDenseCount: _completionSourceIndexes is null
                    ? _completionSourceCount
                    : _completionSourceDenseCount,
                completionSourceIndexes: _completionSourceIndexes,
                callbackDenseCount: _callbackIndexes is null ? _callbackCount : _callbackDenseCount,
                callbackIndexes: _callbackIndexes);

            if (_admissionBudget is { } admissionBudget)
            {
                if (_admissionReservedBytes > _estimatedSize)
                {
                    admissionBudget.Release(_admissionReservedBytes - _estimatedSize);
                }
                else if (_admissionReservedBytes < _estimatedSize)
                {
                    admissionBudget.Charge(_estimatedSize - _admissionReservedBytes);
                    _admissionGeneration = 0;
                }

                readyBatch.UnackedBudget = admissionBudget;
                readyBatch.UnackedReservedBytes = _estimatedSize;
                readyBatch.AdmissionGeneration = _admissionGeneration;
                _admissionBudget = null;
                _admissionGeneration = 0;
                _admissionReservedBytes = 0;
            }

            if (_arenaChargeOwner is not null)
            {
                readyBatch.SetArenaCharge(_arenaChargeOwner, _arenaChargeBudget!, _arenaLiveBytes, _arenaChargedBytes);
                ClearArenaCharge();
            }

            _completedBatch = readyBatch;

            batch = null;
            readyBatch = null;

            // Null out references whose ownership transferred to ReadyBatch.
            if (transfersCompletionSources)
            {
                _completionSources = null;
            }

            _completionSourceIndexes = null;
            _arena = null;
            _incrementalBuffer = null;
            _callbacks = null;
            _callbackIndexes = null;
        }
        catch
        {
            if (readyBatch is not null && _readyBatchPool is not null)
            {
                _readyBatchPool.Return(readyBatch);
            }

            if (batch is not null)
            {
                batch.ReturnPreCompressedBuffer();
                batch.DisposeRecordList();
                batch.ReturnToPool();
            }

            throw;
        }

        return _completedBatch;
    }

    internal int FailCompleteFailure(Exception exception, out int recordsToRelease)
    {
        int bytesToRelease = _reservedSize + _bufferLeaseBytes;
        // Every committed record carries its own reservation (bytes and record slot).
        recordsToRelease = _recordCount;
        ReleaseAdmissionReservation();

        if (_completionSourceCount > 0 && _completionSources is not null)
        {
            for (int deliveryIndex = 0; deliveryIndex < _completionSourceCount; deliveryIndex++)
            {
                int recordIndex = _completionSourceIndexes is null
                                  || deliveryIndex < _completionSourceDenseCount
                    ? deliveryIndex
                    : _completionSourceIndexes![deliveryIndex - _completionSourceDenseCount];
                if (_completionSources[recordIndex] is { } source)
                {
                    PooledCompletionSource.TrySetException(source, exception);
                }
            }
        }

        if (_callbackCount > 0 && _callbacks is not null)
        {
            for (int deliveryIndex = 0; deliveryIndex < _callbackCount; deliveryIndex++)
            {
                int recordIndex = _callbackIndexes is null || deliveryIndex < _callbackDenseCount
                    ? deliveryIndex
                    : _callbackIndexes![deliveryIndex - _callbackDenseCount];
                Action<RecordMetadata, Exception?>? callback = _callbacks[recordIndex].Handler;
                if (callback is null)
                {
                    continue;
                }

                try
                {
                    ProducerCallbackContext.Invoke(callback, default, exception);
                }
                catch { }

                _callbacks[recordIndex] = default;
            }
        }

        ReturnBatchArraysToPool();
        _recordCount = 0;
        _completionSourceCount = 0;
        _completionSourceDenseCount = 0;
        _completionSourceIndexCount = 0;
        _callbackCount = 0;
        _callbackDenseCount = 0;
        _callbackIndexCount = 0;
        _encodedRecordsStart = 0;
        _encodedRecordsLength = 0;
        _estimatedSize = 0;
        _reservedSize = 0;
        _bufferLeaseBytes = 0;
        _completedBatch = null;

        return bytesToRelease;
    }

    internal void DiscardSplitBuild()
    {
        if (_completionSources is not null)
        {
            Array.Clear(_completionSources, 0, Math.Min(_recordCount, _completionSources.Length));
        }

        if (_callbacks is not null)
        {
            Array.Clear(_callbacks, 0, Math.Min(_recordCount, _callbacks.Length));
        }

        ReleaseAdmissionReservation();
        ReturnBatchArraysToPool();
        _recordCount = 0;
        _completionSourceCount = 0;
        _completionSourceDenseCount = 0;
        _completionSourceIndexCount = 0;
        _callbackCount = 0;
        _callbackDenseCount = 0;
        _callbackIndexCount = 0;
        _encodedRecordsStart = 0;
        _encodedRecordsLength = 0;
        _estimatedSize = 0;
        _reservedSize = 0;
        _bufferLeaseBytes = 0;
        _completedBatch = null;
    }

    private void ReleaseAdmissionReservation()
    {
        BrokerUnackedByteBudget? budget = _admissionBudget;
        int bytes = _admissionReservedBytes;
        _admissionBudget = null;
        _admissionGeneration = 0;
        _admissionReservedBytes = 0;
        if (budget is not null && bytes > 0)
        {
            budget.Release(bytes);
        }
    }

    private void ReturnBatchArraysToPool()
    {
        // Return working arrays to dedicated pools (with null checks since they may have been transferred)
        // clearArray: false for internal tracking arrays - they will be overwritten on next use
        if (_completionSources is not null)
        {
            ProducerContainerPools.CompletionSources.Return(_completionSources, clearArray: false);
        }

        if (_completionSourceIndexes is not null)
        {
            ProducerContainerPools.DeliveryIndexes.Return(_completionSourceIndexes, clearArray: false);
        }

        // Return arena buffer if present
        ReleaseArena();
        if (_incrementalBuffer is not null)
        {
            IncrementalBatchBuffer.ReturnToPool(_incrementalBuffer);
        }

        // Null out references to prevent accidental reuse
        _completionSources = null;
        _completionSourceIndexes = null;
        _incrementalBuffer = null;

        if (_callbacks is not null)
        {
            ProducerContainerPools.Callbacks.Return(_callbacks, clearArray: true);
            _callbacks = null;
        }

        if (_callbackIndexes is not null)
        {
            ProducerContainerPools.DeliveryIndexes.Return(_callbackIndexes, clearArray: false);
            _callbackIndexes = null;
        }
    }

    /// <summary>
    /// Estimates the size of a record in the batch for buffer memory accounting.
    /// This is an upper-bound estimate that includes:
    /// - 36 bytes base overhead (worst-case varints for record length, timestamp delta,
    ///   offset delta, key/value lengths, and header count, plus 1 byte attributes)
    /// - Key and value payload lengths
    /// - Exact header sizes via <see cref="HeaderProtocol.CalculateSize"/>
    /// This must be internal so KafkaProducer can calculate size before reserving memory.
    /// </summary>
    /// <param name="keyLength">Length of the serialized key in bytes (0 if null)</param>
    /// <param name="valueLength">Length of the serialized value in bytes (0 if null)</param>
    /// <param name="headers">Optional collection of record headers</param>
    /// <returns>Estimated size in bytes for buffer memory reservation (upper bound)</returns>
    /// <remarks>
    /// The actual size may be smaller due to varint compression, but this conservative estimate
    /// ensures we never under-allocate BufferMemory.
    /// </remarks>
    internal static int EstimateRecordSize(int keyLength, int valueLength, Header[]? headers, int headerCount)
    {
        return EstimateRecordSize(
            keyLength,
            valueLength,
            headers is null ? ReadOnlySpan<Header>.Empty : headers.AsSpan(0, headerCount),
            out _,
            out _);
    }

    /// <inheritdoc cref="EstimateRecordSize(int, int, Header[], int)"/>
    /// <param name="headersEncodedSize">The exact encoded size of <paramref name="headers"/>, for
    /// <see cref="TryAppendFromSpansWithBorrowedHeaders"/>.</param>
    /// <param name="headersEncodeUnderLock">
    /// Whether encoding <paramref name="headers"/> runs no caller code, so the record may be
    /// encoded under the partition lock: no value is backed by a <see cref="MemoryManager{T}"/>.
    /// </param>
    internal static int EstimateRecordSize(
        int keyLength,
        int valueLength,
        ReadOnlySpan<Header> headers,
        out int headersEncodedSize,
        out bool headersEncodeUnderLock)
    {
        // Upper bound for record wrapper/body metadata:
        // record length (5) + attributes (1) + timestamp delta (10) + offset delta (5) +
        // key length (5) + value length (5) + header count (5).
        int headersSize = 0;
        bool encodeUnderLock = true;
        for (int i = 0; i < headers.Length; i++)
        {
            ref readonly Header header = ref headers[i];
            headersSize += HeaderProtocol.CalculateSize(in header);
            encodeUnderLock &= !header.HasMemoryManagerValue;
        }

        headersEncodedSize = headersSize;
        headersEncodeUnderLock = encodeUnderLock;
        return 36 + keyLength + valueLength + headersSize;
    }
}

/// <summary>
/// Result of a record append operation.
/// </summary>
/// <param name="Success">Whether the append succeeded.</param>
/// <param name="ActualSizeAdded">Actual size added to batch (for memory accounting). Only valid when Success=true.</param>
/// <param name="FirstCompletionSourceInBatch">True when this append added the first awaited completion source to the batch.</param>
public readonly record struct RecordAppendResult(
    bool Success,
    int ActualSizeAdded = 0,
    bool FirstCompletionSourceInBatch = false);

/// <summary>
/// Pool for ReadyBatch objects to eliminate per-batch class allocations.
/// Extends <see cref="ObjectPool{T}"/> for pre-warm support and miss tracking.
/// </summary>
internal sealed class ReadyBatchPool(
    int maxPoolSize = BatchArena.DefaultPoolSize * 2,
    RecordAccumulator? failureObserver = null)
    : ObjectPool<ReadyBatch>(maxPoolSize)
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public new ReadyBatch Rent()
    {
        ReadyBatch batch = base.Rent();
        ProducerDebugCounters.RecordReadyBatchRented();
        return batch;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public new void Return(ReadyBatch item)
    {
        base.Return(item);
        ProducerDebugCounters.RecordReadyBatchReturned();
    }

    protected override ReadyBatch Create()
    {
        return failureObserver is null ? new() : new(failureObserver);
    }
    protected override void Reset(ReadyBatch item)
    {
        item.Reset();
    }
}

/// <summary>
/// Reuse queue for completion source arrays rented by PartitionBatch.
/// When ReadyBatch finishes cleanup, it pushes the array here instead of returning it to
/// ArrayPool. PartitionBatch.PrepareForPooling() dequeues from here first, falling back
/// to ArrayPool on miss. Fire-only batches retain their array and skip the handoff.
/// </summary>
internal sealed class BatchArrayReuseQueue
{
    private readonly Reservoir.ObjectPool<
        PooledValueTaskSource<RecordMetadata>[],
        CompletionSourceArrayPolicy> _pool;
    private readonly int _capacity;
    private int _retentionLimit;
    // Arrays admitted by EnqueueOrReturn and not yet dequeued or destroyed, reserved before
    // pooling so concurrent enqueues cannot exceed the retention limit.
    private int _retainedCount;
    // Changes each time a lowered limit clears the queue; an enqueue that spans a change clears again.
    private int _releaseEpoch;

    public BatchArrayReuseQueue(int maxSize = 128)
    {
        _capacity = maxSize;
        _retentionLimit = maxSize;
        _pool = new Reservoir.ObjectPool<
            PooledValueTaskSource<RecordMetadata>[],
            CompletionSourceArrayPolicy>(new CompletionSourceArrayPolicy(this), maxSize);
    }

    /// <summary>Arrays currently queued for reuse.</summary>
    internal int RetainedCount => Volatile.Read(ref _retainedCount);

    /// <summary>
    /// Limits how many arrays the queue keeps (never above its fixed capacity). Lowering it
    /// returns the queued arrays to the dedicated array pool.
    /// </summary>
    public void SetRetentionLimit(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        limit = Math.Min(limit, _capacity);
        int previous = Interlocked.Exchange(ref _retentionLimit, limit);
        if (limit < previous)
        {
            Interlocked.Increment(ref _releaseEpoch);
            _pool.Clear();
        }
    }

    /// <summary>
    /// Pushes the array for reuse. If the queue is at its retention limit, the array is
    /// returned to the dedicated ArrayPool instead.
    /// </summary>
    public void EnqueueOrReturn(PooledValueTaskSource<RecordMetadata>[] completionSources)
    {
        // Arrays that grew past the budgeted length are not kept (the ArrayPool drops them).
        if (completionSources.Length > ProducerContainerPools.MaxRecordArrayLength)
        {
            ProducerContainerPools.CompletionSources.Return(completionSources, clearArray: false);
            return;
        }

        int epoch = Volatile.Read(ref _releaseEpoch);
        if (Interlocked.Increment(ref _retainedCount) > Volatile.Read(ref _retentionLimit))
        {
            Interlocked.Decrement(ref _retainedCount);
            ProducerContainerPools.CompletionSources.Return(completionSources, clearArray: false);
            return;
        }

        // A rejected return destroys the array, which releases its slot.
        _pool.Return(completionSources);
        if (Volatile.Read(ref _releaseEpoch) != epoch)
        {
            _pool.Clear();
        }
    }

    /// <summary>
    /// Tries to pop a reusable completion sources array.
    /// </summary>
    public bool TryDequeue([NotNullWhen(true)] out PooledValueTaskSource<RecordMetadata>[]? completionSources)
    {
        PooledValueTaskSource<RecordMetadata>[] candidate = _pool.Rent();
        if (candidate.Length == 0)
        {
            completionSources = null;
            return false;
        }

        Interlocked.Decrement(ref _retainedCount);
        completionSources = candidate;
        return true;
    }

    /// <summary>Returns all retained arrays to the dedicated array pool.</summary>
    public void Clear()
    {
        _pool.Clear();
    }

    private readonly struct CompletionSourceArrayPolicy(BatchArrayReuseQueue owner)
        : Reservoir.IPooledObjectDestroyPolicy<PooledValueTaskSource<RecordMetadata>[]>,
          Reservoir.INonThrowingResetPolicy
    {
        // Empty singleton represents a cache miss without allocating or renting an unusable array.
        public PooledValueTaskSource<RecordMetadata>[] Create()
        {
            return [];
        }

        public bool TryReset(PooledValueTaskSource<RecordMetadata>[] completionSources)
        {
            return true;
        }

        public void Destroy(PooledValueTaskSource<RecordMetadata>[] completionSources)
        {
            if (completionSources.Length != 0)
            {
                Interlocked.Decrement(ref owner._retainedCount);
                ProducerContainerPools.CompletionSources.Return(
                    completionSources,
                    clearArray: false);
            }
        }
    }
}

/// <summary>
/// A batch ready to be sent. Poolable to eliminate per-batch allocations.
/// Returns pooled arrays to ArrayPool when complete.
/// PooledValueTaskSource instances auto-return to their pool when GetResult() is called.
/// </summary>
internal sealed class ReadyBatch
#if NET
    : IThreadPoolWorkItem
#endif
{
    private TopicPartition _topicPartition;
    private RecordBatch _recordBatch = null!;

    /// <summary>
    /// The topic-partition this batch is for.
    /// </summary>
    public TopicPartition TopicPartition => _topicPartition;

    /// <summary>
    /// The record batch to send.
    /// </summary>
    public RecordBatch RecordBatch => _recordBatch;

    /// <summary>
    /// Number of completion sources (messages) in this batch.
    /// </summary>
    public int CompletionSourcesCount => _completionSourcesCount;

    /// <summary>
    /// Total number of records sealed into this batch.
    /// </summary>
    public int RecordCount => _recordCount;

    /// <summary>
    /// Uncompressed encoded record bytes reserved against BufferMemory.
    /// </summary>
    public int DataSize
    {
        get; private set;
    }

    /// <summary>
    /// Full encoded record batch size used for MaxRequestSize drain accounting.
    /// </summary>
    public int EncodedSize
    {
        get; private set;
    }

    /// <summary>
    /// Gets a ValueTask that completes when this batch is done (either sent successfully or failed).
    /// The producer's FlushAsync path uses RecordAccumulator's in-flight counter; this task is
    /// retained for diagnostics and direct batch observers.
    /// IMPORTANT: This task never faults - it completes with true (success) or false (failure).
    /// This design eliminates UnobservedTaskException issues for fire-and-forget scenarios.
    /// Per-message exceptions are handled via the completion sources array, not this task.
    /// </summary>
    public ValueTask<bool> DoneTask
    {
        get
        {
            DoneTaskState state = RegisterDoneTaskObserver(out bool? completedResult);
            if (completedResult is { } succeeded)
            {
                return new ValueTask<bool>(succeeded);
            }

            AfterDoneTaskObserverRegisteredForTest?.Invoke();
            return new ValueTask<bool>(state.Source.Task);
        }
    }

    // Working arrays from accumulator (pooled) - mutable for pooling
    private PooledValueTaskSource<RecordMetadata>[]? _completionSourcesArray;
    private int _completionSourcesCount;
    private int _completionSourceDenseCount;
    private int[]? _completionSourceIndexes;

    // Total records sealed into this batch, captured at Initialize because the
    // RecordBatch's record list may already be recycled when Fail needs the count.
    private int _recordCount;

    // Reuse queue for returning working arrays back to PartitionBatch without ArrayPool round-trip
    private BatchArrayReuseQueue? _arrayReuseQueue;
    private BatchArena? _arena; // Arena holding the batch's encoded record bytes
    // Live-arena accounting moved from the PartitionBatch; released with the arena in cleanup.
    private RecordAccumulator? _arenaChargeOwner;
    private LiveArenaBudget? _arenaChargeBudget;
    private int _arenaLiveBytes;
    private int _arenaChargedBytes;
    private IncrementalBatchBuffer? _incrementalBuffer;

    // Callbacks for Send(message, callback) - inline invocation without ThreadPool
    private DeliveryCallback[]? _callbacks;
    private int _callbackCount;
    private int _callbackDenseCount;
    private int[]? _callbackIndexes;

    internal PooledValueTaskSource<RecordMetadata>? GetCompletionSource(int recordIndex)
    {
        if (_completionSourcesArray is null || recordIndex < 0)
        {
            return null;
        }

        if (recordIndex < _completionSourceDenseCount)
        {
            return _completionSourcesArray[recordIndex];
        }

        int[]? indexes = _completionSourceIndexes;
        if (indexes is null)
        {
            return null;
        }

        int low = 0;
        int high = _completionSourcesCount - _completionSourceDenseCount - 1;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            int indexedRecord = indexes[middle];
            if (indexedRecord == recordIndex)
            {
                return _completionSourcesArray[recordIndex];
            }

            if (indexedRecord < recordIndex)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return null;
    }

    internal Action<RecordMetadata, Exception?>? GetCallback(int recordIndex)
    {
        return _callbacks?[recordIndex].Handler;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetCompletionSourceRecordIndex(int deliveryIndex)
    {
        return deliveryIndex < _completionSourceDenseCount
            ? deliveryIndex
            : _completionSourceIndexes![deliveryIndex - _completionSourceDenseCount];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetCallbackRecordIndex(int deliveryIndex)
    {
        return deliveryIndex < _callbackDenseCount
            ? deliveryIndex
            : _callbackIndexes![deliveryIndex - _callbackDenseCount];
    }

    // A late response for a recycled batch must not mark its next use as a broker attempt.
    internal int BrokerRejectionGeneration;

    internal bool IsSplitBatch
    {
        get; private set;
    }

    internal int MaxRecordSize
    {
        get; private set;
    }

    internal double ObservedCompressionRatio
    {
        get; set;
    } = 1.0;

    internal void MarkAsSplitBatch(int maxRecordSize, bool isRetry)
    {
        IsSplitBatch = true;
        MaxRecordSize = maxRecordSize;
        IsRetry = isRetry;
    }

    // In-flight tracker entry for coordinated retry with multiple in-flight batches per partition.
    // Set by KafkaProducer when registering with PartitionInflightTracker, cleared in Reset().
    internal InflightEntry? InflightEntry
    {
        get; set;
    }

    // Unacked-byte budget this batch's DataSize is currently charged against. Released
    // once (first terminal path wins, guarded by OnBatchExitsPipeline's InFlightBatchListRemove)
    // and cleared in Reset(). Rerouting transfers this charge to the selected leader.
    internal BrokerUnackedByteBudget? UnackedBudget;
    internal int UnackedReservedBytes;
    internal long AdmissionGeneration;
    internal int UnackedBudgetPipelineTracked;

    /// <summary>
    /// 1 while this flight is counted in the accumulator's undelivered-record count
    /// (app-limited bypass gate, #2510). Armed by OnBatchEntersPipeline; the first
    /// MarkBatchDeliveryComplete call (sender pre-CompleteSend, ReportBatchFailure, or the
    /// OnBatchExitsPipeline fallback) disarms it and decrements. Batches that never
    /// entered the pipeline (e.g. test harnesses enqueueing straight into a sender)
    /// stay at 0, so completion marking is a no-op for them.
    /// </summary>
    internal int DeliveryAccountingArmed;

    /// <summary>
    /// True from when <see cref="RecordAccumulator"/> takes a batch out of its partition queue to
    /// fail it (compression failure, queue purge, disposal, delivery timeout without a leader, or one
    /// record over the request size limit) until the batch is recycled. An in-flight purge must not take
    /// the batch: its delivery handlers can still be running, and <c>FlushAsync</c> waits for them.
    /// Set and read under the partition lock; cleared in <see cref="Reset"/>.
    /// </summary>
    internal bool IsFailingAfterQueueRemoval;

    /// <summary>
    /// True while a produce request with this batch is written and unanswered. Cleared when the
    /// batch goes back to wait for a retry. Read by the per-partition gauges only (#4713).
    /// </summary>
    internal bool AwaitingResponse
    {
        get
        {
            return Volatile.Read(ref _awaitingResponse);
        }
        set
        {
            Volatile.Write(ref _awaitingResponse, value);
        }
    }
    private bool _awaitingResponse;

    // Intrusive linked list pointers for RecordAccumulator._inFlightBatchList.
    // Using embedded pointers eliminates per-batch ConcurrentDictionary.Node allocations
    // that caused pathological Gen2 GC promotion (nodes survived Gen0 during network
    // round-trip, got promoted to Gen2, then died — creating near 1:1 Gen0:Gen2 ratio).
    // Read and written only while holding RecordAccumulator._inFlightBatchLock.
    internal ReadyBatch? InFlightPrev;
    internal ReadyBatch? InFlightNext;
    // Read and written only while holding RecordAccumulator._inFlightBatchLock.
    // Guards against double-remove races.
    internal bool InFlightLinked;
    // True while the path that fails this batch (a purge or the orphan sweep) owns its removal from
    // the in-flight list. Other paths must leave it linked: FlushAsync waits for its delivery handlers.
    // Set before the batch is linked or while holding RecordAccumulator._inFlightBatchLock.
    internal bool InFlightExitClaimed;
    // Position of this batch in the in-flight list's entry order, assigned when it is
    // linked. The list stays sorted by this value, so FlushAsync's checkpoint is reached
    // once the list head is newer than the checkpoint (#3386). Split children inherit
    // their source's value so a flush that covered the source also covers them.
    // Read and written only while holding RecordAccumulator._inFlightBatchLock.
    internal long InFlightEntrySequence;

    private int _pipelineGeneration;

    internal int PipelineGeneration => Volatile.Read(ref _pipelineGeneration);

    internal void EnableDeliveryDiagnostics()
    {
        Volatile.Write(ref _pipelineGeneration, Generation);
    }

    /// <summary>
    /// Lightweight lifecycle trace for diagnosing orphaned batches in Release builds.
    /// Tracks the last few transitions as single-char codes to keep overhead minimal.
    /// Codes: E=EntersPipeline, D=Drained, Q=EnqueuedToBrokerSender, C=Coalesced,
    /// O=CarriedOver, S=Sent, R=ResponseReceived, Y=LoopExitRedelivery,
    /// X=ExitsPipeline, F=Failed
    /// </summary>
    internal string DiagTrace
    {
        get
        {
            int len = Volatile.Read(ref _diagTraceLen);
            if (len <= 0)
            {
                return "";
            }

            int count = Math.Min(len, _diagTrace.Length);
            if (len <= _diagTrace.Length)
            {
                return new string(_diagTrace, 0, count);
            }

            char[] chars = new char[count];
            int start = len - count;
            for (int i = 0; i < count; i++)
            {
                chars[i] = _diagTrace[(start + i) & (DiagTraceCapacity - 1)];
            }

            return new string(chars);
        }
    }
    private const int DiagTraceCapacity = 32; // power of two, so the ring index is a mask
    private readonly char[] _diagTrace = new char[DiagTraceCapacity];
    private int _diagTraceLen;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AppendDiag(char code)
    {
        int idx = Interlocked.Increment(ref _diagTraceLen) - 1;
        _diagTrace[idx & (DiagTraceCapacity - 1)] = code;
    }

    internal ProducerBatchDeliveryDiagnostic CreateDeliveryDiagnostic(
        int expectedGeneration,
        TopicPartition capturedTopicPartition)
    {
        if (!TryAcquireResourcePin(expectedGeneration))
        {
            return CreateStaleDeliveryDiagnostic(capturedTopicPartition, expectedGeneration);
        }

        try
        {
            RecordBatch recordBatch = _recordBatch;
            BatchArena? arena = _arena;
            string trace = DiagTrace;
            int pipelineGeneration = PipelineGeneration;
            bool isPreSerialized = IsPreSerialized;
            bool isSendCompleted = IsSendCompleted;
            bool isDoneTaskCompleted = Volatile.Read(ref _completed) != 0;
            bool isMemoryReleased = MemoryReleased;
            bool isReturnedToPool = IsReturnedToPool;
            bool inFlightLinked = InFlightLinked;

            var diagnostic = new ProducerBatchDeliveryDiagnostic
            {
                Topic = _topicPartition.Topic ?? string.Empty,
                Partition = _topicPartition.Partition,
                RecordCount = _recordCount > 0 ? _recordCount : _completionSourcesCount,
                DataSize = DataSize,
                EncodedSize = EncodedSize,
                ReadyBatchId = RuntimeHelpers.GetHashCode(this),
                RecordBatchId = recordBatch is null ? null : RuntimeHelpers.GetHashCode(recordBatch),
                ArenaId = arena is null ? null : RuntimeHelpers.GetHashCode(arena),
                PipelineGeneration = pipelineGeneration,
                CurrentGeneration = Generation,
                LifecycleState = GetLifecycleState(
                    isReturnedToPool,
                    isSendCompleted,
                    isMemoryReleased,
                    inFlightLinked,
                    isPreSerialized),
                Trace = trace,
                LastTouchedBy = DescribeLastTouchedBy(trace),
                IsStale = false,
                IsPreSerialized = isPreSerialized,
                IsSendCompleted = isSendCompleted,
                IsDoneTaskCompleted = isDoneTaskCompleted,
                IsMemoryReleased = isMemoryReleased,
                IsReturnedToPool = isReturnedToPool,
                InFlightLinked = inFlightLinked
            };

            return IsCurrentIncarnation(expectedGeneration)
                ? diagnostic
                : CreateStaleDeliveryDiagnostic(capturedTopicPartition, expectedGeneration);
        }
        finally
        {
            ReleaseResourcePin();
        }
    }

    private ProducerBatchDeliveryDiagnostic CreateStaleDeliveryDiagnostic(
        TopicPartition capturedTopicPartition,
        int expectedGeneration)
    {
        return new()
        {
            Topic = capturedTopicPartition.Topic ?? string.Empty,
            Partition = capturedTopicPartition.Partition,
            RecordCount = 0,
            DataSize = 0,
            EncodedSize = 0,
            ReadyBatchId = RuntimeHelpers.GetHashCode(this),
            RecordBatchId = null,
            ArenaId = null,
            PipelineGeneration = expectedGeneration,
            CurrentGeneration = Generation,
            LifecycleState = "stale",
            Trace = "",
            LastTouchedBy = "stale",
            IsStale = true,
            IsPreSerialized = false,
            IsSendCompleted = false,
            IsDoneTaskCompleted = false,
            IsMemoryReleased = false,
            IsReturnedToPool = false,
            InFlightLinked = false
        };
    }

    private static string GetLifecycleState(
        bool isReturnedToPool,
        bool isSendCompleted,
        bool isMemoryReleased,
        bool inFlightLinked,
        bool isPreSerialized)
    {
        if (isReturnedToPool)
        {
            return "recycled";
        }

        if (isSendCompleted)
        {
            return "completed-send";
        }

        if (isMemoryReleased)
        {
            return "awaiting-response";
        }

        if (inFlightLinked)
        {
            return isPreSerialized ? "in-flight" : "appended";
        }

        return isPreSerialized ? "serialized" : "appended";
    }

    private static string DescribeLastTouchedBy(string trace)
    {
        if (trace.Length == 0)
        {
            return "none";
        }

        return trace[^1] switch
        {
            'E' => "RecordAccumulator.OnBatchEntersPipeline",
            'D' => "RecordAccumulator.Drain",
            'Q' => "KafkaProducer.SenderLoop.EnqueueBrokerSender",
            'C' => "BrokerSender.CoalesceBatch",
            'O' => "BrokerSender.CarryOver",
            'S' => "BrokerSender.SendLoop",
            'G' => "BrokerSender.GetConnection",
            'W' => "BrokerSender.PendingResponse",
            'P' => "BrokerSender.ProcessFaultedResponse",
            'R' => "BrokerSender.ProcessResponse",
            'H' => "BrokerSender.HandleRetriableBatch",
            'T' => "BrokerSender.HandleTimedOutRequest",
            'Z' => "BrokerSender.SendFailed",
            'Y' => "BrokerSender.LoopExitRedelivery",
            'F' => "BrokerSender.FailAndCleanupBatch",
            'X' => "RecordAccumulator.OnBatchExitsPipeline",
            _ => "unknown"
        };
    }

    /// <summary>
    /// Replaces the record batch with a rewritten one (updated PID/epoch/sequence).
    /// Only called during epoch bump recovery — not in the hot path.
    /// </summary>
    internal void RewriteRecordBatch(RecordBatch newRecordBatch)
    {
        _recordBatch = newRecordBatch;
    }

    internal void SetEncodedSize(int encodedSize)
    {
        EncodedSize = encodedSize;
    }

    /// <summary>
    /// Whether the batch's records have been pre-serialized (and compressed, when
    /// configured). Set after <see cref="RecordAccumulator.PrepareBatchForPublish"/> finishes.
    /// The drain loop skips batches where this is false so the per-broker send loop
    /// only ever handles wire-ready payloads.
    /// Uses Volatile reads for lock-free checking from the sender thread.
    /// </summary>
    internal bool IsPreSerialized
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            return Volatile.Read(ref _preSerialized) != 0;
        }
    }
    private int _preSerialized;

    /// <summary>
    /// Marks pre-serialization as complete. Called by
    /// <see cref="RecordAccumulator.PrepareBatchForPublish"/> after the records are encoded
    /// (and compressed, when configured).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void MarkPreSerialized()
    {
        Volatile.Write(ref _preSerialized, 1);
    }

    /// <summary>
    /// Prepares background pre-serialization of this incarnation; <see cref="StartPreSerialization"/>
    /// queues it once the batch is visible in its partition deque. From here until the work completes,
    /// <see cref="WaitForPreSerializationIfStarted"/> waits for it. The batch is its own thread-pool work
    /// item, so a compressed batch allocates nothing to schedule it and captures no execution context.
    /// </summary>
    /// <param name="accumulator">The accumulator that prepares the batch.</param>
    /// <param name="senderWakeup">
    /// For a batch split for a sender retry, the sender's wakeup; null for a batch that is published
    /// through its partition deque.
    /// </param>
    internal void PreparePreSerialization(RecordAccumulator accumulator, Action? senderWakeup)
    {
        _preSerializationAccumulator = accumulator;
        _preSerializationSenderWakeup = senderWakeup;
        _preSerializationGeneration = Generation;
        Volatile.Write(ref _preSerializationWaiter, null);
        Volatile.Write(ref _preSerializationState, PreSerializationPending);
    }

    internal void ClearUnstartedPreSerialization()
    {
        _preSerializationAccumulator = null;
        _preSerializationSenderWakeup = null;
        Volatile.Write(ref _preSerializationState, PreSerializationNone);

        // After the state write: a waiter that registers after this exchange re-reads None.
        Interlocked.Exchange(ref _preSerializationWaiter, null)?.TrySetResult(true);
    }

    internal void StartPreSerialization()
    {
        if (Volatile.Read(ref _preSerializationState) != PreSerializationPending)
        {
            throw new InvalidOperationException("Pre-serialization was not prepared.");
        }

#if NET
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
#else
        ThreadPool.UnsafeQueueUserWorkItem(
            static state => ((ReadyBatch)state!).ExecutePreSerialization(), this);
#endif
    }

#if NET
    void IThreadPoolWorkItem.Execute()
#else
    private void ExecutePreSerialization()
#endif
    {
        RecordAccumulator accumulator = _preSerializationAccumulator!;
        Action? senderWakeup = _preSerializationSenderWakeup;
        int generation = _preSerializationGeneration;
        _preSerializationAccumulator = null;
        _preSerializationSenderWakeup = null;
        try
        {
            if (senderWakeup is null)
            {
                accumulator.PreSerializeAndPublishBatch(this, generation);
            }
            else
            {
                accumulator.PreSerializeSenderRetryBatch(this, generation, senderWakeup);
            }
        }
        catch (Exception ex)
        {
            // A thread-pool work item must not throw: an escaped exception ends the process.
            // Compression failures are handled inside; this only reports an unexpected one.
            accumulator.ReportPreSerializationWorkFailure(ex);
        }
        finally
        {
            // Claim the waiter slot first, so a waiter that registers later sees the sentinel and
            // spins out the last write instead of blocking on a signal that never comes.
            TaskCompletionSource<bool>? waiter =
                Interlocked.Exchange(ref _preSerializationWaiter, s_preSerializationFinishing);

            // Last touch: a waiting pool return may recycle the batch as soon as it sees this.
            Volatile.Write(ref _preSerializationState, PreSerializationComplete);

            // Never touches the batch; continuations run asynchronously.
            if (waiter is not null && !ReferenceEquals(waiter, s_preSerializationFinishing))
            {
                waiter.TrySetResult(true);
            }
        }
    }

    /// <summary>
    /// Waits for prepared pre-serialization to finish, including work not yet queued. Failure, purge
    /// and pool-return paths only. A prepared batch that is never queued must be released with
    /// <see cref="ClearUnstartedPreSerialization"/>, or this waits forever.
    /// </summary>
    /// <remarks>
    /// Spins briefly first, because the work is usually one batch's compression. A longer wait
    /// blocks on a <see cref="Task"/>, as the per-batch task did before: the runtime reports a
    /// thread-pool thread blocked on a task to the pool, which adds a thread, so the queued work can
    /// run even when every worker is waiting on a batch. Spinning alone would keep them busy.
    /// </remarks>
    internal void WaitForPreSerializationIfStarted()
    {
        if (Volatile.Read(ref _preSerializationState) != PreSerializationPending)
        {
            return;
        }

        SpinWait spinner = default;
        while (!spinner.NextSpinWillYield)
        {
            spinner.SpinOnce();
            if (Volatile.Read(ref _preSerializationState) != PreSerializationPending)
            {
                return;
            }
        }

        WaitForPreSerializationBlocking();
    }

    /// <summary>Whether a waiter is registered for the blocking wait. Tests only.</summary>
    internal bool HasBlockedPreSerializationWaiterForTest =>
        Volatile.Read(ref _preSerializationWaiter) is { } waiter
        && !ReferenceEquals(waiter, s_preSerializationFinishing);

    private void WaitForPreSerializationBlocking()
    {
        // Slow path (failure, purge or pool return racing queued work): allocates one waiter.
        SpinWait spinner = default;
        while (Volatile.Read(ref _preSerializationState) == PreSerializationPending)
        {
            TaskCompletionSource<bool>? waiter = Volatile.Read(ref _preSerializationWaiter);
            if (waiter is null)
            {
                var created = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                waiter = Interlocked.CompareExchange(ref _preSerializationWaiter, created, null) ?? created;
            }

            if (ReferenceEquals(waiter, s_preSerializationFinishing))
            {
                // The work has finished and is writing its completion state.
                spinner.SpinOnce();
                continue;
            }

            // Re-check after registering: the work and ClearUnstartedPreSerialization exchange the
            // slot before (work) or after (clear) leaving Pending, so one of them signals this waiter
            // or this read sees the new state.
            if (Volatile.Read(ref _preSerializationState) != PreSerializationPending)
            {
                return;
            }

            waiter.Task.GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Whether BufferMemory release has been claimed or completed for this batch.
    /// Prevents double-release across send and cleanup paths.
    /// Uses atomic operations because multiple threads may race to release:
    /// BrokerSender send loop, orphan sweep, and forceful disposal.
    /// For observation/diagnostics only. Production cleanup uses
    /// <see cref="RecordAccumulator.ReleaseBatchMemory"/>.
    /// </summary>
    internal bool MemoryReleased => Volatile.Read(ref _memoryReleased) != MemoryReleasePending;
    private int _memoryReleased;

    private const int MemoryReleasePending = 0;
    private const int MemoryReleaseInProgress = 1;
    private const int MemoryReleaseComplete = 2;
    // Bytes released after the TCP write; MaxBufferedRecords slots held until delivery or failure.
    private const int MemoryReleaseBytesOnly = 3;

    /// <summary>
    /// Atomically marks memory as already released. Used by tests and batches whose memory
    /// accounting is intentionally external. Production cleanup uses
    /// <see cref="RecordAccumulator.ReleaseBatchMemory"/> so pool reset waits for release.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TrySetMemoryReleased()
    {
        return Interlocked.CompareExchange(
            ref _memoryReleased,
            MemoryReleaseComplete,
            MemoryReleasePending) == MemoryReleasePending;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryBeginMemoryRelease(out int dataSize, out int recordCount)
    {
        if (Interlocked.CompareExchange(
                ref _memoryReleased,
                MemoryReleaseInProgress,
                MemoryReleasePending) != MemoryReleasePending)
        {
            dataSize = 0;
            recordCount = 0;
            return false;
        }

        dataSize = DataSize;
        // Every record sealed into the batch (or moved into it by a split) holds one
        // MaxBufferedRecords slot, released with the batch's bytes.
        recordCount = _recordCount;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CompleteMemoryRelease()
    {
        Volatile.Write(ref _memoryReleased, MemoryReleaseComplete);
    }

    /// <summary>
    /// Ends a byte-only release begun by <see cref="TryBeginMemoryRelease"/>: the batch's
    /// MaxBufferedRecords slots stay held for <see cref="TryBeginHeldRecordRelease"/>.
    /// </summary>
    internal void CompleteByteReleaseHoldingRecords()
    {
        Volatile.Write(ref _memoryReleased, MemoryReleaseBytesOnly);
    }

    /// <summary>
    /// Claims, exactly once, the record slots that a byte-only release left held. Pool reset
    /// waits for the claim's <see cref="CompleteMemoryRelease"/>, as for a full release.
    /// </summary>
    internal bool TryBeginHeldRecordRelease(out int recordCount)
    {
        if (Interlocked.CompareExchange(
                ref _memoryReleased,
                MemoryReleaseInProgress,
                MemoryReleaseBytesOnly) != MemoryReleaseBytesOnly)
        {
            recordCount = 0;
            return false;
        }

        recordCount = _recordCount;
        return true;
    }

    /// <summary>
    /// True while a release is running or a byte-only release left MaxBufferedRecords slots
    /// held, so a failed <see cref="TryBeginHeldRecordRelease"/> must retry.
    /// </summary>
    internal bool MayStillHoldRecords
    {
        get
        {
            int state = Volatile.Read(ref _memoryReleased);
            return state is MemoryReleaseInProgress or MemoryReleaseBytesOnly;
        }
    }

    internal void WaitForMemoryReleaseIfStarted()
    {
        if (Volatile.Read(ref _memoryReleased) != MemoryReleaseInProgress)
        {
            return;
        }

        var spinWait = new SpinWait();
        while (Volatile.Read(ref _memoryReleased) == MemoryReleaseInProgress)
        {
            spinWait.SpinOnce();
        }
    }

    /// <summary>
    /// When true, this batch is a same-broker retry. The send loop unmutes the partition
    /// when coalescing a retry batch, ensuring it is sent before newer batches for the
    /// same partition. Set by ProcessCompletedResponses, cleared during coalescing or in Reset().
    /// </summary>
    internal bool IsRetry
    {
        get; set;
    }

    /// <summary>
    /// True while this batch owns a crash-recovery mute reference. Kept separate from
    /// <see cref="IsRetry"/> because the reference survives sender-to-sender reroutes and
    /// is released only when the batch reaches a terminal state.
    /// </summary>
    internal bool IsLoopExitRedelivery => Volatile.Read(ref _loopExitRecoveryRegistered) != 0;
    private int _loopExitRecoveryRegistered;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryRegisterLoopExitRecovery()
    {
        return Interlocked.CompareExchange(ref _loopExitRecoveryRegistered, 1, 0) == 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryCompleteLoopExitRecovery()
    {
        return Interlocked.CompareExchange(ref _loopExitRecoveryRegistered, 0, 1) == 1;
    }

    /// <summary>Replacement-sender FIFO position for loop-exit recovery ordering.</summary>
    internal long LoopExitRedeliveryOrder
    {
        get; set;
    }

    /// <summary>
    /// Position in which the owning send loop first took this batch from its channel (0 before
    /// that). A partition's batches arrive in partition order, so this orders its retries: a
    /// retry that fails again must go back ahead of a newer retry that was held in carry-over
    /// meanwhile, not behind it. Written and read by the send loop only.
    /// </summary>
    internal long SenderArrivalOrder
    {
        get; set;
    }

    /// <summary>
    /// Stopwatch timestamp before which this retry batch should not be sent (backoff).
    /// Set by ProcessCompletedResponses when a retriable error occurs. The send loop
    /// skips batches where the backoff hasn't elapsed. 0 means no backoff.
    /// </summary>
    internal long RetryNotBefore
    {
        get; set;
    }

    /// <summary>Number of consecutive failed requests for this batch.</summary>
    internal int RetryFailureCount
    {
        get; set;
    }

    /// <summary>
    /// Number of retries charged against <see cref="ProducerOptions.Retries"/>: failures of a
    /// request that was written to the broker. Written and read by the send loop only.
    /// </summary>
    internal int CountedRetries
    {
        get; set;
    }

    /// <summary>
    /// Stopwatch timestamp when the accumulator batch was created. Used for absolute delivery
    /// deadline computation in ProcessCompletedResponses (prevents infinite retries with relative
    /// deadlines and includes configured linger time).
    /// </summary>
    internal long StopwatchCreatedTicks
    {
        get; private set;
    }

    /// <summary>
    /// Stopwatch timestamp when the accumulator batch was sealed into this ready batch. Producer
    /// queue-latency control starts here so configured linger is not mistaken for admission delay.
    /// </summary>
    internal long StopwatchSealedTicks
    {
        get; private set;
    }

    /// <summary>
    /// Origin for the governed delivery-delay sample: the seal, or the linger deadline when
    /// sealing stalled past it. Configured linger is the caller's chosen batching delay and
    /// must not read as queueing, but a batch held open beyond its linger (admission-flush
    /// stalls, drain starvation) is delay the user pays that seal-to-send alone cannot see.
    /// Fixed at seal time so retries keep their original origin.
    /// </summary>
    internal long GovernedOriginTicks
    {
        get; private set;
    }

    /// <summary>
    /// Age of this ready batch in milliseconds since sealing (or since last reenqueue).
    /// </summary>
    internal int AgeMs => (int)((Stopwatch.GetTimestamp() - _createdTimestamp) * 1000 / Stopwatch.Frequency);
    private long _createdTimestamp;

    /// <summary>
    /// Called when this batch is reenqueued for retry. Resets the age timer
    /// and marks the batch as a retry so Ready() knows to apply backoff.
    /// </summary>
    internal void Reenqueued(long nowMs)
    {
        _createdTimestamp = Stopwatch.GetTimestamp();
        IsRetry = true;
    }

    internal void PreserveDeliveryTimeline(ReadyBatch source)
    {
        StopwatchCreatedTicks = source.StopwatchCreatedTicks;
        StopwatchSealedTicks = source.StopwatchSealedTicks;
        GovernedOriginTicks = source.GovernedOriginTicks;
        // A split child takes its parent's place in the partition's retry order.
        SenderArrivalOrder = source.SenderArrivalOrder;
        // The records keep the retries they already used, like their delivery deadline.
        CountedRetries = source.CountedRetries;
        _createdTimestamp = Stopwatch.GetTimestamp();
    }

    // DoneTask is observed only by diagnostics/tests; producer flushing uses the accumulator's
    // in-flight counter. Allocate its source lazily so the hot path remains allocation-free.
    // A Task is deliberately used instead of a resettable IValueTaskSource: ReadyBatch can be
    // returned to its pool before an asynchronous continuation consumes the prior result.
    private sealed class DoneTaskState(int generation)
    {
        public int Generation
        {
            get;
        } = generation;
        public TaskCompletionSource<bool> Source
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // SpinLock is a mutable struct: a readonly field would make Enter/Exit run on defensive copies.
#pragma warning disable IDE0044
    private SpinLock _doneTaskObserverLock = new(enableThreadOwnerTracking: false);
#pragma warning restore IDE0044
    private List<DoneTaskState>? _doneTaskObservers;
    private int _doneTaskObserverCount;
    private long _lastDoneTaskCompletion;
    internal Action? AfterDoneTaskObserverIntentPublishedForTest;
    internal Action? AfterDoneTaskObserverRegisteredForTest;

    private const int CompletionSucceeded = 1;
    private const int CompletionFailed = 2;

    private int _cleanedUp; // 0 = not cleaned, 1 = cleaned (prevents double-cleanup in Cleanup())
    private const int ResourceCleanupPending = 0;
    private const int ResourceCleanupInProgress = 1;
    private const int ResourceCleanupComplete = 2;

    private int _resourcesCleanedUp;
    private int _activeResourcePins; // readers holding RecordBatch/arena stable during serialization
    private int _completed; // 0 = pending, 1 = success, 2 = failure
    private int _sendCompleted; // 0 = not done, 1 = done (prevents concurrent CompleteSend/Fail)
    private int _terminalBookkeepingCompleted = 1; // generation-safe terminal owner finished post-Fail cleanup
    internal int _returnedToPool; // 0 = not returned, 1 = returned (prevents double pool return)
    private int _generation; // Incremented on each Initialize() — detects batch object recycling
    private const int PreSerializationNone = 0;
    private const int PreSerializationPending = 1; // prepared, queued or running
    private const int PreSerializationComplete = 2;
    private int _preSerializationState;
    private int _preSerializationGeneration;
    private RecordAccumulator? _preSerializationAccumulator;
    private Action? _preSerializationSenderWakeup;
    private TaskCompletionSource<bool>? _preSerializationWaiter; // slow-path waiter, or the sentinel below
    private static readonly TaskCompletionSource<bool> s_preSerializationFinishing = new();

    /// <summary>
    /// True when this batch has been returned to the pool. The authoritative signal for
    /// "batch is no longer live" — set atomically by ReturnReadyBatch before Reset() runs.
    /// </summary>
    internal bool IsReturnedToPool => Volatile.Read(ref _returnedToPool) != 0;

    internal bool IsSendCompleted => Volatile.Read(ref _sendCompleted) != 0;

    /// <summary>
    /// Monotonically increasing counter, incremented on each Initialize(). Used to detect
    /// batch object recycling: if a PendingResponse holds a reference to a batch and the
    /// batch's generation doesn't match the expected value, the batch was recycled
    /// (Reset + re-Initialize with a different topic) while the PendingResponse was in flight.
    /// </summary>
    internal int Generation => Volatile.Read(ref _generation);

    /// <summary>
    /// Returns true if this batch is still the live incarnation the caller captured
    /// <paramref name="expectedGeneration"/> from. Unlike <see cref="IsReturnedToPool"/>
    /// alone — whose flag is reset when the object is re-rented, making a recycled batch
    /// indistinguishable from a live one — this also compares the generation stamp, which
    /// only ever moves forward.
    /// </summary>
    /// <remarks>
    /// Read order matters and must not be changed: <see cref="IsReturnedToPool"/> is read
    /// before <see cref="Generation"/>. Initialize() increments the generation before it
    /// clears <c>_returnedToPool</c>, so a reader that observes the cleared flag is
    /// guaranteed to observe the new generation and fail the comparison. Reading in the
    /// opposite order reintroduces the window where both checks pass on a recycled batch.
    /// </remarks>
    internal bool IsCurrentIncarnation(int expectedGeneration)
    {
        return !IsReturnedToPool && Generation == expectedGeneration;
    }

    internal bool TryAcquireResourcePin(int expectedGeneration)
    {
        while (true)
        {
            if (!IsCurrentIncarnation(expectedGeneration) || Volatile.Read(ref _cleanedUp) != 0)
            {
                return false;
            }

            int current = Volatile.Read(ref _activeResourcePins);
            if (Interlocked.CompareExchange(ref _activeResourcePins, current + 1, current) == current)
            {
                if (IsCurrentIncarnation(expectedGeneration) && Volatile.Read(ref _cleanedUp) == 0)
                {
                    return true;
                }

                ReleaseResourcePin();
                return false;
            }
        }
    }

    /// <summary>
    /// Pins a terminal batch whose payload cleanup has started. This is reserved for the
    /// cold owner-cleanup path; normal serialization pins must continue rejecting cleaned batches.
    /// </summary>
    internal bool TryAcquireCleanupPin(int expectedGeneration)
    {
        while (true)
        {
            if (!IsCurrentIncarnation(expectedGeneration))
            {
                return false;
            }

            int current = Volatile.Read(ref _activeResourcePins);
            if (Interlocked.CompareExchange(ref _activeResourcePins, current + 1, current) == current)
            {
                if (IsCurrentIncarnation(expectedGeneration))
                {
                    return true;
                }

                ReleaseResourcePin();
                return false;
            }
        }
    }

    internal void ReleaseResourcePin()
    {
        int remaining = Interlocked.Decrement(ref _activeResourcePins);
        Debug.Assert(remaining >= 0, "ReadyBatch resource pin count went negative");
        if (remaining == 0 && Volatile.Read(ref _cleanedUp) != 0)
        {
            TryCleanupResources();
        }
    }

    internal void WaitForResourcePins()
    {
        if (Volatile.Read(ref _activeResourcePins) == 0)
        {
            return;
        }

        var sw = new SpinWait();
        do
        {
            sw.SpinOnce();
        }
        while (Volatile.Read(ref _activeResourcePins) != 0);
    }

    /// <summary>
    /// Creates an uninitialized ReadyBatch. Call Initialize() before use.
    /// </summary>
    public ReadyBatch()
    {
        // Default constructor for pooling - Initialize() must be called before use
    }

    /// <summary>
    /// Creates a pooled batch that reports its failures to the accumulator that owns it (see
    /// <see cref="RecordAccumulator.OnTransactionalBatchFailed"/>). The owner is fixed for the
    /// object's lifetime, so reuse writes nothing on the append or send path.
    /// </summary>
    internal ReadyBatch(RecordAccumulator failureObserver)
    {
        _failureObserver = failureObserver;
    }

    private readonly RecordAccumulator? _failureObserver;

    /// <summary>
    /// Initializes the batch with data. Must be called after Rent() from pool.
    /// </summary>
    public void Initialize(
        TopicPartition topicPartition,
        RecordBatch recordBatch,
        PooledValueTaskSource<RecordMetadata>[]? completionSourcesArray,
        int completionSourcesCount,
        int recordCount,
        int dataSize,
        BatchArena? arena = null,
        DeliveryCallback[]? callbacks = null,
        int callbackCount = 0,
        BatchArrayReuseQueue? arrayReuseQueue = null,
        long createdStopwatchTimestamp = 0,
        long lingerTicks = 0,
        IncrementalBatchBuffer? incrementalBuffer = null,
        int completionSourceDenseCount = -1,
        int[]? completionSourceIndexes = null,
        int callbackDenseCount = -1,
        int[]? callbackIndexes = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(recordCount, completionSourcesCount);
        ArgumentOutOfRangeException.ThrowIfLessThan(recordCount, callbackCount);

        // The generation increment must happen BEFORE the lifecycle flags are cleared.
        // Stale-reference holders validate liveness by reading _returnedToPool first and
        // _generation second (see IsCurrentIncarnation). With the increment ordered first,
        // a stale holder that observes _returnedToPool == 0 (this re-initialization already
        // cleared it) is guaranteed to also observe the new generation and bail on the
        // mismatch. With the old order (flags first), a holder could see _returnedToPool == 0
        // while still reading its own stale generation — passing both checks and acting on
        // a batch now owned by someone else.
        Interlocked.Increment(ref _generation);

        // Reset lifecycle flags at the START of a new lifecycle (not in Reset()).
        // This ensures stale references from a previous lifecycle see _cleanedUp=1
        // and return early from CompleteSend/Fail, preventing pool corruption.
        // _memoryReleased follows the same pattern: stale references seeing a nonzero state
        // will skip the release, which is the safe/defensive behavior.
        //
        // These are plain writes. A recycled batch still has _returnedToPool == 1 here, so it
        // is not live (a new batch is not shared yet), and the release write that clears it at
        // the end of this method publishes every reset and field below to any thread that reads
        // the cleared flag (IsCurrentIncarnation reads it with acquire semantics first). The
        // generation increment above stays a full fence so it is visible before any of these
        // writes.
        _cleanedUp = 0;
        _resourcesCleanedUp = ResourceCleanupPending;
        _activeResourcePins = 0;
        _completed = 0;
        _sendCompleted = 0;
        _terminalBookkeepingCompleted = 1;
        _memoryReleased = 0;
        _preSerialized = 0;
        _preSerializationAccumulator = null;
        _preSerializationSenderWakeup = null;
        Volatile.Write(ref _preSerializationWaiter, null);
        Volatile.Write(ref _preSerializationState, PreSerializationNone);

        _topicPartition = topicPartition;
        _recordBatch = recordBatch;
        _completionSourcesArray = completionSourcesArray;
        _completionSourcesCount = completionSourcesCount;
        _completionSourceDenseCount = completionSourceDenseCount >= 0
            ? completionSourceDenseCount
            : completionSourcesCount;
        _completionSourceIndexes = completionSourceIndexes;
        // Captured at seal time because the RecordBatch's record list may be recycled or
        // never materialized by the time a (possibly stale) Fail needs the count.
        _recordCount = recordCount;
        DataSize = dataSize;
        EncodedSize = dataSize;
        UnackedBudget = null;
        UnackedReservedBytes = 0;
        AdmissionGeneration = 0;
        UnackedBudgetPipelineTracked = 0;
        _arena = arena;
        _arenaChargeOwner = null;
        _arenaChargeBudget = null;
        _arenaLiveBytes = 0;
        _arenaChargedBytes = 0;
        _incrementalBuffer = incrementalBuffer;
        _callbacks = callbacks;
        _callbackCount = callbackCount;
        _callbackDenseCount = callbackDenseCount >= 0 ? callbackDenseCount : callbackCount;
        _callbackIndexes = callbackIndexes;
        _arrayReuseQueue = arrayReuseQueue;
        StopwatchSealedTicks = Stopwatch.GetTimestamp();
        StopwatchCreatedTicks = createdStopwatchTimestamp > 0
            ? createdStopwatchTimestamp
            : StopwatchSealedTicks;
        GovernedOriginTicks = Math.Min(
            StopwatchSealedTicks,
            StopwatchCreatedTicks + lingerTicks);
        _createdTimestamp = StopwatchSealedTicks;
        IsSplitBatch = false;
        MaxRecordSize = 0;
        ObservedCompressionRatio = 1.0;

        // Must stay last: the release write publishes the new generation, the reset flags and
        // every field above before a stale holder can observe the batch as live again.
        Volatile.Write(ref _returnedToPool, 0);
    }

    /// <summary>
    /// Resets the batch for reuse. Called by ReadyBatchPool.Return().
    /// </summary>
    public void Reset()
    {
        // SAFETY NET: If CompleteSend/Fail wasn't called (_cleanedUp still 0), resolve
        // orphaned completion sources and return pooled arrays before the batch goes back
        // to the pool. Without this, ProduceAsync callers hang forever on unresolved sources.
        // WaitForCleanupIfStarted in ReturnReadyBatch handles the race where CompleteSend/Fail
        // has started but Cleanup hasn't finished. If we reach here, neither was ever called.
        if (Volatile.Read(ref _cleanedUp) == 0)
        {
            ProducerDebugCounters.RecordBatchFailed();
            int failedCount = 0;
            if (_completionSourcesCount > 0 && _completionSourcesArray is not null)
            {
                var orphanedException = new InvalidOperationException(
                    $"Batch recycled without completing delivery — this indicates a bug in the producer pipeline " +
                    $"(tp={_topicPartition}, sendCompleted={Volatile.Read(ref _sendCompleted)}, " +
                    $"completed={Volatile.Read(ref _completed)}, trace={DiagTrace})");
                for (int deliveryIndex = 0; deliveryIndex < _completionSourcesCount; deliveryIndex++)
                {
                    int recordIndex = GetCompletionSourceRecordIndex(deliveryIndex);
                    if (_completionSourcesArray[recordIndex] is { } source
                        && PooledCompletionSource.TrySetException(source, orphanedException))
                    {
                        failedCount++;
                    }
                }
            }

            ProducerDebugCounters.RecordCompletionSourceFailed(failedCount);
            CompleteDoneTask(succeeded: false);

            // Cleanup() is idempotent (uses Interlocked.Exchange), so double-call is safe.
            Cleanup();
        }

        WaitForCleanupIfStarted();

        // Clear all references to allow GC
        _topicPartition = default;
        _recordBatch = null!;
        _completionSourcesArray = null;
        _completionSourcesCount = 0;
        _completionSourceDenseCount = 0;
        _completionSourceIndexes = null;
        DataSize = 0;
        EncodedSize = 0;
        _arena = null;
        _incrementalBuffer = null;
        _callbacks = null;
        _callbackCount = 0;
        _callbackDenseCount = 0;
        _callbackIndexes = null;
        _arrayReuseQueue = null;
        InflightEntry = null;
        BrokerUnackedByteBudget? orphanedBudget = Interlocked.Exchange(ref UnackedBudget, null);
        if (orphanedBudget is not null
            && Interlocked.Exchange(ref UnackedBudgetPipelineTracked, 0) != 0)
        {
            orphanedBudget.RecordPipelineBatchExited();
        }

        orphanedBudget?.Release(UnackedReservedBytes);
        UnackedReservedBytes = 0;
        AdmissionGeneration = 0;
        InFlightPrev = null;
        InFlightNext = null;
        InFlightLinked = false;
        InFlightExitClaimed = false;
        IsFailingAfterQueueRemoval = false;
        BrokerRejectionGeneration = _generation;
        AwaitingResponse = false;
        // NOTE: _memoryReleased is NOT reset here — it stays complete while in pool,
        // so stale references calling TrySetMemoryReleased() return false (safe no-op).
        // Cleared in Initialize() at the start of the next lifecycle.
        IsRetry = false;
        Volatile.Write(ref _loopExitRecoveryRegistered, 0);
        LoopExitRedeliveryOrder = 0;
        SenderArrivalOrder = 0;
        RetryNotBefore = 0;
        RetryFailureCount = 0;
        CountedRetries = 0;
        IsSplitBatch = false;
        MaxRecordSize = 0;
        ObservedCompressionRatio = 1.0;
        _diagTraceLen = 0;

        // NOTE: _cleanedUp, _completed, and _sendCompleted are NOT reset here. They stay
        // nonzero (armed) while the batch is in the pool, so stale references from a
        // previous lifecycle calling CompleteSend/Fail will hit the guard and return early.
        // These flags are reset in Initialize() when the batch starts a new lifecycle.
        // Captured DoneTask instances retain their own TaskCompletionSource after pool return.
    }

    /// <summary>
    /// Marks batch as "ready" (processed by completion loop).
    /// Called by RecordAccumulator.CompletionLoopAsync or unified SenderLoopAsync.
    /// This unblocks FlushAsync for fire-and-forget scenarios.
    /// For unit tests without a sender loop, this is the final completion.
    /// </summary>
    public void CompleteDelivery()
    {
        CompleteDoneTask(succeeded: true);
    }

    /// <summary>
    /// Marks batch as successfully sent to Kafka.
    /// Called by KafkaProducer.SenderLoopAsync after network send.
    /// This completes per-message ProduceAsync operations with success metadata.
    /// Also invokes any registered callbacks inline (no ThreadPool scheduling).
    /// </summary>
    /// <param name="baseOffset">Offset of the first record, or -1 when the broker returned none.</param>
    /// <param name="timestamp">
    /// The broker's append time on a LogAppendTime topic. Null reports each record's own timestamp.
    /// </param>
    public void CompleteSend(long baseOffset, DateTimeOffset? timestamp)
    {
        TryCompleteSend(baseOffset, timestamp, recordTimestamps: default);
    }

    /// <summary>
    /// <see cref="CompleteSend"/>, which first copies the Kafka timestamp of each record to
    /// <paramref name="recordTimestamps"/>, which is empty or has one slot per record. Returns false,
    /// with nothing copied, when another path (a purge, for example) completed the batch first: its
    /// records can then already be released.
    /// </summary>
    internal bool TryCompleteSend(long baseOffset, DateTimeOffset? timestamp, Span<long> recordTimestamps)
    {
        // Atomic entry guard: only one thread can execute CompleteSend/Fail.
        // Separate from _cleanedUp so Cleanup() in the finally block still runs.
        if (Interlocked.Exchange(ref _sendCompleted, 1) != 0)
        {
            return false;
        }

        try
        {
            if (!recordTimestamps.IsEmpty)
            {
                _recordBatch.CopyRecordTimestamps(recordTimestamps);
            }

            ProducerDebugCounters.RecordBatchSentSuccessfully();

            // Counted exactly once here — see DekafMetrics.RecordBatchDelivered.
            Diagnostics.DekafMetrics.RecordBatchDelivered(_topicPartition.Topic, _recordCount, EncodedSize, _failureObserver);

            // Records of a batch nearly always share one millisecond timestamp, so the last
            // conversion is reused for the next record with the same timestamp.
            var timestampCache = new MetadataTimestampCache(timestamp);

            // Complete per-message completion sources with metadata
            if (_completionSourcesCount > 0 && _completionSourcesArray is not null)
            {
#if DEBUG
                int completedCount = 0;
#endif
                for (int deliveryIndex = 0; deliveryIndex < _completionSourcesCount; deliveryIndex++)
                {
                    int recordIndex = GetCompletionSourceRecordIndex(deliveryIndex);
                    PooledValueTaskSource<RecordMetadata> source = _completionSourcesArray[recordIndex];
                    if (source is not null && PooledCompletionSource.TrySetResult(source, new RecordMetadata
                    {
                        Topic = _topicPartition.Topic,
                        Partition = _topicPartition.Partition,
                        Offset = GetRecordOffset(baseOffset, recordIndex),
                        Timestamp = timestampCache.Get(source.RecordTimestampMs)
                    }))
                    {
#if DEBUG
                        completedCount++;
#endif
                    }
                }
#if DEBUG
                ProducerDebugCounters.RecordCompletionSourceCompleted(completedCount);
#endif
            }

            // Invoke callbacks inline - NO ThreadPool scheduling for zero-allocation
            // Callbacks are invoked on the sender thread, so they must be non-blocking
            if (_callbackCount > 0 && _callbacks is not null)
            {
                for (int deliveryIndex = 0; deliveryIndex < _callbackCount; deliveryIndex++)
                {
                    int recordIndex = GetCallbackRecordIndex(deliveryIndex);
                    (Action<RecordMetadata, Exception?>? callback, long timestampMs) = _callbacks[recordIndex];
                    if (callback is not null)
                    {
                        try
                        {
                            ProducerCallbackContext.Invoke(
                                callback,
                                new RecordMetadata
                                {
                                    Topic = _topicPartition.Topic,
                                    Partition = _topicPartition.Partition,
                                    Offset = GetRecordOffset(baseOffset, recordIndex),
                                    Timestamp = timestampCache.Get(timestampMs)
                                },
                                null);
                        }
                        catch
                        {
                            // Swallow callback exceptions - don't crash sender loop
                            // User callbacks are responsible for their own error handling
                        }

                        _callbacks[recordIndex] = default; // Clear for pool reuse
                    }
                }
            }

            // Signal batch is done (successfully) if not already signaled by CompleteDelivery
            CompleteDoneTask(succeeded: true);
        }
        finally
        {
            Cleanup();
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long GetRecordOffset(long baseOffset, int recordIndex)
    {
        return baseOffset < 0 ? -1 : baseOffset + recordIndex;
    }

    /// <summary>
    /// Converts record timestamps for <see cref="RecordMetadata.Timestamp"/>, reusing the previous
    /// conversion while the timestamp repeats. A log append time, when given, replaces every one.
    /// </summary>
    private struct MetadataTimestampCache
    {
        private readonly DateTimeOffset? _logAppendTime;
        private long _lastTimestampMs;
        private DateTimeOffset _lastTimestamp;
        private bool _hasLast;

        public MetadataTimestampCache(DateTimeOffset? logAppendTime)
        {
            _logAppendTime = logAppendTime;
            _lastTimestampMs = 0;
            _lastTimestamp = default;
            _hasLast = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public DateTimeOffset Get(long timestampMs)
        {
            if (_logAppendTime is { } logAppendTime)
            {
                return logAppendTime;
            }

            if (!_hasLast || timestampMs != _lastTimestampMs)
            {
                _lastTimestamp = ToMetadataTimestamp(timestampMs);
                _lastTimestampMs = timestampMs;
                _hasLast = true;
            }

            return _lastTimestamp;
        }
    }

    /// <summary>
    /// Converts a Kafka timestamp for <see cref="RecordMetadata.Timestamp"/>. A Kafka timestamp can be
    /// outside the <see cref="DateTimeOffset"/> range; it is clamped, because throwing here would leave
    /// the remaining records of an acknowledged batch incomplete.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static DateTimeOffset ToMetadataTimestamp(long timestampMs)
    {
        const long MinTimestampMs = -62_135_596_800_000; // 0001-01-01T00:00:00.000Z
        const long MaxTimestampMs = 253_402_300_799_999; // 9999-12-31T23:59:59.999Z
        return DateTimeOffset.FromUnixTimeMilliseconds(
            Math.Min(Math.Max(timestampMs, MinTimestampMs), MaxTimestampMs));
    }

    /// <summary>
    /// Marks batch as failed with an exception.
    /// Called when batch cannot be sent (disposal, errors, etc).
    /// Per-message completion sources receive the exception for ProduceAsync callers.
    /// Callbacks receive the exception as the second parameter.
    /// DoneTask completes with false (no exception) to avoid UnobservedTaskException.
    /// </summary>
    public void Fail(Exception exception)
    {
        TryFail(exception);
    }

    /// <summary>
    /// Fails the batch and returns the exception its records were failed with: the failure
    /// observer (<see cref="RecordAccumulator.ReportBatchFailure"/>) may replace the one passed in.
    /// Returns null when another path completed the batch first; that path reports the records.
    /// Error paths only.
    /// </summary>
    internal Exception? TryFail(Exception exception)
    {
        return FailCore(exception, waitForPreSerialization: true);
    }

    /// <summary><see cref="TryFail"/>, for the pre-serialization worker itself.</summary>
    internal Exception? FailFromPreSerialization(Exception exception)
    {
        return FailCore(exception, waitForPreSerialization: false);
    }

    /// <summary>
    /// Claims terminal completion for the expected incarnation while its caller holds a
    /// resource pin. Pool return waits for pins before evaluating cleanup state, so a
    /// successful claim may safely finish after releasing the pin. The accumulator claims a batch
    /// linked in its in-flight list under that list's lock instead: no path returns a linked batch.
    /// </summary>
    internal bool TryClaimSendCompletion(int expectedGeneration)
    {
        if (!IsCurrentIncarnation(expectedGeneration)
            || Interlocked.CompareExchange(ref _sendCompleted, 1, 0) != 0)
        {
            return false;
        }

        // Caller holds a resource pin. Any racing pool return must wait for that pin,
        // then for this flag, before Reset can recycle fields used by post-Fail cleanup.
        Volatile.Write(ref _terminalBookkeepingCompleted, 0);
        return true;
    }

    /// <summary>
    /// Ends the rejected source batch after its delivery work has moved to split children.
    /// No record future or callback is completed here.
    /// </summary>
    internal bool TryAbandonForSplit(int expectedGeneration)
    {
        if (!TryAcquireResourcePin(expectedGeneration))
        {
            return false;
        }

        try
        {
            if (Interlocked.CompareExchange(ref _sendCompleted, 1, 0) != 0)
            {
                return false;
            }

            CompleteDoneTask(succeeded: true);
            Cleanup();
            return true;
        }
        finally
        {
            ReleaseResourcePin();
        }
    }

    internal void CompleteTerminalBookkeeping()
    {
        Volatile.Write(ref _terminalBookkeepingCompleted, 1);
    }

    internal void WaitForTerminalBookkeeping()
    {
        if (Volatile.Read(ref _terminalBookkeepingCompleted) != 0)
        {
            return;
        }

        var sw = new SpinWait();
        do
        {
            sw.SpinOnce();
        }
        while (Volatile.Read(ref _terminalBookkeepingCompleted) == 0);
    }

    /// <summary>
    /// Fails a batch whose completion the caller claimed (<see cref="TryClaimSendCompletion"/>) and
    /// returns the exception its records were failed with (see <see cref="TryFail"/>).
    /// </summary>
    internal Exception FailAfterSendCompletionClaimed(Exception exception)
    {
        return CompleteFailure(exception, waitForPreSerialization: true);
    }

    private Exception? FailCore(Exception exception, bool waitForPreSerialization)
    {
        // Atomic entry guard: only one thread can execute Fail/CompleteSend.
        // Separate from _cleanedUp so Cleanup() in the finally block still runs.
        return Interlocked.Exchange(ref _sendCompleted, 1) != 0
            ? null
            : CompleteFailure(exception, waitForPreSerialization);
    }

    private Exception CompleteFailure(Exception exception, bool waitForPreSerialization)
    {
        if (waitForPreSerialization)
        {
            WaitForPreSerializationIfStarted();
        }

        // Before any record completes: a caller that observes the failure must already see the
        // transaction state it causes. Failure path only; reports its own errors.
        if (_failureObserver is { } failureObserver)
        {
            exception = failureObserver.ReportBatchFailure(this, exception);
        }

        try
        {
            ProducerDebugCounters.RecordBatchFailed();

            if (BrokerRejectionGeneration == Generation)
            {
                Diagnostics.DekafMetrics.RecordRejectedMessages(_topicPartition.Topic, _recordCount);
            }

            // Records without a completion source (fire-and-forget and callback appends) have
            // no awaiter that will observe this failure, so count them here — otherwise
            // dekaf.producer.send.errors never reflects fire-and-forget delivery failures.
            // ProduceAsync records are excluded: each awaiter increments the counter itself.
            int unobservedRecords = _recordCount - _completionSourcesCount;
            Diagnostics.DekafMetrics.RecordUnobservedProduceErrors(_topicPartition.Topic, unobservedRecords);

            // Fail per-message completion sources - these throw for ProduceAsync callers
            if (_completionSourcesCount > 0 && _completionSourcesArray is not null)
            {
#if DEBUG
                int failedCount = 0;
#endif
                for (int deliveryIndex = 0; deliveryIndex < _completionSourcesCount; deliveryIndex++)
                {
                    int recordIndex = GetCompletionSourceRecordIndex(deliveryIndex);
                    PooledValueTaskSource<RecordMetadata> source = _completionSourcesArray[recordIndex];
                    if (source is not null && PooledCompletionSource.TrySetException(source, exception))
                    {
#if DEBUG
                        failedCount++;
#endif
                    }
                }
#if DEBUG
                ProducerDebugCounters.RecordCompletionSourceFailed(failedCount);
#endif
            }

            // Invoke callbacks with exception - NO ThreadPool scheduling
            if (_callbackCount > 0 && _callbacks is not null)
            {
                for (int deliveryIndex = 0; deliveryIndex < _callbackCount; deliveryIndex++)
                {
                    int recordIndex = GetCallbackRecordIndex(deliveryIndex);
                    Action<RecordMetadata, Exception?>? callback = _callbacks[recordIndex].Handler;
                    if (callback is not null)
                    {
                        try
                        {
                            ProducerCallbackContext.Invoke(callback, default, exception);
                        }
                        catch
                        {
                            // Swallow callback exceptions - don't crash during failure handling
                        }

                        _callbacks[recordIndex] = default; // Clear for pool reuse
                    }
                }
            }

            // Signal batch is done (failed) - NO EXCEPTION to avoid UnobservedTaskException
            // For fire-and-forget, no one awaits this, so exception would go unobserved
            // For FlushAsync, it just needs to know "done", not success/failure details
            CompleteDoneTask(succeeded: false);
        }
        finally
        {
            Cleanup();
        }

        return exception;
    }

    private void CompleteDoneTask(bool succeeded)
    {
        int generation = Generation;
        int completion = succeeded ? CompletionSucceeded : CompletionFailed;
        if (Interlocked.CompareExchange(ref _completed, completion, 0) != 0)
        {
            return;
        }

        if (Volatile.Read(ref _doneTaskObserverCount) == 0)
        {
            Volatile.Write(ref _lastDoneTaskCompletion, PackDoneTaskCompletion(generation, completion));

            // Close the race with a registration that published its intent after the first
            // count read. It will either consume the packed result under the observer lock,
            // or this thread will acquire that lock and deliver the result directly.
            if (Volatile.Read(ref _doneTaskObserverCount) == 0)
            {
                return;
            }
        }

        CompleteDoneTaskObservers(generation, completion, succeeded);
    }

    private DoneTaskState RegisterDoneTaskObserver(out bool? completedResult)
    {
        completedResult = null;
        bool lockTaken = false;
        bool observerCountIncremented = false;
        try
        {
            _doneTaskObserverLock.Enter(ref lockTaken);

            // Publish intent while holding the same lock used by observed completions. Once
            // the count is visible, the current lifecycle cannot complete and recycle before
            // its generation is captured and registered below.
            Interlocked.Increment(ref _doneTaskObserverCount);
            observerCountIncremented = true;
            AfterDoneTaskObserverIntentPublishedForTest?.Invoke();

            var state = new DoneTaskState(Generation);
            (_doneTaskObservers ??= new List<DoneTaskState>(1)).Add(state);

            // A completion that observed zero registrations publishes its result before
            // checking the count again. Consume that hand-off before releasing the lock so a
            // later lifecycle cannot overwrite it first.
            if (TryGetDoneTaskCompletion(state.Generation, out bool succeeded))
            {
                _doneTaskObservers.Remove(state);
                Interlocked.Decrement(ref _doneTaskObserverCount);
                observerCountIncremented = false;
                completedResult = succeeded;
            }

            return state;
        }
        catch
        {
            if (observerCountIncremented)
            {
                Interlocked.Decrement(ref _doneTaskObserverCount);
            }

            throw;
        }
        finally
        {
            if (lockTaken)
            {
                _doneTaskObserverLock.Exit();
            }
        }
    }

    private void CompleteDoneTaskObservers(int generation, int completion, bool succeeded)
    {
        bool lockTaken = false;
        try
        {
            _doneTaskObserverLock.Enter(ref lockTaken);
            Volatile.Write(ref _lastDoneTaskCompletion, PackDoneTaskCompletion(generation, completion));

            if (_doneTaskObservers is null)
            {
                return;
            }

            for (int i = _doneTaskObservers.Count - 1; i >= 0; i--)
            {
                DoneTaskState state = _doneTaskObservers[i];
                if (state.Generation != generation)
                {
                    continue;
                }

                _doneTaskObservers.RemoveAt(i);
                Interlocked.Decrement(ref _doneTaskObserverCount);
                state.Source.TrySetResult(succeeded);
            }
        }
        finally
        {
            if (lockTaken)
            {
                _doneTaskObserverLock.Exit();
            }
        }
    }

    private bool TryGetDoneTaskCompletion(int generation, out bool succeeded)
    {
        long packedCompletion = Volatile.Read(ref _lastDoneTaskCompletion);
        int result = unchecked((int)packedCompletion);
        if (result != 0 && unchecked((int)(packedCompletion >> 32)) == generation)
        {
            succeeded = result == CompletionSucceeded;
            return true;
        }

        succeeded = false;
        return false;
    }

    private static long PackDoneTaskCompletion(int generation, int completion)
    {
        return ((long)generation << 32) | (uint)completion;
    }

    /// <summary>
    /// If CompleteSend/Fail has been called but Cleanup hasn't finished yet, spin-waits
    /// for the winning thread to complete. Returns immediately if no send completion has
    /// started (_sendCompleted == 0) — the safety net in Reset() handles that case.
    /// </summary>
    /// <remarks>
    /// Prevents a race where ForceFailAllInFlightBatches loses the _sendCompleted CAS
    /// (because BrokerSender's CompleteSend won it), then immediately returns the batch
    /// to pool via ReturnReadyBatch — before CompleteSend reaches its finally { Cleanup() }.
    /// Reset() would see _cleanedUp == 0 and fire the safety net, corrupting completion
    /// sources that CompleteSend is still iterating. If cleanup is deferred behind active
    /// resource pins, also waits until the final pin returns the arena and RecordBatch to pools.
    /// </remarks>
    internal void WaitForCleanupIfStarted()
    {
        if (Volatile.Read(ref _cleanedUp) == 0 && Volatile.Read(ref _sendCompleted) != 0)
        {
            var sw = new SpinWait();
            do
            {
                sw.SpinOnce();
            }
            while (Volatile.Read(ref _cleanedUp) == 0);
        }

        if (Volatile.Read(ref _cleanedUp) != 0
            && Volatile.Read(ref _resourcesCleanedUp) != ResourceCleanupComplete)
        {
            // Reset must wait for deferred resource cleanup; otherwise it can recycle fields
            // while the last serialization pin is still returning the old RecordBatch/arena.
            var sw = new SpinWait();
            do
            {
                sw.SpinOnce();
            }
            while (Volatile.Read(ref _resourcesCleanedUp) != ResourceCleanupComplete);
        }
    }

    /// <summary>Arena bytes this batch counts as live (0 when it carries no charge).</summary>
    internal int ArenaCapacityForTest => _arenaLiveBytes;

    /// <summary>
    /// Takes over a sealing PartitionBatch's live-arena accounting. Called once per batch,
    /// after <see cref="Initialize"/>.
    /// </summary>
    internal void SetArenaCharge(RecordAccumulator owner, LiveArenaBudget budget, int liveBytes, int chargedBytes)
    {
        _arenaChargeOwner = owner;
        _arenaChargeBudget = budget;
        _arenaLiveBytes = liveBytes;
        _arenaChargedBytes = chargedBytes;
    }

    private void Cleanup()
    {
        // Guard against double-cleanup request. Actual pooled-resource return may be
        // deferred until active serialization pins release.
        if (Interlocked.Exchange(ref _cleanedUp, 1) != 0)
        {
            return;
        }

        TryCleanupResources();
    }

    private void TryCleanupResources()
    {
        if (Volatile.Read(ref _activeResourcePins) != 0)
        {
            return;
        }

        if (Interlocked.CompareExchange(
                ref _resourcesCleanedUp,
                ResourceCleanupInProgress,
                ResourceCleanupPending) != ResourceCleanupPending)
        {
            return;
        }

        PooledValueTaskSource<RecordMetadata>[]? completionSourcesArray = _completionSourcesArray;
        int[]? completionSourceIndexes = _completionSourceIndexes;
        BatchArrayReuseQueue? arrayReuseQueue = _arrayReuseQueue;
        BatchArena? arena = _arena;
        IncrementalBatchBuffer? incrementalBuffer = _incrementalBuffer;
        DeliveryCallback[]? callbacks = _callbacks;
        int[]? callbackIndexes = _callbackIndexes;
        RecordBatch recordBatch = _recordBatch;
        RecordAccumulator? arenaChargeOwner = _arenaChargeOwner;
        LiveArenaBudget? arenaChargeBudget = _arenaChargeBudget;
        int arenaLiveBytes = _arenaLiveBytes;
        int arenaChargedBytes = _arenaChargedBytes;
        _arenaChargeOwner = null;
        _arenaChargeBudget = null;
        _arenaLiveBytes = 0;
        _arenaChargedBytes = 0;

        try
        {
            // Return the working (container) array: either to the reuse queue for fast recycling
            // back to PartitionBatch, or to ArrayPool as fallback.
            // Safety: clearArray: false is intentional. Array slots past the used count may contain
            // stale PooledValueTaskSource references, but these are never accessed because counters
            // reset to 0 on reuse. PooledValueTaskSource instances auto-return to their pool via
            // GetResult(), so stale references don't prevent pool recycling.
            if (completionSourcesArray is not null)
            {
                if (arrayReuseQueue is not null)
                {
                    arrayReuseQueue.EnqueueOrReturn(completionSourcesArray);
                }
                else
                {
                    // Fallback: return to the dedicated pool (not ArrayPool<T>.Shared) to prevent
                    // TLS accumulation from cross-thread return on BrokerSender threads
                    ProducerContainerPools.CompletionSources.Return(completionSourcesArray, clearArray: false);
                }
            }

            if (completionSourceIndexes is not null)
            {
                ProducerContainerPools.DeliveryIndexes.Return(completionSourceIndexes, clearArray: false);
            }

            // Return arena to pool for reuse (arena-based path)
            // This avoids allocating a new BatchArena object on each batch recycle
            if (arena is not null)
            {
                BatchArena.ReturnToPool(arena);
            }

            if (incrementalBuffer is not null)
            {
                IncrementalBatchBuffer.ReturnToPool(incrementalBuffer);
            }

            // Return callback array to dedicated pool if present
            if (callbacks is not null)
            {
                ProducerContainerPools.Callbacks.Return(callbacks, clearArray: true);
            }

            if (callbackIndexes is not null)
            {
                ProducerContainerPools.DeliveryIndexes.Return(callbackIndexes, clearArray: false);
            }

            // Return pre-compressed buffer and RecordBatch to pool.
            // ReturnPreCompressedBuffer() releases the producer-pool buffer, then ReturnToPool()
            // clears all references and returns the RecordBatch object for reuse.
            if (recordBatch is not null)
            {
                recordBatch.ReturnPreCompressedBuffer();
                recordBatch.DisposeRecordList();
                recordBatch.ReturnToPool();
            }
        }
        finally
        {
            // Reset must not clear fields until every pooled resource return above completes.
            Volatile.Write(ref _resourcesCleanedUp, ResourceCleanupComplete);

            // After completion so Reset does not spin while a charged release drains pending
            // appends. The locals were taken above, so a re-Initialize cannot lose the release.
            arenaChargeOwner?.ReleaseLiveArena(arenaChargeBudget!, arenaLiveBytes, arenaChargedBytes, drainInline: true);
        }
    }
}
