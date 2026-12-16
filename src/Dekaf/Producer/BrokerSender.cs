using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using Dekaf.Compression;
using Dekaf.Errors;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Retry;
using Dekaf.Security.Sasl;
using Microsoft.Extensions.Logging;

namespace Dekaf.Producer;

/// <param name="IsEnrolled">Every batch of the pass may be sent.</param>
/// <param name="Error">The enrollment failure of the partitions in the failed set.</param>
/// <param name="AcquiredEnrollmentLease">
/// The pass enrolls new partitions implicitly (transaction version 2), and this broker now holds
/// the producer's enrollment lease: the sender releases it once every request of the pass has been
/// answered, failed or abandoned, and other leaders hold their new partitions until then (#5075).
/// </param>
internal readonly record struct TransactionPartitionEnrollmentResult(
    bool IsEnrolled,
    Exception? Error,
    bool AcquiredEnrollmentLease = false)
{
    public static TransactionPartitionEnrollmentResult Enrolled => new(true, null);
    public static TransactionPartitionEnrollmentResult EnrolledWithLease => new(true, null, true);
    public static TransactionPartitionEnrollmentResult Pending => new(false, null);
    public static TransactionPartitionEnrollmentResult Failed(Exception error)
    {
        return new(false, error);
    }
}

/// <summary>
/// Per-broker sender that serializes all writes to a single broker connection.
/// A single-threaded send loop drains events from a unified channel, coalesces batches into
/// ProduceRequests, and sends them via pipelined writes. This guarantees wire-order
/// for same-partition requests, but non-idempotent retries can still reorder records
/// that were already written in later requests.
///
/// All wake-up sources (new batches, response completions, partition unmutes) flow through
/// a single <see cref="_eventChannel"/> — like Java Kafka's Sender.poll() model. Response
/// tasks complete and signal the channel via lightweight <c>UnsafeOnCompleted</c> wake-ups;
/// the send loop then polls <c>_pendingResponsesByConnection</c> for completed tasks (like main's
/// ProcessCompletedResponses). This avoids cross-thread reference sharing of batches arrays.
///
/// Retry handling uses a mute set (aligned with the Java Kafka producer): when a batch
/// enters retry, its partition is muted so no additional batches can be sent until the
/// outstanding pipeline drains and the retry is written. This cannot undo a later
/// non-idempotent request that the broker already appended before the error was observed.
///
/// Epoch recovery for OutOfOrderSequenceNumber uses the Java Kafka Sender pattern:
/// response handlers signal a flag, and the single-threaded send loop bumps the epoch
/// before the next send. This eliminates all races between concurrent handlers. An
/// OutOfOrderSequenceNumber for a batch behind an earlier batch that the broker rejected
/// without appending (a KIP-126 split, or a retriable error) is only the gap that batch left:
/// it is resent with its stamp behind that batch, without a bump (Java's isNextSequence rule).
///
/// In-flight limiting uses both request count and encoded bytes. The byte ceiling keeps
/// acknowledged pipelines near broker BDP instead of filling the full admission buffer.
/// Completed responses are processed by polling <c>_pendingResponsesByConnection</c>.
///
/// All writes go through the send loop — there are no out-of-loop write paths.
/// </summary>
/// <remarks>
/// <para><b>Thread model:</b></para>
/// <para>
/// The core of BrokerSender is the <see cref="SendLoopAsync"/> method, which runs on a single
/// dedicated thread (Task). This send loop owns and exclusively accesses the following mutable state:
/// <see cref="_pendingResponsesByConnection"/>, <see cref="_sendFailedRetries"/>, carry-over batch lists,
/// coalesced batch arrays, and <see cref="_pinnedConnections"/>. No locks are needed for these
/// because they are only ever touched by the send loop thread.
/// </para>
/// <para>
/// Response completion is detected by polling <c>_pendingResponsesByConnection</c> for completed tasks
/// (checking <c>ResponseTask.IsCompleted</c>). <c>UnsafeOnCompleted</c> callbacks write lightweight
/// <see cref="SendLoopEvent.ResponseReady"/> signals to wake up the send loop when responses
/// arrive. In-flight capacity is measured by request count and encoded bytes.
/// </para>
/// <para>
/// External threads (producer callers) interact with BrokerSender only through the unbounded
/// <see cref="_eventChannel"/> (lock-free channel). Backpressure is provided by BufferMemory,
/// not channel bounding.
/// </para>
/// <para><b>Epoch bump synchronization:</b></para>
/// <para>
/// When a response handler (running inline in <see cref="ProcessCompletedResponses"/>) encounters
/// an <c>OutOfOrderSequenceNumber</c>, <c>InvalidProducerEpoch</c>, or <c>UnknownProducerId</c>
/// error, it signals the need for an epoch bump by writing the stale epoch value into
/// <see cref="_epochBumpRequestedForEpoch"/> via <c>Interlocked.CompareExchange</c> (CAS from -1
/// to the stale epoch). The send loop checks this field before coalescing, using
/// <c>Volatile.Read</c> and, if set, performs the epoch bump before coalescing any batches.
/// The bump is local and synchronous until the epoch reaches <see cref="short.MaxValue"/>; then
/// the producer replaces its producer ID through <c>InitProducerId</c> and the send loop awaits
/// that reset so nothing is sent under the exhausted ID. Whether the bump succeeded or failed,
/// the flag is cleared via <c>Interlocked.CompareExchange</c> (CAS from stale epoch back to -1):
/// a flag that stayed set would park every coalesced wave and livelock the sender. If a new
/// epoch error arrives concurrently, the CAS fails and the flag remains set for the next iteration.
/// Transactional producers have no epoch bump here: the sender fails such a batch at once. Like
/// every failed batch of a transactional producer, it reaches the producer's transaction state
/// through the accumulator's batch-failure observer (fatal for a fence, abortable otherwise),
/// which the caller's abort resolves.
/// </para>
/// <para>
/// Memory ordering for <see cref="_epochBumpRequestedForEpoch"/>: All accesses use
/// <c>Interlocked</c> operations (CompareExchange) or <c>Volatile.Read</c>, which provide
/// acquire/release semantics on x86/x64 and explicit memory barriers on ARM.
/// </para>
/// </remarks>
internal sealed partial class BrokerSender : IAsyncDisposable
{
    private static readonly double s_stopwatchTicksPerMillisecond = Stopwatch.Frequency / 1000.0;

    /// <summary>
    /// Timeout for SendCoalescedAsync which only does TCP write + response task wiring.
    /// Longer than this indicates a broken/stale connection. Reduced from 5000ms to 1500ms
    /// to bound tail latency: a degraded connection previously held batches for up to 5s
    /// before timing out, contributing to p99+ spikes. Connection setup is not under this
    /// budget: a send that needs a connection only waits this long for the setup that
    /// <see cref="_pendingConnections"/> keeps running on the sender lifetime token.
    /// </summary>
    private const int SendCoalescedTimeoutMs = 1500;

    private static readonly TimeSpan s_leaseRetryDelay = TimeSpan.FromMilliseconds(1);

    private const int ResponsePollIntervalMs = 100;
    private const int BlockedBucketPollIntervalMs = 1;
    private static readonly TimeSpan s_disposalDrainTimeout = TimeSpan.FromSeconds(5);

    // A request wave often reaches the sender over hundreds of microseconds. Waiting for one
    // short quiet period coalesces that wave without paying the full configured linger, while
    // the hard cap prevents a continuously busy producer from postponing dispatch forever.
    // Zero-linger producers retain the historical sub-millisecond bounds: asking for immediate
    // dispatch must not implicitly add the wider throughput-oriented coalescing delay.
    private const int WaveCoalesceQuietMicroseconds = 1000;
    private const int WaveCoalesceMaxMicroseconds = 2000;
    private const int WaveCoalesceLingerDivisor = 5;
    private const int WaveCoalesceTailDivisor = 2;
    private const int WaveCoalesceGapMultiplier = 2;
    private const int ZeroLingerWaveCoalesceQuietMicroseconds = 75;
    private const int ZeroLingerWaveCoalesceMaxMicroseconds = 500;

    /// <summary>
    /// Maximum batches coalesced into one send-loop pass. The in-flight limit can be very
    /// high for non-idempotent producers, but coalescing capacity should stay bounded.
    /// </summary>
    private const int MaxCoalescedBatchesPerPass = 1024;
    // The historical multi-broker workload drains about 1 GB/s with roughly 30 ms broker
    // acknowledgement latency, making 32 MB a practical default BDP per connection. This
    // also prevents the 100-request non-idempotent count limit from turning BufferMemory
    // into an acknowledgement queue. Shared with the per-broker unacked-byte admission
    // budget so the pipeline ceiling and the admission ceiling stay consistent.
    private const int InFlightByteBudgetBatchMultiplier = BrokerUnackedByteBudget.CapBatchMultiplier;

    private static int s_instanceCounter;
    private readonly int _instanceId = Interlocked.Increment(ref s_instanceCounter);

    private readonly int _brokerId;
    private readonly IConnectionPool _connectionPool;
    private readonly ConnectionPool? _retainedConnectionGroupPool;
    private readonly bool[] _retainedConnectionIndices;
    private readonly System.Threading.Lock _retainedConnectionIndicesLock = new();
    private int _retainedConnectionIndexCount;
    private readonly MetadataManager _metadataManager;
    private readonly RecordAccumulator _accumulator;
    private readonly ProducerOptions _options;

    /// <summary>
    /// Records the per-batch steady-state transitions (C, S, G, W, R) in
    /// <see cref="ReadyBatch.DiagTrace"/>. Each record is an <see cref="Interlocked"/> increment,
    /// so it is off unless delivery diagnostics are enabled. Error and retry transitions are
    /// always recorded. Tests that synchronize on these markers turn it on.
    /// </summary>
    internal bool TraceBatchLifecycle
    {
        get; set;
    }

    private readonly CompressionCodecRegistry _compressionCodecs;
    private readonly PartitionInflightTracker _inflightTracker;
    private readonly Action<ReadyBatch, int>? _rerouteBatch;
    private readonly Action<BrokerSender>? _requestRerouteBarrier;
    private readonly Action<TopicPartition, long, DateTimeOffset, int, Exception?>? _onAcknowledgement;
    // Epoch recovery hooks for idempotent (non-transactional) producers; null otherwise.
    // _bumpEpoch completes synchronously for a local epoch bump and asynchronously when the
    // producer ID is replaced because its epoch space is exhausted. _getProducerState returns the
    // producer ID/epoch as one snapshot so stale-batch re-stamping never pairs the ID of one
    // producer session with the epoch of another.
    private readonly Func<short, ErrorCode, CancellationToken, ValueTask<ProducerIdAndEpoch>>? _bumpEpoch;
    private readonly Func<ProducerIdAndEpoch>? _getProducerState;
    private readonly ILogger _logger;
    private readonly Action<int>? _onBrokerThrottle;
    private readonly Action? _onBlockedBucketRequeued;
    private readonly Action? _onPipelinedResponseAcquired;
    private readonly Action? _onWaveCoalesceStarted;
    private readonly Action? _onIdleWaitStarted;
    // Test hook: the idle branch is about to await the pending fire-and-forget write.
    private readonly Action? _onIdlePendingSendAwaitStarted;
    private readonly Action<TopicPartition>? _onSequenceRestartHeld;
    // Test hook: a re-stamped batch registered its new entry and has not yet completed its old one.
    private readonly Action<TopicPartition>? _onRestampRegistered;
    private readonly Func<long> _getTimestamp;
    private readonly Func<int, CancellationToken, ValueTask> _delayForThrottle;
    private readonly TimeSpan _disposalDrainTimeout;

    private readonly Channel<SendLoopEvent> _eventChannel;

    // Send-loop-owned except for the timer callback, which only clears the flag (#4112).
    private Timer? _requestTimeoutWakeTimer;
    private int _requestTimeoutWakeArmed;
    private readonly Task _sendLoopTask;
    private readonly CancellationTokenSource _cts;

    // Pending responses: send-loop owned (single-threaded). Entries are added when a pipelined
    // request is sent and removed by ProcessCompletedResponses when the response task completes.
    // HandleTimedOutRequests (Java pattern) checks request timeout centrally and fails all
    // pending responses on timeout, invalidating the connection.
    /// <summary>
    /// One batch of a pipelined request: the batch, the generation snapshot the send captured
    /// before its first await (it detects batch recycling between send and response), and the
    /// topic ID the request carried for it (Produce v13+, otherwise <see cref="Guid.Empty"/>).
    /// </summary>
    internal struct PendingBatch
    {
        public ReadyBatch? Batch;
        public int Generation;
        public Guid TopicId;
    }

    /// <summary>
    /// Wraps a pipelined response with the batches it carries. A single-batch request keeps its
    /// batch inline and rents nothing; a multi-batch request copies its batches into one pooled
    /// <see cref="PendingBatch"/> array, returned by <see cref="TryReturnArrays"/>. The arrays
    /// passed in stay with the caller.
    /// </summary>
    internal struct PendingResponse
    {
        private PendingBatch _single;
        private readonly PendingBatch[]? _batches;

        /// <summary>
        /// The request implicitly enrolls new transaction partitions and holds one count of the
        /// sender's enrollment lease, dropped when the response is claimed (#5075).
        /// </summary>
        public bool CarriesEnrollmentLease;

        public PipelinedResponse<ProduceResponse> ResponseTask
        {
            get;
        }
        public short ApiVersion
        {
            get;
        }
        public int Count
        {
            get;
        }
        public long EncodedBytes
        {
            get;
        }
        public long DataBytes
        {
            get;
        }
        public long RequestStartTime
        {
            get;
        }
        public BrokerUnackedByteBudget.DeliverySnapshot DeliverySnapshotAtSend
        {
            get;
        }

        /// <summary>
        /// The connection the request was written to. The slot's pinned connection can be
        /// replaced while this response is still pending, so a request timeout retires this
        /// one and not whatever is pinned by then.
        /// </summary>
        public IKafkaConnection? Connection
        {
            get;
        }

        /// <summary>
        /// Task-backed fallbacks keep a reference-typed claim because PendingResponse is
        /// copied by value. The normal producer path keeps the claim on its already-pooled,
        /// versioned response source, which cannot return to its pool until arrays release.
        /// Both forms prevent two copies from returning the same array (#2187).
        /// </summary>
        private ArrayReturnGuard? ReturnGuard
        {
            get;
        }

        public PendingResponse(
            PipelinedResponse<ProduceResponse> responseTask,
            ReadyBatch[] batches,
            int[] batchGenerations,
            Guid[]? topicIds,
            short apiVersion,
            int count,
            long encodedBytes,
            long dataBytes,
            long requestStartTime,
            BrokerUnackedByteBudget.DeliverySnapshot deliverySnapshotAtSend)
            : this(
                responseTask,
                batches,
                batchGenerations,
                topicIds,
                apiVersion,
                count,
                encodedBytes,
                dataBytes,
                requestStartTime,
                deliverySnapshotAtSend,
                new ArrayReturnGuard())
        {
        }

        private PendingResponse(
            PipelinedResponse<ProduceResponse> responseTask,
            ReadyBatch[] batches,
            int[] batchGenerations,
            Guid[]? topicIds,
            short apiVersion,
            int count,
            long encodedBytes,
            long dataBytes,
            long requestStartTime,
            BrokerUnackedByteBudget.DeliverySnapshot deliverySnapshotAtSend,
            ArrayReturnGuard? returnGuard,
            IKafkaConnection? connection = null)
        {
            Connection = connection;
            ResponseTask = responseTask;
            ApiVersion = apiVersion;
            Count = count;
            EncodedBytes = encodedBytes;
            DataBytes = dataBytes;
            RequestStartTime = requestStartTime;
            DeliverySnapshotAtSend = deliverySnapshotAtSend;
            ReturnGuard = returnGuard;
            if (count > 1)
            {
                PendingBatch[] pendingBatches = ArrayPool<PendingBatch>.Shared.Rent(count);
                for (int i = 0; i < count; i++)
                {
                    pendingBatches[i] = CopyBatch(batches, batchGenerations, topicIds, i);
                }

                _batches = pendingBatches;
            }
            else if (count == 1)
            {
                _single = CopyBatch(batches, batchGenerations, topicIds, 0);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static PendingBatch CopyBatch(ReadyBatch[] batches, int[] generations, Guid[]? topicIds, int i)
        {
            // Bounds-checked so a caller that passes shorter arrays than count gets empty slots.
            return new PendingBatch
            {
                Batch = (uint)i < (uint)batches.Length ? batches[i] : null,
                Generation = (uint)i < (uint)generations.Length ? generations[i] : 0,
                TopicId = topicIds is not null && (uint)i < (uint)topicIds.Length ? topicIds[i] : Guid.Empty
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static PendingResponse Create(
            PipelinedResponse<ProduceResponse> responseTask,
            ReadyBatch[] batches,
            int[] batchGenerations,
            Guid[]? topicIds,
            short apiVersion,
            int count,
            long encodedBytes,
            long dataBytes,
            long requestStartTime,
            BrokerUnackedByteBudget.DeliverySnapshot deliverySnapshotAtSend,
            IKafkaConnection? connection = null)
        {
            ExternalOwnershipClaimResult ownershipClaim = responseTask.TryRetainExternalOwner();
            if (ownershipClaim == ExternalOwnershipClaimResult.Rejected)
            {
                ThrowExternalOwnershipClaimRejected();
            }

            return new PendingResponse(
                responseTask,
                batches,
                batchGenerations,
                topicIds,
                apiVersion,
                count,
                encodedBytes,
                dataBytes,
                requestStartTime,
                deliverySnapshotAtSend,
                ownershipClaim == ExternalOwnershipClaimResult.Retained
                    ? null
                    : new ArrayReturnGuard(),
                connection);
        }

        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowExternalOwnershipClaimRejected()
        {
            throw new InvalidOperationException(
                "Pooled pipelined response rejected its external ownership claim.");
        }

        /// <summary>
        /// True for the default-valued tombstone left in a pending list by
        /// <c>ClaimPendingResponseAt</c>. Live entries always have Count &gt; 0
        /// (SendCoalescedAsync never constructs an empty PendingResponse).
        /// </summary>
        public readonly bool IsClaimed => Count == 0;

        /// <summary>True when the batches live in a pooled array rather than inline.</summary>
        internal readonly bool HasPooledBatches => _batches is not null;

        /// <summary>The batch at <paramref name="i"/>, or null once processed or never present.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly ReadyBatch? GetBatch(int i)
        {
            return _batches is { } batches ? batches[i].Batch : _single.Batch;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly int GetGeneration(int i)
        {
            return _batches is { } batches ? batches[i].Generation : _single.Generation;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly Guid GetTopicId(int i)
        {
            return _batches is { } batches ? batches[i].TopicId : _single.TopicId;
        }

        /// <summary>
        /// Marks the batch at <paramref name="i"/> as processed, so loop-exit cleanup of this
        /// response does not hand it out again. An inline batch is cleared in this copy only.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ClearBatch(int i)
        {
            if (_batches is { } batches)
            {
                batches[i].Batch = null;
            }
            else
            {
                _single.Batch = null;
            }
        }

        /// <summary>
        /// Returns true if the batch at index <paramref name="i"/> is the same incarnation
        /// that was present when this PendingResponse was created.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool IsSameIncarnation(int i)
        {
            return GetBatch(i) is { } batch && batch.IsCurrentIncarnation(GetGeneration(i));
        }

        /// <summary>
        /// Clears batch references and returns the pooled array to <see cref="ArrayPool{T}.Shared"/>.
        /// Only the first call (across all copies of this struct) claims the return; later
        /// calls are no-ops that return false so the caller can log the breached
        /// exactly-once cleanup contract instead of double-returning to the pool.
        /// </summary>
        public readonly bool TryReturnArrays()
        {
            if (!TryClaimArrayOwnership())
            {
                return false;
            }

            if (_batches is { } batches)
            {
                batches.AsSpan(0, Count).Clear();
                ArrayPool<PendingBatch>.Shared.Return(batches);
            }

            return true;
        }

        internal readonly bool TryAbandonArrayOwnership()
        {
            return TryClaimArrayOwnership();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly bool TryClaimArrayOwnership()
        {
            return ReturnGuard?.TryClaim()
            ?? ResponseTask.TryReleaseExternalOwner();
        }
    }

    internal readonly record struct ProduceResponseKey(string Topic, Guid TopicId, int Partition)
    {
        public static ProduceResponseKey FromName(string topic, int partition)
        {
            return new(topic, Guid.Empty, partition);
        }

        public static ProduceResponseKey FromId(Guid topicId, int partition)
        {
            return new(string.Empty, topicId, partition);
        }

        public override string ToString()
        {
            return TopicId == Guid.Empty ? $"{Topic}-{Partition}" : $"{TopicId}-{Partition}";
        }
    }

    /// <summary>Single-claim flag backing <see cref="PendingResponse.TryReturnArrays"/>.</summary>
    internal sealed class ArrayReturnGuard
    {
        private int _claimed;

        public bool TryClaim()
        {
            return Interlocked.Exchange(ref _claimed, 1) == 0;
        }
    }

    internal enum SendLoopEventType : byte
    {
        NewBatch,
        ResponseReady, // Lightweight signal: a response task completed, poll _pendingResponsesByConnection
        Unmute,
        RerouteBarrier,
        TransactionEnrollmentReady
    }

    internal readonly struct BatchReference
    {
        public readonly ReadyBatch Batch;
        public readonly int Generation;

        public BatchReference(ReadyBatch batch, int generation)
        {
            Batch = batch;
            Generation = generation;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsCurrentIncarnation()
        {
            return Batch.IsCurrentIncarnation(Generation);
        }
    }

    [StructLayout(LayoutKind.Auto)]
    internal readonly struct SendLoopEvent
    {
        public readonly SendLoopEventType Type;
        public readonly ReadyBatch? Batch;
        public readonly int BatchGeneration;
        public readonly Exception? EnrollmentError;

        private SendLoopEvent(
            SendLoopEventType type,
            ReadyBatch? batch = null,
            int batchGeneration = 0,
            Exception? enrollmentError = null)
        {
            Type = type;
            Batch = batch;
            BatchGeneration = batchGeneration;
            EnrollmentError = enrollmentError;
        }

        public static SendLoopEvent NewBatch(ReadyBatch batch)
        {
            return NewBatch(batch, batch.Generation);
        }

        public static SendLoopEvent NewBatch(ReadyBatch batch, int generation)
        {
            return new(SendLoopEventType.NewBatch, batch, generation);
        }

        public BatchReference GetBatchReference()
        {
            return new(Batch!, BatchGeneration);
        }

        public static SendLoopEvent ResponseReady()
        {
            return new(SendLoopEventType.ResponseReady);
        }

        public static SendLoopEvent Unmute()
        {
            return new(SendLoopEventType.Unmute);
        }

        public static SendLoopEvent RerouteBarrier()
        {
            return new(SendLoopEventType.RerouteBarrier);
        }

        public static SendLoopEvent TransactionEnrollmentReady(Exception? error)
        {
            return new(SendLoopEventType.TransactionEnrollmentReady, enrollmentError: error);
        }
    }

    /// <summary>
    /// Pre-allocated bucket for grouping coalesced batches by connection affinity.
    /// Single-threaded: only accessed by the send loop.
    /// </summary>
    internal struct ConnectionBucket
    {
        public ReadyBatch[] Batches;
        public int[] Generations;
        public int Count;

        // Set when the bucket sends in this pass. Its retries are finalized only then.
        public bool Dispatch;

        public void Clear()
        {
            Array.Clear(Batches, 0, Count);
            Array.Clear(Generations, 0, Count);
            Count = 0;
        }

        public readonly bool HasBatches => Count > 0;
    }

    /// <summary>
    /// Per-partition carry-over queues matching Java Kafka's per-partition Deque design.
    /// Retries go to the FRONT (AddFirst), new batches to the BACK (Add).
    /// Guarantees per-partition FIFO ordering during coalescing.
    /// Single-threaded: only accessed by the send loop.
    /// </summary>
    /// <remarks>
    /// Uses List&lt;BatchReference&gt; instead of LinkedList&lt;BatchReference&gt; to avoid per-operation
    /// LinkedListNode heap allocations. Carry-over queues are typically small (1-3 items per
    /// partition), so List.Insert(0, item) O(n) shifts are negligible compared to the GC
    /// pressure from LinkedListNode allocations at high throughput.
    /// </remarks>
    internal sealed class PartitionCarryOver
    {
        private readonly Dictionary<TopicPartition, List<BatchReference>> _partitions = new();
        private int _count;
        // Conservative lower bound: additions lower it immediately; removals may leave an
        // earlier value until the next expiry sweep recomputes it from live entries.
        private long _earliestCreatedTicks = long.MaxValue;
        private bool _mayContainUnreadyBatch;
        private TopicPartition _readdedPrefixPartition;
        private int _readdedPrefixCount;
        private bool _hasReaddedPrefix;

        public int Count => _count;
        public Dictionary<TopicPartition, List<BatchReference>> Partitions => _partitions;

        private List<BatchReference> GetOrCreateQueue(TopicPartition tp)
        {
            if (!_partitions.TryGetValue(tp, out List<BatchReference>? queue))
            {
                queue = new List<BatchReference>(4);
                _partitions[tp] = queue;
            }

            return queue;
        }

        /// <summary>Add to back of partition queue (normal carry-over, new batches).</summary>
        public void Add(BatchReference batchRef)
        {
            if (batchRef.Batch.IsLoopExitRedelivery)
            {
                AddLoopExitRedelivery(batchRef);
                return;
            }

            GetOrCreateQueue(batchRef.Batch.TopicPartition).Add(batchRef);
            TrackAddedBatch(batchRef);
        }

        /// <summary>
        /// Puts a batch that was coalesced but not sent (pending epoch bump, broker throttle,
        /// transaction enrollment) back at the front of its partition's queue, as Java's
        /// Deque.addFirst() does on reenqueue, but never ahead of an older retry of the
        /// partition. One can be queued by now: responses are processed while a coalesced wave
        /// waits for in-flight capacity, and the failed request may carry a batch the send loop
        /// received before this one. Two retries that are both re-stamped take their sequences in
        /// the order they are sent, so the broker would accept the swap as the intended order.
        /// </summary>
        public void AddFirst(BatchReference batchRef)
        {
            if (batchRef.Batch.IsLoopExitRedelivery)
            {
                AddLoopExitRedelivery(batchRef);
                return;
            }

            List<BatchReference> queue = GetOrCreateQueue(batchRef.Batch.TopicPartition);
            queue.Insert(IndexAfterOlderRetries(queue, batchRef.Batch.SenderArrivalOrder), batchRef);
            TrackAddedBatch(batchRef);
        }

        private static int IndexAfterOlderRetries(List<BatchReference> queue, long arrivalOrder)
        {
            if (arrivalOrder == 0)
            {
                return 0;
            }

            int index = 0;
            for (int i = 0; i < queue.Count; i++)
            {
                BatchReference queued = queue[i];
                if (!queued.IsCurrentIncarnation() || !queued.Batch.IsRetry)
                {
                    continue;
                }

                long queuedArrivalOrder = queued.Batch.SenderArrivalOrder;
                if (queuedArrivalOrder != 0 && queuedArrivalOrder < arrivalOrder)
                {
                    index = i + 1;
                }
            }

            return index;
        }

        /// <summary>
        /// Re-adds an older wire-ready prefix entry before the unready suffix that blocked it.
        /// Multiple re-adds retain their original drain order.
        /// </summary>
        public void ReAddBeforeUnreadySuffix(BatchReference batchRef)
        {
            List<BatchReference> queue = GetOrCreateQueue(batchRef.Batch.TopicPartition);
            if (!_hasReaddedPrefix || _readdedPrefixPartition != batchRef.Batch.TopicPartition)
            {
                _readdedPrefixPartition = batchRef.Batch.TopicPartition;
                _readdedPrefixCount = 0;
                _hasReaddedPrefix = true;
            }

            queue.Insert(_readdedPrefixCount++, batchRef);
            TrackAddedBatch(batchRef);
        }

        /// <summary>
        /// Add after existing retry batches but before non-retry batches.
        /// Used by HandleRetriableBatch where multiple responses may add retries
        /// for the same partition — preserves FIFO among retries while keeping
        /// them ahead of newer non-retry carry-over batches.
        /// </summary>
        /// <remarks>
        /// The scan + insert is O(n^2) worst case, but acceptable given typical
        /// per-partition queue sizes of 1-3 items.
        /// </remarks>
        public void AddAfterRetries(BatchReference batchRef)
        {
            if (batchRef.Batch.IsLoopExitRedelivery)
            {
                AddLoopExitRedelivery(batchRef);
                return;
            }

            List<BatchReference> queue = GetOrCreateQueue(batchRef.Batch.TopicPartition);

            // Responses are processed oldest first, so a retry normally belongs behind the
            // retries already queued. A retry that was re-sent and failed again is the
            // exception: a newer retry of its partition may have waited here meanwhile (held
            // for a sequence restart), and the partition's order is the order in which the
            // send loop first received its batches.
            long arrivalOrder = batchRef.Batch.SenderArrivalOrder;
            int insertIdx = 0;
            while (insertIdx < queue.Count && queue[insertIdx].Batch.IsRetry)
            {
                long queuedArrivalOrder = queue[insertIdx].Batch.SenderArrivalOrder;
                // Split children inherit the same arrival order. A rejected first child
                // must return ahead of its still-queued siblings, even across sequence wrap.
                if (arrivalOrder != 0 && queuedArrivalOrder != 0 && (queuedArrivalOrder > arrivalOrder
                    || (queuedArrivalOrder == arrivalOrder && batchRef.Batch.IsSplitBatch
                        && !RecordAccumulator.IsSequenceAtOrAfter(
                            batchRef.Batch.RecordBatch.BaseSequence, queue[insertIdx].Batch.RecordBatch.BaseSequence))))
                {
                    break;
                }

                insertIdx++;
            }

            queue.Insert(insertIdx, batchRef);
            TrackAddedBatch(batchRef);
        }

        private void AddLoopExitRedelivery(BatchReference batchRef)
        {
            List<BatchReference> queue = GetOrCreateQueue(batchRef.Batch.TopicPartition);
            int insertIdx = 0;
            while (insertIdx < queue.Count
                && queue[insertIdx].Batch.IsLoopExitRedelivery
                && queue[insertIdx].Batch.LoopExitRedeliveryOrder <= batchRef.Batch.LoopExitRedeliveryOrder)
            {
                insertIdx++;
            }

            queue.Insert(insertIdx, batchRef);
            TrackAddedBatch(batchRef);
        }

        /// <summary>
        /// Drains each partition's wire-ready prefix to the destination in FIFO order.
        /// A split retry can enter carry-over before asynchronous compression completes;
        /// keeping its suffix queued prevents later same-partition retries overtaking it.
        /// </summary>
        public void DrainTo(List<BatchReference> destination)
        {
            if (_hasReaddedPrefix)
            {
                _hasReaddedPrefix = false;
            }

            if (!_mayContainUnreadyBatch)
            {
                foreach (KeyValuePair<TopicPartition, List<BatchReference>> kvp in _partitions)
                {
                    List<BatchReference> queue = kvp.Value;
                    for (int i = 0; i < queue.Count; i++)
                    {
                        destination.Add(queue[i]);
                    }

                    queue.Clear();
                }

                _count = 0;
                _earliestCreatedTicks = long.MaxValue;
                return;
            }

            bool hasUnreadyBatch = false;
            foreach (KeyValuePair<TopicPartition, List<BatchReference>> kvp in _partitions)
            {
                List<BatchReference> queue = kvp.Value;
                int readyCount = 0;
                while (readyCount < queue.Count)
                {
                    BatchReference batchReference = queue[readyCount];
                    if (batchReference.IsCurrentIncarnation()
                        && !batchReference.Batch.IsPreSerialized)
                    {
                        hasUnreadyBatch = true;
                        break;
                    }

                    readyCount++;
                }

                for (int i = 0; i < readyCount; i++)
                {
                    destination.Add(queue[i]);
                }

                if (readyCount == queue.Count)
                {
                    queue.Clear();
                }
                else if (readyCount > 0)
                {
                    queue.RemoveRange(0, readyCount);
                }

                _count -= readyCount;
            }

            _mayContainUnreadyBatch = hasUnreadyBatch;
            if (_count == 0)
            {
                _earliestCreatedTicks = long.MaxValue;
            }
        }

        public void Clear()
        {
            foreach (KeyValuePair<TopicPartition, List<BatchReference>> kvp in _partitions)
            {
                kvp.Value.Clear();
            }

            _count = 0;
            _earliestCreatedTicks = long.MaxValue;
            _mayContainUnreadyBatch = false;
        }

        public void RemoveAt(List<BatchReference> queue, int index)
        {
            queue.RemoveAt(index);
            _count--;
            if (_count == 0)
            {
                _earliestCreatedTicks = long.MaxValue;
            }
        }

        /// <summary>Clears one partition's queue in a single pass, keeping the count in sync.</summary>
        public void ClearQueue(List<BatchReference> queue)
        {
            _count -= queue.Count;
            queue.Clear();
            if (_count == 0)
            {
                _earliestCreatedTicks = long.MaxValue;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MayContainExpiredBatch(long now, long deliveryTimeoutTicks)
        {
            long earliestCreatedTicks = _earliestCreatedTicks;
            return earliestCreatedTicks != long.MaxValue
                && now >= earliestCreatedTicks + deliveryTimeoutTicks;
        }

        public void SetEarliestCreatedTicks(long earliestCreatedTicks)
        {
            _earliestCreatedTicks = earliestCreatedTicks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void TrackAddedBatch(BatchReference batchRef)
        {
            ReadyBatch batch = batchRef.Batch;
            _count++;
            _mayContainUnreadyBatch |= !batch.IsPreSerialized;

            long createdTicks = batch.StopwatchCreatedTicks;
            _earliestCreatedTicks = Math.Min(_earliestCreatedTicks, createdTicks);
        }

        public bool HasRetry(TopicPartition topicPartition)
        {
            if (!_partitions.TryGetValue(topicPartition, out List<BatchReference>? queue))
            {
                return false;
            }

            for (int i = 0; i < queue.Count; i++)
            {
                if (queue[i].IsCurrentIncarnation() && queue[i].Batch.IsRetry)
                {
                    return true;
                }
            }

            return false;
        }
    }

    // Per-connection pending responses. Each list tracks in-flight requests for one connection.
    // Single-threaded: only accessed by the send loop. Pre-sized at the scaling ceiling.
    private readonly List<PendingResponse>[] _pendingResponsesByConnection;

    // Batches that failed during SendCoalescedAsync (connection error, etc.) and need retry.
    // Must be thread-safe: with multi-connection sends, multiple Z handlers (catch blocks)
    // can Enqueue simultaneously from different thread-pool threads. ConcurrentQueue provides
    // FIFO ordering (matching the old List iteration order) and is optimized for the
    // cross-thread producer-consumer pattern used here.
    //
    // The send loop drains this queue through HandleRetriableBatch so connection failures
    // trigger the same metadata refresh and ordering logic as broker error responses.
    //
    // Each entry carries the batch's generation captured at send start. ReadyBatch objects
    // are pooled, so a reference sitting in this queue can be completed and recycled by
    // another owner before the send loop dequeues it. IsReturnedToPool alone cannot detect
    // that (the flag is reset on re-rent); the generation comparison can. Dequeuers must
    // validate with IsCurrentIncarnation before acting on the batch — acting on a recycled
    // entry re-sends or fails a batch now owned by a different partition, which is the
    // root cause of the PRODUCE framing-guard failures in issue #1570.
    private readonly ConcurrentQueue<(ReadyBatch Batch, int Generation)> _sendFailedRetries = new();

    // The most recent failure to reach this broker: a connection setup that failed, or a
    // connection lost with a request on it (not a request timeout on a live connection).
    // Cleared once a connection is set up or
    // a response arrives. A delivery timeout carries it as its inner exception, so a caller can
    // tell "the broker could not be reached" from "the broker was slow" (#4800). Written from
    // send paths that may overlap, so reads and writes are volatile; only failure and recovery
    // paths touch it.
    private Exception? _lastTransportFailure;

    // Partitions whose batch SendCoalescedAsync failed permanently off the send loop. Only the
    // send loop may read carry-over, so it decides whether each mute can lift: a retry of the
    // partition still queued in carry-over keeps it (UnmuteUnlessRetryQueued). Error path only.
    private readonly ConcurrentQueue<TopicPartition> _deferredUnmutes = new();

    // Batches recovered from an unexpectedly exited sender. These must run before both
    // send-failure retries and normal channel backlog on the replacement sender. Their
    // separate queue preserves LoopExitRedeliveryOrder while carry-over insertion keeps
    // every crash recovery ahead of ordinary retries and new work.
    private readonly ConcurrentQueue<(ReadyBatch Batch, int Generation)> _loopExitRedeliveries = new();

    // Partitions accepted while this sender is alive. Guarded with _loopExited so an
    // unexpected exit can install every accumulator barrier before replacement is visible.
    private readonly HashSet<TopicPartition> _enqueuedPartitions = [];
    private readonly System.Threading.Lock _loopExitRedeliveryLock = new();
    private long _nextLoopExitRedeliveryOrder;

    // Non-blocking in-flight request limiter. The send loop uses _totalPendingResponseCount
    // (which it exclusively owns) as the in-flight measure. No cross-thread signaling needed.
    private readonly int _maxInFlight;
    private int _totalMaxInFlight;

    // Compatibility fallback for injected test connections that do not expose a physical
    // capability snapshot. Production KafkaConnection instances never use these delegates.
    private readonly Func<int> _getProduceApiVersion;
    private readonly Action<int> _setProduceApiVersion;

    // Transaction support
    private readonly Func<bool> _isTransactional;
    private readonly Func<bool> _usesTransactionV2;
    private readonly Func<ReadyBatch[], int, Action<Exception?>, HashSet<TopicPartition>, HashSet<TopicPartition>,
        TransactionPartitionEnrollmentResult>?
        _tryEnsurePartitionsInTransaction;
    private readonly Action<Exception?> _transactionEnrollmentCompleted;
    // Releases the producer's implicit enrollment lease for this broker (#5075).
    private readonly Action<int>? _releaseTransactionEnrollmentLease;
    // Holds on the enrollment lease: one per unanswered request that carries it, plus one for
    // the send pass that acquired it until that pass has written its requests. The last one to
    // drop releases the lease. Changed with Interlocked: parallel bucket sends add holds.
    private int _transactionEnrollmentLeaseHolds;
    // Send-loop owned: the current pass acquired the lease, so its requests carry it.
    private bool _transactionEnrollmentLeasePass;
    private readonly HashSet<TopicPartition> _transactionEnrollmentPendingPartitions = [];
    private readonly HashSet<TopicPartition> _transactionEnrollmentFailedPartitions = [];

    // Send-time muting is needed when the configured request limit is already 1 or when
    // Acks.None provides no broker acknowledgement boundary.
    // With a deeper pipeline, partition affinity keeps every batch on one connection and
    // Kafka processes requests on that connection in wire order. Errors still mute the
    // partition through HandleRetriableBatch until its retry is ordered on the wire.
    private readonly bool _muteOnSend;

    // Muted partitions: partitions with a retry in progress or configured for only one
    // in-flight request. Prevents newer batches from being sent, maintaining
    // per-partition ordering. Aligned with Java Kafka producer's mute mechanism.
    // Uses ConcurrentDictionary as a concurrent set (byte value unused): with multi-connection
    // sends, concurrent Z handlers (catch blocks in SendCoalescedAsync) can write from
    // different threads. HashSet<T> is not thread-safe for concurrent writes.
    private readonly ConcurrentDictionary<TopicPartition, byte> _mutedPartitions = new();
    private int _mutedPartitionCount;
    private int _mutedPartitionHighWatermark;

    // Allocated only on a leader handoff. Keep the source mute until its carry-over and
    // the producer's preceding drain have followed the retry to the leader.
    // Only the send loop accesses this state.
    private HashSet<TopicPartition>? _partitionsRerouting;
    private int _rerouteBarriersPending;

    // Epoch bump recovery flag (Java Kafka Sender pattern): set by response handlers
    // when OutOfOrderSequenceNumber is received. The single-threaded send loop checks
    // this before coalescing and bumps the epoch if needed, eliminating all races
    // between concurrent response handlers. Value is the stale epoch (-1 = no bump needed).
    private int _epochBumpRequestedForEpoch = -1;

    // Broker error that made the pending epoch bump request. Send loop only.
    private ErrorCode _epochBumpReason;

    // Partitions that triggered OOSN/InvalidProducerEpoch and need sequence reset
    // during the next epoch bump (Java-style per-partition reset, KIP-360).
    // Single-threaded send loop — no locks needed.
    // The producer ID/epoch snapshot this loop iteration coalesces and stamps under, refreshed
    // once per iteration (step 4c). Null for producers without epoch recovery.
    private ProducerIdAndEpoch? _iterationProducerState;

    // Set when the snapshot changes and cleared once no batch stamped under another state is
    // unresolved (pending here, queued here for a kept-stamp retry, or in flight in any loop on a
    // partition that has not restarted). While set, _partitionsPendingUnderPreviousState is
    // rebuilt each iteration and CoalesceBatch holds those partitions until their old-state
    // batches are answered (Java's shouldStopDrainBatchesForPartition) so they can restart at sequence 0.
    private bool _sequenceRestartHoldArmed;
    private readonly HashSet<TopicPartition> _partitionsPendingUnderPreviousState = new();

    // Set while armed when some partition that has not restarted under this iteration's state
    // still has a batch in flight in the shared tracker, which may belong to another send loop
    // (#3385): after a leader move the old-state batch is pending on, or being rerouted from,
    // the previous leader's loop, where _partitionsPendingUnderPreviousState cannot see it.
    private bool _previousStateBatchInflight;

    // Registered with the shared tracker while this loop may hold a restart for another loop's
    // batch, whose answer would not otherwise wake this loop: the loop may be waiting on an
    // unrelated local response or a delivery deadline. Wakes the same signal responses do.
    private readonly Action _inflightCompletionWake;
    private bool _inflightCompletionWakeRegistered;

    // During a sequence restart or sequence-zero mute, a held batch can leave the loop
    // waiting only for responses and deadlines (#4877). Signal on enqueue so another
    // partition can use spare capacity. One volatile read per enqueue.
    private int _signalEnqueuesWhileHoldArmed;

    // Partitions whose oldest retry went back to carry-over in this coalescing pass (backoff, or
    // held for a sequence restart), with the time before which that retry will not be sent (0 when
    // something other than backoff blocks it). A later retry of the same partition must not pass
    // it: two retries that are both re-stamped take their sequences in the order they are sent,
    // so the broker could not tell the overtake from the intended order. The later retry takes
    // over the older one's backoff, or its own elapsed one would make ComputeNextWakeupMs
    // return 0 and spin the loop until the older retry is due. Cleared every pass.
    private readonly Dictionary<TopicPartition, long> _partitionsWithRequeuedRetry = new();

    // Send-loop-only counters behind ReadyBatch.SenderArrivalOrder: channel arrivals count up
    // from 1, crash-recovered redeliveries (which predate them all) count up from long.MinValue.
    private long _nextArrivalOrder;
    private long _nextRedeliveryArrivalOrder = long.MinValue;

    // Partition-affined connections: each partition pins to _pinnedConnections[GetConnectionForPartition(topicPartition)].
    // For single-connection mode (_connectionCount == 1), degenerates to the original pinned behavior.
    // All producers use dense per-broker partition ordinals for CPU cache locality and
    // even distribution when raw Kafka partition IDs are congruent modulo the width.
    // Idempotent producers additionally require affinity for per-partition sequence ordering;
    // during routing changes, _migratingPartitions preserves ordering.
    private readonly IKafkaConnection?[] _pinnedConnections;

    // In-flight pool acquisitions per connection slot, started on the sender lifetime token so
    // a TCP/TLS/SASL setup slower than SendCoalescedTimeoutMs survives the send that gave up
    // waiting for it. Each later send for the slot waits on the same task instead of
    // cancelling the setup and starting another one. A slot that leaves the routing width
    // drops its task (the fault stays observed) so a later scale-up starts fresh. Send-loop owned.
    private readonly Task<IKafkaConnection>?[] _pendingConnections;
    private int _connectionCount;
    private readonly bool _isIdempotent;

    // Dense routing ranks derived from the immutable metadata snapshot's broker reverse index.
    // The dictionary keeps GetConnectionForPartition O(1); the reusable list is sorted only
    // when metadata replaces the broker's partition-list snapshot. Send-loop owned.
    private readonly Dictionary<TopicPartition, int> _partitionOrdinals = new();
    private readonly List<TopicPartition> _rankedPartitions = [];
    private readonly HashSet<TopicPartition> _rankedPartitionSet = [];
    private IReadOnlyList<TopicPartition>? _partitionRoutingSnapshot;
    private int _nextStablePartitionOrdinal;

    // Adaptive connection scaling state (send-loop owned, single-threaded)
    private readonly bool _adaptiveScalingEnabled;
    private readonly bool _canPhysicallyShrinkConnections;
    private bool _hasScaledConnectionGroup;
    private readonly int _minConnectionCount; // Initial ConnectionsPerBroker — never scale below this
    private readonly int _maxConnectionsPerBroker;
    private long _lastPressureSnapshot;
    private long _sendLoopPressureEvents;
    private long _lastSendLoopPressureSnapshot;
    private long _partitionLimitedPressureEvents;
    private long _lastPartitionLimitedPressureSnapshot;
    private long _lastPartitionLimitedDiagnosticMs;
    private long _partitionLimitedDiagnosticObservationCount;
    private long _partitionLimitedDiagnosticMaxBufferPressureDelta;
    private long _partitionLimitedDiagnosticMaxSendLoopPressureDelta;
    private double _partitionLimitedDiagnosticMaxBufferUtilization;
    private long _lastScaleTimeTicks;
    private Task<int>? _pendingScaleTask; // Background connection creation, polled by send loop
    private double _pendingScaleBufferUtilization;
    private long _pendingScaleBufferPressureDelta;
    private long _pendingScaleSendLoopPressureDelta;

    // Scale-down state (send-loop owned, single-threaded)
    private long _lowUtilizationStartTicks; // When low utilization was first detected (0 = not tracking)
    private long _lastMutedPartitionLoadTicks; // Last observed load-bearing muted width
    private Task<IKafkaConnection?>? _pendingShrinkTask; // Background shrink, polled by send loop
    private IKafkaConnection? _drainingConnection; // Connection being drained before disposal

    // A connection removed from the pool by scale-down, parked until its pending-response
    // list (slot _connectionCount — frozen while parked, because a parked connection blocks
    // all new scale events) is confirmed empty, then promoted to _drainingConnection for
    // disposal. The list is expected to already be empty when parked; a non-empty list
    // means a request slipped in against the width-reduction invariant and is logged.
    private IKafkaConnection? _retiringConnection;
    private readonly ConcurrentDictionary<Task, byte> _retirementDrainTasks = new();

    // Set at send-loop finally entry so IsAlive turns false before surviving batches are
    // reroute-redelivered — GetOrCreateBrokerSender must build a replacement, not return
    // this instance whose event channel is already completed.
    private volatile bool _loopExited;
    private volatile bool _redeliverAfterLoopExit;

    // Per-partition migration fencing for all acknowledged producers: when connection width
    // or metadata changes an assignment, partitions with in-flight batches stay on their old
    // connection until those batches clear, then use the latest ordinal assignment.
    // Scale-down never fences (its drain gates guarantee no in-flight) and clears any
    // stale entries at initiation. Send-loop owned (single-threaded) — no synchronization needed.
    private readonly Dictionary<TopicPartition, int> _migratingPartitions = new();
    private volatile bool _hasMigratingPartitions;
    // Reused removal buffer keeps CompleteMigrations O(migrating) and allocation-free.
    // Capacity grows during scale-up, outside response completion processing.
    private readonly List<TopicPartition> _migrationRemovalBuffer = [];

    // Scaling thresholds
    // Also the per-connection unit of pressure for step estimation (step = delta / threshold),
    // so changing this value affects both trigger sensitivity and per-step magnitude.
    private const long ScalePressureDeltaThreshold = 100;
    private const long ScaleCooldownMs = 5_000;
    private const long PartitionLimitedDiagnosticIntervalMs = 15_000;
    private const double ScaleUtilizationThreshold = 0.7;
    private const int ScaleUpAwaitingSlotZeroDrain = -1;

    private const int MaxScaleStep = 3; // Cap per scale-up to avoid over-provisioning from a brief spike

    // Scale-down thresholds
    private const double ScaleDownUtilizationThreshold = 0.3; // Buffer utilization below which scale-down is considered
    private const double ScaleDownInFlightUtilizationThreshold = 0.3;
    private const long ScaleDownSustainedMs = 120_000; // 2 minutes of sustained low utilization required

    // Effective scaling timings: the constants above unless overridden via the internal
    // ProducerOptions test knobs (so tests can drive scale cycles without waiting minutes).
    // Readonly — set once in the constructor before the send loop starts.
    private readonly long _scaleCooldownMs;
    private readonly long _scaleDownSustainedMs;

    // Maintained counter for O(1) hot-path access. Incremented in SendCoalescedAsync
    // when a PendingResponse is added and decremented when ClaimPendingResponseAt
    // transfers its ownership out of the list. Must use Interlocked: with
    // multi-connection sends, concurrent SendCoalescedAsync calls increment from
    // different threads. Non-atomic ++ silently loses increments, causing the send
    // loop to undercount pending responses and enter idle wait prematurely.
    private int _totalPendingResponseCount;

    // Bumped by every response-completion wake-up (_responseCompletionCallback). The send loop
    // compares it with its value at the start of an iteration before parking on the event
    // channel, whose ResponseReady events coalescing consumes as plain wake-ups.
    private int _responseCompletionCount;
    private long _totalPendingResponseBytes;
    private long _totalMaxInFlightBytes;
    private readonly long _maxInFlightBytesPerConnection;
    private readonly long[] _pendingResponseBytesByConnection;

    // Diagnostic accessors for the producer state gauges (DekafMetrics), read from
    // the metric-collection thread. _connectionCount is send-loop-owned with plain
    // writes, so the gauge observes an eventually-consistent value — fine at 1 Hz.
    internal int CurrentConnectionCount => Volatile.Read(ref _connectionCount);
    internal int InFlightRequestCount => Volatile.Read(ref _totalPendingResponseCount);
    internal long InFlightBytes => Interlocked.Read(ref _totalPendingResponseBytes);
    internal Exception? LastTransportFailure => Volatile.Read(ref _lastTransportFailure);

    // Per-broker unacked-byte admission budget (owned by the accumulator, shared with the
    // producer's admission gate). This send loop is the single writer of its drain-rate
    // and minimum-RTT estimates (OnAcked) and cap (SetCap); null when the bound is disabled.
    private readonly BrokerUnackedByteBudget? _unackedBudget;

    // Snapshot of the budget's admission-block counter for scale-pressure deltas. The gate
    // keeps BufferUtilization near zero, so blocked admissions must feed scale-up directly.
    // Reset only on successful scale-up (like _lastPressureSnapshot) so pressure keeps
    // accumulating across failed grow attempts.
    private long _lastUnackedBlockSnapshot;

    // Separate capped-diagnostic snapshot. Partition-limited observations must not consume
    // _lastUnackedBlockSnapshot because newly discovered partitions can make that pressure
    // scale-useful later.
    private long _lastPartitionLimitedUnackedBlockSnapshot;
    private long _lastPartitionLimitedBufferPressureSnapshot;

    // Recency tracking for the scale-down veto: the counter value last seen by the scale
    // check, and the monotonic-ms time of its last observed movement. Kept separate from
    // the scale-up snapshot above, whose reset-on-scale-up policy would otherwise pin the
    // veto forever on workloads that can never grow (at the ceiling or partition-capped).
    private long _lastUnackedBlockObserved;
    private long _lastUnackedBlockObservedMs;

    // Compatibility fallback for custom IConnectionPool implementations that do not expose
    // the shared networking throttle state. Dekaf's ConnectionPool always uses the shared path.
    private long _fallbackBrokerThrottleUntilTimestamp;

    // Tracks distinct partitions this broker has seen, used to skip MicroLinger when all
    // known partitions are already coalesced (e.g., single-partition topics).
    // Conservative: a brand-new partition not yet in _knownPartitions may miss one
    // coalescing opportunity on its first appearance — benign, picked up next iteration.
    // Single-threaded: only accessed by the send loop.
    private readonly HashSet<TopicPartition> _knownPartitions = [];

    /// <summary>
    /// Zero-allocation async auto-reset signal for response completion notification.
    /// Uses <see cref="ManualResetValueTaskSourceCore{TResult}"/> internally — no per-wait
    /// TaskNode allocations unlike <c>SemaphoreSlim.WaitAsync(CancellationToken)</c>.
    /// Timeout is handled by an internal reusable <see cref="Timer"/> (no per-call allocation).
    /// Single waiter (send loop), multiple signalers (response callbacks on thread pool).
    /// </summary>
    private readonly AsyncAutoResetSignal _anyResponseCompleted = new();

    internal bool HasResponseWaiterForTesting => _anyResponseCompleted.HasWaiterForTesting;

    /// <summary>
    /// Pre-allocated callback for response completion signaling.
    /// Caches a single <see cref="Action"/> delegate that is reused across all response tasks,
    /// eliminating the continuation <see cref="Task"/> allocation that <c>ContinueWith</c> would create.
    /// The <see cref="Action"/> is registered via <c>UnsafeOnCompleted</c> which has no return value
    /// (no Task allocation).
    /// </summary>
    /// <remarks>
    /// <c>UnsafeOnCompleted</c> is used instead of <c>OnCompleted</c> because it skips
    /// <see cref="System.Threading.ExecutionContext"/> capture/restore. This is safe because the
    /// callback only writes to a channel and signals an <see cref="AsyncAutoResetSignal"/> —
    /// no ambient context (e.g. <c>AsyncLocal</c>, <c>SecurityContext</c>) needs to flow.
    /// </remarks>
    private readonly Action _responseCompletionCallback;
    private readonly Action _senderRetryReadyCallback;
    private int _disposed;
    private int _deferredPendingResponseCleanupCount;

    public BrokerSender(
        int brokerId,
        IConnectionPool connectionPool,
        MetadataManager metadataManager,
        RecordAccumulator accumulator,
        ProducerOptions options,
        CompressionCodecRegistry compressionCodecs,
        PartitionInflightTracker inflightTracker,
        Func<int> getProduceApiVersion,
        Action<int> setProduceApiVersion,
        Func<bool> isTransactional,
        Func<ReadyBatch[], int, Action<Exception?>, HashSet<TopicPartition>, HashSet<TopicPartition>,
            TransactionPartitionEnrollmentResult>? tryEnsurePartitionsInTransaction,
        Func<short, ErrorCode, CancellationToken, ValueTask<ProducerIdAndEpoch>>? bumpEpoch,
        Func<ProducerIdAndEpoch>? getProducerState,
        Action<ReadyBatch, int>? rerouteBatch,
        Action<TopicPartition, long, DateTimeOffset, int, Exception?>? onAcknowledgement,
        ILogger? logger,
        bool canPhysicallyShrinkConnections = true,
        Action<int>? onBrokerThrottle = null,
        Func<long>? getTimestamp = null,
        Func<int, CancellationToken, ValueTask>? delayForThrottle = null,
        Action? onBlockedBucketRequeued = null,
        BrokerUnackedByteBudget? unackedBudget = null,
        TimeSpan? disposalDrainTimeout = null,
        Func<bool>? usesTransactionV2 = null,
        Action? onPipelinedResponseAcquired = null,
        Action? onWaveCoalesceStarted = null,
        Action? onIdleWaitStarted = null,
        Action<TopicPartition>? onSequenceRestartHeld = null,
        Channel<SendLoopEvent>? eventChannel = null,
        Action<TopicPartition>? onRestampRegistered = null,
        Action? onIdlePendingSendAwaitStarted = null,
        Action<BrokerSender>? requestRerouteBarrier = null,
        Action<int>? releaseTransactionEnrollmentLease = null)
    {
        _unackedBudget = unackedBudget;
        _brokerId = brokerId;
        _connectionPool = connectionPool;
        _metadataManager = metadataManager;
        _accumulator = accumulator;
        _options = options;
        TraceBatchLifecycle = options.EnableDeliveryDiagnostics;
        _compressionCodecs = compressionCodecs;
        _inflightTracker = inflightTracker;
        _getProduceApiVersion = getProduceApiVersion;
        _setProduceApiVersion = setProduceApiVersion;
        _isTransactional = isTransactional;
        _tryEnsurePartitionsInTransaction = tryEnsurePartitionsInTransaction;
        _releaseTransactionEnrollmentLease = releaseTransactionEnrollmentLease;
        _usesTransactionV2 = usesTransactionV2 ?? (static () => false);
        _bumpEpoch = bumpEpoch;
        _getProducerState = getProducerState;
        _rerouteBatch = rerouteBatch;
        _requestRerouteBarrier = requestRerouteBarrier;
        _onAcknowledgement = onAcknowledgement;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _onBrokerThrottle = onBrokerThrottle;
        _getTimestamp = getTimestamp ?? Stopwatch.GetTimestamp;
        _delayForThrottle = delayForThrottle ?? DelayForThrottleAsync;
        _onBlockedBucketRequeued = onBlockedBucketRequeued;
        _onPipelinedResponseAcquired = onPipelinedResponseAcquired;
        _onWaveCoalesceStarted = onWaveCoalesceStarted;
        _onIdleWaitStarted = onIdleWaitStarted;
        _onIdlePendingSendAwaitStarted = onIdlePendingSendAwaitStarted;
        _onSequenceRestartHeld = onSequenceRestartHeld;
        _onRestampRegistered = onRestampRegistered;
        _disposalDrainTimeout = disposalDrainTimeout ?? s_disposalDrainTimeout;

        _eventChannel = eventChannel ??
            Channel.CreateUnbounded<SendLoopEvent>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
        // The event wakes a loop waiting on the channel. A loop holding enrollment-pending
        // carry-over waits on the response signal instead (up to 100 ms), so signal it too, as
        // WakeForTransactionAbort does. Once per enrollment, never per message.
        _transactionEnrollmentCompleted = error =>
        {
            _eventChannel.Writer.TryWrite(SendLoopEvent.TransactionEnrollmentReady(error));
            _anyResponseCompleted.Signal();
        };

        _maxInFlight = options.MaxInFlightRequestsPerConnection;
        _isIdempotent = options.EnableIdempotence;

        // Kafka processes healthy requests in wire order on each connection. Partition
        // affinity therefore permits non-idempotent same-partition pipelining, matching
        // librdkafka. If an earlier request fails after a later request was written, a retry
        // can reorder records; callers requiring retry-safe order must enable idempotence
        // or configure MaxInFlightRequestsPerConnection = 1.
        _muteOnSend = _maxInFlight <= 1 || options.Acks == Acks.None;

        // All producers use dense broker-partition affinity for CPU cache
        // locality. Idempotent producers additionally need affinity for sequence ordering.
        _connectionCount = options.ConnectionsPerBroker;
        _totalMaxInFlight = _connectionCount * _maxInFlight;
        _maxInFlightBytesPerConnection = GetInFlightByteBudget(connectionCount: 1);
        UpdateInFlightByteBudget(_connectionCount);

        // Transactions are excluded because coordinator requests require a single connection.
        // Acks.None is excluded because no broker acknowledgement establishes a safe boundary
        // for remapping a partition to another connection without risking reordered appends.
        _adaptiveScalingEnabled = options.EnableAdaptiveConnections
            && options.TransactionalId is null
            && options.Acks != Acks.None;
        _canPhysicallyShrinkConnections = canPhysicallyShrinkConnections;
        _minConnectionCount = options.ConnectionsPerBroker;
        _maxConnectionsPerBroker = options.MaxConnectionsPerBroker;
        _scaleCooldownMs = options.ScaleCooldownMsOverride ?? ScaleCooldownMs;
        _scaleDownSustainedMs = options.ScaleDownSustainedMsOverride ?? ScaleDownSustainedMs;

        // Per-connection arrays are allocated once at the adaptive-scaling ceiling and never
        // resized: scale events change only _connectionCount, and slots beyond it sit unused.
        // Response/timeout scans iterate the full array, so a slot that leaves the routing
        // width during a scale-down keeps having its in-flight requests polled to completion
        // instead of being dropped by an array truncation.
        int connectionCapacity = _adaptiveScalingEnabled
            ? Math.Max(_connectionCount, _maxConnectionsPerBroker)
            : _connectionCount;
        _pinnedConnections = new IKafkaConnection?[connectionCapacity];
        _pendingConnections = new Task<IKafkaConnection>?[connectionCapacity];
        _retainedConnectionIndices = new bool[connectionCapacity];
        _pendingResponsesByConnection = new List<PendingResponse>[connectionCapacity];
        _pendingResponseBytesByConnection = new long[connectionCapacity];
        for (int i = 0; i < connectionCapacity; i++)
        {
            _pendingResponsesByConnection[i] = new List<PendingResponse>();
        }

        _responseCompletionCallback = () =>
        {
            Interlocked.Increment(ref _responseCompletionCount);
            if (ShouldPublishResponseReadyEvent(Volatile.Read(ref _totalMaxInFlight)))
            {
                _eventChannel.Writer.TryWrite(SendLoopEvent.ResponseReady());
            }

            _anyResponseCompleted.Signal();
        };
        _senderRetryReadyCallback = _anyResponseCompleted.Signal;
        _inflightCompletionWake = _anyResponseCompleted.Signal;
        _cts = new CancellationTokenSource();
        _retainedConnectionGroupPool = connectionPool as ConnectionPool;
        try
        {
            _sendLoopTask = Task.Factory.StartNew(
                () => SendLoopAsync(_cts.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
        }
        catch
        {
            ReleaseConnectionIndices();
            throw;
        }
    }

    private void RetainConnectionIndex(int connectionIndex)
    {
        if (_retainedConnectionGroupPool is null
            || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_retainedConnectionIndices[connectionIndex])
        {
            return;
        }

        lock (_retainedConnectionIndicesLock)
        {
            if (Volatile.Read(ref _disposed) != 0
                || _retainedConnectionIndices[connectionIndex]
                || !_retainedConnectionGroupPool.TryRetainConnectionGroupIndex(
                    _brokerId, connectionIndex))
            {
                return;
            }

            _retainedConnectionIndices[connectionIndex] = true;
            _retainedConnectionIndexCount++;
        }
    }

    private void ReleaseConnectionIndex(int connectionIndex)
    {
        if (_retainedConnectionGroupPool is null)
        {
            return;
        }

        lock (_retainedConnectionIndicesLock)
        {
            if (!_retainedConnectionIndices[connectionIndex])
            {
                return;
            }

            _retainedConnectionIndices[connectionIndex] = false;
            _retainedConnectionIndexCount--;
            _retainedConnectionGroupPool.ReleaseConnectionGroupIndex(_brokerId, connectionIndex);
        }
    }

    private void ReleaseConnectionIndices()
    {
        if (_retainedConnectionGroupPool is null)
        {
            return;
        }

        lock (_retainedConnectionIndicesLock)
        {
            for (int connectionIndex = 0;
                 connectionIndex < _retainedConnectionIndices.Length;
                 connectionIndex++)
            {
                if (!_retainedConnectionIndices[connectionIndex])
                {
                    continue;
                }

                _retainedConnectionIndices[connectionIndex] = false;
                _retainedConnectionIndexCount--;
                _retainedConnectionGroupPool.ReleaseConnectionGroupIndex(
                    _brokerId, connectionIndex);
            }
        }
    }

    private static ValueTask DelayForThrottleAsync(int delayMs, CancellationToken cancellationToken)
    {
        return new(Task.Delay(delayMs, cancellationToken));
    }

    /// <summary>
    /// Returns true if the send loop is still running. When false, this BrokerSender
    /// should be replaced — its send loop has exited and it can no longer process batches.
    /// </summary>
    internal bool IsAlive => !_loopExited && !_sendLoopTask.IsCompleted;

    /// <summary>
    /// Requests cancellation of this BrokerSender's send loop without waiting for it to exit.
    /// Called during forceful shutdown so all BrokerSender loops begin exiting concurrently
    /// before DisposeAsync awaits each one.
    /// Uses synchronous Cancel() because this is a fire-and-forget context where we cannot await.
    /// Safe to call multiple times: TryComplete and Cancel are both idempotent.
    /// </summary>
    /// <remarks>
    /// Wrapped in try/catch because <c>Cancel()</c> invokes registered callbacks synchronously.
    /// If a callback ever throws, the exception must not prevent cancellation of remaining senders
    /// in the caller's foreach loop.
    /// </remarks>
    internal void RequestCancellation()
    {
        _eventChannel.Writer.TryComplete();
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException) { /* CTS already disposed by a concurrent DisposeAsync */ }
    }

    /// <summary>
    /// Bulk enqueue for the sender loop. Each batch is a separate channel event, so the send
    /// loop may observe a prefix if this producer thread is preempted between writes. The
    /// sender's request-wave coalescing window joins siblings that arrive in time.
    /// </summary>
    /// <remarks>
    /// Channel.TryWrite on unbounded channels always succeeds unless the channel is completed.
    /// Writes are deliberately not treated as one atomic publication.
    /// </remarks>
    public void EnqueueBulk(List<ReadyBatch> batches)
    {
        ChannelWriter<SendLoopEvent> writer = _eventChannel.Writer;
        int rejectedIndex = -1;
        bool rerouteRejected = false;

        lock (_loopExitRedeliveryLock)
        {
            if (_loopExited)
            {
                rejectedIndex = 0;
                rerouteRejected = true;
            }
            else
            {
                for (int i = 0; i < batches.Count; i++)
                {
                    _enqueuedPartitions.Add(batches[i].TopicPartition);
                    if (!writer.TryWrite(SendLoopEvent.NewBatch(batches[i])))
                    {
                        rejectedIndex = i;
                        break;
                    }
                }
            }
        }

        if (rejectedIndex < 0)
        {
            SignalEnqueueWhileHoldArmed();
            return;
        }

        // Channel completion during disposal keeps the existing fail behavior. A batch that
        // raced an unexpected loop exit is handed to the replacement sender instead.
        for (int i = rejectedIndex; i < batches.Count; i++)
        {
            if (rerouteRejected)
            {
                RerouteRejectedBatch(batches[i], batches[i].Generation);
            }
            else
            {
                FailEnqueuedBatch(batches[i], batches[i].Generation);
            }
        }
    }

    /// <summary>
    /// Synchronous enqueue for the reroute callback (called from BrokerSender's send loop
    /// when a retry discovers the leader moved). TryWrite on unbounded channel always succeeds
    /// unless the channel is completed.
    /// </summary>
    public void Enqueue(ReadyBatch batch)
    {
        Enqueue(batch, batch.Generation);
    }

    internal void Enqueue(ReadyBatch batch, int expectedGeneration)
    {
        if (!batch.TryAcquireResourcePin(expectedGeneration))
        {
            return;
        }

        bool reroute = false;
        bool enqueued = false;
        try
        {
            lock (_loopExitRedeliveryLock)
            {
                if (_loopExited)
                {
                    reroute = true;
                }
                else
                {
                    TopicPartition topicPartition = batch.TopicPartition;
                    _enqueuedPartitions.Add(topicPartition);

                    if (batch.IsLoopExitRedelivery)
                    {
                        // Recovery pre-dates normal work already owned by this sender.
                        batch.LoopExitRedeliveryOrder = ++_nextLoopExitRedeliveryOrder;
                        _loopExitRedeliveries.Enqueue((batch, expectedGeneration));
                        _eventChannel.Writer.TryWrite(SendLoopEvent.Unmute());
                        enqueued = true;
                    }
                    else
                    {
                        enqueued = _eventChannel.Writer.TryWrite(
                            SendLoopEvent.NewBatch(batch, expectedGeneration));
                    }
                }
            }
        }
        finally
        {
            batch.ReleaseResourcePin();
        }

        if (reroute)
        {
            RerouteRejectedBatch(batch, expectedGeneration);
        }
        else if (!enqueued)
        {
            FailEnqueuedBatch(batch, expectedGeneration);
        }
        else
        {
            SignalEnqueueWhileHoldArmed();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SignalEnqueueWhileHoldArmed()
    {
        if (Volatile.Read(ref _signalEnqueuesWhileHoldArmed) != 0)
        {
            _anyResponseCompleted.Signal();
        }
    }

    private void RerouteRejectedBatch(ReadyBatch batch, int expectedGeneration)
    {
        if (_redeliverAfterLoopExit && _rerouteBatch is not null)
        {
            try
            {
                // KafkaProducer disposes a crashed sender as soon as its first survivor
                // creates the replacement. Callers that already captured this sender can
                // still race in afterward; they must follow that same replacement path.
                // Producer disposal is guarded by the reroute callback itself.
                _rerouteBatch(batch, expectedGeneration);
                return;
            }
            catch (Exception ex)
            {
                try
                {
                    FailAndCleanupBatch(batch, expectedGeneration, ex);
                }
                catch (Exception cleanupEx)
                {
                    LogBatchCleanupStepFailed(cleanupEx, _brokerId);
                }

                return;
            }
        }

        FailEnqueuedBatch(batch, expectedGeneration);
    }

    private void FailEnqueuedBatch(ReadyBatch batch, int expectedGeneration)
    {
        if (!batch.TryAcquireResourcePin(expectedGeneration))
        {
            return;
        }

        try
        {
            if (batch.IsRetry)
            {
                batch.IsRetry = false;
                UnmutePartition(batch.TopicPartition);
            }
        }
        finally
        {
            batch.ReleaseResourcePin();
        }

        FailAndCleanupBatch(batch, expectedGeneration,
            new ObjectDisposedException(nameof(BrokerSender)));
    }

    /// <summary>
    /// Main send loop: drains events from the unified channel, coalesces batches by partition,
    /// and sends pipelined requests. Single-threaded: coalescing is deterministically FIFO.
    ///
    /// New batches, partition unmutes, and pipelined response completions flow through
    /// <see cref="_eventChannel"/>. A capacity-one sender uses its direct response signal instead,
    /// avoiding a redundant channel event. The loop processes responses inline like Java Kafka's
    /// Sender.poll() model.
    /// </summary>
    private async Task SendLoopAsync(CancellationToken cancellationToken)
    {
        ChannelReader<SendLoopEvent> eventReader = _eventChannel.Reader;
        int maxCoalesce = (int)Math.Clamp(
            (long)_options.MaxInFlightRequestsPerConnection * 4,
            4L,
            MaxCoalescedBatchesPerPass);

        var coalescedPartitions = new HashSet<TopicPartition>();
        var carryOver = new PartitionCarryOver();
        var drainList = new List<BatchReference>();

        var coalescedBatches = new ReadyBatch[maxCoalesce];
        int[] coalescedGenerations = new int[maxCoalesce];
        int coalescedCount = 0;
        // Sum individually framed batch sizes, matching RecordAccumulator.Drain's
        // conservative request budget across batches from separate drain passes.
        long coalescedRequestBudgetUsed = 0L;
        (int QuietMicroseconds, int MaximumMicroseconds) waveCoalesceBounds = SelectWaveCoalesceBounds(_options.LingerMs);
        long waveCoalesceMaxTicks = MicrosecondsToStopwatchTicks(waveCoalesceBounds.MaximumMicroseconds);
        long waveCoalesceQuietTicks = MicrosecondsToStopwatchTicks(waveCoalesceBounds.QuietMicroseconds);
        bool waveCoalesceArmed = true;
        var waveCoalesceGate = new WaveCoalesceGate();

        // Pre-allocate reusable response lookup dictionary to avoid per-response allocation.
        // Single-threaded: only accessed by the send loop, cleared after each use.
        var responseLookup = new Dictionary<ProduceResponseKey, ProduceResponsePartitionData>();

        // Pre-allocate reusable ProduceRequest structures.
        // The send loop is single-threaded. Acks.None single-connection sends can be
        // one write ahead, so that path gets a second scratch slot before reuse.
        var requestScratch = new ProduceRequestScratch(_options, _compressionCodecs, maxCoalesce);
        ProduceRequestScratch[] singleConnectionFireAndForgetScratches = _options.Acks == Acks.None
            ? new[] { requestScratch, new ProduceRequestScratch(_options, _compressionCodecs, maxCoalesce) }
            : Array.Empty<ProduceRequestScratch>();

        // Per-connection scratch and buckets for partition-affined multi-send.
        // Arrays are sized at the adaptive-scaling ceiling (matching the per-connection
        // field arrays) so scale events never resize them — entries beyond the current
        // connection count are created lazily on scale-up. When _connectionCount == 1,
        // only slot 0 is populated — no grouping overhead.
        int connectionCapacity = _pendingResponsesByConnection.Length;
        var scratches = new ProduceRequestScratch[connectionCapacity];
        scratches[0] = requestScratch; // Reuse the existing one for index 0
        for (int c = 1; c < _connectionCount; c++)
        {
            scratches[c] = new ProduceRequestScratch(_options, _compressionCodecs, maxCoalesce);
        }

        var connectionBuckets = new ConnectionBucket[connectionCapacity];
        for (int c = 0; c < _connectionCount; c++)
        {
            connectionBuckets[c].Batches = new ReadyBatch[maxCoalesce];
            connectionBuckets[c].Generations = new int[maxCoalesce];
        }

        // Send budgets are reused across sends and armed only when a send observes them
        // (see SendTimeout), so steady-state acked sends make no timer-queue calls.
        var sendTimeout = new SendTimeout(SendCoalescedTimeoutMs, cancellationToken);
        SendTimeout[] singleConnectionFireAndForgetTimeouts = _options.Acks == Acks.None
            ? new[]
            {
                new SendTimeout(SendCoalescedTimeoutMs, cancellationToken),
                new SendTimeout(SendCoalescedTimeoutMs, cancellationToken)
            }
            : Array.Empty<SendTimeout>();
        var pendingSingleConnectionFireAndForgetSend = default(ValueTask);
        bool hasPendingSingleConnectionFireAndForgetSend = false;
        int nextSingleConnectionFireAndForgetSlot = 0;

        // Pre-allocated array for parallel multi-connection sends. Each entry holds
        // a pending SendConnectionBucketAsync ValueTask so connections can flush concurrently
        // instead of sequentially (overlaps TCP FlushAsync waits across connections).
        ValueTask[] parallelSends = connectionCapacity > 1
            ? new ValueTask[connectionCapacity]
            : Array.Empty<ValueTask>();

        // Shared by all connection buckets dispatched in one send-loop iteration. Send
        // failures can complete concurrently, so PrepareDeferredNetworkRetry protects it.
        HashSet<string>? retryMetadataRefreshTopics = null;

        // Per-connection send budgets for multi-connection mode, reused across sends like
        // sendTimeout for single-connection. Entries beyond the current connection count are
        // created lazily on scale-up.
        SendTimeout[] bucketTimeouts = connectionCapacity > 1
            ? new SendTimeout[connectionCapacity]
            : Array.Empty<SendTimeout>();
        for (int c = 0; c < _connectionCount && c < bucketTimeouts.Length; c++)
        {
            bucketTimeouts[c] = new SendTimeout(SendCoalescedTimeoutMs, cancellationToken);
        }

        // Register shutdown token once — persists for the lifetime of the send loop.
        // Zero per-wait allocation: the signal uses an internal reusable timer for the
        // 100ms poll timeout, and this one-time registration handles shutdown cancellation.
        _anyResponseCompleted.RegisterShutdownToken(cancellationToken);

        // A non-cancellable wait lets the single-reader channel reuse its waiter. Complete the
        // writer once on shutdown instead of registering for cancellation on every empty read.
        using CancellationTokenRegistration closeEvents = cancellationToken.Register(
            static state => ((ChannelWriter<SendLoopEvent>)state!).TryComplete(), _eventChannel.Writer);
        Timer? routingRefreshTimer = null;

        async ValueTask AwaitPendingSingleConnectionFireAndForgetSendAsync()
        {
            if (!hasPendingSingleConnectionFireAndForgetSend)
            {
                return;
            }

            await pendingSingleConnectionFireAndForgetSend.ConfigureAwait(false);
            pendingSingleConnectionFireAndForgetSend = default;
            hasPendingSingleConnectionFireAndForgetSend = false;
        }

        // Records an UNEXPECTED loop exit (escaped exception) as opposed to shutdown —
        // set at the one catch site that knows, rather than derived in the finally from
        // shared state that a concurrent RequestCancellation mutates in two steps.
        bool crashed = false;

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                LogSendLoopIteration(_brokerId, carryOver.Count, _totalPendingResponseCount);
                bool transactionEnrollmentReady = false;
                // A pass that acquired the enrollment lease and then left early (continue).
                EndTransactionEnrollmentLeasePass();

                // Taken before this iteration polls, so a response that completes after the poll
                // is detected before the loop parks on the event channel (step 7).
                int responseCompletionsAtIterationStart = Volatile.Read(ref _responseCompletionCount);

                // ── 1. Poll pending responses (like Java's client.poll()) ──
                // Signal events (ResponseReady, Unmute) may have woken us up — processing
                // completed responses here handles them. Batch events stay in the channel
                // and are read lazily during coalescing (step 5) to avoid O(n²) carry-over growth.
                if (Volatile.Read(ref _totalPendingResponseCount) > 0)
                {
                    ProcessCompletedResponses(carryOver, cancellationToken, responseLookup);
                }

                // ── 2. Pick up send-failed retries ──
                // Process these through the common retriable-error path. In particular, a
                // stopped leader often fails before returning a ProduceResponse, so this is
                // the only point that can request fresh metadata before the stale route retries.
                while (_sendFailedRetries.TryDequeue(out (ReadyBatch Batch, int Generation) retry))
                {
                    if (retry.Batch.IsCurrentIncarnation(retry.Generation))
                    {
                        HandleRetriableBatch(
                            retry.Batch,
                            retry.Generation,
                            ErrorCode.NetworkException,
                            carryOver,
                            cancellationToken,
                            networkRetryPrepared: true);
                    }
                    else
                    {
                        LogStaleRetryBatchSkipped(_instanceId, _brokerId);
                    }
                }

                // Crash-recovered batches predate all work already owned by this replacement
                // sender. Persistent carry-over insertion preserves FIFO across loop cycles
                // while keeping every recovery ahead of send-failure retries and normal work.
                while (_loopExitRedeliveries.TryDequeue(out (ReadyBatch Batch, int Generation) redelivery))
                {
                    if (redelivery.Batch.IsCurrentIncarnation(redelivery.Generation))
                    {
                        // Older than everything this sender took from its channel, in the
                        // order the redeliveries were queued: negative and increasing.
                        redelivery.Batch.SenderArrivalOrder = ++_nextRedeliveryArrivalOrder;
                        carryOver.Add(new BatchReference(redelivery.Batch, redelivery.Generation));
                    }
                    else
                    {
                        LogStaleRetryBatchSkipped(_instanceId, _brokerId);
                    }
                }

                // After both retry intakes, so a send-failed retry or a crash-recovered retry
                // of the same partition is already in carry-over when the mute is decided.
                while (_deferredUnmutes.TryDequeue(out TopicPartition deferredUnmute))
                {
                    UnmuteUnlessRetryQueued(deferredUnmute, carryOver);
                }

                // ── 3. Handle timed-out requests (Java handleTimedOutRequests pattern) ──
                int pendingResponseCount = Volatile.Read(ref _totalPendingResponseCount);
                if (pendingResponseCount > 0
                    && (pendingResponseCount > 1
                        || carryOver.Count > 0
                        || !_sendFailedRetries.IsEmpty
                        || !_loopExitRedeliveries.IsEmpty
                        || IsRequestTimeoutDue()))
                {
                    HandleTimedOutRequests(carryOver, cancellationToken);
                }

                // ── 4. Epoch bump (Java-style client-side, KIP-360) ──
                // Usually synchronous: no network call, just epoch+1. Every partition restarts
                // its sequences at 0 on its next send under the new epoch (step 4c/5 hold it
                // until its old-epoch batches are answered), which is what the broker accepts
                // as the start of the new epoch. When the epoch space of the producer ID is
                // exhausted (short.MaxValue), the producer replaces the ID through
                // InitProducerId and this await suspends the send loop until the new ID is
                // known or the earliest delivery deadline the loop owns, whichever comes
                // first (AwaitProducerIdResetAsync). A producer whose epoch already
                // moved past staleEpoch (another sender bumped, or a successor of an already
                // recovered batch reports the same rejection) just returns the current state.
                int staleEpoch = Volatile.Read(ref _epochBumpRequestedForEpoch);
                if (staleEpoch >= 0 && _bumpEpoch is not null)
                {
                    try
                    {
                        // A local bump completes synchronously. Replacing an exhausted producer
                        // ID is a network round trip the producer retries for up to
                        // max.block.ms; the loop waits for it no longer than the earliest
                        // delivery deadline it owns, or delivery.timeout.ms would be overrun
                        // by up to max.block.ms for every batch of this broker.
                        ValueTask<ProducerIdAndEpoch> bump = _bumpEpoch(
                            (short)staleEpoch, _epochBumpReason, cancellationToken);
                        if (bump.IsCompleted)
                        {
                            await bump.ConfigureAwait(false);
                        }
                        else
                        {
                            await AwaitProducerIdResetAsync(bump.AsTask(), carryOver, staleEpoch, cancellationToken)
                                .ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // The request is still cleared below. A flag that stays set parks every
                        // coalesced wave at the pre-send epoch check (step 6) and livelocks this
                        // sender for all partitions. The affected batches keep their retry backoff,
                        // are re-sent as they are, and re-signal if the broker rejects them again.
                        LogEpochBumpFailed(ex, staleEpoch);
                    }
                    finally
                    {
                        Interlocked.CompareExchange(ref _epochBumpRequestedForEpoch, -1, staleEpoch);
                    }
                }

                // ── 4c. Producer state for this iteration ──
                // One snapshot for coalescing and sending: the hold decision in step 5 and the
                // stamps in step 6 must agree on the state, or a partition could restart at
                // sequence 0 under a state newer than the one its pending batches carry.
                if (_getProducerState is not null)
                {
                    RefreshIterationProducerState(carryOver);

                    // Publish before draining the channel. A new mute with carry-over after a
                    // send always gets another iteration before the response-only wait.
                    int signalEnqueues = _sequenceRestartHoldArmed
                        || (!_muteOnSend && Volatile.Read(ref _mutedPartitionCount) > 0) ? 1 : 0;
                    if (_signalEnqueuesWhileHoldArmed != signalEnqueues)
                    {
                        Volatile.Write(ref _signalEnqueuesWhileHoldArmed, signalEnqueues);
                    }
                }

                // ── 4b. Adaptive connection scaling ──
                if (_adaptiveScalingEnabled)
                {
                    bool hasUnreadEvent = !_isIdempotent && eventReader.TryPeek(out _);
                    int scaledToCount = MaybeScaleConnections(carryOver, hasUnreadEvent);

                    if (scaledToCount == ScaleUpAwaitingSlotZeroDrain)
                    {
                        // The first adaptive scale replaces endpoint-cache slot 0 with the
                        // indexed group's distinct slot 0. Stop admitting new writes until
                        // every request on the old physical stream completes; otherwise a
                        // logically unchanged partition can cross streams and violate broker
                        // append order or idempotent sequence order.
                        await WaitForAnyResponseAsync(
                                SelectPendingResponseWaitMs(ComputeNextWakeupMs(carryOver)),
                                cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    if (scaledToCount > 0)
                    {
                        // Arrays are pre-sized at the scaling ceiling (scale targets are
                        // clamped to it) — just fill in any slots that have never been
                        // used. Entries persist across a scale-down for reuse on the next
                        // scale-up; the CTS entries are disposed in the send loop's
                        // finally block (scratches and buckets are plain managed objects).
                        for (int i = 0; i < scaledToCount; i++)
                        {
                            scratches[i] ??= new ProduceRequestScratch(_options, _compressionCodecs, maxCoalesce);
                            if (connectionBuckets[i].Batches is null)
                            {
                                connectionBuckets[i].Batches = new ReadyBatch[maxCoalesce];
                                connectionBuckets[i].Generations = new int[maxCoalesce];
                            }

                            bucketTimeouts[i] ??= new SendTimeout(SendCoalescedTimeoutMs, cancellationToken);
                        }
                    }
                }

                if (_connectionCount > 1)
                {
                    await AwaitPendingSingleConnectionFireAndForgetSendAsync().ConfigureAwait(false);
                }

                // ── 5. Coalesce ──
                coalescedPartitions.Clear();
                if (_partitionsWithRequeuedRetry.Count > 0)
                {
                    _partitionsWithRequeuedRetry.Clear();
                }

                coalescedCount = 0;
                coalescedRequestBudgetUsed = 0;

                // While a transaction abort settles its batches (the accumulator is closed to
                // appends), a batch this sender holds for a resend (a retry, or one carried over)
                // belongs to the aborting transaction. It is failed here, on the loop thread,
                // instead of being resent until the delivery timeout while the abort waits for it.
                // Only when carry-over exists: one field read and one volatile read per pass.
                if (carryOver.Count > 0
                    && _options.TransactionalId is not null
                    && _accumulator.TransactionalAppendsClosed)
                {
                    FailCarryOverForTransactionAbort(carryOver);
                }

                // Drain carry-over into temp list for iteration. Per-partition FIFO order
                // ensures oldest batch per partition is seen first (Java's Deque.pollFirst).
                drainList.Clear();
                bool hadCarryOver = carryOver.Count > 0;
                if (hadCarryOver)
                {
                    carryOver.DrainTo(drainList);
                }

                for (int i = 0; i < drainList.Count; i++)
                {
                    CoalesceBatch(drainList[i], coalescedBatches, coalescedGenerations, ref coalescedCount,
                        ref coalescedRequestBudgetUsed, coalescedPartitions, carryOver,
                        fromCarryOver: true);
                }

                // Read from the event channel lazily during coalescing (like main reads
                // from its bounded batch channel). Non-batch events are consumed as signals.
                // Carry-over budget: limit channel-read carry-overs so total carry-over
                // never exceeds maxCoalesce. This bounds carry-over growth while allowing
                // multi-partition workloads to fill all partition slots from the channel.
                // On main, the bounded channel (capacity 10) prevents this naturally;
                // the unbounded event channel needs an explicit budget instead.
                // A pending reroute barrier bypasses that budget to reach the marker;
                // carry-over can temporarily grow with the channel's pre-barrier backlog.
                {
                    int carryOverBudget = maxCoalesce - carryOver.Count;
                    int channelReads = 0;
                    int channelCarryOvers = 0;
                    while (((coalescedCount < maxCoalesce && channelReads < maxCoalesce)
                            || _rerouteBarriersPending > 0)
                        && eventReader.TryRead(out SendLoopEvent evt))
                    {
                        if (evt.Type == SendLoopEventType.NewBatch)
                        {
                            int carryBefore = carryOver.Count;
                            channelReads++;
                            CoalesceBatch(evt.GetBatchReference(), coalescedBatches, coalescedGenerations, ref coalescedCount,
                                ref coalescedRequestBudgetUsed, coalescedPartitions, carryOver,
                                fromCarryOver: false);
                            if (carryOver.Count > carryBefore)
                            {
                                channelCarryOvers++;
                                if (channelCarryOvers >= carryOverBudget && _rerouteBarriersPending == 0)
                                {
                                    break;
                                }
                            }
                        }
                        else if (evt.Type == SendLoopEventType.RerouteBarrier)
                        {
                            _rerouteBarriersPending--;
                        }
                        else if (evt.Type == SendLoopEventType.TransactionEnrollmentReady)
                        {
                            if (evt.EnrollmentError is not null)
                            {
                                FailPendingTransactionEnrollmentBatches(
                                    carryOver,
                                    _transactionEnrollmentPendingPartitions,
                                    evt.EnrollmentError);
                            }

                            _transactionEnrollmentPendingPartitions.Clear();
                            transactionEnrollmentReady = true;
                            break;
                        }
                        // ResponseReady/Unmute: consumed as wake-up signals, no data to process
                    }
                }

                if (carryOver.Count > 0)
                {
                    SweepExpiredCarryOver(carryOver);
                }

                if (carryOver.Count > 0 || coalescedCount == maxCoalesce)
                {
                    RecordSendLoopPressureIfScaleUseful();
                }

                // ── 5b. Form a request wave across known partitions ──
                // Sealed batches for one producer wave reach this broker over hundreds of
                // microseconds. Wait for a short quiet interval, extending it whenever another
                // distinct partition arrives, but never beyond the configured hard cap.
                //
                // Skip when all known partitions are already coalesced — any new batch from the
                // channel would be for an already-coalesced partition and get carried over, making
                // the spin pure waste. This is especially important for single-partition topics
                // where coalescedCount is always 1 and every MicroLinger iteration is wasted.
                if (waveCoalesceArmed
                    && coalescedCount > 0
                    && coalescedCount < maxCoalesce
                    && coalescedPartitions.Count < _knownPartitions.Count
                    && carryOver.Count == 0
                    && waveCoalesceGate.ShouldSpin(Stopwatch.GetTimestamp())
                    && ShouldMicroLinger(
                        coalescedBatches,
                        coalescedCount,
                        _options.TransactionalId is not null))
                {
                    waveCoalesceArmed = false;
                    int coalescedCountBeforeSpin = coalescedCount;
                    long started = Stopwatch.GetTimestamp();
                    long hardDeadline = started + waveCoalesceMaxTicks;
                    long quietDeadline = Math.Min(started + waveCoalesceQuietTicks, hardDeadline);
                    long previousArrival = 0L;
                    long maximumArrivalGap = 0L;
                    int additionalBatchCount = 0;
                    _onWaveCoalesceStarted?.Invoke();
                    // Probe once before consulting the deadline. A queued sibling must not be
                    // split into a later request solely because this thread was preempted here.
                    do
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!eventReader.TryRead(out SendLoopEvent evt))
                        {
                            // Fixed CPU spin never escalates to Sleep(1), so it preserves
                            // the configured microsecond deadline.
                            global::System.Threading.Thread.SpinWait(32);
                            continue;
                        }

                        if (evt.Type == SendLoopEventType.NewBatch)
                        {
                            int countBefore = coalescedCount;
                            CoalesceBatch(evt.GetBatchReference(), coalescedBatches, coalescedGenerations, ref coalescedCount,
                                ref coalescedRequestBudgetUsed, coalescedPartitions, carryOver,
                                fromCarryOver: false);
                            if (coalescedCount > countBefore)
                            {
                                long now = Stopwatch.GetTimestamp();
                                RecordWaveArrival(
                                    now,
                                    ref previousArrival,
                                    ref maximumArrivalGap,
                                    ref additionalBatchCount);
                                long tailTicks = SelectWaveCoalesceTailTicks(
                                    waveCoalesceQuietTicks,
                                    maximumArrivalGap,
                                    additionalBatchCount);
                                quietDeadline = Math.Min(now + tailTicks, hardDeadline);
                            }
                        }
                        else if (evt.Type == SendLoopEventType.RerouteBarrier)
                        {
                            _rerouteBarriersPending--;
                        }
                        else if (evt.Type == SendLoopEventType.TransactionEnrollmentReady)
                        {
                            if (evt.EnrollmentError is not null)
                            {
                                FailPendingTransactionEnrollmentBatches(
                                    carryOver,
                                    _transactionEnrollmentPendingPartitions,
                                    evt.EnrollmentError);
                            }

                            _transactionEnrollmentPendingPartitions.Clear();
                            transactionEnrollmentReady = true;
                            break;
                        }
                    }
                    while (coalescedCount < maxCoalesce
                           && coalescedPartitions.Count < _knownPartitions.Count
                           && Stopwatch.GetTimestamp() < quietDeadline);

                    waveCoalesceGate.OnSpinCompleted(
                        coalescedCount > coalescedCountBeforeSpin,
                        Stopwatch.GetTimestamp());
                }

                // ── 6. Send or wait ──
                if (_partitionsRerouting is not null)
                {
                    CompletePartitionReroutes(carryOver);
                }

                bool sentThisIteration = false;
                bool requeuedBlockedBuckets = false;
                if (coalescedCount > 0)
                {
                    int pendingCount = Volatile.Read(ref _totalPendingResponseCount);
                    if (pendingCount >= _totalMaxInFlight)
                    {
                        RecordSendLoopPressureIfScaleUseful();
                        LogWaitingForInFlightCapacity(_brokerId, pendingCount, _totalMaxInFlight);
                    }

                    long pendingBytes = Interlocked.Read(ref _totalPendingResponseBytes);
                    // Set once responses are processed or the loop awaits here. Until then nothing
                    // has muted a partition or recycled a batch since this pass coalesced them.
                    bool waitedForInFlight = false;
                    while (pendingCount >= _totalMaxInFlight
                        || (_connectionCount == 1 && pendingBytes >= _totalMaxInFlightBytes))
                    {
                        waitedForInFlight = true;
                        // Poll for completed responses to free in-flight slots.
                        ProcessCompletedResponses(carryOver, cancellationToken, responseLookup);
                        pendingCount = Volatile.Read(ref _totalPendingResponseCount);
                        pendingBytes = Interlocked.Read(ref _totalPendingResponseBytes);

                        if (pendingCount >= _totalMaxInFlight
                            || (_connectionCount == 1 && pendingBytes >= _totalMaxInFlightBytes))
                        {
                            RecordSendLoopPressureIfScaleUseful();

                            // Handle timed-out requests (Java pattern) to free zombie entries.
                            // Without this, the send loop blocks forever when a response task
                            // never completes.
                            HandleTimedOutRequests(carryOver, cancellationToken);
                            pendingCount = Volatile.Read(ref _totalPendingResponseCount);
                            pendingBytes = Interlocked.Read(ref _totalPendingResponseBytes);
                            if (pendingCount < _totalMaxInFlight
                                && (_connectionCount > 1 || pendingBytes < _totalMaxInFlightBytes))
                            {
                                break;
                            }

                            // Wait for any pending response to complete.
                            // Cannot use eventReader.WaitToReadAsync here — the channel may
                            // contain unread NewBatch events that cause immediate (synchronous)
                            // return, creating a spin loop that starves the thread pool and
                            // prevents I/O completion callbacks from running.
                            await WaitForAnyResponseAsync(
                                    SelectPendingResponseWaitMs(ComputeNextWakeupMs(carryOver)),
                                    cancellationToken)
                                .ConfigureAwait(false);
                            pendingCount = Volatile.Read(ref _totalPendingResponseCount);
                            pendingBytes = Interlocked.Read(ref _totalPendingResponseBytes);
                        }
                    }

                    // If a response processed during the in-flight wait muted a partition
                    // (retry scheduled), any coalesced batch for that partition must NOT be sent —
                    // it would arrive after the retry batch, violating ordering. Move muted
                    // batches back to carry-over so they're re-sent after the retry completes.
                    // This scan also drops recycled batches, so the compaction below is skipped.
                    if (waitedForInFlight && coalescedCount > 0)
                    {
                        int dst = 0;
                        for (int src = 0; src < coalescedCount; src++)
                        {
                            ReadyBatch batch = coalescedBatches[src];
                            int generation = coalescedGenerations[src];

                            if (!batch.IsCurrentIncarnation(generation))
                            {
                                LogStaleBatchInSendSkipped(_instanceId, _brokerId);
                                continue;
                            }

                            if (!batch.IsRetry
                                && (_mutedPartitions.ContainsKey(batch.TopicPartition)
                                    || _accumulator.IsMuted(batch.TopicPartition))
                                && !IsUnansweredPreviousStateBatchPastMute(batch))
                            {
                                // Normal batch whose partition was muted during the in-flight
                                // wait (a different batch for this partition triggered a retry).
                                // Must not send — it would arrive after the retry, violating order.
                                carryOver.AddAfterRetries(new BatchReference(batch, generation));
                            }
                            else
                            {
                                coalescedBatches[dst] = batch;
                                coalescedGenerations[dst] = generation;
                                dst++;
                            }
                        }

                        // Clear trailing slots so we don't hold stale references
                        for (int i = dst; i < coalescedCount; i++)
                        {
                            coalescedBatches[i] = null!;
                            coalescedGenerations[i] = 0;
                        }

                        coalescedCount = dst;
                    }

                    // If a response processed during the in-flight wait triggered an epoch
                    // bump request, we must NOT send the already-coalesced batches — they have
                    // stale epoch/sequences. Move them back to carry-over and loop back so the
                    // epoch bump (step 4) runs before re-coalescing.
                    if (coalescedCount > 0 && Volatile.Read(ref _epochBumpRequestedForEpoch) >= 0)
                    {
                        MoveCoalescedToCarryOver(
                            coalescedBatches, coalescedGenerations, ref coalescedCount, carryOver);
                        continue;
                    }

                    if (coalescedCount > 0)
                    {
                        int throttleDelayMs = GetRemainingBrokerThrottleMs();
                        if (throttleDelayMs > 0)
                        {
                            MoveCoalescedToCarryOver(
                                coalescedBatches, coalescedGenerations, ref coalescedCount, carryOver);
                            SweepExpiredCarryOver(carryOver);

                            if (carryOver.Count == 0)
                            {
                                continue;
                            }

                            int nextDeadlineMs = ComputeNextWakeupMs(carryOver);

                            // Keep polling already-sent requests while new sends are throttled.
                            // Their acknowledgements must not wait behind the broker delay.
                            if (Volatile.Read(ref _totalPendingResponseCount) > 0)
                            {
                                int responseWaitMs = ComputeThrottledResponseWaitMs(
                                    throttleDelayMs,
                                    nextDeadlineMs);
                                await WaitForAnyResponseAsync(responseWaitMs, cancellationToken)
                                    .ConfigureAwait(false);
                                continue;
                            }

                            int delayMs = Math.Min(throttleDelayMs, nextDeadlineMs);
                            if (delayMs > 0)
                            {
                                // A transactional sender waits out the throttle on the response
                                // signal, so a transaction abort (WakeForTransactionAbort) can cut
                                // it short and fail the carry-over; a spurious early wake only
                                // recomputes the remaining throttle on the next pass.
                                if (_options.TransactionalId is not null)
                                {
                                    await WaitForAnyResponseAsync(delayMs, cancellationToken)
                                        .ConfigureAwait(false);
                                }
                                else
                                {
                                    await _delayForThrottle(delayMs, cancellationToken).ConfigureAwait(false);
                                }
                            }

                            continue;
                        }
                    }

                    if (coalescedCount > 0)
                    {
                        // One recycling check per pass: the muted-partition scan above already
                        // made it when the loop waited for in-flight capacity, with no await since.
                        if (!waitedForInFlight)
                        {
                            coalescedCount = CompactCurrentBatches(coalescedBatches, coalescedGenerations, coalescedCount);
                            if (coalescedCount == 0)
                            {
                                continue;
                            }
                        }

                        if (_isTransactional() && _tryEnsurePartitionsInTransaction is not null)
                        {
                            _transactionEnrollmentFailedPartitions.Clear();
                            TransactionPartitionEnrollmentResult enrollment = _tryEnsurePartitionsInTransaction(
                                coalescedBatches,
                                coalescedCount,
                                _transactionEnrollmentCompleted,
                                _transactionEnrollmentPendingPartitions,
                                _transactionEnrollmentFailedPartitions);
                            if (enrollment.Error is not null)
                            {
                                FailCoalescedTransactionEnrollmentBatches(
                                    coalescedBatches,
                                    coalescedGenerations,
                                    ref coalescedCount,
                                    _transactionEnrollmentFailedPartitions,
                                    enrollment.Error);
                                _transactionEnrollmentPendingPartitions.Clear();
                                MoveCoalescedToCarryOver(
                                    coalescedBatches,
                                    coalescedGenerations,
                                    ref coalescedCount,
                                    carryOver);
                                continue;
                            }

                            if (enrollment.AcquiredEnrollmentLease && !_transactionEnrollmentLeasePass)
                            {
                                // Held until this pass has written its requests; each written
                                // request then holds the lease until it is claimed.
                                _transactionEnrollmentLeasePass = true;
                                Interlocked.Increment(ref _transactionEnrollmentLeaseHolds);
                            }

                            if (!enrollment.IsEnrolled)
                            {
                                MoveEnrollmentPendingToCarryOver(
                                    coalescedBatches,
                                    coalescedGenerations,
                                    ref coalescedCount,
                                    carryOver,
                                    _transactionEnrollmentPendingPartitions);
                                if (coalescedCount == 0)
                                {
                                    continue;
                                }
                            }
                        }

                        // The abort fence at the write commit point. A transaction abort that
                        // closed the accumulator after this pass's carry-over check (for example
                        // during the enrollment step above) must not get a new request it would
                        // then wait for. None of these batches has a request outstanding, so
                        // they fail here instead. One volatile read per coalesced send, for a
                        // transactional producer only.
                        if (_options.TransactionalId is not null && _accumulator.TransactionalAppendsClosed)
                        {
                            // Clear the retry mutes of these batches, as a send would.
                            FinalizeCoalescedRetries(coalescedBatches, coalescedCount, carryOver);
                            FailCoalescedForTransactionAbort(
                                coalescedBatches, coalescedGenerations, ref coalescedCount);
                            continue;
                        }

                        LogSendingCoalesced(_brokerId, coalescedCount);
                        if (TraceBatchLifecycle)
                        {
                            for (int si = 0; si < coalescedCount; si++)
                            {
                                coalescedBatches[si].AppendDiag('S');
                            }
                        }

                        if (_connectionCount == 1)
                        {
                            // === Single-connection fast path (no grouping overhead) ===
                            // Every coalesced batch is sent now (the epoch bump check passed),
                            // so clear IsRetry and unmute partitions.
                            FinalizeCoalescedRetries(coalescedBatches, coalescedCount, carryOver);

                            // The send owns its scratch's arrays. The coalesced batches were
                            // checked for recycling just above with no await since, so they are
                            // handed over without another scan; the send's resource pins make
                            // the final check.
                            int countToSend = coalescedCount;
                            int slot = 0;
                            ProduceRequestScratch sendScratch;
                            if (_options.Acks == Acks.None)
                            {
                                slot = nextSingleConnectionFireAndForgetSlot;
                                nextSingleConnectionFireAndForgetSlot = 1 - nextSingleConnectionFireAndForgetSlot;
                                sendScratch = singleConnectionFireAndForgetScratches[slot];
                            }
                            else
                            {
                                sendScratch = scratches[0];
                            }

                            Array.Copy(coalescedBatches, sendScratch.Batches, countToSend);
                            Array.Copy(coalescedGenerations, sendScratch.Generations, countToSend);
                            Array.Clear(coalescedBatches, 0, coalescedCount);
                            Array.Clear(coalescedGenerations, 0, coalescedCount);
                            coalescedCount = 0;

                            if (_options.Acks == Acks.None)
                            {
                                // The single-connection fire-and-forget path starts the next write
                                // before awaiting the previous flush. Fence these partitions before
                                // starting the write so a newer same-partition batch stays in
                                // carry-over while other partitions can still use the open slot.
                                MutePartitionsForSend(sendScratch.Batches, countToSend);

                                SendTimeout slotTimeout = singleConnectionFireAndForgetTimeouts[slot];
                                slotTimeout.Restart();

                                ValueTask currentSend = SendCoalescedAsync(
                                    sendScratch,
                                    countToSend,
                                    0,
                                    carryOver,
                                    slotTimeout);

                                if (hasPendingSingleConnectionFireAndForgetSend)
                                {
                                    try
                                    {
                                        await pendingSingleConnectionFireAndForgetSend.ConfigureAwait(false);
                                    }
                                    catch
                                    {
                                        try
                                        {
                                            await currentSend.ConfigureAwait(false);
                                        }
                                        catch { }

                                        throw;
                                    }
                                }

                                pendingSingleConnectionFireAndForgetSend = currentSend;
                                hasPendingSingleConnectionFireAndForgetSend = true;
                            }
                            else
                            {
                                sendTimeout.Restart();

                                await SendCoalescedAsync(sendScratch, countToSend,
                                        0, carryOver, sendTimeout)
                                    .ConfigureAwait(false);
                            }

                            sentThisIteration = true;
                        }
                        else
                        {
                            // === Multi-connection path ===

                            HashSet<string> metadataRefreshTopics = retryMetadataRefreshTopics ??=
                                new HashSet<string>(StringComparer.Ordinal);
                            metadataRefreshTopics.Clear();

                            // Distribute coalesced batches into per-connection buckets.
                            // Dense broker-partition affinity keeps each partition's batches on
                            // one connection for CPU cache locality and sequence ordering.
                            // Note: when ConnectionsPerBroker exceeds the partition count, some
                            // connections will be idle. Adaptive scaling handles this naturally
                            // by scaling down unused connections.
                            for (int i = 0; i < coalescedCount; i++)
                            {
                                int connIdx = GetConnectionForPartition(coalescedBatches[i].TopicPartition);
                                ref ConnectionBucket bucket = ref connectionBuckets[connIdx];
                                bucket.Batches[bucket.Count] = coalescedBatches[i];
                                bucket.Generations[bucket.Count] = coalescedGenerations[i];
                                bucket.Count++;
                            }

                            Array.Clear(coalescedBatches, 0, coalescedCount);
                            Array.Clear(coalescedGenerations, 0, coalescedCount);
                            coalescedCount = 0;

                            // Count buckets with batches to avoid O(N) scans in the wait loop.
                            int remainingBuckets = 0;
                            for (int c = 0; c < _connectionCount; c++)
                            {
                                if (connectionBuckets[c].HasBatches)
                                {
                                    remainingBuckets++;
                                }
                            }

                            MarkDispatchableBuckets(connectionBuckets, carryOver);

                            // Fire all eligible connection sends concurrently so TCP
                            // FlushAsync waits overlap instead of serializing.
                            int pendingSendCount = 0;
                            for (int c = 0; c < _connectionCount; c++)
                            {
                                if (!connectionBuckets[c].Dispatch)
                                {
                                    continue;
                                }

                                connectionBuckets[c].Dispatch = false;

                                SendTimeout bucketTimeout = bucketTimeouts[c];
                                bucketTimeout.Restart();
                                parallelSends[pendingSendCount++] = SendConnectionBucketAsync(c, connectionBuckets,
                                    scratches[c], carryOver, metadataRefreshTopics, bucketTimeout);
                            }

                            int completedSends = await AwaitParallelSendsAsync(parallelSends, pendingSendCount)
                                .ConfigureAwait(false);
                            if (completedSends > 0)
                            {
                                sentThisIteration = true;
                            }

                            remainingBuckets -= completedSends;

                            // Do not wait here for a saturated connection. Requeue its batches
                            // so the outer loop can read fresh events and keep other connections
                            // busy. Step 7 waits for a response when no bucket made progress.
                            if (remainingBuckets > 0)
                            {
                                requeuedBlockedBuckets = true;
                                for (int c = 0; c < _connectionCount; c++)
                                {
                                    ref ConnectionBucket bucket = ref connectionBuckets[c];
                                    if (!bucket.HasBatches)
                                    {
                                        continue;
                                    }

                                    MoveCoalescedToCarryOver(
                                        bucket.Batches, bucket.Generations, ref bucket.Count, carryOver);
                                }

                                _onBlockedBucketRequeued?.Invoke();
                            }
                        }
                    }
                    else
                    {
                        // coalescedCount dropped to 0 (all batches moved to carry-over for
                        // muted partitions). Nothing to send; array already cleared by
                        // the muting loop above.
                        coalescedCount = 0;
                    }
                }
                else
                {
                    // No batches were coalesced at all — nothing to clear.
                    coalescedCount = 0;
                }

                // Keep forming request waves while the pipeline is busy. Without rearming here,
                // only the first request after an idle period can coalesce adjacent partitions.
                // The gate suppresses the spin itself once it proves fruitless on this workload.
                if (sentThisIteration)
                {
                    waveCoalesceArmed = true;
                }

                // Every request of this pass is written (or was never sent), so the pass's own
                // hold on the enrollment lease ends before the loop waits.
                EndTransactionEnrollmentLeasePass();

                // ── 7. Compute timeout and wait ──
                if (transactionEnrollmentReady)
                {
                    continue;
                }

                int waitPendingCount = Volatile.Read(ref _totalPendingResponseCount);
                if (carryOver.Count == 0
                    && waitPendingCount == 0
                    && _sendFailedRetries.IsEmpty
                    && _loopExitRedeliveries.IsEmpty
                    && _deferredUnmutes.IsEmpty)
                {
                    if (hasPendingSingleConnectionFireAndForgetSend && !eventReader.TryPeek(out _))
                    {
                        _onIdlePendingSendAwaitStarted?.Invoke();
                        await AwaitPendingSingleConnectionFireAndForgetSendAsync().ConfigureAwait(false);

                        // A failed write queues its batches for retry without posting an event and
                        // leaves their partitions muted, so no later append can wake this loop for
                        // them. Re-check before the untimed wait so the retry runs after backoff.
                        // A write that fails fatally or past its deadline instead defers its
                        // unmute, whose wake event an earlier step of this iteration may have
                        // consumed; re-check it too, or the partition stays muted while idle.
                        if (!_sendFailedRetries.IsEmpty
                            || !_loopExitRedeliveries.IsEmpty
                            || !_deferredUnmutes.IsEmpty)
                        {
                            continue;
                        }
                    }

                    ReleaseRetainedConnectionsIfBrokerIdle();

                    // Fully idle — wait for any event (new batch, response, unmute). While an
                    // indexed route remains retained, periodically recheck whether this broker
                    // still leads any partitions so an unused socket can become reapable.
                    _onIdleWaitStarted?.Invoke();
                    bool refreshRouting = Volatile.Read(ref _retainedConnectionIndexCount) > 0
                        && _options.ConnectionsMaxIdleMs >= 0;
                    if (refreshRouting)
                    {
                        // A callback racing disarm can only cause an extra poll. It never cancels
                        // a later wait or touches a connection from the timer thread.
                        routingRefreshTimer ??= new Timer(
                            static state => ((ChannelWriter<SendLoopEvent>)state!).TryWrite(SendLoopEvent.Unmute()),
                            _eventChannel.Writer,
                            Timeout.Infinite,
                            Timeout.Infinite);
                        routingRefreshTimer.Change(
                            Math.Clamp(_options.ConnectionsMaxIdleMs / 2, 1000, 60000),
                            Timeout.Infinite);
                    }

                    if (!await eventReader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
                    {
                        break;
                    }

                    if (refreshRouting)
                    {
                        routingRefreshTimer!.Change(Timeout.Infinite, Timeout.Infinite);
                    }

                    waveCoalesceArmed = true;
                }
                else if (carryOver.Count > 0 && sentThisIteration)
                {
                    // Carry-over exists and we sent batches — loop immediately to process
                    // responses and re-coalesce. Carry-over batches that were blocked by
                    // duplicate-partition will coalesce next time (coalescedPartitions is cleared).
                }
                else if (waitPendingCount > 0)
                {
                    // When we just sent successfully with no carry-over (no muted partitions)
                    // and have in-flight capacity, use the event channel as the unified wait
                    // source. The channel receives both NewBatch events (from the sender loop)
                    // and ResponseReady events (from _responseCompletionCallback).
                    // This wakes the send loop on whichever arrives first, enabling pipelining:
                    // new batches can be sent immediately using remaining in-flight slots
                    // without waiting for the previous response to complete first.
                    //
                    // In multi-broker setups where each broker receives only 2 partitions per
                    // linger cycle, this eliminates dead time where the BrokerSender waits for
                    // a response while new batches sit unprocessed in the channel.
                    //
                    // Can pipeline: progress was made, no muted carry-over that could
                    // generate stale channel events, and in-flight capacity remains.
                    // A request limit of 1 always fills capacity and takes the response-wait path.
                    // Non-idempotent producers can still pipeline batches for other partitions;
                    // their same-partition batches remain in carry-over while muted.
                    bool canPipeline = sentThisIteration
                        && carryOver.Count == 0
                        && waitPendingCount < _totalMaxInFlight
                        && (_connectionCount > 1
                            || Interlocked.Read(ref _totalPendingResponseBytes) < _totalMaxInFlightBytes);

                    if (canPipeline)
                    {
                        // Coalescing consumes ResponseReady events as plain wake-ups (step 5). A
                        // response that completed after this iteration polled may have had its
                        // event consumed there, and the channel would not wake the loop for it
                        // again: go around once more to process it.
                        if (Volatile.Read(ref _responseCompletionCount) != responseCompletionsAtIterationStart)
                        {
                            continue;
                        }

                        // The channel wait has no deadline of its own, and a shared client's
                        // connection may time out later than this producer's requests do.
                        ArmRequestTimeoutWake(carryOver);

                        // Note: if this wakes on a ResponseReady event, the freed in-flight slot
                        // is only visible after ProcessCompletedResponses runs at the top of the
                        // next iteration — not in this one.
                        if (!await eventReader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
                        {
                            break;
                        }
                    }
                    else if (requeuedBlockedBuckets)
                    {
                        // A queued same-connection batch makes WaitToReadAsync complete
                        // synchronously and can starve response callbacks. Poll briefly so
                        // fresh work for another connection waits at most 1 ms while the
                        // guaranteed asynchronous yield lets acknowledgements make progress.
                        await WaitForAnyResponseAsync(BlockedBucketPollIntervalMs, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        // Either carry-over exists (muted partitions may generate stale events),
                        // or at in-flight capacity limit, or no progress was made this iteration —
                        // wait for a response only.
                        await WaitForAnyResponseAsync(
                                SelectPendingResponseWaitMs(ComputeNextWakeupMs(carryOver)),
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                else if (carryOver.Count > 0)
                {
                    if (hasPendingSingleConnectionFireAndForgetSend)
                    {
                        await AwaitPendingSingleConnectionFireAndForgetSendAsync().ConfigureAwait(false);
                        continue;
                    }

                    // Carry-over exists but no pending responses (e.g. retry backoff waiting).
                    // Timed wait — loop back after earliest retry backoff or delivery deadline.
                    int wakeupMs = ComputeNextWakeupMs(carryOver);
                    if (wakeupMs > 0)
                    {
                        await WaitForNoPendingCarryOverAsync(wakeupMs, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
        catch (Exception ex)
        {
            LogSendLoopFailed(ex, _brokerId);
            crashed = true;
        }
        finally
        {
            routingRefreshTimer?.Dispose();
            UnregisterInflightCompletionWake();
            EndTransactionEnrollmentLeasePass();
            EmitPartitionLimitedDiagnostic(Dekaf.MonotonicClock.GetMilliseconds());

            bool redeliver = crashed
                && Volatile.Read(ref _disposed) == 0
                && _rerouteBatch is not null;
            List<TopicPartition>? crashBarriers = null;

            // Mark this sender dead BEFORE disposing surviving batches: when the loop exited
            // unexpectedly, batches are handed back through the reroute callback, which goes
            // via GetOrCreateBrokerSender — IsAlive must already be false there so a fresh
            // replacement is built instead of re-enqueueing into this completed channel.
            lock (_loopExitRedeliveryLock)
            {
                if (redeliver)
                {
                    // Fence every partition accepted by this sender before publishing its
                    // death. Replacement senders consult the accumulator mute, so newer work
                    // cannot be sent during survivor discovery and handoff.
                    crashBarriers = new List<TopicPartition>(_enqueuedPartitions.Count);
                    foreach (TopicPartition topicPartition in _enqueuedPartitions)
                    {
                        _accumulator.MutePartition(topicPartition);
                        crashBarriers.Add(topicPartition);
                    }
                }

                _redeliverAfterLoopExit = redeliver;
                _loopExited = true;
            }

            try
            {
                try
                {
                    await AwaitPendingSingleConnectionFireAndForgetSendAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogSendLoopFailed(ex, _brokerId);
                }

                sendTimeout.Dispose();
                for (int c = 0; c < singleConnectionFireAndForgetTimeouts.Length; c++)
                {
                    singleConnectionFireAndForgetTimeouts[c].Dispose();
                }

                for (int c = 0; c < bucketTimeouts.Length; c++)
                {
                    bucketTimeouts[c]?.Dispose();
                }

                _eventChannel.Writer.TryComplete();

                // Shutdown (close/disposal) permanently fails surviving batches — the producer
                // is going away. An UNEXPECTED loop exit (escaped exception) must not drop them:
                // the producer is still healthy and replaces this sender on the next drain, so
                // every surviving batch is redelivered through the reroute callback instead.
                // Idempotent sequencing keeps redelivery of already-written requests safe — the
                // batch keeps its sequence and the broker dedupes.
                if (redeliver)
                {
                    LogSendLoopExitRedelivery(_brokerId);
                }

                var disposedException = new ObjectDisposedException(nameof(BrokerSender));
                List<BatchReference>? recoveredBatches = redeliver ? new List<BatchReference>() : null;
                HashSet<(ReadyBatch Batch, int Generation)>? recoveredBatchSet = redeliver ? new HashSet<(ReadyBatch Batch, int Generation)>() : null;

                // Disposition order preserves per-partition FIFO for redelivery:
                // in-flight pending responses hold the oldest batches, then already-recovered work,
                // send-failed retries, this pass's coalesced head, carry-over, and channel backlog.
                CleanupPendingResponsesOnLoopExit(
                    redeliver,
                    disposedException,
                    recoveredBatches,
                    recoveredBatchSet);

                while (_loopExitRedeliveries.TryDequeue(out (ReadyBatch Batch, int Generation) redelivery))
                {
                    if (redelivery.Batch.IsCurrentIncarnation(redelivery.Generation))
                    {
                        CollectOrFailOnLoopExit(
                            new BatchReference(redelivery.Batch, redelivery.Generation),
                            redeliver, disposedException,
                            recoveredBatches, recoveredBatchSet);
                    }
                }

                while (_sendFailedRetries.TryDequeue(out (ReadyBatch Batch, int Generation) retry))
                {
                    if (retry.Batch.IsCurrentIncarnation(retry.Generation))
                    {
                        CollectOrFailOnLoopExit(
                            new BatchReference(retry.Batch, retry.Generation),
                            redeliver, disposedException,
                            recoveredBatches, recoveredBatchSet);
                    }
                }

                for (int i = 0; i < coalescedCount; i++)
                {
                    if (coalescedBatches[i].IsCurrentIncarnation(coalescedGenerations[i]))
                    {
                        CollectOrFailOnLoopExit(
                            new BatchReference(coalescedBatches[i], coalescedGenerations[i]),
                            redeliver, disposedException,
                            recoveredBatches, recoveredBatchSet);
                    }
                }

                Array.Clear(coalescedBatches, 0, coalescedCount);
                Array.Clear(coalescedGenerations, 0, coalescedCount);

                DisposeCarryOverBatchesOnLoopExit(carryOver, redeliver, disposedException,
                    recoveredBatches, recoveredBatchSet);

                // Drain remaining events — only NewBatch events carry batches that need cleanup.
                // ResponseReady and Unmute events are lightweight signals with no data.
                while (eventReader.TryRead(out SendLoopEvent evt))
                {
                    if (evt.Type == SendLoopEventType.NewBatch)
                    {
                        BatchReference batchRef = evt.GetBatchReference();
                        if (batchRef.IsCurrentIncarnation())
                        {
                            CollectOrFailOnLoopExit(batchRef, redeliver, disposedException,
                                recoveredBatches, recoveredBatchSet);
                        }
                    }
                }

                if (recoveredBatches is not null)
                {
                    // All recovery mute references were registered before the first callback,
                    // so even synchronous completion cannot expose a later sibling or newer work.
                    for (int i = 0; i < recoveredBatches.Count; i++)
                    {
                        BatchReference batchRef = recoveredBatches[i];
                        if (batchRef.IsCurrentIncarnation())
                        {
                            RedeliverOrFailOnLoopExit(batchRef.Batch, batchRef.Generation,
                                redeliver: true, disposedException);
                        }
                    }
                }
            }
            finally
            {
                if (crashBarriers is not null)
                {
                    for (int i = 0; i < crashBarriers.Count; i++)
                    {
                        _accumulator.UnmutePartition(crashBarriers[i]);
                    }
                }

                // Unmute all partitions this BrokerSender had muted in the accumulator.
                // Without this, partitions stay permanently muted after BrokerSender disposal,
                // preventing Ready()/Drain() from ever picking up queued batches for those
                // partitions. This causes orphaned batch timeouts on slow CI runners where
                // transient connection errors kill the send loop while retries are pending.
                foreach ((TopicPartition tp, _) in _mutedPartitions)
                {
                    _accumulator.UnmutePartition(tp);
                }

                _mutedPartitions.Clear();
                Interlocked.Exchange(ref _mutedPartitionCount, 0);
                Interlocked.Exchange(ref _mutedPartitionHighWatermark, 0);
            }
        }
    }

    /// <summary>
    /// Processes a single batch for coalescing. Retry batches unmute their partition and are
    /// coalesced ahead of normal batches. Muted or duplicate-partition batches are carried over.
    /// Extracted to avoid duplicating the logic for carry-over and channel sources.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CoalesceBatch(
        BatchReference batchRef,
        ReadyBatch[] coalescedBatches,
        int[] coalescedGenerations,
        ref int coalescedCount,
        ref long coalescedRequestBudgetUsed,
        HashSet<TopicPartition> coalescedPartitions,
        PartitionCarryOver carryOver,
        bool fromCarryOver)
    {
        // Batch may have been returned to pool or re-rented by a racing owner before
        // the send loop sees this reference. Skip silently; the original owner already
        // failed/completed it, and the current owner must not be touched.
        if (!batchRef.IsCurrentIncarnation())
        {
            LogStaleBatchInSendSkipped(_instanceId, _brokerId);
            return;
        }

        ReadyBatch batch = batchRef.Batch;

        // First sight of the batch in this send loop: its place in its partition's retry order
        // (PartitionCarryOver.AddAfterRetries). One increment and one field write per batch.
        if (!fromCarryOver)
        {
            batch.SenderArrivalOrder = ++_nextArrivalOrder;
        }

        RefreshPartitionRouting();

        // Track distinct partitions this broker serves for MicroLinger skip optimization.
        _knownPartitions.Add(batch.TopicPartition);

        if (batch.IsRetry)
        {
            // Check delivery deadline before re-sending. Without this, a retrying batch
            // can loop past HandleRetriableBatch's deadline check indefinitely when the
            // broker keeps returning fast retriable errors — the batch is coalesced/sent/
            // responded/retried in a tight loop, and SweepExpiredCarryOver never sees it
            // because it's already drained from carry-over by the time the sweep runs.
            long now = Stopwatch.GetTimestamp();
            if (now >= batch.StopwatchCreatedTicks + _options.DeliveryTimeoutTicks)
            {
                LogDeliveryTimeoutExceeded(_brokerId, batch.TopicPartition.Topic, batch.TopicPartition.Partition);
                UnmuteUnlessRetryQueued(batch.TopicPartition, carryOver);
                TimeSpan elapsed = Stopwatch.GetElapsedTime(batch.StopwatchCreatedTicks);
                FailAndCleanupBatch(batch, CreateDeliveryTimeoutException(
                    elapsed,
                    $"Delivery timeout exceeded for {batch.TopicPartition.Topic}-{batch.TopicPartition.Partition} during retry coalesce"));
                return;
            }

            // An older retry of this partition went back to carry-over earlier in this pass.
            // An elapsed backoff of its own is no reason to wake: it takes the older retry's
            // (0 when that one is blocked by something else, such as a sequence-restart hold).
            if (_partitionsWithRequeuedRetry.Count > 0
                && _partitionsWithRequeuedRetry.TryGetValue(batch.TopicPartition, out long olderRetryNotBefore))
            {
                if (olderRetryNotBefore > batch.RetryNotBefore || now >= batch.RetryNotBefore)
                {
                    batch.RetryNotBefore = olderRetryNotBefore;
                }

                RequeueBatch(carryOver, batchRef, fromCarryOver);
                return;
            }

            // Check backoff — carry over if backoff hasn't elapsed
            if (batch.RetryNotBefore > 0 && now < batch.RetryNotBefore)
            {
                _partitionsWithRequeuedRetry[batch.TopicPartition] = batch.RetryNotBefore;
                RequeueBatch(carryOver, batchRef, fromCarryOver);
                return;
            }

            // Non-idempotent retries have no sequence numbers to reconcile requests that
            // were already written after the failed batch. Keep the partition muted until
            // that same-connection pipeline drains, then order the retry before new work.
            // Split children are retries too. They bypass the normal mute, so check
            // the outstanding write before a successor can consume the retry mute.
            if ((!_isIdempotent || (_getProducerState is not null && !_muteOnSend))
                && HasResponseBlockingRetry(batch.TopicPartition))
            {
                // Only a response can release this retry. An elapsed backoff would poll every millisecond.
                batch.RetryNotBefore = 0;
                _partitionsWithRequeuedRetry[batch.TopicPartition] = 0;
                RequeueBatch(carryOver, batchRef, fromCarryOver);
                return;
            }

            // Check if leader changed (synchronous cache check — no async needed)
            if (_rerouteBatch is not null)
            {
                BrokerNode? leader = _metadataManager.TryGetCachedPartitionLeader(
                    batch.TopicPartition.Topic, batch.TopicPartition.Partition);
                if (leader is not null && leader.NodeId != _brokerId)
                {
                    // Leader moved to different broker — unmute and reroute
                    LogRetryRerouted(_brokerId, batch.TopicPartition.Topic, batch.TopicPartition.Partition, leader.NodeId);
                    batch.RetryNotBefore = 0;
                    if (!batch.IsLoopExitRedelivery)
                    {
                        batch.IsRetry = false;
                    }

                    if (!_isIdempotent && _muteOnSend)
                    {
                        (_partitionsRerouting ??= []).Add(batch.TopicPartition);
                        // The producer publishes the barrier after its current drain is fully
                        // enqueued, including batches detached before this partition was muted.
                        _rerouteBarriersPending++;
                        if (_requestRerouteBarrier is not null)
                        {
                            _requestRerouteBarrier(this);
                        }
                        else
                        {
                            PublishRerouteBarrier();
                        }
                    }
                    else
                    {
                        UnmutePartition(batch.TopicPartition);
                    }

                    _rerouteBatch(batch, batchRef.Generation);
                    return;
                }
            }

            // A retry re-stamped under a new epoch restarts its partition at sequence 0 (step 6);
            // its successors under the old epoch must be answered first.
            if (ShouldHoldForSequenceRestart(batch))
            {
                // Its backoff has elapsed, and an elapsed backoff would make ComputeNextWakeupMs
                // return 0 and spin the loop for as long as the hold lasts (#4877). The hold ends
                // with an inflight answer, which the tracker's completion wake signals.
                batch.RetryNotBefore = 0;
                _partitionsWithRequeuedRetry[batch.TopicPartition] = 0;
                HoldForSequenceRestart(batchRef, carryOver, fromCarryOver);
                return;
            }

            // Retry batch: coalesce it ahead of newer batches.
            // NOTE: Do NOT clear IsRetry or unmute here. These are deferred to
            // FinalizeCoalescedRetries() after the epoch bump check passes.
            // If an epoch bump is pending, coalesced batches are moved back to
            // carry-over — they must retain their retry state and mute status.
            batch.RetryNotBefore = 0;

            if (CarryOverIfCoalescedLimitReached(
                    batchRef,
                    coalescedBatches,
                    coalescedCount,
                    coalescedRequestBudgetUsed,
                    carryOver,
                    fromCarryOver,
                    out int batchRequestBodySize))
            {
                _partitionsWithRequeuedRetry[batch.TopicPartition] = 0;
                return;
            }

            if (!coalescedPartitions.Add(batch.TopicPartition))
            {
                // Same partition already in this request (shouldn't happen — only one
                // retry per partition at a time). Carry over as safety net.
                RequeueBatch(carryOver, batchRef, fromCarryOver);
                return;
            }

            AddCoalescedBatch(
                batchRef,
                coalescedBatches,
                coalescedGenerations,
                ref coalescedCount,
                ref coalescedRequestBudgetUsed,
                batchRequestBodySize);
            return;
        }

        if (_partitionsRerouting is not null && _partitionsRerouting.Contains(batch.TopicPartition))
        {
            // A channel batch follows any unready suffix still owned by carry-over.
            if (!fromCarryOver
                && carryOver.Partitions.TryGetValue(batch.TopicPartition, out List<BatchReference>? queue) && queue.Count > 0)
            {
                RequeueBatch(carryOver, batchRef, fromCarryOver);
                return;
            }

            _rerouteBatch!(batch, batchRef.Generation);
            return;
        }

        // Normal batch: skip any local retry/recovery mute and crash barriers owned by
        // another sender. The accumulator check closes the handoff gap before the first
        // recovered batch reaches this replacement sender.
        bool locallyMuted = _transactionEnrollmentPendingPartitions.Contains(batch.TopicPartition)
            || _mutedPartitions.ContainsKey(batch.TopicPartition);
        if ((locallyMuted || _accumulator.IsMuted(batch.TopicPartition))
            && !IsUnansweredPreviousStateBatchPastMute(batch))
        {
            // Another sender can release its handoff mute during this pass. Reserve the
            // partition so a later channel batch cannot overtake this carried-over batch.
            if (!locallyMuted)
            {
                coalescedPartitions.Add(batch.TopicPartition);
            }

            LogPartitionMuted(_brokerId, batch.TopicPartition.Topic, batch.TopicPartition.Partition);
            batch.AppendDiag('O');
            RequeueBatch(carryOver, batchRef, fromCarryOver);
            return;
        }

        if (ShouldHoldForSequenceRestart(batch))
        {
            HoldForSequenceRestart(batchRef, carryOver, fromCarryOver);
            return;
        }

        if (CarryOverIfCoalescedLimitReached(
                batchRef,
                coalescedBatches,
                coalescedCount,
                coalescedRequestBudgetUsed,
                carryOver,
                fromCarryOver,
                out int normalBatchRequestBodySize))
        {
            // A smaller batch could still fit the remaining bytes. Reserve this partition
            // for the rest of the pass so it cannot overtake the head before sequencing.
            if (coalescedCount < coalescedBatches.Length)
            {
                coalescedPartitions.Add(batch.TopicPartition);
            }

            return;
        }

        // Ensure at most one batch per partition per coalesced request
        if (!coalescedPartitions.Add(batch.TopicPartition))
        {
            batch.AppendDiag('O');
            RequeueBatch(carryOver, batchRef, fromCarryOver);
            return;
        }

        AddCoalescedBatch(
            batchRef,
            coalescedBatches,
            coalescedGenerations,
            ref coalescedCount,
            ref coalescedRequestBudgetUsed,
            normalBatchRequestBodySize);
    }

    /// <summary>
    /// True for a batch that may pass its partition's retry or handoff mute: one sent under a
    /// previous producer state and not answered since (<see cref="KeepsPreviousStateStamp"/>),
    /// typically rerouted here after its leader moved. Its sequence is fixed, so the broker orders
    /// it whatever is sent first, and it is what the partition's held batches wait for: they cannot
    /// restart the partition under the new state until it is answered (#4873). Held behind their
    /// mute it would never be sent, and the partition would stall until every batch expired. A
    /// partition still enrolling in a transaction stays muted. With send-time muting (one request
    /// in flight) a partition never has two unanswered batches, and that batch's answer would lift
    /// the retry mute, so the mute is kept there. Muted partitions only, while the sequence-restart
    /// hold is armed (after a bump); otherwise one bool check.
    /// </summary>
    private bool IsUnansweredPreviousStateBatchPastMute(ReadyBatch batch)
    {
        return _sequenceRestartHoldArmed
            && !_muteOnSend
            && !_transactionEnrollmentPendingPartitions.Contains(batch.TopicPartition)
            && KeepsPreviousStateStamp(batch, _iterationProducerState!);
    }

    internal void PublishRerouteBarrier()
    {
        _eventChannel.Writer.TryWrite(SendLoopEvent.RerouteBarrier());
    }

    private void CompletePartitionReroutes(PartitionCarryOver carryOver)
    {
        if (_rerouteBarriersPending > 0)
        {
            return;
        }

        foreach (TopicPartition topicPartition in _partitionsRerouting!)
        {
            // An unready split suffix or a retry still in backoff can span passes. Its
            // successors stay behind the source mute until that suffix has transferred.
            if (carryOver.Partitions.TryGetValue(topicPartition, out List<BatchReference>? queue) && queue.Count > 0)
            {
                continue;
            }

            UnmutePartition(topicPartition);
            _partitionsRerouting.Remove(topicPartition);
        }

        if (_partitionsRerouting.Count == 0)
        {
            _partitionsRerouting = null;
        }
    }

    /// <summary>
    /// Serial transactional ProduceAsync traffic cannot enqueue another record until its sole
    /// completion resolves, so spinning for a co-temporal batch can never improve coalescing.
    /// </summary>
    internal static bool ShouldMicroLinger(
        ReadyBatch[] coalescedBatches,
        int coalescedCount,
        bool isTransactional)
    {
        if (!isTransactional || coalescedCount != 1)
        {
            return true;
        }

        ReadyBatch batch = coalescedBatches[0];
        return batch.RecordCount != 1 || batch.CompletionSourcesCount != 1;
    }

    /// <summary>
    /// True when a response partition belongs to the expected batch. The caller bounds its
    /// indexes into the pooled response arrays by the response's topic and partition counts.
    /// </summary>
    internal static bool IsMatchingResponsePartition(
        TopicPartition expected,
        short apiVersion,
        Guid expectedTopicId,
        in ProduceResponseTopicData responseTopic,
        int responsePartition)
    {
        return (apiVersion >= ProduceRequest.TopicIdVersion
                ? expectedTopicId == responseTopic.TopicId
                : expected.Topic == responseTopic.Name)
            && expected.Partition == responsePartition;
    }

    /// <summary>
    /// True when <paramref name="response"/> holds exactly one partition for each batch of
    /// <paramref name="pending"/>, in batch order, so the batches pair with the response
    /// positionally. Also reports whether every and whether any response partition succeeded,
    /// in the same pass.
    /// </summary>
    internal static bool MatchesRequestOrder(
        in PendingResponse pending,
        ProduceResponse response,
        out bool allPartitionsSucceeded,
        out bool anyPartitionSucceeded)
    {
        allPartitionsSucceeded = true;
        anyPartitionSucceeded = false;
        bool inOrder = true;
        int matched = 0;
        int count = pending.Count;
        short apiVersion = pending.ApiVersion;
        for (int t = 0; t < response.TopicCount; t++)
        {
            ref ProduceResponseTopicData topicResponse = ref response.Responses[t];
            for (int p = 0; p < topicResponse.PartitionCount; p++)
            {
                ref ProduceResponsePartitionData partitionResponse = ref topicResponse.PartitionResponses[p];
                if (partitionResponse.ErrorCode != ErrorCode.None)
                {
                    allPartitionsSucceeded = false;
                }
                else
                {
                    anyPartitionSucceeded = true;
                }

                if (inOrder)
                {
                    inOrder = matched < count
                        && pending.GetBatch(matched) is { } batch
                        && IsMatchingResponsePartition(
                            batch.TopicPartition,
                            apiVersion,
                            pending.GetTopicId(matched),
                            in topicResponse,
                            partitionResponse.Index);
                    matched++;
                }
            }
        }

        return inOrder && matched == count;
    }

    /// <summary>
    /// Keys every partition of <paramref name="response"/> for a response that does not follow
    /// request order. Reuses <paramref name="reusableLookup"/>, which the caller clears after use.
    /// </summary>
    private static Dictionary<ProduceResponseKey, ProduceResponsePartitionData> BuildResponseLookup(
        ProduceResponse response,
        short apiVersion,
        Dictionary<ProduceResponseKey, ProduceResponsePartitionData>? reusableLookup)
    {
        Dictionary<ProduceResponseKey, ProduceResponsePartitionData> lookup = reusableLookup
            ?? new Dictionary<ProduceResponseKey, ProduceResponsePartitionData>();
        for (int t = 0; t < response.TopicCount; t++)
        {
            ref ProduceResponseTopicData topicResponse = ref response.Responses[t];
            for (int p = 0; p < topicResponse.PartitionCount; p++)
            {
                ProduceResponseKey responseKey = apiVersion >= ProduceRequest.TopicIdVersion
                    ? ProduceResponseKey.FromId(topicResponse.TopicId, topicResponse.PartitionResponses[p].Index)
                    : ProduceResponseKey.FromName(topicResponse.Name, topicResponse.PartitionResponses[p].Index);
                lookup[responseKey] = topicResponse.PartitionResponses[p];
            }
        }

        return lookup;
    }

    private static int CountResponsePartitions(ProduceResponse response)
    {
        int partitions = 0;
        for (int t = 0; t < response.TopicCount; t++)
        {
            partitions += response.Responses[t].PartitionCount;
        }

        return partitions;
    }

    /// <summary>Debug logging only: the response's partitions in response order.</summary>
    private static string FormatResponseKeys(ProduceResponse response, short apiVersion)
    {
        var keys = new List<string>(CountResponsePartitions(response));
        for (int t = 0; t < response.TopicCount; t++)
        {
            ref ProduceResponseTopicData topicResponse = ref response.Responses[t];
            for (int p = 0; p < topicResponse.PartitionCount; p++)
            {
                int partition = topicResponse.PartitionResponses[p].Index;
                keys.Add(apiVersion >= ProduceRequest.TopicIdVersion
                    ? ProduceResponseKey.FromId(topicResponse.TopicId, partition).ToString()
                    : ProduceResponseKey.FromName(topicResponse.Name, partition).ToString());
            }
        }

        return string.Join(", ", keys);
    }

    internal static (int QuietMicroseconds, int MaximumMicroseconds) SelectWaveCoalesceBounds(int lingerMs)
    {
        if (lingerMs == 0)
        {
            return (ZeroLingerWaveCoalesceQuietMicroseconds, ZeroLingerWaveCoalesceMaxMicroseconds);
        }

        long lingerMicroseconds = (long)lingerMs * 1_000;
        long quietMicroseconds = Math.Clamp(
            lingerMicroseconds / WaveCoalesceLingerDivisor,
            1,
            WaveCoalesceQuietMicroseconds);
        long maximumMicroseconds = Math.Clamp(
            lingerMicroseconds * 2 / WaveCoalesceLingerDivisor,
            quietMicroseconds,
            WaveCoalesceMaxMicroseconds);
        return ((int)quietMicroseconds, (int)maximumMicroseconds);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RecordWaveArrival(
        long now,
        ref long previousArrival,
        ref long maximumArrivalGap,
        ref int additionalBatchCount)
    {
        if (additionalBatchCount > 0)
        {
            maximumArrivalGap = Math.Max(maximumArrivalGap, now - previousArrival);
        }

        previousArrival = now;
        additionalBatchCount++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long SelectWaveCoalesceTailTicks(
        long configuredQuietTicks,
        long maximumArrivalGapTicks,
        int additionalBatchCount)
    {
        // Preserve the full discovery window until two siblings establish a wave cadence.
        // Thereafter, stop paying the full quiet interval after the final sibling while
        // retaining enough slack for a sibling delayed by up to twice the widest observed gap.
        if (additionalBatchCount < 2)
        {
            return configuredQuietTicks;
        }

        long minimumTailTicks = Math.Max(1, configuredQuietTicks / WaveCoalesceTailDivisor);
        long arrivalTailTicks = maximumArrivalGapTicks * WaveCoalesceGapMultiplier;
        return Math.Min(configuredQuietTicks, Math.Max(minimumTailTicks, arrivalTailTicks));
    }

    private static long MicrosecondsToStopwatchTicks(long microseconds)
    {
        return Math.Max(1, microseconds * Stopwatch.Frequency / 1_000_000);
    }

    /// <summary>
    /// Origin timestamp for the governed delivery-delay sample of one request: the oldest
    /// per-batch governed origin (seal, capped at the linger deadline when sealing stalled —
    /// see <see cref="ReadyBatch.GovernedOriginTicks"/>).
    /// </summary>
    internal static long GetOldestBatchOriginTimestamp(ReadyBatch[] batches, int count)
    {
        long oldestBatchTimestamp = long.MaxValue;
        for (int i = 0; i < count; i++)
        {
            oldestBatchTimestamp = Math.Min(oldestBatchTimestamp, batches[i].GovernedOriginTicks);
        }

        return oldestBatchTimestamp == long.MaxValue ? 0 : oldestBatchTimestamp;
    }

    internal static long GetCommonAdmissionGeneration(ReadyBatch[] batches, int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        long generation = batches[0].AdmissionGeneration;
        if (generation <= 0)
        {
            return 0;
        }

        for (int i = 1; i < count; i++)
        {
            if (batches[i].AdmissionGeneration != generation)
            {
                return 0;
            }
        }

        return generation;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CarryOverIfCoalescedLimitReached(
        BatchReference batchRef,
        ReadyBatch[] coalescedBatches,
        int coalescedCount,
        long coalescedRequestBudgetUsed,
        PartitionCarryOver carryOver,
        bool fromCarryOver,
        out int batchRequestBodySize)
    {
        batchRequestBodySize = 0;
        if (coalescedCount < coalescedBatches.Length)
        {
            ReadyBatch candidateBatch = batchRef.Batch;
            batchRequestBodySize = ProduceRequestSizeCalculator.GetConservativeSingleBatchRequestBodySize(
                _options.TransactionalId,
                candidateBatch.TopicPartition.Topic,
                candidateBatch.EncodedSize);
            int maxRequestSize = _options.MaxRequestSize > 0
                ? _options.MaxRequestSize
                : ProduceRequestSizeCalculator.DefaultMaxRequestSize;
            if (coalescedCount == 0
                || coalescedRequestBudgetUsed + batchRequestBodySize <= maxRequestSize)
            {
                return false;
            }
        }

        ReadyBatch batch = batchRef.Batch;
        batch.AppendDiag('O');
        RequeueBatch(carryOver, batchRef, fromCarryOver);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RequeueBatch(
        PartitionCarryOver carryOver,
        BatchReference batchRef,
        bool fromCarryOver)
    {
        if (fromCarryOver)
        {
            carryOver.ReAddBeforeUnreadySuffix(batchRef);
        }
        else
        {
            carryOver.Add(batchRef);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddCoalescedBatch(
        BatchReference batchRef,
        ReadyBatch[] coalescedBatches,
        int[] coalescedGenerations,
        ref int coalescedCount,
        ref long coalescedRequestBudgetUsed,
        int batchRequestBodySize)
    {
        ReadyBatch batch = batchRef.Batch;
        if (TraceBatchLifecycle)
        {
            batch.AppendDiag('C');
        }

        coalescedBatches[coalescedCount] = batch;
        coalescedGenerations[coalescedCount] = batchRef.Generation;
        coalescedCount++;
        coalescedRequestBudgetUsed += batchRequestBodySize;
    }

    /// <summary>
    /// Closes the gaps <see cref="HoldUnsentForSequenceRestart"/> left in a request's batches,
    /// keeping their order. Recovery race only.
    /// </summary>
    private static int RemoveHeldBatches(ReadyBatch[] batches, int[] generations, int count)
    {
        int writeIdx = 0;
        for (int readIdx = 0; readIdx < count; readIdx++)
        {
            ReadyBatch batch = batches[readIdx];
            if (batch is null)
            {
                continue;
            }

            batches[writeIdx] = batch;
            generations[writeIdx] = generations[readIdx];
            writeIdx++;
        }

        for (int i = writeIdx; i < count; i++)
        {
            batches[i] = null!;
            generations[i] = 0;
        }

        return writeIdx;
    }

    private int CompactCurrentBatches(ReadyBatch[] batches, int[] generations, int count)
    {
        int writeIdx = 0;
        for (int readIdx = 0; readIdx < count; readIdx++)
        {
            ReadyBatch batch = batches[readIdx];
            int generation = generations[readIdx];
            if (!batch.IsCurrentIncarnation(generation))
            {
                LogStaleBatchInSendSkipped(_instanceId, _brokerId);
                continue;
            }

            batches[writeIdx] = batch;
            generations[writeIdx] = generation;
            writeIdx++;
        }

        for (int i = writeIdx; i < count; i++)
        {
            batches[i] = null!;
            generations[i] = 0;
        }

        return writeIdx;
    }

    private int AcquireResourcePins(ReadyBatch[] batches, int[] generations, int count)
    {
        int writeIdx = 0;
        for (int readIdx = 0; readIdx < count; readIdx++)
        {
            ReadyBatch batch = batches[readIdx];
            int generation = generations[readIdx];
            if (!batch.TryAcquireResourcePin(generation))
            {
                if (!_accumulator.TryCleanupFailedPreSerializationBatch(batch, generation))
                {
                    LogStaleBatchInSendSkipped(_instanceId, _brokerId);
                }

                continue;
            }

            batches[writeIdx] = batch;
            generations[writeIdx] = generation;
            writeIdx++;
        }

        for (int i = writeIdx; i < count; i++)
        {
            batches[i] = null!;
            generations[i] = 0;
        }

        return writeIdx;
    }

    private static void ReleaseResourcePins(ReadyBatch[] batches, int count)
    {
        for (int i = 0; i < count; i++)
        {
            batches[i]?.ReleaseResourcePin();
        }
    }

    private ValueTask<PipelinedResponse<ProduceResponse>> SendPipelinedAfterWriteAsync(
        IKafkaConnection connection,
        ProduceRequest request,
        short apiVersion)
    {
        if (connection is IKafkaPipelinedWriteCompletionConnection writeCompletionConnection)
        {
            return writeCompletionConnection.SendPipelinedAfterWriteAsync<ProduceRequest, ProduceResponse>(
                request,
                apiVersion,
                _cts.Token);
        }

        throw new InvalidOperationException(
            $"{nameof(BrokerSender)} requires {nameof(IKafkaPipelinedWriteCompletionConnection)} for pipelined produce sends; " +
            $"connection type '{connection.GetType().FullName}' cannot safely hold batch resources until the socket write completes.");
    }

    /// <summary>
    /// Finalizes retry batches that have been coalesced and are about to be sent.
    /// Called after the epoch bump check passes to ensure retry state is only cleared
    /// when the batch will actually be sent. If called during CoalesceBatch instead,
    /// an epoch bump check that moves batches back to carry-over would lose the retry
    /// state — causing the batch to be treated as a normal batch and sent out of order.
    /// The multi-connection path calls it per dispatched connection bucket for the same
    /// reason: a bucket blocked on a saturated connection goes back to carry-over (#3798).
    /// </summary>
    private void FinalizeCoalescedRetries(
        ReadyBatch[] batches,
        int count,
        PartitionCarryOver carryOver)
    {
        for (int i = 0; i < count; i++)
        {
            ReadyBatch batch = batches[i];
            if (batch.IsRetry)
            {
                batch.IsRetry = false;
                if (!carryOver.HasRetry(batch.TopicPartition))
                {
                    UnmutePartition(batch.TopicPartition);
                }
            }
        }
    }

    /// <summary>
    /// Marks the connection buckets that send in this pass, those whose connection has
    /// in-flight capacity, and finalizes the retries of those buckets only. A bucket blocked on
    /// a saturated connection goes back to carry-over with its retry state, so AddFirst keeps
    /// each retry ahead of newer retries of its partition (#3798). Every dispatched bucket is
    /// finalized before the first send of the wave starts. Send loop only; one check per
    /// connection and one per dispatched batch.
    /// </summary>
    internal void MarkDispatchableBuckets(ConnectionBucket[] connectionBuckets, PartitionCarryOver carryOver)
    {
        for (int c = 0; c < _connectionCount; c++)
        {
            ref ConnectionBucket bucket = ref connectionBuckets[c];
            bucket.Dispatch = bucket.HasBatches
                && _pendingResponsesByConnection[c].Count < _maxInFlight
                && Interlocked.Read(ref _pendingResponseBytesByConnection[c]) < _maxInFlightBytesPerConnection;
            if (bucket.Dispatch)
            {
                FinalizeCoalescedRetries(bucket.Batches, bucket.Count, carryOver);
            }
        }
    }

    private bool HasResponseBlockingRetry(TopicPartition topicPartition)
    {
        return HasInflightForPartition(GetConnectionForPartition(topicPartition), topicPartition, sequenceZeroOnly: _isIdempotent);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RecordSendLoopPressureIfScaleUseful()
    {
        if (IsPartitionPressureScaleUseful(
            _adaptiveScalingEnabled,
            _connectionCount,
            _maxConnectionsPerBroker,
            _knownPartitions.Count))
        {
            _sendLoopPressureEvents++;
        }
        else if (IsPartitionLimitedScalePressure(
                     _adaptiveScalingEnabled,
                     _connectionCount,
                     _maxConnectionsPerBroker,
                     _knownPartitions.Count))
        {
            _partitionLimitedPressureEvents++;
        }
    }

    /// <summary>
    /// Assigns <paramref name="batch"/> the next base sequence of its partition and registers it
    /// in the shared inflight tracker in one step (<see cref="RecordAccumulator.RegisterWithNextSequence"/>),
    /// restarting the partition at 0 first when it has not produced under
    /// <paramref name="sequenceState"/> yet (Java's <c>maybeUpdateProducerIdAndEpoch</c>) and no
    /// batch of any send loop that the broker may still receive comes before this one. Step 5
    /// already holds such a partition; the check here is the authoritative one, made under the
    /// lock every loop registers under, so it also covers a batch another loop registered after
    /// this loop's step 5 (#3385). When that check finds such a batch, nothing is claimed and this
    /// returns false: the caller holds the batch (<see cref="HoldUnsentForSequenceRestart"/>)
    /// instead of sending it under the previous state, where it would travel on another
    /// connection than the unresolved batch and could reach the leader first.
    /// <para/>
    /// Otherwise stamps the batch with the state its sequence belongs to: the one passed (only
    /// written when <paramref name="restamp"/>, for a batch sealed under another state), or the
    /// state the partition's counter still belongs to when this loop's snapshot is out of date.
    /// Then the hold is armed again, so the partition is held until that state's batches are
    /// answered and it can restart. Steady state: the registration the batch needs anyway, with
    /// the sequence claimed inside its lock.
    /// </summary>
    private bool RegisterWithNextSequence(ReadyBatch batch, ProducerIdAndEpoch? sequenceState, bool restamp)
    {
        TopicPartition topicPartition = batch.TopicPartition;
        RecordBatch recordBatch = batch.RecordBatch;
        ProducerIdAndEpoch? stampState = sequenceState;
        InflightEntry? entry = _accumulator.RegisterWithNextSequence(
            _inflightTracker, topicPartition, recordBatch.Records.Count, recordBatch.BaseSequence,
            ref stampState, out bool restarted);
        if (entry is null)
        {
            return false;
        }

        batch.InflightEntry = entry;
        recordBatch.BaseSequence = entry.BaseSequence;

        if (ReferenceEquals(stampState, sequenceState))
        {
            if (restamp)
            {
                recordBatch.ProducerId = stampState!.ProducerId;
                recordBatch.ProducerEpoch = stampState.Epoch;
            }

            if (restarted)
            {
                LogSequenceRestarted(_brokerId, topicPartition.Topic, topicPartition.Partition, stampState!.ProducerId, stampState.Epoch);
            }

            return true;
        }

        recordBatch.ProducerId = stampState!.ProducerId;
        recordBatch.ProducerEpoch = stampState.Epoch;
        _sequenceRestartHoldArmed = true;
        LogStampFollowsSequenceState(_brokerId, topicPartition.Topic, topicPartition.Partition,
            sequenceState!.Epoch, stampState.ProducerId, stampState.Epoch);
        return true;
    }

    /// <summary>
    /// Puts back a batch whose sequence restart <see cref="RegisterWithNextSequence"/> refused at
    /// send time: a batch of the previous state that another send loop registered after this
    /// loop's step 5 must be answered first, or an earlier successor behind a restart fence
    /// re-stamped first. The batch keeps its stamp, sequence and inflight entry (nothing was
    /// claimed) and goes back to the front of its partition's queue, exactly as a batch
    /// <see cref="CoalesceBatch"/> holds; step 5 now sees the other loop's batch in the tracker
    /// and holds the partition until it is answered. A send-time fence already taken for the batch
    /// is released, unless a retry of the partition still needs it. Recovery race only.
    /// </summary>
    private void HoldUnsentForSequenceRestart(ReadyBatch batch, int generation, PartitionCarryOver carryOver)
    {
        TopicPartition topicPartition = batch.TopicPartition;
        _sequenceRestartHoldArmed = true;
        _previousStateBatchInflight = true;
        if (_muteOnSend && !batch.IsLoopExitRedelivery)
        {
            UnmuteUnlessRetryQueued(topicPartition, carryOver);
        }

        LogSequenceRestartHeld(_brokerId, topicPartition.Topic, topicPartition.Partition, _iterationProducerState!.Epoch);
        _onSequenceRestartHeld?.Invoke(topicPartition);
        carryOver.AddFirst(new BatchReference(batch, generation));

        // The batch that refused the claim belongs to another loop and may be answered before
        // this loop registers for tracker completions. Go around once more: the next iteration
        // registers, then checks the tracker, and holds the batch or sends it.
        RegisterInflightCompletionWake();
        _anyResponseCompleted.Signal();
    }

    /// <summary>
    /// Waits for the producer ID reset, but not past the earliest delivery deadline of a batch
    /// this loop owns (queued or awaiting a response). When the deadline comes first the loop
    /// goes on: it expires what is due, keeps processing responses, and sends what it has under
    /// the old producer state, which is still valid for every partition the broker did not
    /// reject. The reset continues in the producer; its state is picked up in step 4c when it is
    /// published, the partitions restart lazily under it, and a batch rejected again meanwhile
    /// asks for the reset again and joins the one in flight. Cold path: once per exhausted epoch
    /// space, so the task and timer allocations are per 32767 bumps.
    /// </summary>
    private async ValueTask AwaitProducerIdResetAsync(
        Task<ProducerIdAndEpoch> reset,
        PartitionCarryOver carryOver,
        int staleEpoch,
        CancellationToken cancellationToken)
    {
        long deadlineTicks = GetEarliestDeliveryDeadlineTicks(carryOver);
        if (deadlineTicks == long.MaxValue)
        {
            await reset.ConfigureAwait(false);
            return;
        }

        // The deadline is a Stopwatch time and the timer runs on the coarser system tick, which
        // lets it fire several milliseconds early. Waking before the batch is due would send it
        // once more instead of expiring it, so wait again until the Stopwatch agrees.
        long waitedFrom = Stopwatch.GetTimestamp();
        while (true)
        {
            long remainingTicks = deadlineTicks - Stopwatch.GetTimestamp();
            if (remainingTicks < 0)
            {
                break;
            }

            long remainingMs = (long)(remainingTicks / s_stopwatchTicksPerMillisecond) + 1;
            try
            {
                await reset.WaitAsync(TimeSpan.FromMilliseconds(remainingMs), cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (TimeoutException)
            {
            }
        }

        LogProducerIdResetStillPending(
            _brokerId, staleEpoch, (long)Stopwatch.GetElapsedTime(waitedFrom).TotalMilliseconds);
        // Nobody awaits the reset any more; its failure is the producer's to report.
        _ = reset.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private long GetEarliestDeliveryDeadlineTicks(PartitionCarryOver carryOver)
    {
        long earliestCreatedTicks = long.MaxValue;
        foreach (List<BatchReference> queue in carryOver.Partitions.Values)
        {
            for (int i = 0; i < queue.Count; i++)
            {
                BatchReference batchRef = queue[i];
                if (batchRef.IsCurrentIncarnation())
                {
                    earliestCreatedTicks = Math.Min(earliestCreatedTicks, batchRef.Batch.StopwatchCreatedTicks);
                }
            }
        }

        for (int connIdx = 0; connIdx < _pendingResponsesByConnection.Length; connIdx++)
        {
            Span<PendingResponse> pendingList = CollectionsMarshal.AsSpan(_pendingResponsesByConnection[connIdx]);
            for (int i = 0; i < pendingList.Length; i++)
            {
                ref readonly PendingResponse pending = ref pendingList[i];
                for (int j = 0; j < pending.Count; j++)
                {
                    if (pending.IsSameIncarnation(j))
                    {
                        earliestCreatedTicks = Math.Min(earliestCreatedTicks, pending.GetBatch(j)!.StopwatchCreatedTicks);
                    }
                }
            }
        }

        return earliestCreatedTicks == long.MaxValue
            ? long.MaxValue
            : earliestCreatedTicks + _options.DeliveryTimeoutTicks;
    }

    /// <summary>
    /// Reads the producer state this iteration works under. When it changed, or while a batch
    /// stamped under a previous state is unresolved (its request still pending, or queued for a
    /// retry under that stamp), rebuilds the set of partitions such batches belong to so
    /// <see cref="CoalesceBatch"/> can hold the batch that would restart the partition, and checks
    /// the shared inflight tracker for such batches of other send loops. Steady state costs one
    /// delegate call and one reference compare per iteration; the pending, carry-over and tracker
    /// scans run only from a bump until the old-state batches are resolved.
    /// </summary>
    private void RefreshIterationProducerState(PartitionCarryOver carryOver)
    {
        ProducerIdAndEpoch state = _getProducerState!();
        if (!ReferenceEquals(state, _iterationProducerState))
        {
            _iterationProducerState = state;
            _sequenceRestartHoldArmed = true;
        }

        if (!_sequenceRestartHoldArmed)
        {
            return;
        }

        _partitionsPendingUnderPreviousState.Clear();
        bool retryKeepsPreviousStamp = false;
        _previousStateBatchInflight = false;
        if (state.Epoch >= 0)
        {
            CollectPartitionsPendingUnderOtherState(state, _partitionsPendingUnderPreviousState);
            retryKeepsPreviousStamp = CollectPartitionsQueuedUnderOtherState(
                state, carryOver, _partitionsPendingUnderPreviousState);

            // Registered before the check, so an entry answered after it still wakes this loop.
            RegisterInflightCompletionWake();
            _previousStateBatchInflight = _inflightTracker.AnyInflightPartition(
                static (topicPartition, arg) => arg.Accumulator.HasStaleSequenceState(topicPartition, arg.State),
                (Accumulator: _accumulator, State: state));
        }

        if (!_previousStateBatchInflight)
        {
            UnregisterInflightCompletionWake();
        }

        _sequenceRestartHoldArmed = retryKeepsPreviousStamp
            || _partitionsPendingUnderPreviousState.Count > 0
            || _previousStateBatchInflight;
    }

    private void RegisterInflightCompletionWake()
    {
        if (_inflightCompletionWakeRegistered)
        {
            return;
        }

        _inflightTracker.AddCompletionWaiter(_inflightCompletionWake);
        _inflightCompletionWakeRegistered = true;
    }

    private void UnregisterInflightCompletionWake()
    {
        if (!_inflightCompletionWakeRegistered)
        {
            return;
        }

        _inflightTracker.RemoveCompletionWaiter(_inflightCompletionWake);
        _inflightCompletionWakeRegistered = false;
    }

    /// <summary>
    /// Adds every partition whose oldest queued batch is a retry that keeps the stamp of a
    /// previous state (<see cref="KeepsPreviousStateStamp"/>): until that retry is answered the
    /// partition is as unresolved as if the request were still on the wire, and anything behind
    /// it that would restart the partition must wait. A kept-stamp retry that is not the oldest
    /// holds nothing: the batch ahead of it restarts the partition first (it was definitively
    /// rejected, so nothing after it was appended either), and the retry is re-stamped after it,
    /// as Java rewrites every in-flight batch of the partition that triggered a bump. Returns
    /// whether any queued retry keeps such a stamp, so the scan stays armed until none does.
    /// Runs only while armed, i.e. from a bump until the previous state's batches are resolved.
    /// </summary>
    private bool CollectPartitionsQueuedUnderOtherState(
        ProducerIdAndEpoch state,
        PartitionCarryOver carryOver,
        HashSet<TopicPartition> partitions)
    {
        if (carryOver.Count == 0)
        {
            return false;
        }

        bool retryKeepsPreviousStamp = false;
        foreach (List<BatchReference> queue in carryOver.Partitions.Values)
        {
            bool isOldest = true;
            for (int i = 0; i < queue.Count; i++)
            {
                BatchReference batchRef = queue[i];
                if (!batchRef.IsCurrentIncarnation())
                {
                    continue;
                }

                if (KeepsPreviousStateStamp(batchRef.Batch, state))
                {
                    retryKeepsPreviousStamp = true;
                    if (isOldest)
                    {
                        partitions.Add(batchRef.Batch.TopicPartition);
                    }
                }

                isOldest = false;
            }
        }

        return retryKeepsPreviousStamp;
    }

    /// <summary>
    /// True for a batch that was handed to the wire under a producer state other than
    /// <paramref name="state"/>, was not definitively rejected since (its inflight entry is
    /// completed when the broker answers OutOfOrderSequenceNumber, InvalidProducerEpoch or
    /// UnknownProducerId), and whose partition has not restarted under <paramref name="state"/>.
    /// The broker may hold the batch already, so it must be retried under its original stamp.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool KeepsPreviousStateStamp(ReadyBatch batch, ProducerIdAndEpoch state)
    {
        RecordBatch recordBatch = batch.RecordBatch;
        return batch.InflightEntry is not null
            && recordBatch.BaseSequence >= 0
            && recordBatch.ProducerEpoch >= 0
            && (recordBatch.ProducerEpoch != state.Epoch || recordBatch.ProducerId != state.ProducerId)
            && _accumulator.HasStaleSequenceState(batch.TopicPartition, state);
    }

    /// <summary>
    /// Adds the partition of every live batch in a pending request whose wire stamp names a
    /// producer ID/epoch other than <paramref name="state"/>. The stamps are the ones written
    /// at send time; a pending batch is never re-stamped, so they are exact.
    /// </summary>
    private void CollectPartitionsPendingUnderOtherState(
        ProducerIdAndEpoch state,
        HashSet<TopicPartition> partitions)
    {
        for (int connIdx = 0; connIdx < _pendingResponsesByConnection.Length; connIdx++)
        {
            Span<PendingResponse> pendingList = CollectionsMarshal.AsSpan(_pendingResponsesByConnection[connIdx]);
            for (int i = 0; i < pendingList.Length; i++)
            {
                ref readonly PendingResponse pending = ref pendingList[i];
                for (int j = 0; j < pending.Count; j++)
                {
                    if (!pending.IsSameIncarnation(j))
                    {
                        continue;
                    }

                    ReadyBatch batch = pending.GetBatch(j)!;
                    RecordBatch recordBatch = batch.RecordBatch;
                    if (recordBatch.ProducerEpoch != state.Epoch || recordBatch.ProducerId != state.ProducerId)
                    {
                        partitions.Add(batch.TopicPartition);
                    }
                }
            }
        }
    }

    /// <summary>
    /// True when sending <paramref name="batch"/> would restart its partition's sequences under
    /// this iteration's producer state while a batch the partition sent under a previous state is
    /// unresolved: still awaiting its response, or queued for a retry under its original stamp.
    /// Sending now would put sequence 0 of the new epoch ahead of an old-epoch batch that may yet
    /// be retried, and reorder the partition. A retry that keeps its previous stamp restarts
    /// nothing and is never held (it is what the partition is waiting for). One bool in steady state.
    /// <para/>
    /// The unresolved batch may belong to another send loop (#3385): when the partition's leader
    /// moves during a bump, the old-state batch is still pending on the previous leader's loop,
    /// or on its way here as a reroute, while this loop already has the partition's next batch.
    /// Sent now, that batch would restart the partition at sequence 0, and the rerouted batch,
    /// which the broker may already hold, would then be re-stamped and appended a second time.
    /// The shared inflight tracker covers that case: its entries are the batches sent and not yet
    /// answered, rejected or re-stamped, whichever loop sent them.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ShouldHoldForSequenceRestart(ReadyBatch batch)
    {
        return _sequenceRestartHoldArmed && ShouldHoldForSequenceRestartArmed(batch);
    }

    private bool ShouldHoldForSequenceRestartArmed(ReadyBatch batch)
    {
        TopicPartition topicPartition = batch.TopicPartition;
        bool pendingHere = _partitionsPendingUnderPreviousState.Contains(topicPartition);
        if (!pendingHere && !_previousStateBatchInflight)
        {
            return false;
        }

        ProducerIdAndEpoch state = _iterationProducerState!;
        if (!_accumulator.HasStaleSequenceState(topicPartition, state))
        {
            // Restarted, possibly by a rejected head ahead of its unanswered successors. They are
            // re-stamped behind the restart, so a batch that would claim a sequence (never sent,
            // or re-stamped from an earlier state) must not claim one ahead of them.
            return ClaimsSequence(batch, state)
                && _inflightTracker.IsRestartFencedBefore(topicPartition, batch.RecordBatch.BaseSequence);
        }

        if (KeepsPreviousStateStamp(batch, state))
        {
            return false;
        }

        // Only a batch ahead of this one in the partition holds it: a batch that was sent and then
        // definitively rejected (its own entry completed) restarts the partition ahead of any
        // unanswered successors, exactly as for this loop's own queued retries.
        return pendingHere
            || _inflightTracker.HasInflightBefore(topicPartition, batch.RecordBatch.BaseSequence);
    }

    /// <summary>
    /// True for a batch that takes a new sequence at send time: one never sent, or one stamped
    /// under a state other than <paramref name="state"/> (re-stamped). A retry that keeps its
    /// current-state sequence claims nothing.
    /// </summary>
    private static bool ClaimsSequence(ReadyBatch batch, ProducerIdAndEpoch state)
    {
        RecordBatch recordBatch = batch.RecordBatch;
        return recordBatch.BaseSequence < 0
            || recordBatch.ProducerEpoch != state.Epoch
            || recordBatch.ProducerId != state.ProducerId;
    }

    private void HoldForSequenceRestart(
        BatchReference batchRef,
        PartitionCarryOver carryOver,
        bool fromCarryOver)
    {
        TopicPartition topicPartition = batchRef.Batch.TopicPartition;
        LogSequenceRestartHeld(_brokerId, topicPartition.Topic, topicPartition.Partition, _iterationProducerState!.Epoch);
        _onSequenceRestartHeld?.Invoke(topicPartition);
        RequeueBatch(carryOver, batchRef, fromCarryOver);
    }

    /// <summary>
    /// Requeues an unsent request without changing retry state. Retries stay ahead of
    /// normal batches so quota waits and epoch bumps cannot reorder a partition.
    /// </summary>
    private void MoveCoalescedToCarryOver(
        ReadyBatch[] batches,
        int[] generations,
        ref int count,
        PartitionCarryOver carryOver)
    {
        for (int i = 0; i < count; i++)
        {
            ReadyBatch batch = batches[i];
            int generation = generations[i];
            if (!batch.IsCurrentIncarnation(generation))
            {
                LogStaleBatchInSendSkipped(_instanceId, _brokerId);
                continue;
            }

            var batchReference = new BatchReference(batch, generation);
            if (batch.IsRetry)
            {
                carryOver.AddFirst(batchReference);
            }
            else
            {
                carryOver.AddAfterRetries(batchReference);
            }
        }

        Array.Clear(batches, 0, count);
        Array.Clear(generations, 0, count);
        count = 0;
    }

    private void MoveEnrollmentPendingToCarryOver(
        ReadyBatch[] batches,
        int[] generations,
        ref int count,
        PartitionCarryOver carryOver,
        HashSet<TopicPartition> pendingPartitions)
    {
        int writeIdx = 0;
        for (int readIdx = 0; readIdx < count; readIdx++)
        {
            ReadyBatch batch = batches[readIdx];
            int generation = generations[readIdx];
            if (!batch.IsCurrentIncarnation(generation))
            {
                LogStaleBatchInSendSkipped(_instanceId, _brokerId);
                continue;
            }

            if (pendingPartitions.Contains(batch.TopicPartition))
            {
                var batchReference = new BatchReference(batch, generation);
                if (batch.IsRetry)
                {
                    carryOver.AddFirst(batchReference);
                }
                else
                {
                    carryOver.AddAfterRetries(batchReference);
                }

                continue;
            }

            batches[writeIdx] = batch;
            generations[writeIdx] = generation;
            writeIdx++;
        }

        Array.Clear(batches, writeIdx, count - writeIdx);
        Array.Clear(generations, writeIdx, count - writeIdx);
        count = writeIdx;
    }

    private void FailPendingTransactionEnrollmentBatches(
        PartitionCarryOver carryOver,
        HashSet<TopicPartition> pendingPartitions,
        Exception error)
    {
        foreach (TopicPartition topicPartition in pendingPartitions)
        {
            if (!carryOver.Partitions.TryGetValue(topicPartition, out List<BatchReference>? queue))
            {
                continue;
            }

            // Forward scan + single ClearQueue: repeated RemoveAt(0) would be O(n²), and
            // the queue can hold a deep retry backlog (bounded by BufferMemory, not
            // max-in-flight). Failing in place before removal also means an escaped
            // exception leaves unprocessed entries queued for the loop-exit sweep — the
            // old remove-then-finalize order could drop a batch (removed but not yet
            // failed) with no cleanup path.
            for (int i = 0; i < queue.Count; i++)
            {
                BatchReference batchReference = queue[i];
                if (!batchReference.IsCurrentIncarnation())
                {
                    LogStaleBatchInSendSkipped(_instanceId, _brokerId);
                    continue;
                }

                FailTransactionEnrollmentBatch(batchReference.Batch, batchReference.Generation, error);
            }

            carryOver.ClearQueue(queue);
        }
    }

    private void FailCoalescedTransactionEnrollmentBatches(
        ReadyBatch[] batches,
        int[] generations,
        ref int count,
        HashSet<TopicPartition> failedPartitions,
        Exception error)
    {
        int writeIdx = 0;
        for (int readIdx = 0; readIdx < count; readIdx++)
        {
            ReadyBatch batch = batches[readIdx];
            int generation = generations[readIdx];
            if (!batch.IsCurrentIncarnation(generation))
            {
                LogStaleBatchInSendSkipped(_instanceId, _brokerId);
                continue;
            }

            if (!failedPartitions.Contains(batch.TopicPartition))
            {
                batches[writeIdx] = batch;
                generations[writeIdx] = generation;
                writeIdx++;
                continue;
            }

            FailTransactionEnrollmentBatch(batch, generation, error);
        }

        Array.Clear(batches, writeIdx, count - writeIdx);
        Array.Clear(generations, writeIdx, count - writeIdx);
        count = writeIdx;
    }

    private void FailTransactionEnrollmentBatch(ReadyBatch batch, int generation, Exception error)
    {
        // Each step independently guarded: a finalize (unmute) hiccup must neither skip
        // failing the batch nor escape into the send loop's outer catch, where it would
        // tear down the whole sender over a single batch.
        try
        {
            FinalizeFailedTransactionEnrollmentRetry(batch);
        }
        catch (Exception finalizeError)
        {
            LogBatchCleanupStepFailed(finalizeError, _brokerId);
        }

        try
        {
            FailAndCleanupBatch(batch, generation, error);
        }
        catch (Exception cleanupError)
        {
            LogBatchCleanupStepFailed(cleanupError, _brokerId);
        }
    }

    private void FinalizeFailedTransactionEnrollmentRetry(ReadyBatch batch)
    {
        if (!batch.IsRetry)
        {
            return;
        }

        batch.IsRetry = false;
        UnmutePartition(batch.TopicPartition);
    }

    private void ObserveBrokerThrottleFallback(int throttleTimeMs)
    {
        if (_connectionPool is IBrokerThrottleProvider)
        {
            return;
        }

        _onBrokerThrottle?.Invoke(throttleTimeMs);

        if (throttleTimeMs <= 0)
        {
            return;
        }

        long now = _getTimestamp();
        long delayTicks = (long)Math.Ceiling(
            throttleTimeMs * (double)Stopwatch.Frequency / 1000);
        long throttleUntil = delayTicks >= long.MaxValue - now
            ? long.MaxValue
            : now + delayTicks;

        if (throttleUntil > _fallbackBrokerThrottleUntilTimestamp)
        {
            _fallbackBrokerThrottleUntilTimestamp = throttleUntil;
        }
    }

    private int GetRemainingBrokerThrottleMs()
    {
        if (_connectionPool is IBrokerThrottleProvider throttleProvider)
        {
            return throttleProvider.GetRemainingBrokerThrottleMilliseconds(_brokerId);
        }

        if (_fallbackBrokerThrottleUntilTimestamp == 0)
        {
            return 0;
        }

        long remainingTicks = _fallbackBrokerThrottleUntilTimestamp - _getTimestamp();
        if (remainingTicks <= 0)
        {
            _fallbackBrokerThrottleUntilTimestamp = 0;
            return 0;
        }

        long remainingMs = (long)Math.Ceiling(
            remainingTicks * 1000d / Stopwatch.Frequency);
        return (int)Math.Min(remainingMs, int.MaxValue);
    }

    /// <summary>
    /// Polls _pendingResponsesByConnection for completed response tasks and processes them inline.
    /// Equivalent to Java's Sender processing completed sends inside NetworkClient.poll().
    /// Claims completed entries before processing, then compacts their tombstones in place.
    /// This prevents exit cleanup from observing a returned array after an exception without
    /// adding allocations or quadratic List.RemoveAt shifts to the response hot path.
    /// </summary>
    private void ProcessCompletedResponses(
        PartitionCarryOver carryOver,
        CancellationToken cancellationToken,
        Dictionary<ProduceResponseKey, ProduceResponsePartitionData>? reusableResponseLookup = null)
    {
        // CRITICAL: Process responses in FORWARD order (oldest request first).
        // With multi-inflight, R1 and R2 may both complete with errors for the same partition.
        // Forward iteration ensures R1's retry batches are added to carry-over before R2's,
        // preserving per-partition FIFO ordering during the next coalescing pass.
        // Reverse iteration (swap-with-last O(1) removal) would process R2 before R1,
        // causing the newer batch to be coalesced first and violating ordering.
        bool anyAckedThisPass = false;
        long lastAckTimestamp = 0;
        for (int connIdx = 0; connIdx < _pendingResponsesByConnection.Length; connIdx++)
        {
            List<PendingResponse> pendingList = _pendingResponsesByConnection[connIdx];
            if (pendingList.Count == 0)
            {
                continue;
            }

            bool removedAny = false;
            // First entry this scan skipped as incomplete. A connection completes its responses
            // in request order, but an earlier response can complete after the scan skipped it
            // and before the scan reaches a later completed one. Going back keeps the order, so a
            // rejected batch is queued before a later batch of its partition is judged (#3823).
            int firstSkipped = -1;
            for (int i = 0; i < pendingList.Count; i++)
            {
                PendingResponse pending = pendingList[i];
                if (pending.IsClaimed)
                {
                    continue;
                }

                if (!pending.ResponseTask.IsCompleted)
                {
                    if (firstSkipped < 0)
                    {
                        firstSkipped = i;
                    }

                    continue;
                }

                if (firstSkipped >= 0 && pendingList[firstSkipped].ResponseTask.IsCompleted)
                {
                    // Restart at the skipped entry; the loop increment lands on it. Each restart
                    // claims that entry, so the scan ends. A skipped entry that is still
                    // incomplete means a genuine out-of-order completion: process as before.
                    i = firstSkipped - 1;
                    firstSkipped = -1;
                    continue;
                }

                pending = ClaimPendingResponseAt(connIdx, i);
                removedAny = true;
                PipelinedResponse<ProduceResponse> task = pending.ResponseTask;
                int count = pending.Count;
                ProduceResponse? responseToReturn = null;

                try
                {
                    if (task.IsFaulted || task.IsCanceled)
                    {
                        Exception ex;
                        try
                        {
                            _ = task.GetResult();
                            ex = new OperationCanceledException();
                        }
                        catch (Exception responseException)
                        {
                            ex = responseException;
                        }
                        // The batches below are retried, so this is recoverable: warn, not error.
                        LogResponseFailedRetrying(ex, _brokerId);
                        RecordTransportFailure(ex, duringConnectionSetup: false);
                        _pinnedConnections[connIdx] = null; // Invalidate only the affected connection

                        for (int j = 0; j < count; j++)
                        {
                            if (pending.IsSameIncarnation(j))
                            {
                                ReadyBatch faultedBatch = pending.GetBatch(j)!;
                                faultedBatch.AppendDiag('P'); // Faulted/cancelled response processed
                                try
                                {
                                    HandleRetriableBatch(faultedBatch, pending.GetGeneration(j), ErrorCode.NetworkException,
                                        carryOver, cancellationToken);
                                }
                                catch (Exception batchEx)
                                {
                                    try
                                    {
                                        FailAndCleanupBatch(faultedBatch, ex);
                                    }
                                    catch (Exception cleanupEx)
                                    {
                                        LogBatchCleanupStepFailed(cleanupEx, _brokerId);
                                    }

                                    LogBatchCleanupStepFailed(batchEx, _brokerId);
                                }
                            }
                        }

                        continue;
                    }

                    ProduceResponse response = task.GetResult();
                    responseToReturn = response;
                    ClearTransportFailure();
                    ObserveBrokerThrottleFallback(response.ThrottleTimeMs);
                    // Brokers answer partitions in request order, and ProduceRequestScratch.Build
                    // wrote this request's batches in the order PendingResponse holds them, so
                    // batch j normally pairs with the j-th response partition. The keyed lookup is
                    // the fallback for a response that is out of order or misses a partition.
                    Dictionary<ProduceResponseKey, ProduceResponsePartitionData>? responseLookup = null;
                    if (!MatchesRequestOrder(
                            in pending,
                            response,
                            out bool allPartitionsSucceeded,
                            out bool anyPartitionSucceeded))
                    {
                        responseLookup = BuildResponseLookup(response, pending.ApiVersion, reusableResponseLookup);
                    }

                    if (allPartitionsSucceeded && _unackedBudget is { } unackedBudget)
                    {
                        // Feed logical request bytes and direct timing into the broker window.
                        // Publication remains once per response pass, keeping the ack path O(1).
                        lastAckTimestamp = Stopwatch.GetTimestamp();
                        unackedBudget.OnAcked(
                            pending.DataBytes,
                            pending.DeliverySnapshotAtSend,
                            lastAckTimestamp);
                        anyAckedThisPass = true;
                    }
                    else if (anyPartitionSucceeded && _unackedBudget is { } partiallyAckedBudget)
                    {
                        // Mixed responses carry no cleanly attributable request timing, so they
                        // feed no window sample — but a delivered partition still proves the
                        // broker drains data, which must end the cold-start clamp.
                        partiallyAckedBudget.NotePartialDeliverySuccess();
                    }

                    // Diagnostic: log response content and expected batches for mismatch diagnosis
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        var debugBatches = new ReadyBatch[count];
                        for (int b = 0; b < count; b++)
                        {
                            debugBatches[b] = pending.GetBatch(b)!;
                        }

                        string batchKeys = FormatBatchKeys(debugBatches, count);
                        string respKeys = FormatResponseKeys(response, pending.ApiVersion);
                        int responsePartitionCount = CountResponsePartitions(response);
                        LogProduceResponseProcessed(_instanceId, _brokerId, task.Id, count, batchKeys,
                            responsePartitionCount, respKeys.Length > 0 ? respKeys : "(empty)");
                    }

                    ProcessResponseBatches(ref pending, response, responseLookup,
                        carryOver, cancellationToken, task.Id);
                }
                catch
                {
                    QueueDetachedPendingResponseForLoopExit(in pending);
                    throw;
                }
                finally
                {
                    // A ??=-allocated lookup (reusable was null) is a throwaway local, so only
                    // the caller's reused dictionary ever needs clearing. Guarded like every
                    // other step here so a throw cannot skip the pooled-array returns below.
                    try
                    {
                        reusableResponseLookup?.Clear();
                    }
                    catch (Exception clearEx)
                    {
                        LogBatchCleanupStepFailed(clearEx, _brokerId);
                    }

                    if (responseToReturn is not null)
                    {
                        try
                        {
                            responseToReturn.Return();
                        }
                        catch (Exception returnEx)
                        {
                            LogBatchCleanupStepFailed(returnEx, _brokerId);
                        }
                    }

                    ReturnPendingResponseArrays(in pending);
                }
            }

            if (removedAny)
            {
                CompactClaimedPendingResponses(pendingList);

                // Prevent unbounded capacity ratcheting: when the list shrinks well below
                // its internal array capacity, trim the excess. This is amortized — it only
                // fires when count drops below 1/4 of capacity, which happens infrequently
                // (e.g., after a burst of completions). TrimExcess() reallocates the internal
                // array to match Count, reclaiming the wasted capacity.
                // The > 16 guard avoids trimming tiny lists: with MaxInFlightRequestsPerConnection
                // defaulting to 5, normal-operation lists stay within 8-16 capacity and the
                // reallocation overhead would exceed the memory savings.
                if (pendingList.Capacity > 16 && pendingList.Count < pendingList.Capacity / 4)
                {
                    pendingList.TrimExcess();
                }

                // Check if any migrating partitions can be unfenced after responses completed
                if (_hasMigratingPartitions)
                {
                    int beforeCount = GetMigratingPartitionCount();
                    CompleteMigrations(connIdx);

                    if (!_hasMigratingPartitions)
                    {
                        LogPartitionMigrationComplete(_brokerId, beforeCount);
                    }
                }
            }
        }

        if (anyAckedThisPass)
        {
            _unackedBudget!.CompleteAckedPass(lastAckTimestamp);
        }
    }

    /// <summary>
    /// Processes per-partition results for a completed response. Extracted from the success path
    /// of the former ProcessCompletedResponses — handles response lookup, error codes, retries,
    /// epoch bump flagging, acknowledgement callbacks, and batch cleanup.
    /// </summary>
    private void ProcessResponseBatches(
        ref PendingResponse pending,
        ProduceResponse response,
        Dictionary<ProduceResponseKey, ProduceResponsePartitionData>? responseLookup,
        PartitionCarryOver carryOver,
        CancellationToken cancellationToken,
        int responseTaskId = 0)
    {
        int count = pending.Count;
        IReadOnlyList<NodeEndpoint> nodeEndpoints = response.NodeEndpoints;
        // Without a lookup, MatchesRequestOrder proved the response holds exactly one partition
        // per batch, in batch order: walk it in lockstep with the batches.
        int responseTopic = 0;
        int responsePartition = 0;

        for (int j = 0; j < count; j++)
        {
            // Advance the response cursor for every batch, including skipped ones.
            var orderedResponse = default(ProduceResponsePartitionData);
            if (responseLookup is null)
            {
                while (responsePartition == response.Responses[responseTopic].PartitionCount)
                {
                    responseTopic++;
                    responsePartition = 0;
                }

                orderedResponse = response.Responses[responseTopic].PartitionResponses[responsePartition++];
            }

            ReadyBatch? batch = pending.GetBatch(j);
            if (batch is null)
            {
                continue;
            }

            // Detect batch object recycling: if the batch was returned to pool AND
            // re-Initialize'd (new topic, _returnedToPool reset to 0), IsReturnedToPool
            // returns false but the generation won't match. Also catches the simpler case
            // where the batch is still in the pool (IsReturnedToPool = true).
            if (!pending.IsSameIncarnation(j))
            {
                LogBatchAlreadyReturnedToPool(_instanceId, responseTaskId, count, batch.DiagTrace);
                continue;
            }

            try
            {
                if (TraceBatchLifecycle)
                {
                    batch.AppendDiag('R');
                }

                string expectedTopic = batch.TopicPartition.Topic;
                int expectedPartition = batch.TopicPartition.Partition;

                // In request order the cursor already holds this batch's partition; the fallback
                // looks it up by key, and partitionResponse is consumed only when it was found.
                ProduceResponsePartitionData partitionResponse = orderedResponse;
                bool foundResponse = true;
                if (responseLookup is not null)
                {
                    ProduceResponseKey expectedKey = pending.ApiVersion >= ProduceRequest.TopicIdVersion
                        ? ProduceResponseKey.FromId(pending.GetTopicId(j), expectedPartition)
                        : ProduceResponseKey.FromName(expectedTopic, expectedPartition);
                    foundResponse = responseLookup.TryGetValue(expectedKey, out partitionResponse);
                }

                if (!foundResponse)
                {
                    // Log what the response actually contains for diagnosis.
                    // The response may be empty (broker didn't respond for this partition),
                    // or contain different topic-partitions than expected.
                    int responseTopicCount = responseLookup?.Count ?? 0;
                    string responseKeys = responseLookup is not null
                        ? string.Join(", ", responseLookup.Keys)
                        : "(null)";
                    LogNoResponseForPartition(_instanceId, expectedTopic, expectedPartition,
                        responseTopicCount, responseKeys, count, responseTaskId, batch.DiagTrace);
                    HandleRetriableBatch(batch, pending.GetGeneration(j), ErrorCode.NetworkException,
                        carryOver, cancellationToken);
                    pending.ClearBatch(j);
                    continue;
                }

                if (partitionResponse.ErrorCode == ErrorCode.DuplicateSequenceNumber)
                {
                    LogDuplicateSequenceNumber(expectedTopic, expectedPartition, partitionResponse.BaseOffset);
                }
                else if (partitionResponse.ErrorCode != ErrorCode.None)
                {
                    // A retry can still succeed. Count these records only at terminal completion.
                    batch.BrokerRejectionGeneration = pending.GetGeneration(j);

                    if (partitionResponse.ErrorCode == ErrorCode.MessageTooLarge
                        && batch.RecordCount > 1
                        && !batch.IsSendCompleted)
                    {
                        TopicPartition splitTopicPartition = batch.TopicPartition;
                        LogBatchSplit(
                            _brokerId,
                            splitTopicPartition.Topic,
                            splitTopicPartition.Partition,
                            batch.RecordCount);
                        MutePartition(splitTopicPartition);
                        try
                        {
                            CompleteInflightEntry(batch);
                            List<ReadyBatch>? splitRetries = _accumulator.SplitForSenderRetry(
                                batch,
                                pending.GetGeneration(j),
                                _senderRetryReadyCallback);
                            if (splitRetries is not null)
                            {
                                // ProcessCompletedResponses walks requests oldest-first. Put
                                // every child on that same retry path now, so a later response
                                // cannot publish a newer retry ahead of this split range.
                                for (int i = 0; i < splitRetries.Count; i++)
                                {
                                    ReadyBatch splitRetry = splitRetries[i];
                                    carryOver.AddAfterRetries(new BatchReference(
                                        splitRetry,
                                        splitRetry.Generation));
                                }

                                pending.ClearBatch(j);
                                continue;
                            }
                        }
                        catch
                        {
                            UnmuteUnlessRetryQueued(splitTopicPartition, carryOver);
                            throw;
                        }

                        UnmuteUnlessRetryQueued(splitTopicPartition, carryOver);
                    }

                    // An earlier batch of the partition under the same stamp was rejected without
                    // being appended and waits to be resent (a KIP-126 split, or a retriable error
                    // while this batch was on the wire): the broker saw a gap that closes once the
                    // earlier batch lands, so this batch is resent with its sequence unchanged
                    // behind it, without failing the transaction or bumping the epoch (Java's
                    // TransactionManager.canRetry, !isNextSequence). Error path only.
                    bool behindRejectedPredecessor = partitionResponse.ErrorCode == ErrorCode.OutOfOrderSequenceNumber
                        && HasRejectedPredecessor(batch, carryOver);

                    // A transactional producer has no epoch-bump recovery, so resending the same
                    // stamp after a fence or a sequence error can only be rejected again until the
                    // delivery timeout. Fail the batch now with the transaction's own error.
                    bool transactionalStampRejected = partitionResponse.ErrorCode is ErrorCode.ProducerFenced
                            or ErrorCode.InvalidProducerEpoch
                            or ErrorCode.OutOfOrderSequenceNumber
                            or ErrorCode.UnknownProducerId
                        && _options.TransactionalId is not null
                        && !behindRejectedPredecessor;

                    if (!transactionalStampRejected
                        && (partitionResponse.ErrorCode.IsRetriable()
                        || (partitionResponse.ErrorCode == ErrorCode.ConcurrentTransactions
                            && _isTransactional()
                            && _usesTransactionV2())
                        || partitionResponse.ErrorCode == ErrorCode.OutOfOrderSequenceNumber
                        || partitionResponse.ErrorCode == ErrorCode.InvalidProducerEpoch
                        || partitionResponse.ErrorCode == ErrorCode.UnknownProducerId))
                    {
                        LogRetriableError(partitionResponse.ErrorCode, expectedTopic, expectedPartition,
                            batch.RecordBatch.BaseSequence, batch.RecordBatch.Records.Count,
                            batch.RecordBatch.ProducerEpoch, batch.RecordBatch.ProducerId);

                        HandleRetriableBatch(batch, pending.GetGeneration(j), partitionResponse.ErrorCode,
                            partitionResponse.CurrentLeader, nodeEndpoints,
                            carryOver, cancellationToken,
                            behindRejectedPredecessor: behindRejectedPredecessor);
                        pending.ClearBatch(j);
                        continue;
                    }

                    // Every error the producer's transaction state treats as fatal (a fence, or a
                    // transactional-ID, cluster or producer-ID-mapping authorization failure) fails
                    // the batch with the fatal transaction exception, so the caller sees the same
                    // category as every later operation. Error path only.
                    KafkaException failureException = transactionalStampRejected
                        || (_options.TransactionalId is not null
                            && TransactionErrorClassifier.ClassifyFailedBatch(partitionResponse.ErrorCode)
                                == TransactionErrorClassification.Fatal)
                        ? CreateTransactionalBatchFailureException(
                            partitionResponse.ErrorCode, expectedTopic, expectedPartition, batch)
                        : partitionResponse.ErrorCode == ErrorCode.MessageTooLarge
                        ? new ProduceException(partitionResponse.ErrorCode,
                            $"Produce failed: {partitionResponse.ErrorCode}")
                        {
                            Topic = expectedTopic,
                            Partition = expectedPartition
                        }
                        : KafkaException.FromErrorCode(partitionResponse.ErrorCode,
                            $"Produce failed: {partitionResponse.ErrorCode}");
                    if (_muteOnSend || NeedsSequenceZeroAck(batch))
                    {
                        UnmuteUnlessRetryQueued(batch.TopicPartition, carryOver);
                    }

                    try
                    {
                        CompleteInflightEntry(batch);
                    }
                    catch (Exception cleanupEx)
                    {
                        LogBatchCleanupStepFailed(cleanupEx, _brokerId);
                    }

                    FailAndAcknowledge(batch, failureException, sendCompletionClaimed: false);
                    CleanupBatch(batch);
                    pending.ClearBatch(j);
                    continue;
                }

                // A pipelined sibling may own a retry mute. Release only a send-time
                // mute, preserving it while another retry of this partition is queued.
                if (_muteOnSend)
                {
                    UnmutePartition(batch.TopicPartition);
                }
                else if (NeedsSequenceZeroAck(batch))
                {
                    UnmuteUnlessRetryQueued(batch.TopicPartition, carryOver);
                }

                LogBatchCompleted(_brokerId, expectedTopic, expectedPartition, partitionResponse.BaseOffset);
                // The broker returns an append time only for a LogAppendTime topic. On a CreateTime
                // topic it stores the timestamps that were sent.
                DateTimeOffset? logAppendTime = partitionResponse.LogAppendTimeMs > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(partitionResponse.LogAppendTimeMs)
                    : null;
                try
                {
                    CompleteInflightEntry(batch);
                }
                catch (Exception cleanupEx)
                {
                    LogBatchCleanupStepFailed(cleanupEx, _brokerId);
                }
                // Before CompleteSend: the completion resumes a serial awaited caller whose
                // next append reads the undelivered count (app-limited bypass, #2510) —
                // decrementing after would lose that race on nearly every message.
                _accumulator.MarkBatchDeliveryComplete(batch);
                CompleteSendAndAcknowledge(batch, partitionResponse.BaseOffset, logAppendTime);

                CleanupBatch(batch);
                pending.ClearBatch(j);
            }
            catch (Exception batchEx)
            {
                try
                {
                    FailAndCleanupBatch(batch, new InvalidOperationException(
                    "Unexpected exception during response processing", batchEx));
                }
                catch (Exception cleanupEx)
                {
                    LogBatchCleanupStepFailed(cleanupEx, _brokerId);
                }

                pending.ClearBatch(j);
            }
        }
    }

    /// <summary>
    /// Java-style request timeout handling (handleTimedOutRequests pattern).
    /// When the scheduled deadline is due, or multiple requests/work queues require a sweep,
    /// checks if ANY pending response has exceeded the
    /// request timeout. If so, removes ALL entries from the connection's pending list and processes
    /// each batch — exactly like Java's NetworkClient.handleTimedOutRequests() which closes
    /// the connection and calls cancelInFlightRequests() for the node.
    /// <para/>
    /// Processing happens synchronously in the single-threaded send loop. Entries are
    /// claimed (tombstoned) in the connection's pending list BEFORE processing, so
    /// ProcessCompletedResponses cannot also process the same batches (eliminating the
    /// race condition), and the list is cleared once after the scan.
    /// <para/>
    /// The affected connection is also retired from the pool so the next send
    /// establishes a fresh connection. Response tasks from the old connection are orphaned —
    /// they may eventually complete, but nobody polls them since the entries were removed.
    /// </summary>
    private void HandleTimedOutRequests(
        PartitionCarryOver carryOver,
        CancellationToken cancellationToken)
    {
        long now = _getTimestamp();
        long responseTimeoutTicks = _options.ResponseTimeoutTicks;

        // Check each connection's pending responses for timeout.
        for (int connIdx = 0; connIdx < _pendingResponsesByConnection.Length; connIdx++)
        {
            List<PendingResponse> pendingList = _pendingResponsesByConnection[connIdx];
            if (pendingList.Count == 0)
            {
                continue;
            }

            // Check if ANY pending response in this connection's list has exceeded the request timeout.
            bool hasTimedOut = false;
            for (int i = 0; i < pendingList.Count; i++)
            {
                if (now >= pendingList[i].RequestStartTime + responseTimeoutTicks)
                {
                    hasTimedOut = true;
                    break;
                }
            }

            if (!hasTimedOut)
            {
                continue;
            }

            // Request timeout detected — invalidate connection and process ALL pending batches
            // for this connection. Must process ALL entries (not just the timed-out one) because
            // they share the same connection, which is now unreliable. This matches Java's behavior:
            // when any request times out, ALL in-flight requests for that node are failed.
            _pinnedConnections[connIdx] = null; // Invalidate only the affected connection
            LogRequestTimeoutDisconnection(_brokerId, pendingList.Count);

            // Clearing the pin is not enough: the pool would hand the same connection back
            // while its socket still reports connected, and each retry would push that
            // connection's own receive timeout further out.
            var retirementPool = _connectionPool as IConnectionRetirementPool;

            long deliveryTimeoutTicks = _options.DeliveryTimeoutTicks;

            // Claim entries in a single forward scan (preserving per-partition FIFO
            // redelivery order) and clear the list once at the end. Repeated RemoveAt(0)
            // would be O(n²) over up to MaxInFlightRequestsPerConnection entries — a
            // send-loop stall at the worst moment, right as a request timeout fires.
            for (int entryIdx = 0; entryIdx < pendingList.Count; entryIdx++)
            {
                PendingResponse pending = ClaimPendingResponseAt(connIdx, entryIdx);
                if (pending.IsClaimed)
                {
                    continue;
                }

                try
                {
                    // Only the connection a timed-out request was written to: the slot may
                    // have moved to a healthy replacement since. Retiring twice is a no-op.
                    if (retirementPool is not null
                        && pending.Connection is { } timedOutConnection
                        && now >= pending.RequestStartTime + responseTimeoutTicks)
                    {
                        retirementPool.RetireConnection(_brokerId, timedOutConnection);
                    }

                    for (int j = 0; j < pending.Count; j++)
                    {
                        if (!pending.IsSameIncarnation(j))
                        {
                            continue;
                        }

                        ReadyBatch batch = pending.GetBatch(j)!;

                        batch.AppendDiag('T'); // Timed-out request

                        // Check delivery deadline: if exceeded, permanently fail the batch.
                        // Otherwise, retry (like Java's handleProduceResponse for disconnected requests).
                        if (now >= batch.StopwatchCreatedTicks + deliveryTimeoutTicks)
                        {
                            UnmuteUnlessRetryQueued(batch.TopicPartition, carryOver);
                            TimeSpan elapsed = Stopwatch.GetElapsedTime(batch.StopwatchCreatedTicks);
                            try
                            {
                                FailAndCleanupBatch(batch, CreateDeliveryTimeoutException(
                                    elapsed,
                                    $"Delivery timeout exceeded while awaiting response for {batch.TopicPartition}"));
                            }
                            catch (Exception cleanupEx)
                            {
                                LogBatchCleanupStepFailed(cleanupEx, _brokerId);
                            }
                        }
                        else
                        {
                            try
                            {
                                HandleRetriableBatch(batch, pending.GetGeneration(j), ErrorCode.NetworkException,
                                    carryOver, cancellationToken);
                            }
                            catch (Exception batchEx)
                            {
                                try
                                {
                                    FailAndCleanupBatch(batch, batchEx);
                                }
                                catch (Exception cleanupEx)
                                {
                                    LogBatchCleanupStepFailed(cleanupEx, _brokerId);
                                }
                            }
                        }
                    }

                    try
                    {
                        pending.ResponseTask.Abandon();
                    }
                    catch (Exception abandonEx)
                    {
                        LogBatchCleanupStepFailed(abandonEx, _brokerId);
                    }
                }
                catch
                {
                    QueueDetachedPendingResponseForLoopExit(in pending);
                    throw;
                }
                finally
                {
                    ReturnPendingResponseArrays(in pending);
                }
            }

            pendingList.Clear();

            if (_hasMigratingPartitions)
            {
                CompleteMigrations(connIdx);
            }

            // After clearing all entries due to timeout, trim the internal array to
            // prevent capacity from ratcheting up across repeated timeout/recovery cycles.
            // The > 16 guard avoids trimming tiny lists: with MaxInFlightRequestsPerConnection
            // defaulting to 5, normal-operation lists stay within 8-16 capacity.
            if (pendingList.Capacity > 16)
            {
                pendingList.TrimExcess();
            }
        }
    }

    /// <summary>
    /// Computes the next poll timeout in milliseconds. Returns the minimum of:
    /// - Earliest request timeout deadline from _pendingResponsesByConnection
    /// - Earliest retry backoff from carry-over batches
    /// - Earliest delivery deadline from carry-over batches
    /// Returns 0 if a deadline has already passed (immediate re-loop).
    /// Returns int.MaxValue if nothing is pending.
    /// </summary>
    private int ComputeNextWakeupMs(PartitionCarryOver carryOver)
    {
        long now = _getTimestamp();
        long earliestTicks = long.MaxValue;

        // Use request timeout for pending responses (Java handleTimedOutRequests pattern).
        for (int connIdx = 0; connIdx < _pendingResponsesByConnection.Length; connIdx++)
        {
            List<PendingResponse> pendingList = _pendingResponsesByConnection[connIdx];
            for (int i = 0; i < pendingList.Count; i++)
            {
                long deadline = pendingList[i].RequestStartTime + _options.ResponseTimeoutTicks;
                if (deadline < earliestTicks)
                {
                    earliestTicks = deadline;
                }
            }
        }

        long deliveryTimeoutTicks = _options.DeliveryTimeoutTicks;
        foreach (KeyValuePair<TopicPartition, List<BatchReference>> kvp in carryOver.Partitions)
        {
            List<BatchReference> queue = kvp.Value;
            for (int i = 0; i < queue.Count; i++)
            {
                BatchReference batchRef = queue[i];
                if (!batchRef.IsCurrentIncarnation())
                {
                    continue;
                }

                ReadyBatch batch = batchRef.Batch;
                if (batch.RetryNotBefore > 0 && batch.RetryNotBefore < earliestTicks)
                {
                    earliestTicks = batch.RetryNotBefore;
                }

                long deadlineTicks = batch.StopwatchCreatedTicks + deliveryTimeoutTicks;
                if (deadlineTicks < earliestTicks)
                {
                    earliestTicks = deadlineTicks;
                }
            }
        }

        if (earliestTicks >= long.MaxValue)
        {
            return int.MaxValue;
        }

        long delayTicks = earliestTicks - now;
        if (delayTicks <= 0)
        {
            return 0;
        }

        return Math.Max(1, (int)(delayTicks * 1000.0 / Stopwatch.Frequency));
    }

    /// <summary>
    /// Makes sure a timer wakes the event-channel wait no later than the earliest pending
    /// request deadline, so the request-timeout sweep runs even when no batch or response
    /// arrives. The timer is armed only while dormant: with responses flowing this is one
    /// volatile read per wait, and the timer fires about once per request timeout, at or
    /// before every deadline that was pending when it was armed or added since.
    /// </summary>
    private void ArmRequestTimeoutWake(PartitionCarryOver carryOver)
    {
        if (Volatile.Read(ref _requestTimeoutWakeArmed) != 0)
        {
            return;
        }

        int wakeupMs = ComputeNextWakeupMs(carryOver);
        if (wakeupMs == int.MaxValue)
        {
            return;
        }

        _requestTimeoutWakeTimer ??= new Timer(
            static state => ((BrokerSender)state!).OnRequestTimeoutWake(),
            this,
            Timeout.Infinite,
            Timeout.Infinite);
        Volatile.Write(ref _requestTimeoutWakeArmed, 1);
        try
        {
            _requestTimeoutWakeTimer.Change(Math.Max(1, wakeupMs), Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            // Disposal is ending the loop; its cancellation wakes the wait.
        }
    }

    private void OnRequestTimeoutWake()
    {
        // Cleared before the wake is published: a wait that saw the timer still armed is
        // woken by this event, and the wait after it arms the timer again.
        Volatile.Write(ref _requestTimeoutWakeArmed, 0);
        _eventChannel.Writer.TryWrite(SendLoopEvent.ResponseReady());
    }

    private bool IsRequestTimeoutDue()
    {
        long now = _getTimestamp();
        long responseTimeoutTicks = _options.ResponseTimeoutTicks;
        for (int connectionIndex = 0;
             connectionIndex < _pendingResponsesByConnection.Length;
             connectionIndex++)
        {
            List<PendingResponse> pendingResponses = _pendingResponsesByConnection[connectionIndex];
            for (int i = 0; i < pendingResponses.Count; i++)
            {
                if (now >= pendingResponses[i].RequestStartTime + responseTimeoutTicks)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Handles a single batch that received a retriable error. Checks delivery timeout,
    /// mutes the partition, signals epoch bump if needed, sets backoff, and adds to carry-over.
    /// Called inline from ProcessCompletedResponses in the single-threaded send loop.
    /// </summary>
    private void HandleRetriableBatch(ReadyBatch batch, int generation, ErrorCode errorCode,
        PartitionCarryOver carryOver, CancellationToken cancellationToken,
        bool networkRetryPrepared = false)
    {
        HandleRetriableBatch(batch, generation, errorCode, null, [], carryOver, cancellationToken,
            networkRetryPrepared);
    }

    private void HandleRetriableBatch(
        ReadyBatch batch,
        int generation,
        ErrorCode errorCode,
        LeaderIdAndEpoch? currentLeader,
        IReadOnlyList<NodeEndpoint> nodeEndpoints,
        PartitionCarryOver carryOver,
        CancellationToken cancellationToken,
        bool networkRetryPrepared = false,
        bool behindRejectedPredecessor = false)
    {
        if (!batch.IsCurrentIncarnation(generation))
        {
            LogStaleBatchInSendSkipped(_instanceId, _brokerId);
            return;
        }

        // Check delivery deadline
        long deliveryDeadlineTicks = batch.StopwatchCreatedTicks +
            _options.DeliveryTimeoutTicks;

        if (Stopwatch.GetTimestamp() >= deliveryDeadlineTicks)
        {
            LogDeliveryTimeoutExceeded(_brokerId, batch.TopicPartition.Topic, batch.TopicPartition.Partition);
            UnmuteUnlessRetryQueued(batch.TopicPartition, carryOver);
            TimeSpan elapsed = Stopwatch.GetElapsedTime(batch.StopwatchCreatedTicks);
            KafkaTimeoutException ex = CreateDeliveryTimeoutException(
                elapsed,
                $"Delivery timeout exceeded for {batch.TopicPartition.Topic}-{batch.TopicPartition.Partition}" +
                (errorCode != ErrorCode.None ? $" (last error: {errorCode})" : ""));
            FailAndCleanupBatch(batch, ex);
            return;
        }

        // ProducerOptions.Retries bounds the resends of a request that reached the broker. A
        // request that was never written (networkRetryPrepared) and a sequence gap left by an
        // earlier batch are not failures of this batch's own attempt, so they are not charged.
        // Error path only: one int compare per failed batch.
        if (!networkRetryPrepared && !behindRejectedPredecessor
            && batch.CountedRetries++ >= _options.Retries)
        {
            LogRetriesExhausted(_brokerId, batch.TopicPartition.Topic, batch.TopicPartition.Partition,
                _options.Retries, errorCode);
            UnmuteUnlessRetryQueued(batch.TopicPartition, carryOver);
            FailAndCleanupBatch(batch, new ProduceException(errorCode,
                $"Produce to {batch.TopicPartition.Topic}-{batch.TopicPartition.Partition} failed after " +
                $"{_options.Retries} retries (last error: {errorCode})")
            {
                Topic = batch.TopicPartition.Topic,
                Partition = batch.TopicPartition.Partition
            });
            return;
        }

        // Mute partition so no newer batches overtake the retry (ordering guarantee).
        // Also mute in accumulator so Ready/Drain skips this partition — prevents the
        // sender loop from draining newer batches that would jump the retry queue.
        if (!networkRetryPrepared && !batch.IsLoopExitRedelivery)
        {
            MutePartition(batch.TopicPartition);
        }

        // An OutOfOrderSequenceNumber behind a rejected predecessor is a gap that the predecessor's
        // resend closes, not lost sequence state: no epoch bump.
        bool isEpochBumpError = !behindRejectedPredecessor
            && errorCode is ErrorCode.OutOfOrderSequenceNumber
                or ErrorCode.InvalidProducerEpoch or ErrorCode.UnknownProducerId;

        if (isEpochBumpError && _bumpEpoch is not null)
        {
            LogEpochBumpSignaled(errorCode, batch.TopicPartition.Topic, batch.TopicPartition.Partition,
                batch.RecordBatch.BaseSequence);

            // Signal the send loop to bump the epoch
            if (Interlocked.CompareExchange(ref _epochBumpRequestedForEpoch,
                (int)batch.RecordBatch.ProducerEpoch, -1) == -1)
            {
                _epochBumpReason = errorCode;
            }

            // Complete inflight entry — will be re-registered after epoch bump
            try
            {
                CompleteInflightEntry(batch);
            }
            catch (Exception cleanupEx)
            {
                LogBatchCleanupStepFailed(cleanupEx, _brokerId);
            }

            // Apply backoff to prevent tight retry loops if the epoch bump doesn't
            // resolve the error (e.g., broker keeps rejecting with OOSN).
            ApplyRetryBackoff(batch);
        }
        else if (behindRejectedPredecessor)
        {
            int delayMs = ApplyRetryBackoff(batch);
            LogOutOfOrderSequenceBehindRejectedPredecessor(batch.TopicPartition.Topic,
                batch.TopicPartition.Partition, batch.RecordBatch.BaseSequence, delayMs);
        }
        else if (!networkRetryPrepared)
        {
            bool inlineLeaderApplied = TryApplyInlineLeader(
                batch.TopicPartition,
                errorCode,
                currentLeader,
                nodeEndpoints);
            if (inlineLeaderApplied && batch.RetryFailureCount == 0)
            {
                LogRetriableErrorWithoutBackoff(errorCode, batch.TopicPartition.Topic, batch.TopicPartition.Partition);
                // The inline leader update is the first retry attempt, matching ApplyRetryBackoff's
                // pre-increment convention. A later failure therefore starts at failure count 2.
                batch.RetryFailureCount = 1;
                batch.RetryNotBefore = 0;
            }
            else
            {
                int delayMs = ApplyRetryBackoff(batch);
                LogRetriableErrorWithBackoff(errorCode, batch.TopicPartition.Topic, batch.TopicPartition.Partition,
                    delayMs);

                // Fire-and-forget metadata refresh for leader changes.
                // Observe exceptions to prevent UnobservedTaskException on GC.
                _ = ObserveMetadataRefreshAsync(batch.TopicPartition.Topic, cancellationToken);

            }
        }

        Diagnostics.DekafMetrics.Retries.Add(1,
            new System.Diagnostics.TagList { { Diagnostics.DekafDiagnostics.MessagingDestinationName, batch.TopicPartition.Topic } });

        // The batch is resent with its stamp unchanged, so a successor answered with
        // OutOfOrderSequenceNumber before this resend is answered waits behind it.
        if (batch.InflightEntry is { } keptEntry)
        {
            Volatile.Write(ref keptEntry.Resent, true);
        }

        // Insert after existing retries but before non-retry carry-over batches.
        // When ProcessCompletedResponses processes multiple responses (R1, R2, ...)
        // in forward order, each response's retry must go AFTER earlier responses'
        // retries for the same partition to preserve FIFO ordering.
        batch.IsRetry = true;
        batch.AwaitingResponse = false;
        batch.AppendDiag('H'); // HandleRetriableBatch → carry-over
        carryOver.AddAfterRetries(new BatchReference(batch, generation));
    }

    /// <summary>
    /// True when an earlier batch of <paramref name="batch"/>'s partition, stamped with the same
    /// producer ID and epoch, was rejected without being appended and is not resolved yet: it
    /// waits in <paramref name="carryOver"/> to be resent (split children included), or its resend
    /// is in flight. The broker then answers <paramref name="batch"/> with
    /// <c>OutOfOrderSequenceNumber</c> only because of the gap, so its sequence is not the next one
    /// the partition expects. A first send that is merely unanswered does not count: its outcome
    /// is unknown, and the epoch recovery decides as before. <c>OutOfOrderSequenceNumber</c> path
    /// only; scans one partition's carry-over queue and in-flight list.
    /// </summary>
    private bool HasRejectedPredecessor(ReadyBatch batch, PartitionCarryOver carryOver)
    {
        RecordBatch recordBatch = batch.RecordBatch;
        int baseSequence = recordBatch.BaseSequence;
        if (baseSequence < 0)
        {
            return false;
        }

        if (carryOver.Partitions.TryGetValue(batch.TopicPartition, out List<BatchReference>? queue))
        {
            for (int i = 0; i < queue.Count; i++)
            {
                BatchReference queued = queue[i];
                if (!queued.IsCurrentIncarnation() || ReferenceEquals(queued.Batch, batch))
                {
                    continue;
                }

                // Only a batch resent with its stamp closes the gap: a split child, or a retry
                // that kept its in-flight entry. A retry that gave its entry up for an epoch bump
                // is re-stamped, and this batch must take the epoch recovery too.
                ReadyBatch queuedBatch = queued.Batch;
                bool keepsStamp = queuedBatch.InflightEntry is { } queuedEntry
                    ? Volatile.Read(ref queuedEntry.Resent)
                    : queuedBatch.IsSplitBatch;
                RecordBatch queuedRecordBatch = queuedBatch.RecordBatch;
                if (keepsStamp
                    && queuedRecordBatch.BaseSequence >= 0
                    && queuedRecordBatch.ProducerId == recordBatch.ProducerId
                    && queuedRecordBatch.ProducerEpoch == recordBatch.ProducerEpoch
                    && !RecordAccumulator.IsSequenceAtOrAfter(queuedRecordBatch.BaseSequence, baseSequence))
                {
                    return true;
                }
            }
        }

        return _inflightTracker.HasResentBefore(batch.TopicPartition, baseSequence);
    }

    private bool TryApplyInlineLeader(
        TopicPartition topicPartition,
        ErrorCode errorCode,
        LeaderIdAndEpoch? currentLeader,
        IReadOnlyList<NodeEndpoint> nodeEndpoints)
    {
        if (errorCode is not (ErrorCode.NotLeaderOrFollower or ErrorCode.FencedLeaderEpoch)
            || currentLeader is null)
        {
            return false;
        }

        NodeEndpoint? endpoint = LeaderDiscoveryFields.FindNodeEndpoint(nodeEndpoints, currentLeader.LeaderId);
        return _metadataManager.TryUpdatePartitionLeader(
            topicPartition.Topic,
            topicPartition.Partition,
            currentLeader.LeaderId,
            currentLeader.LeaderEpoch,
            endpoint);
    }

    /// <summary>
    /// Waits for any pending response to complete using an <see cref="AsyncAutoResetSignal"/>
    /// for the supplied interval. The normal response-only path supplies the next request
    /// deadline; shorter polling intervals remain available for blocked buckets and throttling.
    ///
    /// Zero-allocation in steady state: the signal uses a reusable internal timer for
    /// the timeout and a one-time shutdown token registration for cancellation.
    /// </summary>
    private async ValueTask WaitForAnyResponseAsync(
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // WaitAsync returns true if signaled, false on timeout.
        // Throws OperationCanceledException only on shutdown (via RegisterShutdownToken).
        await _anyResponseCompleted.WaitAsync(timeoutMs).ConfigureAwait(false);
    }

    private ValueTask WaitForNoPendingCarryOverAsync(
        int wakeupMs,
        CancellationToken cancellationToken)
    {
        return WaitForAnyResponseAsync(Math.Min(wakeupMs, 100), cancellationToken);
    }

    internal static bool ShouldPublishResponseReadyEvent(int totalMaxInFlight)
    {
        return totalMaxInFlight > 1;
    }

    internal static int SelectPendingResponseWaitMs(int nextWakeupMs)
    {
        return Math.Max(1, nextWakeupMs);
    }

    internal static int ComputeThrottledResponseWaitMs(int throttleDelayMs, int batchDeadlineMs)
    {
        return Math.Min(ResponsePollIntervalMs, Math.Min(throttleDelayMs, batchDeadlineMs));
    }

    private long GetInFlightByteBudget(int connectionCount)
    {
        return BrokerUnackedByteBudget.ComputeCap(_options.BatchSize, connectionCount);
    }

    /// <summary>
    /// Recomputes the written-unacked pipeline ceiling for the given routing width and
    /// republishes the admission cap and pre-ack request wave in lockstep. Every path that
    /// changes <c>_connectionCount</c> must go through this so the ceilings never desync.
    /// </summary>
    private void UpdateInFlightByteBudget(int connectionCount)
    {
        _totalMaxInFlightBytes = GetInFlightByteBudget(connectionCount);
        _unackedBudget?.SetCap(
            _options.UnackedByteBudgetCapOverride ?? _totalMaxInFlightBytes,
            _options.UnackedByteBudgetCapOverride is null
                && _options.Acks != Acks.None
                ? BrokerUnackedByteBudget.ComputeColdStartBudget(
                    _options.BatchSize,
                    connectionCount)
                : null,
            _getTimestamp(),
            connectionCount);
    }

    /// <summary>
    /// Sends coalesced batches (one per partition) as a single ProduceRequest.
    /// The in-flight count was already incremented by the send loop before calling this method.
    /// </summary>
    /// <remarks>
    /// The first <paramref name="count"/> entries of <paramref name="scratch"/>'s batch and
    /// generation arrays hold the batches with the generations the send loop coalesced them
    /// under. The send owns those arrays until it returns and clears them then. If the request
    /// builder sorts batches in place, it sorts the generations in lockstep so every later
    /// liveness check still compares the matching batch/generation pair.
    /// <paramref name="carryOver"/> is the send loop's own: it is touched only before the first
    /// await, which runs on the send loop, to put back a batch whose sequence restart must wait.
    /// </remarks>
    private async ValueTask SendCoalescedAsync(
        ProduceRequestScratch scratch,
        int count,
        int connectionIndex,
        PartitionCarryOver carryOver,
        SendTimeout sendTimeout,
        HashSet<string>? metadataRefreshTopics = null)
    {
        if (_options.Acks == Acks.None)
        {
            // The fire-and-forget write observes the budget, so it starts with the send.
            _ = sendTimeout.Arm();
        }

        ReadyBatch[] batches = scratch.Batches;
        int[] generations = scratch.Generations;
        int sentCount = count;

        // Tracks whether PendingResponse was added to _pendingResponsesByConnection. From then
        // on ProcessCompletedResponses settles the batches through the PendingResponse's copy.
        bool pendingResponseAdded = false;
        Guid[]? topicIds = null;
        var responseTask = default(PipelinedResponse<ProduceResponse>);
        // Whether this send got a connection: a failure before that is a connection setup
        // failure, a failure after it happened on a live connection (#4800).
        bool connectionAcquired = false;
        try
        {
            // Assign sequences at send time (Java Kafka Sender pattern).
            // All sequence assignment happens here in the single-threaded send loop,
            // eliminating the race between the accumulator's seal thread and the send
            // loop during epoch bump recovery. Previously, sequences were assigned during
            // PartitionBatch.Seal() on the producer thread, which raced with
            // ResetSequenceNumbers() called inside the epoch bump — both threads called
            // GetAndIncrementSequence on the same shared counter, causing sequence
            // conflicts that led to OutOfOrderSequenceNumber errors.
            //
            // Non-idempotent producers skip sequence assignment and inflight tracking
            // entirely — they have no producer ID, epochs, or sequence numbers.
            // This eliminates per-batch ConcurrentDictionary lookups and pool rent/return
            // that previously ran unnecessarily for non-idempotent producers.
            // Note: transactional producers ARE idempotent and need sequence assignment,
            // but don't use epoch recovery (_getProducerState is null for them).
            if (_isIdempotent) // EnableIdempotence — covers both idempotent and transactional
            {
                // The snapshot this loop iteration coalesced under (step 4c), the same for every
                // request of the wave: the producer ID and epoch come from the same publication,
                // so a batch is never stamped with a new ID and an old epoch, and a partition
                // held in step 5 was held against the state its batches are stamped with here.
                ProducerIdAndEpoch? producerState = _iterationProducerState;
                short currentEpoch = producerState?.Epoch ?? (short)-1;
                long currentPid = currentEpoch >= 0 ? producerState!.ProducerId : -1L;
                ProducerIdAndEpoch? sequenceState = currentEpoch >= 0 ? producerState : null;
                bool heldForSequenceRestart = false;

                for (int i = 0; i < count; i++)
                {
                    ReadyBatch batch = batches[i];
                    TopicPartition tp = batch.TopicPartition;
                    // A batch sealed under an older epoch, or under the previous producer ID after
                    // an exhausted-epoch reset (including a batch that tore across the accumulator's
                    // separate ID and epoch writes), must be re-stamped before it goes on the wire.
                    bool isStaleEpoch = currentEpoch >= 0
                        && batch.RecordBatch.ProducerEpoch >= 0
                        && (batch.RecordBatch.ProducerEpoch != currentEpoch
                            || batch.RecordBatch.ProducerId != currentPid);

                    if (isStaleEpoch && KeepsPreviousStateStamp(batch, sequenceState!))
                    {
                        // Sent before under the previous state, outcome unknown (lost response,
                        // request timeout, a retriable error the broker may return after it
                        // appended). Its partition has not restarted, so the broker still holds
                        // the previous state's entry and deduplicates this stamp; a fresh stamp
                        // would be accepted as a new batch and append the records twice (Java
                        // keeps a partition on its old epoch while it has in-flight batches).
                        // The hold must be armed again: this request is pending under another
                        // state from now on, and the partition may not restart ahead of it.
                        LogPreviousStateStampKept(_brokerId, tp.Topic, tp.Partition,
                            batch.RecordBatch.ProducerEpoch, batch.RecordBatch.BaseSequence, currentEpoch);
                        _sequenceRestartHoldArmed = true;
                    }
                    else if (isStaleEpoch)
                    {
                        // Never sent, or definitively rejected (its inflight entry was completed
                        // with the rejection), or its partition already restarted under the
                        // current state so the broker would fence the old stamp: assign fresh
                        // sequence, update epoch/PID, then complete the old inflight entry. The
                        // new entry is registered first: while a restart fence counts the old
                        // entry, removing it before the new sequence is claimed would let the
                        // fence lift and another loop claim ahead of this successor (#3385).
                        // A refused claim keeps the old entry, so the fence keeps counting it.
                        LogStaleEpochResequencing(_brokerId, tp.Topic, tp.Partition,
                            batch.RecordBatch.ProducerEpoch, currentEpoch);
                        InflightEntry? previousEntry = batch.InflightEntry;
                        if (!RegisterWithNextSequence(batch, sequenceState, restamp: true))
                        {
                            HoldUnsentForSequenceRestart(batch, generations[i], carryOver);
                            batches[i] = null!;
                            heldForSequenceRestart = true;
                        }
                        else if (previousEntry is not null)
                        {
                            _onRestampRegistered?.Invoke(tp);
                            _inflightTracker.Complete(previousEntry);
                        }
                    }
                    else if (batch.RecordBatch.BaseSequence < 0)
                    {
                        // Fresh batch: assign sequence and register (epoch/PID are already
                        // correct, unless the partition's sequences belong to another state)
                        if (!RegisterWithNextSequence(batch, sequenceState, restamp: false))
                        {
                            HoldUnsentForSequenceRestart(batch, generations[i], carryOver);
                            batches[i] = null!;
                            heldForSequenceRestart = true;
                        }
                    }
                    else
                    {
                        // Retry batch with correct epoch — keeps its original sequence
                    }
                }

                if (heldForSequenceRestart)
                {
                    count = RemoveHeldBatches(batches, generations, count);
                    if (count == 0)
                    {
                        return;
                    }
                }

                // Fresh and re-stamped batches were registered above with their sequences. Retry
                // batches with correct epoch keep their existing inflight entries. Only retries
                // that lost theirs need registration.
                for (int i = 0; i < count; i++)
                {
                    ReadyBatch batch = batches[i];
                    if (batch.InflightEntry is null && batch.RecordBatch.BaseSequence >= 0)
                    {
                        InflightEntry entry = _inflightTracker.Register(
                            batch.TopicPartition,
                            batch.RecordBatch.BaseSequence,
                            batch.RecordCount);
                        // A sequence assigned before this send: a split child, or a retry resent
                        // with its stamp after its entry was completed (see HasRejectedPredecessor).
                        Volatile.Write(ref entry.Resent, true);
                        batch.InflightEntry = entry;
                    }
                }
            }

            // Steady state leases the pinned connection synchronously and never arms the send
            // budget: an acked send writes on the sender lifetime token, so only a wait for the
            // connection observes the budget. A lease that completes synchronously also means no
            // await ran since the send loop's last recycling check, so only a lease that had to
            // wait needs another scan.
            ValueTask<KafkaConnectionLease> leaseTask = GetConnectionLeaseAtIndexAsync(connectionIndex, sendTimeout);
            bool leaseWaited = !leaseTask.IsCompleted;
            using KafkaConnectionLease connectionLease = await leaseTask.ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;
            connectionAcquired = true;

            if (leaseWaited)
            {
                count = CompactCurrentBatches(batches, generations, count);
                if (count == 0)
                {
                    return;
                }
            }

            // Diagnostic: mark batches as having acquired a connection.
            // If orphan trace shows 'S' but no 'G' (Got connection), the hang is at
            // GetConnectionLeaseAtIndexAsync (connection creation or write lock contention).
            if (TraceBatchLifecycle)
            {
                for (int i = 0; i < count; i++)
                {
                    batches[i].AppendDiag('G');
                }
            }

            int apiVersion = EnsureApiVersion(connection);

            count = AcquireResourcePins(batches, generations, count);
            if (count == 0)
            {
                return;
            }

            int resourcePinCount = count;
            long requestStartTime = Stopwatch.GetTimestamp();

            try
            {
                // Build coalesced ProduceRequest (reuses pre-allocated scratch structures)
                if (apiVersion >= ProduceRequest.TopicIdVersion)
                {
                    topicIds = scratch.TopicIds;
                }

                ProduceRequest request = scratch.Build(batches, generations, topicIds, count, (short)apiVersion,
                    _metadataManager, StandardTelemetryMetrics, requestStartTime);
                request.TelemetryMetricCollector = TelemetryMetricCollector;
                _accumulator.RecordProduceRequest(_brokerId, count, request.RequestBodySizeHint);

                // Handle Acks.None (fire-and-forget)
                if (_options.Acks == Acks.None)
                {
                    // Use the caller-timeout overload to avoid per-write
                    // CancellationTokenSource + CancellationTokenRegistration allocations.
                    // The send budget, armed when this send started, bounds the write.
                    request.SenderShutdownToken = _cts.Token;
                    await connection.SendFireAndForgetWithCallerTimeoutAsync<ProduceRequest, ProduceResponse>(
                        request, (short)apiVersion, sendTimeout.Arm()).ConfigureAwait(false);

                    // The write is now ordered on the connection. Release the send-time fence
                    // before resource pins so each batch still owns its original partition.
                    if (_muteOnSend)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            UnmutePartition(batches[i].TopicPartition);
                        }
                    }

                    // Clear batch references from scratch arrays (see ClearReferences() doc for exception-path semantics)
                    scratch.ClearReferences();
                    ReleaseResourcePins(batches, resourcePinCount);
                    resourcePinCount = 0;

                    for (int i = 0; i < count; i++)
                    {
                        ReadyBatch batch = batches[i];
                        // Null slot = array corrupted by another owner (pool poisoning); an NRE
                        // here would skip the completion of every remaining batch in this request.
                        if (batch is null || !batch.IsCurrentIncarnation(generations[i]))
                        {
                            LogStaleBatchInSendSkipped(_instanceId, _brokerId);
                            batches[i] = null!;
                            continue;
                        }

                        CompleteInflightEntry(batch);
                        // Same pre-CompleteSend ordering as the acked path (#2510).
                        _accumulator.MarkBatchDeliveryComplete(batch);
                        CompleteSendAndAcknowledge(batch, baseOffset: -1, logAppendTime: null);
                    }

                    // Release everything synchronously (no pipelined response — fire-and-forget
                    // doesn't add to _pendingResponsesByConnection, so no in-flight slot to release)
                    for (int i = 0; i < count; i++)
                    {
                        if (batches[i] is not null)
                        {
                            CleanupBatch(batches[i]);
                        }
                    }

                    return;
                }

                // Pipelined send: write request, get response task.
                // Add to _pendingResponsesByConnection for the send loop to process inline (like Java's client.poll()).
                // No fire-and-forget — responses are processed in the single-threaded send loop,
                // making retry ordering deterministic by construction.
                //
                // Use the connection-owned timeout path for pipelined sends. The send loop can
                // have multiple responses in flight on this connection; a reusable caller-owned
                // CTS would let a later send reset or cancel an earlier response timeout.
                // The delivery token is minted post-serialization but pre-write: an RTT anchor
                // stamped after the write-completion await can postdate the response's arrival
                // (the continuation may run arbitrarily late), which manufactured microsecond
                // RTT samples and disabled the budget's RTT safety floor. Including TCP write
                // time biases individual RTT samples high, which the budget's minimum filter
                // discards.
                long oldestBatchTimestamp = GetOldestBatchOriginTimestamp(batches, count);
                long admissionGeneration = GetCommonAdmissionGeneration(batches, count);

                BrokerUnackedByteBudget.DeliverySnapshot deliverySnapshotAtSend = _unackedBudget?.SnapshotDelivery(
                    Stopwatch.GetTimestamp(),
                    appLimited: Volatile.Read(ref _totalPendingResponseCount) == 0,
                    oldestBatchTimestamp,
                    admissionGeneration) ?? default;
                responseTask = await SendPipelinedAfterWriteAsync(
                    connection,
                    request,
                    (short)apiVersion).ConfigureAwait(false);
                _onPipelinedResponseAcquired?.Invoke();

                // Clear batch references from scratch arrays (see ClearReferences() doc for exception-path semantics)
                scratch.ClearReferences();
                ReleaseResourcePins(batches, resourcePinCount);
                resourcePinCount = 0;

                // Release buffer memory now that data is written to the TCP buffer.
                // The untracked gap (between release and response) is bounded by the
                // per-connection in-flight byte ceiling, independent of request-count depth.
                // This is safe because: (1) the kernel has a copy in the TCP send buffer,
                // (2) the gap is bounded and small, (3) it unblocks producers waiting on
                // BufferMemory without the unbounded growth caused by drain-time release.
                // CleanupBatch still releases for error paths where TCP send wasn't reached.
                long encodedBytes = 0;
                long dataBytes = 0;
                for (int i = 0; i < count; i++)
                {
                    ReadyBatch batch = batches[i];
                    // A null slot means the array was corrupted by another owner (pool
                    // poisoning) — an NRE here would skip the memory release of every
                    // remaining batch in this request, permanently orphaning their
                    // BufferMemory reservations and starving all future appends.
                    if (batch is null || !batch.IsCurrentIncarnation(generations[i]))
                    {
                        LogStaleBatchInSendSkipped(_instanceId, _brokerId);
                        batches[i] = null!;
                        continue;
                    }

                    // Bytes only: MaxBufferedRecords slots stay held until delivery or failure.
                    _accumulator.ReleaseBatchBytesAfterWrite(batch);
                    batch.AwaitingResponse = true;

                    // Kafka can accept a nonzero sequence when the partition has no state for
                    // this producer. If the first write is rejected, even the same TCP stream
                    // can then append its successor before the retry. Fence only this partition.
                    if (NeedsSequenceZeroAck(batch))
                    {
                        MutePartition(batch.TopicPartition);
                    }

                    // EncodedSize is unavailable for some synthetic/test batches. DataSize
                    // is a conservative fallback and deliberately overestimates compression.
                    encodedBytes += Math.Max(batch.EncodedSize, batch.DataSize);
                    dataBytes += batch.DataSize;
                }

                Debug.Assert(count > 0,
                    "PendingResponse must never be constructed empty — Count == 0 is the claimed-tombstone sentinel (IsClaimed).");
                var pendingResponse = PendingResponse.Create(
                    responseTask,
                    batches,
                    generations,
                    topicIds,
                    (short)apiVersion,
                    count,
                    encodedBytes,
                    dataBytes,
                    requestStartTime,
                    deliverySnapshotAtSend,
                    connection);
                if (_transactionEnrollmentLeasePass)
                {
                    // Taken before the response can be claimed; the pass still holds the lease.
                    pendingResponse.CarriesEnrollmentLease = true;
                    Interlocked.Increment(ref _transactionEnrollmentLeaseHolds);
                }

                try
                {
                    _pendingResponsesByConnection[connectionIndex].Add(pendingResponse);
                }
                catch
                {
                    // The outer failure path settles the batches from the scratch arrays. Return
                    // the PendingResponse's own copy and the ownership claim Create() acquired.
                    pendingResponse.TryReturnArrays();
                    if (pendingResponse.CarriesEnrollmentLease)
                    {
                        DropTransactionEnrollmentLeaseHold();
                    }

                    throw;
                }

                pendingResponseAdded = true;
                Interlocked.Increment(ref _totalPendingResponseCount);
                Interlocked.Add(ref _totalPendingResponseBytes, encodedBytes);
                _unackedBudget?.ObserveWrittenUnackedBytes(_unackedBudget.UnackedBytes);
                Interlocked.Add(ref _pendingResponseBytesByConnection[connectionIndex], encodedBytes);

                // Diagnostic: log instance+task+partitions at PendingResponse creation time.
                // This traces which batches are paired with which response task.
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    string pipelinedPartitions = FormatBatchKeys(batches, count);
                    LogPendingResponseCreated(_instanceId, _brokerId, responseTask.Id, count, pipelinedPartitions);
                }

                // Diagnostic: mark batches as successfully pipelined to _pendingResponsesByConnection.
                // If an orphan trace shows 'S' but no 'W' (Wire), the batch never reached here.
                if (TraceBatchLifecycle)
                {
                    for (int i = 0; i < count; i++)
                    {
                        batches[i]?.AppendDiag('W');
                    }
                }

                // Signal the send loop to wake up and poll when the response arrives.
                // Only a lightweight signal — actual processing happens in ProcessCompletedResponses.
                // Two signal paths: (1) channel write for the main WaitToReadAsync path,
                // (2) AsyncAutoResetSignal for the direct response-wait paths (replaces Task.WhenAny).
                //
                // Uses UnsafeOnCompleted with a cached Action delegate instead of ContinueWith
                // to avoid allocating a continuation Task on every pipelined send. The callback
                // is pre-allocated once in the constructor and reused for all response tasks.
                if (responseTask.IsCompleted)
                {
                    // Already completed — signal inline without registering a continuation.
                    _responseCompletionCallback();
                }
                else
                {
                    // KafkaConnection invokes this callback inline from its asynchronous
                    // pending-request completion. The callback only publishes wake-up signals;
                    // response processing remains in ProcessCompletedResponses.
                    responseTask.UnsafeOnCompleted(_responseCompletionCallback);
                }

                // A request limit of one keeps its partition muted until the response.
                // Deeper pipelines fence sequence zero above and otherwise use wire ordering;
                // retry errors install their own mute in HandleRetriableBatch.
                MutePartitionsForSend(batches, count);

                LogPipelinedSend(_brokerId, count, _totalPendingResponseCount);
            }
            catch
            {
                scratch.ClearReferences();
                if (resourcePinCount > 0)
                {
                    ReleaseResourcePins(batches, resourcePinCount);
                    resourcePinCount = 0;
                }

                throw;
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Shutdown — fail batches permanently (no point retrying).
            // Check _cts (BrokerSender lifetime token) instead of the send budget because
            // the budget's token is a linked timeout CTS. On timeout, we want retry (Z path),
            // not permanent failure — only true shutdown should permanently fail batches.
            for (int i = 0; i < count; i++)
            {
                ReadyBatch batch = batches[i];

                // Skip batches recycled by a racing owner (e.g. ForceFailAllInFlightBatches
                // during disposal) — failing a re-rented batch would fail its new owner's data.
                if (batch is null || !batch.IsCurrentIncarnation(generations[i]))
                {
                    continue;
                }

                FailAndCleanupBatch(batch, new ObjectDisposedException(nameof(BrokerSender)));
            }

            scratch.ClearReferences();

        }
        catch (BrokerVersionException ex)
        {
            // A broker capability mismatch cannot be repaired by retrying the same
            // partition leader. Surface the negotiated-version failure immediately.
            for (int i = 0; i < count; i++)
            {
                ReadyBatch batch = batches[i];
                if (batch is null || !batch.IsCurrentIncarnation(generations[i]))
                {
                    continue;
                }

                FailAndCleanupBatch(batch, ex);
            }

            scratch.ClearReferences();
        }
        catch (AuthenticationException ex) when (IsFatalAuthenticationFailure(ex, _options))
        {
            // TLS validation cannot succeed without a configuration/trust change, and a
            // broker-rejected static PLAIN/SCRAM credential cannot repair itself. Surface both
            // immediately instead of hiding the actionable error behind delivery timeout.
            _pinnedConnections[connectionIndex] = null;
            LogResponseFailed(ex, _brokerId);
            for (int i = 0; i < count; i++)
            {
                ReadyBatch batch = batches[i];
                if (batch is null || !batch.IsCurrentIncarnation(generations[i]))
                {
                    continue;
                }

                DeferUnmuteUnlessRetryQueued(batch.TopicPartition);
                try
                {
                    FailAndCleanupBatch(batch, ex);
                }
                catch (Exception cleanupEx)
                {
                    LogBatchCleanupStepFailed(cleanupEx, _brokerId);
                }
            }

            scratch.ClearReferences();
        }
        catch (Exception ex)
        {
            // Send failed (connection error, timeout, etc.) — retry batches instead of permanently failing.
            // Aligned with Java Kafka's Sender: transient failures cause reenqueue for retry.
            if (ex is ConnectionNotReadyException notReady)
            {
                // Nothing is pinned or broken yet: the setup is still running. Say so once
                // per setup at Warning, then keep the follow-up waits at Debug.
                if (notReady.SetupStartedByThisSend)
                {
                    LogConnectionSetupOutlivesSendBudget(_brokerId, notReady.ConnectionIndex, notReady.WaitedMs);
                }
                else
                {
                    LogConnectionSetupStillPending(_brokerId, notReady.ConnectionIndex, notReady.WaitedMs);
                }
            }
            else if (ex is not LocalTopicIdMissException)
            {
                _pinnedConnections[connectionIndex] = null; // Invalidate only the broken connection
                LogResponseFailedRetrying(ex, _brokerId);
            }

            RecordTransportFailure(ex, duringConnectionSetup: !connectionAcquired);

            for (int i = 0; i < count; i++)
            {
                ReadyBatch batch = batches[i];

                // Batch may have been recycled by a racing owner (disposal ForceFail, or a
                // completion that outran this handler). IsReturnedToPool alone is insufficient —
                // the flag resets when the pooled object is re-rented — so compare against the
                // generation snapshot taken at send start (#1570).
                if (batch is null || !batch.IsCurrentIncarnation(generations[i]))
                {
                    continue;
                }

                batch.AwaitingResponse = false;
                batch.AppendDiag('Z'); // Diagnostic: send failed, entering retry/fail path
                try
                {
                    // Buffer memory stays reserved during retry — the batch still holds
                    // physical memory (arena buffer). Release happens in CleanupBatch when
                    // the batch finally completes (success or permanent failure).

                    // Check delivery deadline before retrying
                    long deliveryDeadlineTicks = batch.StopwatchCreatedTicks +
                        _options.DeliveryTimeoutTicks;

                    if (Stopwatch.GetTimestamp() >= deliveryDeadlineTicks)
                    {
                        DeferUnmuteUnlessRetryQueued(batch.TopicPartition);
                        TimeSpan elapsed = Stopwatch.GetElapsedTime(batch.StopwatchCreatedTicks);
                        FailAndCleanupBatch(batch, CreateDeliveryTimeoutException(
                            elapsed,
                            $"Delivery timeout exceeded for {batch.TopicPartition}"));
                    }
                    else
                    {
                        // Deduplication is scoped to this send-loop request wave. A later failed
                        // wave must be allowed to refresh again because broker leadership may
                        // have changed since the preceding recovery attempt.
                        metadataRefreshTopics ??= new HashSet<string>(StringComparer.Ordinal);
                        PrepareDeferredNetworkRetry(batch, metadataRefreshTopics);
                        _sendFailedRetries.Enqueue((batch, generations[i]));
                    }
                }
                catch (Exception batchEx)
                {
                    // Per-batch exception must not skip remaining batches.
                    // Fall back to permanent failure for this batch.
                    LogBatchCleanupStepFailed(batchEx, _brokerId);
                    try
                    {
                        FailAndCleanupBatch(batch, ex);
                    }
                    catch (Exception cleanupEx)
                    {
                        LogBatchCleanupStepFailed(cleanupEx, _brokerId);
                    }
                }
            }

            scratch.ClearReferences();
        }
        finally
        {
            if (!pendingResponseAdded)
            {
                responseTask.Abandon();
            }

            // PendingResponse holds its own copy, so the scratch's slots are released on every
            // path. Topic IDs hold no references and are overwritten by the next build.
            batches.AsSpan(0, sentCount).Clear();
            generations.AsSpan(0, sentCount).Clear();
        }
    }

    internal static string FormatBatchKeys(ReadyBatch[] batches, int count)
    {
        int length = 0;
        for (int i = 0; i < count; i++)
        {
            ReadyBatch batch = batches[i];
            if (batch is null)
            {
                continue;
            }

            if (length > 0)
            {
                length += 2;
            }

            length = checked(length + batch.TopicPartition.Topic.Length + 1);
            length = checked(length + GetPartitionFormattedLength(batch.TopicPartition.Partition));
        }

        if (length == 0)
        {
            return string.Empty;
        }

        return string.Create(
            length,
            (Batches: batches, Count: count),
            static (destination, state) =>
            {
                int position = 0;
                for (int i = 0; i < state.Count; i++)
                {
                    ReadyBatch batch = state.Batches[i];
                    if (batch is null)
                    {
                        continue;
                    }

                    if (position > 0)
                    {
                        destination[position++] = ',';
                        destination[position++] = ' ';
                    }

                    string topic = batch.TopicPartition.Topic;
                    topic.AsSpan().CopyTo(destination[position..]);
                    position += topic.Length;
                    destination[position++] = '-';

                    if (!batch.TopicPartition.Partition.TryFormat(
                            destination[position..],
                            out int partitionLength,
                            provider: CultureInfo.CurrentCulture))
                    {
                        throw new InvalidOperationException("Partition could not be formatted.");
                    }

                    position += partitionLength;
                }
            });
    }

    private static int GetPartitionFormattedLength(int partition)
    {
        uint magnitude = partition < 0 ? (uint)-(long)partition : (uint)partition;
        int digitCount = magnitude switch
        {
            >= 1_000_000_000 => 10,
            >= 100_000_000 => 9,
            >= 10_000_000 => 8,
            >= 1_000_000 => 7,
            >= 100_000 => 6,
            >= 10_000 => 5,
            >= 1_000 => 4,
            >= 100 => 3,
            >= 10 => 2,
            _ => 1,
        };

        return partition < 0
            ? checked(digitCount + NumberFormatInfo.CurrentInfo.NegativeSign.Length)
            : digitCount;
    }

    internal static bool IsFatalAuthenticationFailure(
        AuthenticationException exception,
        ProducerOptions options)
    {
        if (exception.ErrorCode == ErrorCode.SaslAuthenticationFailed)
        {
            return !options.UsesDynamicSaslCredentials
                && options.SaslMechanism is SaslMechanism.Plain
                    or SaslMechanism.ScramSha256
                    or SaslMechanism.ScramSha512;
        }

        return exception.IsTlsHandshakeFailure;
    }

    /// <summary>
    /// Remembers why the last attempt had no usable connection to this broker: the connection
    /// setup failed (refused, DNS, setup timeout) or an established connection was lost (reset,
    /// closed by the peer). A request timeout on a live connection is not recorded: the broker
    /// was reached and was slow, which a delivery timeout without an inner exception already
    /// says. A connection setup that is only still running does not replace a failure that
    /// preceded it, which says more.
    /// </summary>
    private void RecordTransportFailure(Exception failure, bool duringConnectionSetup)
    {
        if (!IsConnectionFailure(failure, duringConnectionSetup)
            || (failure is ConnectionNotReadyException && Volatile.Read(ref _lastTransportFailure) is not null))
        {
            return;
        }

        Volatile.Write(ref _lastTransportFailure, failure);
    }

    /// <summary>
    /// Whether <paramref name="failure"/> means the attempt had no usable connection. Typed here
    /// rather than derived from the retry classifier, which answers a different question.
    /// </summary>
    internal static bool IsConnectionFailure(Exception failure, bool duringConnectionSetup)
    {
        return failure switch
        {
            // Only the connection setup raises these; a setup timeout is a TimeoutException too.
            ConnectionNotReadyException or ConnectionSetupExhaustedException or DnsResolutionException
                or TimeoutException => duringConnectionSetup,
            // The connection pool raises setup timeouts as RequestTimedOut. On a live connection
            // the same code is a request or receive timeout: the broker was reached.
            KafkaException { ErrorCode: ErrorCode.RequestTimedOut } => duringConnectionSetup,
            // A credential service that cannot supply a token or credentials right now fails
            // the setup too. Permanent authentication failures say so on their own.
            AuthenticationException { IsRetriable: true } => duringConnectionSetup,
            // Refused, reset or closed connections, before or after setup.
            SocketException or IOException or ConnectionClosedBeforeSendException => true,
            KafkaException { ErrorCode: ErrorCode.NetworkException } => true,
            _ => false,
        };
    }

    /// <summary>
    /// The broker answered or accepted a connection, so an earlier transport failure no longer
    /// explains a delivery timeout. Writes only when a failure is recorded.
    /// </summary>
    private void ClearTransportFailure()
    {
        if (Volatile.Read(ref _lastTransportFailure) is not null)
        {
            Volatile.Write(ref _lastTransportFailure, null);
        }
    }

    /// <summary>
    /// Creates the delivery timeout for a batch of this broker. While the last attempt had no
    /// usable connection to the broker, that failure is the inner exception and the message says
    /// so (#4800). The failure is recorded per sender, not per batch: with several connections,
    /// a response on one clears a failure recorded on another.
    /// </summary>
    private KafkaTimeoutException CreateDeliveryTimeoutException(TimeSpan elapsed, string message)
    {
        var configured = TimeSpan.FromMilliseconds(_options.DeliveryTimeoutMs);
        Exception? transportFailure = Volatile.Read(ref _lastTransportFailure);
        return transportFailure is null
            ? new KafkaTimeoutException(TimeoutKind.Delivery, elapsed, configured, message)
            : new KafkaTimeoutException(
                TimeoutKind.Delivery,
                elapsed,
                configured,
                $"{message}. No usable connection to broker {_brokerId}: {transportFailure.Message}",
                transportFailure);
    }

    private void PrepareDeferredNetworkRetry(ReadyBatch batch, HashSet<string> metadataRefreshTopics)
    {
        // Parallel connection buckets may still be sending. Begin recovery here so a blocked
        // sibling write cannot postpone metadata refresh or the start of retry backoff.
        if (!batch.IsLoopExitRedelivery)
        {
            MutePartition(batch.TopicPartition);
        }

        int delayMs = ApplyRetryBackoff(batch);
        LogRetriableErrorWithBackoff(ErrorCode.NetworkException, batch.TopicPartition.Topic,
            batch.TopicPartition.Partition, delayMs);

        bool refreshMetadata;
        lock (metadataRefreshTopics)
        {
            refreshMetadata = metadataRefreshTopics.Add(batch.TopicPartition.Topic);
        }

        if (refreshMetadata)
        {
            // The send token may already be cancelled when a write times out. Use the sender
            // lifetime token so recovery can still refresh metadata.
            _ = ObserveMetadataRefreshAsync(batch.TopicPartition.Topic, _cts.Token);
        }
    }

    private int ApplyRetryBackoff(ReadyBatch batch)
    {
        int delayMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
            _options.RetryBackoffMs,
            _options.RetryBackoffMaxMs,
            ++batch.RetryFailureCount);
        batch.RetryNotBefore = _getTimestamp() + (long)(delayMs * s_stopwatchTicksPerMillisecond);
        return delayMs;
    }

    private sealed class LocalTopicIdMissException(string message)
        : KafkaException(Protocol.ErrorCode.UnknownTopicId, message);

    /// <summary>
    /// A send gave up waiting for its connection slot within the send budget while the pool
    /// is still setting the connection up. The batches retry; the setup is not restarted.
    /// </summary>
    private sealed class ConnectionNotReadyException(
        int brokerId,
        int connectionIndex,
        int waitedMs,
        bool setupStartedByThisSend)
        : KafkaException(
            Protocol.ErrorCode.NetworkException,
            $"Connection {connectionIndex} to broker {brokerId} is not ready after {waitedMs}ms; " +
            "the connection setup continues and the batches wait for it")
    {
        public int ConnectionIndex
        {
            get;
        } = connectionIndex;
        public int WaitedMs
        {
            get;
        } = waitedMs;
        public bool SetupStartedByThisSend
        {
            get;
        } = setupStartedByThisSend;
    }

    internal Telemetry.ClientTelemetryMetricCollector? TelemetryMetricCollector
    {
        get; init;
    }
    private Telemetry.StandardClientTelemetryMetrics? StandardTelemetryMetrics => TelemetryMetricCollector?.StandardMetrics;

    /// <summary>
    /// Pre-allocated scratch space for building ProduceRequest without per-send allocations.
    /// The send loop is single-threaded; callers keep one scratch per potentially
    /// outstanding send so arrays and objects are not reused while a write still needs them.
    /// Uses internal array slices so ProduceRequest can serialize scratch data without boxing ArraySegment&lt;T&gt;.
    /// </summary>
    private sealed class ProduceRequestScratch
    {
        private readonly ProduceRequest _request;
        private readonly ProduceRequestTopicData[] _topicData;
        private readonly ProduceRequestPartitionData[] _partitionData;
        private readonly RecordBatch[][] _recordBatches;
        private int _lastTopicCount;
        private int _lastPartitionCount;

        /// <summary>
        /// The batches of the request this scratch is building, with their generation snapshots
        /// and (Produce v13+) topic IDs. A scratch serves one send at a time, so the send owns
        /// these arrays until it returns and needs no pool rentals; PendingResponse copies
        /// what it keeps.
        /// </summary>
        public ReadyBatch[] Batches
        {
            get;
        }

        public int[] Generations
        {
            get;
        }

        public Guid[] TopicIds
        {
            get;
        }

        public ProduceRequestScratch(ProducerOptions options, CompressionCodecRegistry compressionCodecs, int capacity)
        {
            Batches = new ReadyBatch[capacity];
            Generations = new int[capacity];
            TopicIds = new Guid[capacity];
            _request = new ProduceRequest
            {
                Acks = (short)options.Acks,
                TimeoutMs = options.RequestTimeoutMs,
                TransactionalId = options.TransactionalId
            };
            _topicData = new ProduceRequestTopicData[capacity];
            _partitionData = new ProduceRequestPartitionData[capacity];
            _recordBatches = new RecordBatch[capacity][];
            for (int i = 0; i < capacity; i++)
            {
                _topicData[i] = new ProduceRequestTopicData();
                _partitionData[i] = new ProduceRequestPartitionData
                {
                    Compression = options.CompressionType,
                    CompressionCodecs = compressionCodecs
                };
                _recordBatches[i] = new RecordBatch[1];
            }
        }

        private sealed class ReadyBatchTopicComparer : IComparer<ReadyBatch>, System.Collections.IComparer
        {
            public static readonly ReadyBatchTopicComparer Instance = new();

            public int Compare(ReadyBatch? x, ReadyBatch? y)
            {
                return string.Compare(x?.TopicPartition.Topic, y?.TopicPartition.Topic, StringComparison.Ordinal);
            }

            int System.Collections.IComparer.Compare(object? x, object? y)
            {
                return Compare((ReadyBatch?)x, (ReadyBatch?)y);
            }
        }

        /// <summary>
        /// Populates the reusable request from the given batches. Returns the same
        /// ProduceRequest instance each time — callers must not hold references past
        /// the next call.
        /// </summary>
        public ProduceRequest Build(
            ReadyBatch[] batches,
            int[] generations,
            Guid[]? topicIds,
            int count,
            short apiVersion,
            MetadataManager metadataManager,
            Telemetry.StandardClientTelemetryMetrics? telemetryMetrics,
            long drainedTimestamp)
        {
            // Sort batches by topic name so equal topics are contiguous.
            // Fast-path: skip the O(n log n) sort when count <= 1 or already sorted.
            // The pre-scan uses string.Compare (ordinal) because it needs the sign of the
            // comparison to detect out-of-order elements, not just inequality.
            Span<ReadyBatch> batchesSpan = batches.AsSpan(0, count);
            bool alreadySorted = true;
            int topicCount = count > 0 ? 1 : 0;

            for (int i = 1; i < count; i++)
            {
                int cmp = string.Compare(batchesSpan[i - 1].TopicPartition.Topic,
                    batchesSpan[i].TopicPartition.Topic, StringComparison.Ordinal);

                if (cmp > 0)
                {
                    alreadySorted = false;
                    break; // topicCount is partial — will be recomputed after sort below
                }

                if (cmp != 0)
                {
                    topicCount++;
                }
            }

            // Unsorted path: pays a small extra cost (partial pre-scan + sort + recount) compared
            // to sorting directly. This is an acceptable trade-off since multi-topic unsorted
            // batches are rare; the common case (single topic or already sorted) skips the sort.
            if (!alreadySorted)
            {
                System.Array.Sort((System.Array)batches, (System.Array)generations, 0, count, ReadyBatchTopicComparer.Instance);

                // Discard the partial topicCount from the pre-scan and recount from scratch.
                // Post-sort, topics are contiguous so simple != equality suffices (no need for
                // the three-way comparison the pre-scan uses to detect ordering violations).
                topicCount = count > 0 ? 1 : 0;
                for (int i = 1; i < count; i++)
                {
                    if (batchesSpan[i].TopicPartition.Topic != batchesSpan[i - 1].TopicPartition.Topic)
                    {
                        topicCount++;
                    }
                }
            }

            int topicIdx = 0;
            int partIdx = 0;
            int runStart = 0;
            Telemetry.StandardClientTelemetryMetrics.QueueTimeBatch queueTimes = telemetryMetrics?.BeginQueueTimeBatch() ?? default;
            bool flexible = ProduceRequest.IsFlexibleVersion(apiVersion);
            int requestBodySizeHint = checked(
                ProduceRequestSizeCalculator.StringSize(_request.TransactionalId, flexible) +
                2 + // Acks
                4 + // TimeoutMs
                ProduceRequestSizeCalculator.ArrayLengthSize(topicCount, flexible) +
                (flexible ? 1 : 0)); // Request tagged fields

            // Single pass: populate scratch topic and partition data from contiguous runs
            while (runStart < count)
            {
                string topicName = batchesSpan[runStart].TopicPartition.Topic;
                int runEnd = runStart + 1;
                while (runEnd < count && batchesSpan[runEnd].TopicPartition.Topic == topicName)
                {
                    runEnd++;
                }

                int partCount = runEnd - runStart;
                int partitionDataStart = partIdx;
                Guid topicId = Guid.Empty;
                if (apiVersion >= ProduceRequest.TopicIdVersion)
                {
                    if (topicIds is null
                        || !metadataManager.TryGetCachedTopicMetadata(topicName, out TopicInfo? topicMetadata)
                        || topicMetadata is null
                        || topicMetadata.TopicId == Guid.Empty)
                    {
                        // Preserve the successfully-populated prefix so the caller's
                        // exception-path ClearReferences() releases those batch references.
                        _lastTopicCount = Math.Max(_lastTopicCount, topicIdx);
                        _lastPartitionCount = Math.Max(_lastPartitionCount, partIdx);
                        throw new LocalTopicIdMissException(
                            $"Produce v{apiVersion} requires a current topic ID for '{topicName}'.");
                    }

                    topicId = topicMetadata.TopicId;
                    topicIds.AsSpan(runStart, partCount).Fill(topicId);
                }

                requestBodySizeHint = checked(
                    requestBodySizeHint +
                    (apiVersion >= ProduceRequest.TopicIdVersion
                        ? ProduceRequestSizeCalculator.TopicIdSize
                        : ProduceRequestSizeCalculator.StringSize(topicName, flexible)) +
                    ProduceRequestSizeCalculator.ArrayLengthSize(partCount, flexible) +
                    (flexible ? 1 : 0)); // Topic tagged fields

                for (int p = 0; p < partCount; p++)
                {
                    ReadyBatch batch = batchesSpan[runStart + p];
                    queueTimes.Record(batch.StopwatchCreatedTicks, drainedTimestamp);
                    _recordBatches[partIdx][0] = batch.RecordBatch;
                    ProduceRequestPartitionData partData = _partitionData[partIdx];
                    partData.Index = batch.TopicPartition.Partition;
                    partData.Records = _recordBatches[partIdx];
                    requestBodySizeHint = checked(
                        requestBodySizeHint +
                        4 + // Partition index
                        ProduceRequestSizeCalculator.BytesLengthSize(batch.EncodedSize, flexible) +
                        batch.EncodedSize +
                        (flexible ? 1 : 0)); // Partition tagged fields
                    partIdx++;
                }

                ProduceRequestTopicData topicData = _topicData[topicIdx];
                topicData.Name = topicName;
                topicData.TopicId = topicId;
                topicData.SetPartitionDataScratch(_partitionData, partitionDataStart, partCount);
                topicIdx++;

                runStart = runEnd;
            }

            _request.SetTopicDataScratch(_topicData, topicCount);
            _request.RequestBodySizeHint = requestBodySizeHint;
            _lastTopicCount = topicCount;
            _lastPartitionCount = partIdx;
            queueTimes.Complete();
            return _request;
        }

        /// <summary>
        /// Clears references in scratch structures after a send completes to avoid
        /// holding onto RecordBatch data longer than necessary.
        /// </summary>
        public void ClearReferences()
        {
            _request.TelemetryMetricCollector = null;
            _request.ClearTopicDataScratch();
            _request.RequestBodySizeHint = 0;
            for (int i = 0; i < _lastTopicCount; i++)
            {
                _topicData[i].Name = string.Empty;
                _topicData[i].TopicId = Guid.Empty;
                _topicData[i].ClearPartitionDataScratch();
            }

            for (int i = 0; i < _lastPartitionCount; i++)
            {
                _partitionData[i].Records = [];
                _recordBatches[i][0] = default!;
            }

            _lastTopicCount = 0;
            _lastPartitionCount = 0;
        }
    }

    /// <summary>
    /// Selects Produce version from the exact physical connection generation.
    /// </summary>
    private int EnsureApiVersion(IKafkaConnection connection)
    {
        int version;
        if (connection is IKafkaCapabilityProvider)
        {
            version = _metadataManager.GetNegotiatedApiVersion(
                connection,
                ApiKey.Produce,
                ProduceRequest.LowestSupportedVersion,
                ProduceRequest.HighestSupportedVersion);
        }
        else
        {
            version = _getProduceApiVersion();
            if (version < 0)
            {
                version = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    ApiKey.Produce,
                    ProduceRequest.LowestSupportedVersion,
                    ProduceRequest.HighestSupportedVersion);
                _setProduceApiVersion(version);
                version = _getProduceApiVersion();
            }
        }

        if (_usesTransactionV2() &&
            version < ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion)
        {
            throw new BrokerVersionException(
                $"Transaction V2 requires Produce v{ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion} " +
                $"or later, but broker {_brokerId} negotiated v{version} on this connection.");
        }

        return GetProduceRequestVersion(version, _isTransactional(), _usesTransactionV2());
    }

    internal static int GetProduceRequestVersion(
        int negotiatedVersion,
        bool isTransactional,
        bool usesTransactionV2)
    {
        return isTransactional && !usesTransactionV2
            ? Math.Min(
                negotiatedVersion,
                ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion - 1)
            : negotiatedVersion;
    }

    /// <summary>
    /// Sends a bucket of batches on the specified connection: copies them into the connection's
    /// scratch and calls SendCoalescedAsync.
    /// Takes <paramref name="connectionBuckets"/> array + index instead of ref struct
    /// because async methods cannot have ref parameters.
    /// </summary>
    private async ValueTask SendConnectionBucketAsync(
        int connIdx, ConnectionBucket[] connectionBuckets,
        ProduceRequestScratch scratch,
        PartitionCarryOver carryOver,
        HashSet<string> metadataRefreshTopics,
        SendTimeout sendTimeout)
    {
        ref ConnectionBucket bucket = ref connectionBuckets[connIdx];
        ReadyBatch[] batchesToSend = scratch.Batches;
        int[] generationsToSend = scratch.Generations;
        int countToSend = 0;
        for (int i = 0; i < bucket.Count; i++)
        {
            ReadyBatch batch = bucket.Batches[i];
            int generation = bucket.Generations[i];
            if (batch.IsCurrentIncarnation(generation))
            {
                batchesToSend[countToSend] = batch;
                generationsToSend[countToSend] = generation;
                countToSend++;
            }
            else
            {
                LogStaleBatchInSendSkipped(_instanceId, _brokerId);
            }
        }

        bucket.Clear();

        if (countToSend == 0)
        {
            return;
        }

        await SendCoalescedAsync(
                scratch,
                countToSend,
                connIdx,
                carryOver,
                sendTimeout,
                metadataRefreshTopics)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Awaits all pending parallel sends, observing every ValueTask even if one faults.
    /// Returns the number of successfully completed sends. When an exception is thrown,
    /// the return value is not used — the exception unwinds the send loop entirely.
    /// </summary>
    /// <remarks>
    /// All ValueTasks were started before this method is called, so the underlying TCP
    /// FlushAsync operations run concurrently. The sequential await loop simply collects
    /// results in index order — total wall-clock time is max(latencies), identical to
    /// Task.WhenAll. We avoid Task.WhenAll because ValueTask.AsTask() allocates a Task
    /// object per send, violating the zero-allocation hot-path principle.
    /// Stale ValueTask entries from previous iterations are harmlessly overwritten by
    /// the caller before each call (ValueTask is a struct).
    /// </remarks>
    private static async ValueTask<int> AwaitParallelSendsAsync(ValueTask[] sends, int count)
    {
        Exception? firstException = null;

        for (int i = 0; i < count; i++)
        {
            try
            {
                await sends[i].ConfigureAwait(false);
            }
            catch (Exception ex) when (firstException is null)
            {
                firstException = ex;
            }
            catch
            {
                // Observe but discard subsequent exceptions — first one wins.
            }
        }

        if (firstException is not null)
        {
            ExceptionDispatchInfo.Capture(firstException).Throw();
        }

        // All sends succeeded — partial completion is not possible on the success path
        // because any failure throws above.
        return count;
    }

    /// <summary>
    /// Returns the connection index for a partition, respecting any active migration fence.
    /// During migration, fenced partitions continue routing to their old connection
    /// until in-flight batches complete, preserving per-partition broker append order.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetConnectionForPartition(TopicPartition topicPartition)
    {
        // Common case: no migrations active — dictionary Count check is a single branch on 0.
        // During migration: one hash lookup per batch, negligible vs TCP write cost.
        int connectionIndex;
        if (TryGetMigratingConnection(topicPartition, out int oldConn))
        {
            connectionIndex = oldConn;
        }
        else
        {
            if (!_partitionOrdinals.TryGetValue(topicPartition, out int ordinal))
            {
                // First route can precede CoalesceBatch in focused callers/tests. Production
                // normally refreshes once per coalesced batch, before connection selection.
                RefreshPartitionRouting();
            }

            connectionIndex = _partitionOrdinals.TryGetValue(topicPartition, out ordinal)
                ? ordinal % _connectionCount
                : topicPartition.Partition % _connectionCount;
        }

        RetainConnectionIndex(connectionIndex);
        return connectionIndex;
    }

    /// <summary>
    /// Rebuilds dense, deterministic broker-partition ordinals when metadata changes.
    /// Any acknowledged partition whose route changes while a request is in flight stays
    /// fenced to its old connection until response processing clears the migration.
    /// </summary>
    private void RefreshPartitionRouting()
    {
        IReadOnlyList<TopicPartition> metadataPartitions = _metadataManager.GetPartitionsForNode(_brokerId);
        if (ReferenceEquals(metadataPartitions, _partitionRoutingSnapshot))
        {
            return;
        }

        _rankedPartitions.Clear();
        _rankedPartitionSet.Clear();
        for (int i = 0; i < metadataPartitions.Count; i++)
        {
            TopicPartition topicPartition = metadataPartitions[i];
            _rankedPartitions.Add(topicPartition);
            _rankedPartitionSet.Add(topicPartition);
        }

        _rankedPartitions.Sort(static (left, right) =>
        {
            int topicComparison = string.CompareOrdinal(left.Topic, right.Topic);
            return topicComparison != 0
                ? topicComparison
                : left.Partition.CompareTo(right.Partition);
        });

        if (_options.Acks == Acks.None && _partitionRoutingSnapshot is not null)
        {
            // Without acknowledgements there is no safe point to move an existing
            // partition to another TCP stream. Preserve every assigned ordinal for this
            // sender's lifetime and distribute only newly discovered partitions.
            for (int i = 0; i < _rankedPartitions.Count; i++)
            {
                TopicPartition topicPartition = _rankedPartitions[i];
                if (_partitionOrdinals.TryAdd(topicPartition, _nextStablePartitionOrdinal))
                {
                    _nextStablePartitionOrdinal++;
                }
            }

            _partitionRoutingSnapshot = metadataPartitions;
            return;
        }

        for (int newOrdinal = 0; newOrdinal < _rankedPartitions.Count; newOrdinal++)
        {
            TopicPartition topicPartition = _rankedPartitions[newOrdinal];
            if (!_partitionOrdinals.TryGetValue(topicPartition, out int oldOrdinal))
            {
                continue;
            }

            int oldConnection = oldOrdinal % _connectionCount;
            int newConnection = newOrdinal % _connectionCount;
            if (oldConnection != newConnection
                && HasInflightForPartition(oldConnection, topicPartition))
            {
                AddMigratingPartition(topicPartition, oldConnection);
            }
        }

        // Metadata can temporarily omit a partition while an older request remains in
        // flight (unknown leader, leader move, or a partial refresh). Remember its old
        // connection even though it has no current dense ordinal. If it returns before
        // the request completes, the migration fence prevents a cross-stream reorder.
        foreach ((TopicPartition topicPartition, int oldOrdinal) in _partitionOrdinals)
        {
            if (!_rankedPartitionSet.Contains(topicPartition))
            {
                int oldConnection = oldOrdinal % _connectionCount;
                if (HasInflightForPartition(oldConnection, topicPartition))
                {
                    AddMigratingPartition(topicPartition, oldConnection);
                }
            }
        }

        _partitionOrdinals.Clear();
        for (int ordinal = 0; ordinal < _rankedPartitions.Count; ordinal++)
        {
            _partitionOrdinals.Add(_rankedPartitions[ordinal], ordinal);
        }

        _nextStablePartitionOrdinal = _rankedPartitions.Count;

        lock (_migrationRemovalBuffer)
        {
            if (_migrationRemovalBuffer.Capacity < _migratingPartitions.Count)
            {
                _migrationRemovalBuffer.Capacity = _migratingPartitions.Count;
            }
        }

        _partitionRoutingSnapshot = metadataPartitions;
    }

    private void ReleaseRetainedConnectionsIfBrokerIdle()
    {
        if (Volatile.Read(ref _retainedConnectionIndexCount) > 0
            && _metadataManager.GetPartitionsForNode(_brokerId).Count == 0)
        {
            ReleaseConnectionIndices();
        }
    }

    /// <summary>
    /// Checks whether a specific partition has any in-flight batches on the given connection.
    /// Scans pending responses (at most _maxInFlight entries, typically 5) for the connection.
    /// Called during migration transitions and retry coalescing.
    /// </summary>
    private bool HasInflightForPartition(int connectionIndex, TopicPartition topicPartition, bool sequenceZeroOnly = false)
    {
        if ((uint)connectionIndex >= (uint)_pendingResponsesByConnection.Length)
        {
            return false;
        }

        List<PendingResponse> pendingList = _pendingResponsesByConnection[connectionIndex];
        for (int i = 0; i < pendingList.Count; i++)
        {
            PendingResponse pr = pendingList[i];
            for (int j = 0; j < pr.Count; j++)
            {
                // Entries within Count can legally be null: batches with stale generations
                // are nulled out before PendingResponse captures the array.
                if (pr.IsSameIncarnation(j)
                    && pr.GetBatch(j)!.TopicPartition == topicPartition
                    && (!sequenceZeroOnly || NeedsSequenceZeroAck(pr.GetBatch(j)!)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryGetMigratingConnection(
        TopicPartition topicPartition,
        out int connectionIndex)
    {
        if (!_hasMigratingPartitions)
        {
            connectionIndex = default;
            return false;
        }

        lock (_migrationRemovalBuffer)
        {
            return _migratingPartitions.TryGetValue(topicPartition, out connectionIndex);
        }
    }

    private void AddMigratingPartition(TopicPartition topicPartition, int connectionIndex)
    {
        lock (_migrationRemovalBuffer)
        {
            _migratingPartitions.TryAdd(topicPartition, connectionIndex);
            _hasMigratingPartitions = true;
        }
    }

    private int GetMigratingPartitionCount()
    {
        lock (_migrationRemovalBuffer)
        {
            return _migratingPartitions.Count;
        }
    }

    private void ClearMigratingPartitions()
    {
        lock (_migrationRemovalBuffer)
        {
            _migratingPartitions.Clear();
            _hasMigratingPartitions = false;
        }
    }

    /// <summary>
    /// Checks migrating partitions whose old connection is <paramref name="connectionIndex"/>
    /// and unfences them if they no longer have in-flight batches on that connection.
    /// Called from ProcessCompletedResponses only when _migratingPartitions is non-empty.
    /// </summary>
    private void CompleteMigrations(int connectionIndex)
    {
        // The send loop is the production owner. Serialize maintenance/test callers too so
        // they cannot race migration state or this reusable scratch buffer with the loop.
        lock (_migrationRemovalBuffer)
        {
            List<PendingResponse> pendingList = _pendingResponsesByConnection[connectionIndex];
            _migrationRemovalBuffer.Clear();

            foreach ((TopicPartition topicPartition, int oldConnection) in _migratingPartitions)
            {
                if (oldConnection != connectionIndex)
                {
                    continue;
                }

                // Empty connection is the common completion case and avoids rescanning batches.
                if (pendingList.Count == 0 || !HasInflightForPartition(connectionIndex, topicPartition))
                {
                    _migrationRemovalBuffer.Add(topicPartition);
                }
            }

            for (int i = 0; i < _migrationRemovalBuffer.Count; i++)
            {
                _migratingPartitions.Remove(_migrationRemovalBuffer[i]);
            }

            _hasMigratingPartitions = _migratingPartitions.Count > 0;
        }
    }

    /// <summary>
    /// Fences partitions whose connection assignment changes during a scale-up.
    /// Partitions with in-flight batches on their old connection are added to
    /// <see cref="_migratingPartitions"/> so they continue routing to the old connection
    /// until in-flight clears. This preserves broker append order for non-idempotent
    /// producers and sequence order for idempotent producers. Scale-down does not fence:
    /// its drain gate guarantees no in-flight batches before any routing assignment changes.
    /// </summary>
    private void FenceAffectedPartitions(int oldConnCount, int newConnCount)
    {
        lock (_migrationRemovalBuffer)
        {
            foreach (TopicPartition tp in _knownPartitions)
            {
                int routeKey = _partitionOrdinals.TryGetValue(tp, out int ordinal)
                    ? ordinal
                    : tp.Partition;
                int oldConn = routeKey % oldConnCount;
                int newConn = routeKey % newConnCount;

                if (oldConn != newConn && HasInflightForPartition(oldConn, tp))
                {
                    _migratingPartitions.TryAdd(tp, oldConn);
                }
            }

            if (_migrationRemovalBuffer.Capacity < _migratingPartitions.Count)
            {
                _migrationRemovalBuffer.Capacity = _migratingPartitions.Count;
            }

            _hasMigratingPartitions = _migratingPartitions.Count > 0;
        }

        int migratingPartitionCount = GetMigratingPartitionCount();
        if (migratingPartitionCount > 0)
        {
            LogPartitionMigrationStarted(_brokerId, migratingPartitionCount, oldConnCount, newConnCount);
        }
    }

    /// <summary>
    /// Leases the connection pinned to <paramref name="connIdx"/>, completing synchronously
    /// while it is connected. Each connection slot caches a healthy connection for reuse, while
    /// the lease bridges selection to request registration so shared-pool retirement cannot
    /// dispose it between them. Only a send that has to wait arms <paramref name="sendTimeout"/>.
    /// </summary>
    internal ValueTask<KafkaConnectionLease> GetConnectionLeaseAtIndexAsync(
        int connIdx,
        SendTimeout sendTimeout)
    {
        return TryAcquirePinnedConnectionLease(connIdx, out KafkaConnectionLease lease)
            ? new ValueTask<KafkaConnectionLease>(lease)
            : GetConnectionLeaseSlowAsync(connIdx, sendTimeout.Arm());
    }

    private bool TryAcquirePinnedConnectionLease(int connIdx, out KafkaConnectionLease lease)
    {
        IKafkaConnection? conn = _pinnedConnections[connIdx];
        if (conn is not null && conn.IsConnected)
        {
            return KafkaConnectionLease.TryAcquire(conn, out lease);
        }

        lease = default;
        return false;
    }

    /// <summary>
    /// Waits, under <paramref name="cancellationToken"/>, for the slot's pool acquisition, which
    /// runs on the sender lifetime token, and leases the connection it returns.
    /// </summary>
    private async ValueTask<KafkaConnectionLease> GetConnectionLeaseSlowAsync(
        int connIdx,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            Task<IKafkaConnection>? pending = _pendingConnections[connIdx];
            bool startedHere = pending is null;
            if (pending is null)
            {
                pending = StartConnectionAcquisition(connIdx);
                _pendingConnections[connIdx] = pending;
            }

            if (!pending.IsCompleted)
            {
                try
                {
                    await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!pending.IsCompleted)
                {
                    // The send budget expired first. The acquisition keeps running on the
                    // sender lifetime token; the batches retry and the next send resumes
                    // this wait, so a slow setup is never restarted from scratch.
                    throw new ConnectionNotReadyException(
                        _brokerId, connIdx, SendCoalescedTimeoutMs, startedHere);
                }
                catch
                {
                    // The acquisition itself completed with a failure: report it from the
                    // task below so the slot is released together with the exception.
                }
            }

            // Only release the task this send waited on. An Acks.None send loop may overlap two
            // sends on slot 0, so a continuation resuming here must not clear a newer
            // acquisition the loop has started since.
            _ = Interlocked.CompareExchange(ref _pendingConnections[connIdx], null, pending);
            IKafkaConnection connection = await pending.ConfigureAwait(false);
            _pinnedConnections[connIdx] = connection;
            ClearTransportFailure();
            if (KafkaConnectionLease.TryAcquire(connection, out KafkaConnectionLease lease))
            {
                return lease;
            }

            // The pool handed out a retiring connection; give it a moment to publish the
            // replacement before asking again.
            await Task.Delay(s_leaseRetryDelay, cancellationToken).ConfigureAwait(false);

            if (TryAcquirePinnedConnectionLease(connIdx, out lease))
            {
                return lease;
            }
        }
    }

    private Task<IKafkaConnection> StartConnectionAcquisition(int connIdx)
    {
        // Shared pools may retain an expanded group owned by another client. An owning
        // sender also retains a one-slot group after scaling back down. Keep those slots
        // indexed, while preserving the singleton path before this sender first scales up.
        bool usesIndexedGroup = _connectionCount > 1
            || !_canPhysicallyShrinkConnections
            || _hasScaledConnectionGroup;
        if (usesIndexedGroup)
        {
            RetainConnectionIndex(connIdx);
        }

        Task<IKafkaConnection> acquisition = usesIndexedGroup
            ? _connectionPool.GetConnectionByIndexAsync(_brokerId, connIdx, _cts.Token).AsTask()
            : _connectionPool.GetConnectionAsync(_brokerId, _cts.Token).AsTask();

        // A setup that fails while no send is waiting for the slot is reported by the next
        // send; until then, keep its fault observed.
        _ = acquisition.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return acquisition;
    }

    /// <summary>
    /// Observes every pending connection acquisition after the send loop has exited. The
    /// acquisitions run on the sender lifetime token, so cancelling it in disposal ends them;
    /// one drain timeout bounds the whole wait should a pool ignore that token.
    /// </summary>
    private async ValueTask ObservePendingConnectionsAsync()
    {
        List<Task<IKafkaConnection>>? pendingTasks = null;
        for (int i = 0; i < _pendingConnections.Length; i++)
        {
            Task<IKafkaConnection>? pending = _pendingConnections[i];
            if (pending is null)
            {
                continue;
            }

            _pendingConnections[i] = null;
            (pendingTasks ??= []).Add(pending);
        }

        if (pendingTasks is null)
        {
            return;
        }

        try
        {
            await Task.WhenAll(pendingTasks).WaitAsync(_disposalDrainTimeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogBatchCleanupStepFailed(ex, _brokerId);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CompleteInflightEntry(ReadyBatch batch)
    {
        if (batch.InflightEntry is { } entry)
        {
            _inflightTracker.Complete(entry);
            batch.InflightEntry = null;
        }
    }

    /// <summary>
    /// Adds a partition to the muted set and mutes it in the accumulator, so newer batches of
    /// the partition stay behind its in-flight or queued work.
    /// Idempotent: safe to call even if the partition is already muted.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MutePartition(TopicPartition tp)
    {
        if (_mutedPartitions.TryAdd(tp, 0))
        {
            int mutedPartitionCount = Interlocked.Increment(ref _mutedPartitionCount);
            AtomicMax(ref _mutedPartitionHighWatermark, mutedPartitionCount);
            _accumulator.MutePartition(tp);
        }
    }

    private bool NeedsSequenceZeroAck(ReadyBatch batch)
    {
        return batch.RecordBatch.BaseSequence == 0 && _getProducerState is not null
            && !_muteOnSend && !batch.IsLoopExitRedelivery;
    }

    private void MutePartitionsForSend(ReadyBatch[] batches, int count)
    {
        if (!_muteOnSend)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            if (!batches[i].IsLoopExitRedelivery)
            {
                MutePartition(batches[i].TopicPartition);
            }
        }
    }

    /// <summary>
    /// Unmutes the partition of a batch that has just expired or failed, unless a retry of the
    /// partition is still queued. The mute is what keeps newer batches behind the partition's
    /// retries: lifted while one waits out its backoff or a sequence-restart hold, a fresh batch
    /// would be sent first and, when the retry is re-stamped under a new epoch, take the lower
    /// sequence, which the broker accepts as the intended order. The queued retry unmutes the
    /// partition itself when it is sent (FinalizeCoalescedRetries) or expires. Send loop only;
    /// code off the loop uses <see cref="DeferUnmuteUnlessRetryQueued"/>. Error paths only.
    /// </summary>
    private void UnmuteUnlessRetryQueued(TopicPartition tp, PartitionCarryOver carryOver)
    {
        if (!carryOver.HasRetry(tp) && !(_partitionsRerouting?.Contains(tp) ?? false))
        {
            UnmutePartition(tp);
        }
    }

    /// <summary>
    /// <see cref="UnmuteUnlessRetryQueued"/> for code that runs off the send loop, such as the
    /// catch blocks of <see cref="SendCoalescedAsync"/>: carry-over belongs to the send loop, so
    /// the partition is queued for the loop to check, and the loop is woken to do it.
    /// </summary>
    private void DeferUnmuteUnlessRetryQueued(TopicPartition tp)
    {
        _deferredUnmutes.Enqueue(tp);
        _eventChannel.Writer.TryWrite(SendLoopEvent.Unmute());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UnmutePartition(TopicPartition tp)
    {
        if (_mutedPartitions.TryRemove(tp, out _))
        {
            Interlocked.Decrement(ref _mutedPartitionCount);
            _accumulator.UnmutePartition(tp);
        }

        _eventChannel.Writer.TryWrite(SendLoopEvent.Unmute());
    }

    private static void AtomicMax(ref int target, int value)
    {
        int current = Volatile.Read(ref target);
        while (value > current)
        {
            int original = Interlocked.CompareExchange(ref target, value, current);
            if (original == current)
            {
                return;
            }

            current = original;
        }
    }

    private bool RegisterLoopExitRecovery(ReadyBatch batch, int expectedGeneration)
    {
        return _accumulator.TryRegisterLoopExitRecovery(batch, expectedGeneration);
    }

    private static bool PrepareLoopExitRedelivery(ReadyBatch batch, int expectedGeneration)
    {
        if (!batch.TryAcquireResourcePin(expectedGeneration))
        {
            return false;
        }

        try
        {
            if (!batch.IsCurrentIncarnation(expectedGeneration))
            {
                return false;
            }

            batch.IsRetry = true;
            batch.AwaitingResponse = false;
            batch.AppendDiag('Y');
            return batch.IsCurrentIncarnation(expectedGeneration);
        }
        finally
        {
            batch.ReleaseResourcePin();
        }
    }

    /// <summary>
    /// Fails every batch in carry-over with <see cref="ProduceErrorKind.TransactionAborted"/>: a
    /// transaction abort is settling its batches (<see cref="RecordAccumulator.CloseTransactionalAppends"/>),
    /// and these were drained to this sender before the abort's purge but have no request
    /// outstanding, so waiting for them would mean resending them. Batches with a request in
    /// flight stay in the pending responses and are answered normally. Send loop only (the
    /// carry-over is loop-owned); abort path only.
    /// </summary>
    private void FailCarryOverForTransactionAbort(PartitionCarryOver carryOver)
    {
        ProduceException aborted = RecordAccumulator.CreateTransactionAbortedException(
            "The transaction was aborted before this record's batch could be sent again.");
        foreach (KeyValuePair<TopicPartition, List<BatchReference>> kvp in carryOver.Partitions)
        {
            List<BatchReference> queue = kvp.Value;
            for (int i = queue.Count - 1; i >= 0; i--)
            {
                BatchReference batchRef = queue[i];
                if (!batchRef.IsCurrentIncarnation())
                {
                    carryOver.RemoveAt(queue, i);
                    continue;
                }

                ReadyBatch batch = batchRef.Batch;
                if (batch.IsRetry)
                {
                    batch.IsRetry = false;
                    batch.RetryNotBefore = 0;
                    UnmuteUnlessRetryQueued(batch.TopicPartition, carryOver);
                }

                FailAndCleanupBatch(batch, aborted);
                carryOver.RemoveAt(queue, i);
            }
        }

        carryOver.SetEarliestCreatedTicks(long.MaxValue);
    }

    /// <summary>
    /// Fails the coalesced batches of a send that a transaction abort fenced at the write commit
    /// point (see <see cref="FailCarryOverForTransactionAbort"/>): none has a request outstanding.
    /// Send loop only; abort path only.
    /// </summary>
    private void FailCoalescedForTransactionAbort(ReadyBatch[] batches, int[] generations, ref int count)
    {
        ProduceException aborted = RecordAccumulator.CreateTransactionAbortedException(
            "The transaction was aborted before this record's batch was sent.");
        for (int i = 0; i < count; i++)
        {
            ReadyBatch batch = batches[i];
            if (!batch.IsCurrentIncarnation(generations[i]))
            {
                LogStaleBatchInSendSkipped(_instanceId, _brokerId);
                continue;
            }

            FailAndCleanupBatch(batch, aborted);
        }

        Array.Clear(batches, 0, count);
        Array.Clear(generations, 0, count);
        count = 0;
    }

    /// <summary>
    /// Wakes the send loop so it observes a transaction abort that has closed the accumulator
    /// (see <see cref="FailCarryOverForTransactionAbort"/>), whichever wait it is in: the event
    /// channel (idle or pipelining), the response signal (waiting on outstanding requests or a
    /// retry backoff), or a broker throttle delay, which a transactional sender waits out on the
    /// same response signal. Thread-safe: it only writes a channel event and sets the signal;
    /// the loop itself fails the batches. Abort path only.
    /// </summary>
    internal void WakeForTransactionAbort()
    {
        _eventChannel.Writer.TryWrite(SendLoopEvent.ResponseReady());
        _anyResponseCompleted.Signal();
    }

    /// <summary>
    /// Sweeps carry-over for batches that have exceeded their delivery deadline.
    /// Prevents muted batches from sitting indefinitely while their partition's retry cycles.
    /// Called from the single-threaded send loop after coalescing.
    /// </summary>
    private void SweepExpiredCarryOver(PartitionCarryOver carryOver)
    {
        long now = _getTimestamp();
        long deliveryTimeoutTicks = _options.DeliveryTimeoutTicks;
        if (!carryOver.MayContainExpiredBatch(now, deliveryTimeoutTicks))
        {
            return;
        }

        long earliestCreatedTicks = long.MaxValue;

        foreach (KeyValuePair<TopicPartition, List<BatchReference>> kvp in carryOver.Partitions)
        {
            List<BatchReference> queue = kvp.Value;
            for (int i = queue.Count - 1; i >= 0; i--)
            {
                BatchReference batchRef = queue[i];
                if (!batchRef.IsCurrentIncarnation())
                {
                    carryOver.RemoveAt(queue, i);
                    continue;
                }

                ReadyBatch batch = batchRef.Batch;
                long createdTicks = batch.StopwatchCreatedTicks;
                if (now < createdTicks + deliveryTimeoutTicks)
                {
                    if (createdTicks < earliestCreatedTicks)
                    {
                        earliestCreatedTicks = createdTicks;
                    }

                    continue;
                }

                if (batch.IsRetry)
                {
                    batch.IsRetry = false;
                    batch.RetryNotBefore = 0;
                    UnmuteUnlessRetryQueued(batch.TopicPartition, carryOver);
                }

                LogDeliveryTimeoutExceeded(_brokerId, batch.TopicPartition.Topic,
                    batch.TopicPartition.Partition);
                TimeSpan elapsed = Stopwatch.GetElapsedTime(batch.StopwatchCreatedTicks, now);
                FailAndCleanupBatch(batch, CreateDeliveryTimeoutException(
                    elapsed,
                    $"Delivery timeout exceeded for {batch.TopicPartition}"));
                carryOver.RemoveAt(queue, i);
            }
        }

        carryOver.SetEarliestCreatedTicks(earliestCreatedTicks);
    }

    /// <summary>
    /// Transfers send-loop ownership of an entry to its caller before processing. The default-valued
    /// tombstone makes exit cleanup skip the entry if processing throws before compaction.
    /// Every claim pass must compact or clear its list before returning to the loop: read-only
    /// scanners (ComputeNextWakeupMs, IsRequestTimeoutDue) assume tombstone-free lists, and a
    /// surviving tombstone's RequestStartTime of 0 would read as an always-due timeout. Tombstones
    /// may only outlive a pass when the escaping exception is killing the send loop itself.
    /// </summary>
    private PendingResponse ClaimPendingResponseAt(int connectionIndex, int index)
    {
        List<PendingResponse> pendingList = _pendingResponsesByConnection[connectionIndex];
        PendingResponse pending = pendingList[index];
        pendingList[index] = default;
        if (pending.IsClaimed)
        {
            return pending;
        }

        Interlocked.Decrement(ref _totalPendingResponseCount);
        Interlocked.Add(ref _totalPendingResponseBytes, -pending.EncodedBytes);
        Interlocked.Add(ref _pendingResponseBytesByConnection[connectionIndex], -pending.EncodedBytes);
        if (pending.CarriesEnrollmentLease)
        {
            // Every way a request leaves the pending list claims it here: a response, an error,
            // a request timeout, a dropped connection and loop exit. The coordinator has
            // answered the leader's enrollment by the time the produce is answered.
            DropTransactionEnrollmentLeaseHold();
        }

        return pending;
    }

    /// <summary>
    /// Ends the current pass's hold on the implicit enrollment lease, if it took one. Its written
    /// requests keep their own holds until they are claimed.
    /// </summary>
    private void EndTransactionEnrollmentLeasePass()
    {
        if (!_transactionEnrollmentLeasePass)
        {
            return;
        }

        _transactionEnrollmentLeasePass = false;
        DropTransactionEnrollmentLeaseHold();
    }

    private void DropTransactionEnrollmentLeaseHold()
    {
        if (Interlocked.Decrement(ref _transactionEnrollmentLeaseHolds) == 0)
        {
            _releaseTransactionEnrollmentLease?.Invoke(_brokerId);
        }
    }

    private static void CompactClaimedPendingResponses(List<PendingResponse> pendingResponses)
    {
        int writeIndex = 0;
        for (int readIndex = 0; readIndex < pendingResponses.Count; readIndex++)
        {
            PendingResponse pending = pendingResponses[readIndex];
            if (pending.IsClaimed)
            {
                continue;
            }

            pendingResponses[writeIndex++] = pending;
        }

        if (writeIndex < pendingResponses.Count)
        {
            pendingResponses.RemoveRange(writeIndex, pendingResponses.Count - writeIndex);
        }
    }

    private void QueueDetachedPendingResponseForLoopExit(in PendingResponse pending)
    {
        for (int i = 0; i < pending.Count; i++)
        {
            if (pending.IsSameIncarnation(i))
            {
                _loopExitRedeliveries.Enqueue((pending.GetBatch(i)!, pending.GetGeneration(i)));
            }
        }
    }

    private void CleanupPendingResponsesOnLoopExit(
        bool redeliver,
        ObjectDisposedException disposedException,
        List<BatchReference>? recoveredBatches,
        HashSet<(ReadyBatch Batch, int Generation)>? recoveredBatchSet)
    {
        for (int connectionIndex = 0;
             connectionIndex < _pendingResponsesByConnection.Length;
             connectionIndex++)
        {
            List<PendingResponse> pendingList = _pendingResponsesByConnection[connectionIndex];
            // Forward-scan claim + single Clear, as in HandleTimedOutRequests.
            for (int entryIdx = 0; entryIdx < pendingList.Count; entryIdx++)
            {
                PendingResponse pending = ClaimPendingResponseAt(connectionIndex, entryIdx);
                if (pending.IsClaimed)
                {
                    continue;
                }

                try
                {
                    for (int i = 0; i < pending.Count; i++)
                    {
                        if (!pending.IsSameIncarnation(i))
                        {
                            continue;
                        }

                        try
                        {
                            CollectOrFailOnLoopExit(
                                new BatchReference(pending.GetBatch(i)!, pending.GetGeneration(i)),
                                redeliver,
                                disposedException,
                                recoveredBatches,
                                recoveredBatchSet);
                        }
                        catch (Exception cleanupEx)
                        {
                            LogBatchCleanupStepFailed(cleanupEx, _brokerId);
                        }
                    }

                    try
                    {
                        pending.ResponseTask.Abandon();
                    }
                    catch (Exception abandonEx)
                    {
                        LogBatchCleanupStepFailed(abandonEx, _brokerId);
                    }
                }
                finally
                {
                    ReturnPendingResponseArrays(in pending);
                }
            }

            pendingList.Clear();
        }
    }

    private void DisposeCarryOverBatchesOnLoopExit(
        PartitionCarryOver carryOver,
        bool redeliver,
        ObjectDisposedException disposedException,
        List<BatchReference>? recoveredBatches,
        HashSet<(ReadyBatch Batch, int Generation)>? recoveredBatchSet)
    {
        foreach (KeyValuePair<TopicPartition, List<BatchReference>> kvp in carryOver.Partitions)
        {
            List<BatchReference> queue = kvp.Value;
            for (int i = 0; i < queue.Count; i++)
            {
                BatchReference batchRef = queue[i];
                if (batchRef.IsCurrentIncarnation())
                {
                    CollectOrFailOnLoopExit(batchRef, redeliver, disposedException,
                        recoveredBatches, recoveredBatchSet);
                }
            }
        }
    }

    private void CollectOrFailOnLoopExit(
        BatchReference batchRef,
        bool redeliver,
        ObjectDisposedException disposedException,
        List<BatchReference>? recoveredBatches,
        HashSet<(ReadyBatch Batch, int Generation)>? recoveredBatchSet)
    {
        if (!batchRef.IsCurrentIncarnation())
        {
            return;
        }

        if (!redeliver)
        {
            RedeliverOrFailOnLoopExit(batchRef.Batch, batchRef.Generation,
                redeliver: false, disposedException);
            return;
        }

        if (!recoveredBatchSet!.Add((batchRef.Batch, batchRef.Generation)))
        {
            return;
        }

        if (RegisterLoopExitRecovery(batchRef.Batch, batchRef.Generation))
        {
            recoveredBatches!.Add(batchRef);
        }
    }

    /// <summary>
    /// Disposes a batch that survived the send loop's exit. During shutdown the batch is
    /// permanently failed. After an unexpected loop crash the batch is handed back to the
    /// producer via the reroute callback, which routes it to a fresh replacement sender —
    /// unless its delivery deadline has already passed, in which case it fails with a
    /// delivery timeout (the bound that prevents endless redelivery cycles).
    /// Never throws — failures are logged so the finally block's sweep over the remaining
    /// batches always completes. Internal for testing.
    /// </summary>
    internal void RedeliverOrFailOnLoopExit(ReadyBatch batch, bool redeliver, ObjectDisposedException disposedException)
    {
        RedeliverOrFailOnLoopExit(batch, batch.Generation, redeliver, disposedException);
    }

    private void RedeliverOrFailOnLoopExit(
        ReadyBatch batch,
        int expectedGeneration,
        bool redeliver,
        ObjectDisposedException disposedException)
    {
        try
        {
            if (!batch.IsCurrentIncarnation(expectedGeneration))
            {
                return;
            }

            if (!redeliver)
            {
                FailAndCleanupBatch(batch, expectedGeneration, disposedException);
                return;
            }

            if (Stopwatch.GetTimestamp() >= batch.StopwatchCreatedTicks + _options.DeliveryTimeoutTicks)
            {
                TimeSpan elapsed = Stopwatch.GetElapsedTime(batch.StopwatchCreatedTicks);
                FailAndCleanupBatch(batch, expectedGeneration, CreateDeliveryTimeoutException(
                    elapsed,
                    $"Delivery timeout exceeded for {batch.TopicPartition} after send-loop exit"));
                return;
            }

            if (!RegisterLoopExitRecovery(batch, expectedGeneration))
            {
                return;
            }

            if (!PrepareLoopExitRedelivery(batch, expectedGeneration))
            {
                return;
            }

            _rerouteBatch!(batch, expectedGeneration);
        }
        catch (Exception cleanupEx)
        {
            try
            {
                FailAndCleanupBatch(batch, expectedGeneration, cleanupEx);
            }
            catch (Exception failEx)
            {
                LogBatchCleanupStepFailed(failEx, _brokerId);
            }

            LogBatchCleanupStepFailed(cleanupEx, _brokerId);
        }
    }

    private void FailAndCleanupBatch(ReadyBatch batch, Exception ex)
    {
        FailBatch(batch, ex, sendCompletionClaimed: false);
        try
        {
            CleanupBatch(batch);
        }
        catch (Exception cleanupEx)
        {
            LogBatchCleanupStepFailed(cleanupEx, _brokerId);
        }
    }

    private void FailAndCleanupBatch(ReadyBatch batch, int expectedGeneration, Exception ex)
    {
        if (!batch.TryAcquireResourcePin(expectedGeneration))
        {
            return;
        }

        bool sendCompletionClaimed = false;
        try
        {
            sendCompletionClaimed = batch.TryClaimSendCompletion(expectedGeneration);
        }
        finally
        {
            batch.ReleaseResourcePin();
        }

        if (!sendCompletionClaimed)
        {
            return;
        }

        try
        {
            FailBatch(batch, ex, sendCompletionClaimed: true);
            try
            {
                CleanupBatchResources(batch);
            }
            catch (Exception cleanupEx)
            {
                LogBatchCleanupStepFailed(cleanupEx, _brokerId);
            }
        }
        finally
        {
            try
            {
                _accumulator.CompleteTerminalBookkeepingAndReturnReadyBatch(batch);
            }
            catch (Exception returnEx)
            {
                LogBatchCleanupStepFailed(returnEx, _brokerId);
            }
        }
    }

    /// <summary>
    /// Completes a delivered batch, then reports its records to the interceptors. When another
    /// path (a purge, for example) failed the batch first, that path has reported them.
    /// </summary>
    private void CompleteSendAndAcknowledge(ReadyBatch batch, long baseOffset, DateTimeOffset? logAppendTime)
    {
        if (_onAcknowledgement is null)
        {
            batch.CompleteSend(baseOffset, logAppendTime);
            return;
        }

        // Interceptors run after the callers complete, when the batch has released the timestamps, so
        // it copies them first. A LogAppendTime topic has one timestamp for the whole batch.
        TopicPartition topicPartition = batch.TopicPartition;
        int recordCount = batch.RecordCount;
        if (logAppendTime is { } appendTime)
        {
            if (batch.TryCompleteSend(baseOffset, logAppendTime, recordTimestamps: default))
            {
                InvokeAcknowledgement(topicPartition, baseOffset, appendTime, recordCount);
            }

            return;
        }

        // Rented and returned on this thread.
        long[] rented = ArrayPool<long>.Shared.Rent(recordCount);
        try
        {
            Span<long> timestamps = rented.AsSpan(0, recordCount);
            if (batch.TryCompleteSend(baseOffset, timestamp: null, timestamps))
            {
                InvokeAcknowledgements(topicPartition, baseOffset, timestamps);
            }
        }
        finally
        {
            ArrayPool<long>.Shared.Return(rented);
        }
    }

    /// <summary>Makes one call for each run of adjacent records that share a timestamp.</summary>
    private void InvokeAcknowledgements(
        TopicPartition topicPartition, long baseOffset, ReadOnlySpan<long> timestamps)
    {
        int start = 0;
        while (start < timestamps.Length)
        {
            int end = start + 1;
            while (end < timestamps.Length && timestamps[end] == timestamps[start])
            {
                end++;
            }

            InvokeAcknowledgement(
                topicPartition,
                baseOffset < 0 ? -1 : baseOffset + start,
                ReadyBatch.ToMetadataTimestamp(timestamps[start]),
                end - start);
            start = end;
        }
    }

    private void InvokeAcknowledgement(
        TopicPartition topicPartition, long firstOffset, DateTimeOffset timestamp, int recordCount)
    {
        try
        {
            _onAcknowledgement!(topicPartition, firstOffset, timestamp, recordCount, null);
        }
        catch (Exception ackEx)
        {
            LogBatchCleanupStepFailed(ackEx, _brokerId);
        }
    }

    private void FailBatch(ReadyBatch batch, Exception ex, bool sendCompletionClaimed)
    {
        batch.AppendDiag('F');
        // Every operation is wrapped in try/catch to guarantee we reach CleanupBatch.
        // If CompleteInflightEntry throws, batch.Fail must still run to resolve completion sources.
        // If batch.Fail throws, CleanupBatch must still run to release memory and return the batch.
        // A single unwrapped throw here causes the caller's loop to skip remaining batches,
        // leaking their completion sources and causing producer hangs (deadlocks).
        try
        {
            CompleteInflightEntry(batch);
        }
        catch (Exception cleanupEx)
        {
            LogBatchCleanupStepFailed(cleanupEx, _brokerId);
        }

        FailAndAcknowledge(batch, ex, sendCompletionClaimed);
    }

    /// <summary>
    /// Fails the batch, then reports its records to the interceptors with the exception they
    /// failed with (the failure report may replace <paramref name="ex"/>). Reports nothing when another
    /// path completed the batch first. Does not throw.
    /// </summary>
    private void FailAndAcknowledge(ReadyBatch batch, Exception ex, bool sendCompletionClaimed)
    {
        // Read first: once the batch has failed, another owner can recycle it.
        TopicPartition topicPartition = batch.TopicPartition;
        int recordCount = batch.RecordCount;
        Exception? deliveredException = ex;
        try
        {
            deliveredException = sendCompletionClaimed
                ? batch.FailAfterSendCompletionClaimed(ex)
                : batch.TryFail(ex);
        }
        catch (Exception failEx)
        {
            LogBatchCleanupStepFailed(failEx, _brokerId);
        }

        if (deliveredException is null)
        {
            return;
        }

        try
        {
            _onAcknowledgement?.Invoke(
                topicPartition, -1, DateTimeOffset.UtcNow, recordCount, deliveredException);
        }
        catch (Exception ackEx)
        {
            LogBatchCleanupStepFailed(ackEx, _brokerId);
        }
    }

    private TransactionException CreateTransactionalBatchFailureException(
        ErrorCode errorCode,
        string topic,
        int partition,
        ReadyBatch batch)
    {
        if (TransactionErrorClassifier.ClassifyFailedBatch(errorCode) == TransactionErrorClassification.Fatal)
        {
            // An abort bumped the epoch while this batch was in flight: the fence answers the
            // old stamp of a transaction that has already ended, and the producer's transaction
            // state ignores the report (KafkaProducer.OnTransactionalBatchFailed). Telling the
            // caller to close the healthy producer would be wrong. An abort that lands after this
            // check is caught when the batch reports its failure (RecordAccumulator.ReportBatchFailure).
            // Only a fence is scoped to the stamp: an authorization or producer-ID-mapping failure
            // is producer-wide and stays fatal whatever epoch the batch carries.
            if (TransactionErrorClassifier.IsScopedToProducerEpoch(errorCode)
                && IsStampedWithEarlierProducerIdentity(batch))
            {
                return TransactionErrorClassifier.CreateFailureForEarlierProducerEpoch(
                    errorCode, topic, partition, _options.TransactionalId);
            }

            if (errorCode == ErrorCode.ProducerFenced)
            {
                return new FatalTransactionException(errorCode,
                    $"Produce to {topic}-{partition} failed: {errorCode}. The producer has been fenced and must be closed.")
                {
                    TransactionalId = _options.TransactionalId
                };
            }

            // An authorization or producer-ID-mapping failure: keep the typed broker error
            // (for example AuthorizationException) as the cause.
            string message = $"Produce to {topic}-{partition} failed: {errorCode}. The producer must be closed.";
            return new FatalTransactionException(errorCode, message,
                KafkaException.FromErrorCode(errorCode, message))
            {
                TransactionalId = _options.TransactionalId
            };
        }

        return new AbortableTransactionException(errorCode,
            $"Produce to {topic}-{partition} failed: {errorCode}. The transaction must be aborted.")
        {
            TransactionalId = _options.TransactionalId
        };
    }

    /// <summary>
    /// The batch carries a producer ID or epoch the producer has since replaced (the accumulator
    /// holds the current identity; an epoch below zero means none has been assigned). Error path only.
    /// </summary>
    private bool IsStampedWithEarlierProducerIdentity(ReadyBatch batch)
    {
        short currentEpoch = _accumulator.ProducerEpoch;
        RecordBatch recordBatch = batch.RecordBatch;
        return currentEpoch >= 0
            && recordBatch.ProducerEpoch >= 0
            && (recordBatch.ProducerEpoch != currentEpoch || recordBatch.ProducerId != _accumulator.ProducerId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CleanupBatch(ReadyBatch batch)
    {
        CleanupBatchResources(batch);

        // ReturnReadyBatch is idempotent (atomic _returnedToPool flag), so this is safe
        // even if ForceFailAllInFlightBatches races during disposal.
        try
        {
            _accumulator.ReturnReadyBatch(batch);
        }
        catch (Exception returnEx)
        {
            LogBatchCleanupStepFailed(returnEx, _brokerId);
        }
    }

    private void CleanupBatchResources(ReadyBatch batch)
    {
        // Release buffer memory at batch completion (matching Java's RecordAccumulator.deallocate()).
        // This is the primary release path: memory is held throughout the entire pipeline
        // (append → drain → send → response) to provide accurate end-to-end backpressure.
        _accumulator.ReleaseBatchMemory(batch);
        // Remove from tracking and decrement in-flight counter. OnBatchExitsPipeline uses
        // TryRemove as an atomic guard — if another path already removed this batch
        // (e.g., SweepExpiredInFlightBatches), it returns false but we still return
        // the batch to the pool since the sweep defers pool return to BrokerSender.
        _accumulator.OnBatchExitsPipeline(batch);
    }

    /// <summary>
    /// Sole path for returning a PendingResponse's rented arrays. A duplicate call means two
    /// cleanup paths both believed they owned the entry (e.g., a stale entry re-processed after
    /// an exception escaped before list compaction) — previously a silent ArrayPool.Shared
    /// double-return that poisoned the pool process-wide (#2187, #2195).
    /// </summary>
    private void ReturnPendingResponseArrays(in PendingResponse pending)
    {
        try
        {
            if (!pending.TryReturnArrays())
            {
                LogPendingResponseArraysAlreadyReturned(_instanceId, _brokerId);
            }
        }
        catch (Exception returnEx)
        {
            LogBatchCleanupStepFailed(returnEx, _brokerId);
        }
    }

    private void RecordDeferredPendingResponseCleanup(int pendingCount)
    {
        Volatile.Write(ref _deferredPendingResponseCleanupCount, pendingCount);
        Diagnostics.DekafMetrics.PendingResponseCleanupDeferred.Add(pendingCount, BrokerIdTags());

        // Pair the recovered signal with actual loop completion: the loop's finally runs
        // CleanupPendingResponsesOnLoopExit before its task can complete, so completion
        // proves the deferred entries were swept. A same-thread IsCompleted re-check is
        // not enough — the loop can be mid-epilogue (cleanup done, task not yet complete)
        // when the deferred count is published, which would strand a false "deferred"
        // reading forever. The continuation is exactly-once via the Exchange in
        // RecordDeferredPendingResponseCleanupRecovered, and one allocation per deferred
        // disposal is rare by construction.
        _ = _sendLoopTask.ContinueWith(
            static (_, state) => ((BrokerSender)state!).RecordDeferredPendingResponseCleanupRecovered(),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void RecordDeferredPendingResponseCleanupRecovered()
    {
        int recoveredCount = Interlocked.Exchange(ref _deferredPendingResponseCleanupCount, 0);
        if (recoveredCount == 0)
        {
            return;
        }

        Diagnostics.DekafMetrics.PendingResponseCleanupRecovered.Add(recoveredCount, BrokerIdTags());
    }

    private TagList BrokerIdTags()
    {
        return new()
    {
        { Diagnostics.DekafDiagnostics.DekafBrokerId, _brokerId }
    };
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
            ReleaseConnectionIndices();
        }
    }

    private async ValueTask DisposeCoreAsync()
    {
        LogDisposing(_brokerId);

        // Complete the channel so no new events are accepted, and WaitToReadAsync wakes.
        // Cancel the CTS for other pending operations. We use CancelAsync here (rather than
        // synchronous Cancel) because CTS cancellation callbacks may perform I/O and we
        // are already in an async context that can await them without blocking a thread.
        _eventChannel.Writer.TryComplete();
        await _cts.CancelAsync().ConfigureAwait(false);

        // Wait for send loop to finish (should exit quickly now that CTS is cancelled).
        // The send loop owns _pendingResponsesByConnection — it will process remaining responses
        // during its final iteration(s) before exiting.
        LogWaitingForSendLoop(_brokerId);
        try
        {
            await _sendLoopTask.WaitAsync(_disposalDrainTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogBatchCleanupStepFailed(ex, _brokerId);
        }

        // The final loop iteration is not guaranteed to run the scale controller after
        // cancellation. Flush any partial diagnostic window explicitly once its writer exits.
        // If the bounded wait timed out, the send loop still owns this state and must remain
        // its only writer.
        if (_sendLoopTask.IsCompleted)
        {
            EndPartitionLimitedDiagnosticState(MonotonicClock.GetMilliseconds());
            await ObservePendingConnectionsAsync().ConfigureAwait(false);
        }

        int deferredPendingCount = Volatile.Read(ref _totalPendingResponseCount);
        if (deferredPendingCount > 0 && !_sendLoopTask.IsCompleted)
        {
            RecordDeferredPendingResponseCleanup(deferredPendingCount);
            LogSkippingPendingResponseCleanup(_brokerId, deferredPendingCount);
        }

        // A final send-loop iteration may have already detached a retirement drain after
        // clearing the raw connection fields. Wait for every such drain before inspecting
        // the remaining scale-down state.
        Task[] retirementDrainTasks = _retirementDrainTasks.Keys.ToArray();
        if (retirementDrainTasks.Length > 0)
        {
            await WaitForDisposalDrainAsync(
                Task.WhenAll(retirementDrainTasks)).ConfigureAwait(false);
        }

        // Observe any in-flight shrink task and dispose the draining connection.
        // After the send loop exits, these won't be polled by MaybeScaleConnections.
        if (_pendingShrinkTask is { } pendingShrinkTask)
        {
            _pendingShrinkTask = null;
            if (pendingShrinkTask.IsCompleted)
            {
                await WaitForDisposalDrainAsync(
                    DisposeShrinkResultAsync(pendingShrinkTask)).ConfigureAwait(false);
            }
            else
            {
                // A test double or custom pool may ignore the cancelled lifetime token.
                // Keep ownership of any connection removed after disposal returns.
                _ = DisposeShrinkResultAsync(pendingShrinkTask);
            }
        }

        if (_drainingConnection is not null)
        {
            await WaitForDisposalDrainAsync(
                RetiredConnectionDisposer.DrainAndDisposeAsync(
                    _drainingConnection,
                    CancellationToken.None).AsTask()).ConfigureAwait(false);
            _drainingConnection = null;
        }

        if (_retiringConnection is not null)
        {
            await WaitForDisposalDrainAsync(
                RetiredConnectionDisposer.DrainAndDisposeAsync(
                    _retiringConnection,
                    CancellationToken.None).AsTask()).ConfigureAwait(false);
            _retiringConnection = null;
        }

        ClearMigratingPartitions();

        _cts.Dispose();
        _anyResponseCompleted.Dispose();
        Volatile.Read(ref _requestTimeoutWakeTimer)?.Dispose();
    }

    private async ValueTask WaitForDisposalDrainAsync(Task drainTask)
    {
        try
        {
            if (_canPhysicallyShrinkConnections)
            {
                await drainTask.ConfigureAwait(false);
            }
            else
            {
                await drainTask.WaitAsync(_disposalDrainTimeout).ConfigureAwait(false);
            }
        }
        catch (TimeoutException ex)
        {
            LogBatchCleanupStepFailed(ex, _brokerId);
            // WaitAsync bounds DisposeAsync only. The drain retains connection ownership
            // and must continue until sibling leases and operations finish.
            _ = drainTask.ContinueWith(
                static (task, _) =>
                {
                    _ = task.Exception;
                },
                null,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            LogBatchCleanupStepFailed(ex, _brokerId);
        }
    }

    private async Task DisposeShrinkResultAsync(Task<IKafkaConnection?> shrinkTask)
    {
        try
        {
            IKafkaConnection? removedConnection = await shrinkTask.ConfigureAwait(false);
            if (removedConnection is not null)
            {
                await RetiredConnectionDisposer.DrainAndDisposeAsync(
                    removedConnection,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when sender lifetime cancellation reaches pool shrink.
        }
        catch (Exception ex)
        {
            LogBatchCleanupStepFailed(ex, _brokerId);
        }
    }

    private async Task ObserveMetadataRefreshAsync(string topic, CancellationToken cancellationToken)
    {
        try
        {
            await _metadataManager.RefreshMetadataAsync([topic], forceRefresh: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort refresh — failures are already logged by MetadataManager
        }
    }

    /// <summary>
    /// Non-blocking adaptive scaling check. Connection creation/removal runs in the background
    /// so the send loop is never blocked by TCP handshakes or connection draining.
    /// Field mutations happen on the send loop thread when the background task completes
    /// (polled each iteration).
    /// Returns the new connection count when scaling completes, 0 when no action is required,
    /// or <see cref="ScaleUpAwaitingSlotZeroDrain"/> while the original slot 0 is draining.
    /// </summary>
    private int MaybeScaleConnections(PartitionCarryOver carryOver, bool hasUnreadEvent)
    {
        // Phase 0: Poll draining connection for disposal
        MaybeDrainAndDisposeConnection();

        // Phase 1a: Check if a pending background scale-up completed
        if (_pendingScaleTask is not null)
        {
            if (!_pendingScaleTask.IsCompleted)
            {
                return 0; // Still connecting — send loop continues unblocked
            }

            Task<int> task = _pendingScaleTask;

            if (task.Status == TaskStatus.RanToCompletion)
            {
                int actualCount = task.Result;
                if (actualCount > _connectionCount)
                {
                    // Use one identity snapshot for both the drain decision and pin update.
                    // A concurrent slot replacement between separate checks could otherwise
                    // skip the drain using the old identity, then drop the pin using the new one.
                    bool slotZeroIdentitySwap = IsFirstSlotZeroIdentitySwap();

                    // A pool configured at width one serves slot 0 from its endpoint cache.
                    // The first adaptive group owns a different physical slot 0. Logical
                    // route fencing cannot represent that identity change (0 -> 0), so drain
                    // the old stream completely before ApplyScaleUp drops its pin. This preserves
                    // broker append order for non-idempotent producers and sequence order for
                    // idempotent producers.
                    if (slotZeroIdentitySwap
                        && Volatile.Read(ref _totalPendingResponseCount) > 0)
                    {
                        if (carryOver.Count > 0)
                        {
                            SweepExpiredCarryOver(carryOver);
                        }

                        return ScaleUpAwaitingSlotZeroDrain;
                    }

                    _pendingScaleTask = null;
                    return ApplyScaleUp(actualCount, slotZeroIdentitySwap);
                }
            }
            else if (task.Exception is not null)
            {
                LogAdaptiveScaleFailed(task.Exception.InnerException ?? task.Exception, _brokerId, _connectionCount);
            }

            _pendingScaleTask = null;
            return 0;
        }

        // Phase 1b: Check if a pending background shrink completed
        if (_pendingShrinkTask is not null)
        {
            if (!_pendingShrinkTask.IsCompleted)
            {
                return 0; // Still shrinking — send loop continues unblocked
            }

            Task<IKafkaConnection?> task = _pendingShrinkTask;
            _pendingShrinkTask = null;

            if (task.Status == TaskStatus.RanToCompletion)
            {
                IKafkaConnection? removedConnection = task.Result;
                if (removedConnection is not null)
                {
                    return ApplyScaleDown(removedConnection);
                }
                // Nothing was removed (pool group already at or below target) —
                // the reduced routing width stands on its own.
                ReleaseConnectionIndex(_connectionCount);
            }
            else if (task.Exception is not null)
            {
                LogAdaptiveScaleDownFailed(task.Exception.InnerException ?? task.Exception, _brokerId, _connectionCount);

                // The pool still owns the old connection count — restore the routing
                // width so the extra connection isn't orphaned. _connectionCount cannot
                // have changed since initiation: this Phase 1b poll runs before any
                // other scale event can start.
                int reducedConnectionCount = _connectionCount;
                _connectionCount++;
                _totalMaxInFlight = _connectionCount * _maxInFlight;
                UpdateInFlightByteBudget(_connectionCount);
                _accumulator.RecordConnectionScaleEvent(
                    _brokerId,
                    reducedConnectionCount,
                    _connectionCount,
                    _accumulator.BufferUtilization,
                    _accumulator.BufferPressureEvents - _lastPressureSnapshot,
                    _sendLoopPressureEvents - _lastSendLoopPressureSnapshot);
            }

            return 0;
        }

        long now = Dekaf.MonotonicClock.GetMilliseconds();
        bool trackMutedPartitionLoad = _muteOnSend || !_isIdempotent;
        int activeMutedPartitionCount = trackMutedPartitionLoad
            ? Volatile.Read(ref _mutedPartitionCount)
            : 0;
        int mutedPartitionHighWatermark = trackMutedPartitionLoad
            ? Interlocked.Exchange(ref _mutedPartitionHighWatermark, activeMutedPartitionCount)
            : 0;
        if (Math.Max(activeMutedPartitionCount, mutedPartitionHighWatermark) >= _connectionCount)
        {
            _lastMutedPartitionLoadTicks = now;
        }

        // Cooldown applies to both scale-up and scale-down
        if (now - _lastScaleTimeTicks < _scaleCooldownMs)
        {
            return 0;
        }

        // A previous scale-down is still retiring its removed connection — hold off on any
        // new scale event until it drains, so slot indices stay unambiguous (a scale-up
        // would re-activate the retiring slot while its old connection is still pinned).
        if (_retiringConnection is not null)
        {
            return 0;
        }

        double utilization = _accumulator.BufferUtilization;
        long bufferPressureDelta = _accumulator.BufferPressureEvents - _lastPressureSnapshot;
        long partitionLimitedBufferPressureDelta =
            _accumulator.BufferPressureEvents - _lastPartitionLimitedBufferPressureSnapshot;
        long sendLoopPressureDelta = _sendLoopPressureEvents - _lastSendLoopPressureSnapshot;
        long partitionLimitedPressureDelta =
            _partitionLimitedPressureEvents - _lastPartitionLimitedPressureSnapshot;
        // The unacked-byte admission gate holds BufferUtilization near zero while it binds,
        // which would silently starve scale-up (and the budget would self-limit at the drain
        // rate of the initial width). Blocked admissions therefore feed scale pressure directly.
        long unackedBlockEvents = _unackedBudget?.AdmissionBlockEvents ?? 0;
        long unackedBlockDelta = unackedBlockEvents - _lastUnackedBlockSnapshot;
        long partitionLimitedUnackedBlockDelta =
            unackedBlockEvents - _lastPartitionLimitedUnackedBlockSnapshot;
        if (unackedBlockEvents != _lastUnackedBlockObserved)
        {
            _lastUnackedBlockObserved = unackedBlockEvents;
            _lastUnackedBlockObservedMs = now;
        }

        bool partitionLimitedScalePressure = IsPartitionLimitedScalePressure(
            _adaptiveScalingEnabled,
            _connectionCount,
            _maxConnectionsPerBroker,
            _knownPartitions.Count);
        long usefulUnackedBlockDelta = IsPartitionPressureScaleUseful(
            _adaptiveScalingEnabled,
            _connectionCount,
            _maxConnectionsPerBroker,
            _knownPartitions.Count)
            ? unackedBlockDelta
            : 0;
        if (partitionLimitedScalePressure
            && (partitionLimitedPressureDelta >= ScalePressureDeltaThreshold
                || partitionLimitedUnackedBlockDelta >= ScalePressureDeltaThreshold
                || (utilization >= ScaleUtilizationThreshold
                    && partitionLimitedBufferPressureDelta >= ScalePressureDeltaThreshold)))
        {
            ObservePartitionLimitedPressure(
                now,
                utilization,
                partitionLimitedBufferPressureDelta + partitionLimitedUnackedBlockDelta,
                partitionLimitedPressureDelta);
            _lastPartitionLimitedPressureSnapshot = _partitionLimitedPressureEvents;
            _lastPartitionLimitedBufferPressureSnapshot = _accumulator.BufferPressureEvents;
            _lastPartitionLimitedUnackedBlockSnapshot = unackedBlockEvents;
        }
        else if (!partitionLimitedScalePressure)
        {
            EndPartitionLimitedDiagnosticState(now);
        }

        long scalePressureDelta = ComputeScalePressureDelta(
            bufferPressureDelta + usefulUnackedBlockDelta, sendLoopPressureDelta);
        bool hasScalePressure = scalePressureDelta >= ScalePressureDeltaThreshold;

        // Phase 2: Check if we should start a new scale-up
        if (sendLoopPressureDelta >= ScalePressureDeltaThreshold
            || usefulUnackedBlockDelta >= ScalePressureDeltaThreshold
            || (utilization >= ScaleUtilizationThreshold && hasScalePressure))
        {
            // High utilization — reset low-utilization tracking
            _lowUtilizationStartTicks = 0;

            if (_connectionCount >= _maxConnectionsPerBroker)
            {
                return 0; // At ceiling — cannot scale up, but scale-down remains active
            }

            int targetCount = ComputeScaleTarget(scalePressureDelta, _connectionCount, _maxConnectionsPerBroker);

            // Dense partition affinity means connections beyond the partition
            // count can never receive traffic — they'd sit idle and immediately arm
            // scale-down churn. Cap the target at the partitions this broker serves.
            if (_knownPartitions.Count > 0 && targetCount > _knownPartitions.Count)
            {
                targetCount = Math.Max(_connectionCount, _knownPartitions.Count);
            }

            if (targetCount <= _connectionCount)
            {
                return 0; // Cap left nothing to add
            }

            // Launch connection creation in the background — send loop continues immediately
            _lastScaleTimeTicks = now;
            _pendingScaleBufferUtilization = utilization;
            _pendingScaleBufferPressureDelta = bufferPressureDelta;
            _pendingScaleSendLoopPressureDelta = sendLoopPressureDelta;
            _pendingScaleTask = _connectionPool.ScaleConnectionGroupAsync(
                _brokerId, targetCount, _cts.Token).AsTask();

            return 0;
        }

        // Phase 3: Check if we should start a scale-down
        if (_connectionCount <= _minConnectionCount)
        {
            _lowUtilizationStartTicks = 0; // At minimum — nothing to scale down
            return 0;
        }

        // Recent admission-gate blocks mean the workload is throttled by the unacked-byte
        // budget, not idle — buffer utilization is a false-idle signal here (same inversion
        // as the mute-on-send guards below). Never shrink while the gate was recently
        // binding, using the same sustained window as the muted-partition-load guard.
        if (_lastUnackedBlockObservedMs > 0
            && now - _lastUnackedBlockObservedMs < _scaleDownSustainedMs)
        {
            _lowUtilizationStartTicks = 0;
            return 0;
        }

        if (utilization >= ScaleDownUtilizationThreshold)
        {
            // Above scale-down threshold — reset tracking
            _lowUtilizationStartTicks = 0;
            return 0;
        }

        // Utilization is below the scale-down threshold
        if (_lowUtilizationStartTicks == 0)
        {
            // Start tracking sustained low utilization
            _lowUtilizationStartTicks = now;
            return 0;
        }

        if (now - _lowUtilizationStartTicks < _scaleDownSustainedMs)
        {
            return 0; // Not sustained long enough
        }

        // Low buffer occupancy can mean the expanded connection group is keeping up, not
        // that it is idle. Mute-on-send limits each active partition to one request, so
        // connectionCount * maxInFlight overstates usable capacity by up to two orders of
        // magnitude. Compare occupancy with active partition capacity and require a full
        // sustained window after the muted width was large enough to occupy every
        // connection. Tracking the peak catches mute/unmute cycles between scale checks
        // without treating continuous single-partition trickle as full-width load.
        int pendingResponseCount = Volatile.Read(ref _totalPendingResponseCount);
        int effectiveInFlightCapacity = activeMutedPartitionCount > 0
            ? Math.Min(_totalMaxInFlight, activeMutedPartitionCount)
            : _totalMaxInFlight;
        double inFlightUtilization = effectiveInFlightCapacity > 0
            ? (double)pendingResponseCount / effectiveInFlightCapacity
            : 0;
        bool hasRecentMutedPartitionLoad = _lastMutedPartitionLoadTicks > 0
            && now - _lastMutedPartitionLoadTicks < _scaleDownSustainedMs;
        bool hasLoadBearingMutedWidth = activeMutedPartitionCount >= _connectionCount;
        if (inFlightUtilization >= ScaleDownInFlightUtilizationThreshold
            || hasLoadBearingMutedWidth
            || hasRecentMutedPartitionLoad
            || HasMutedPartitionLoad(carryOver, hasUnreadEvent))
        {
            _lowUtilizationStartTicks = 0;
            return 0;
        }

        // Every acknowledged producer requires ALL connections to drain before shrinking.
        // Modulo routing changes for partitions on retained slots too (P % N -> P % (N-1));
        // moving a non-idempotent partition while its old request remains unacknowledged can
        // reorder broker appends just as surely as it can violate idempotent sequence order.
        if (_totalPendingResponseCount > 0)
        {
            return 0;
        }

        // Sustained low utilization with no in-flight on the connection being removed —
        // initiate scale-down.
        int targetShrinkCount = _connectionCount - 1;

        // Reduce the routing width IMMEDIATELY, before the pool shrink runs in the background.
        // This closes the race where sends later in this same iteration (or in iterations
        // while the shrink task runs) pipeline a request onto the connection being removed:
        // previously those pending responses were silently dropped when the arrays were
        // truncated at apply time, stranding their batches with never-completing delivery
        // tasks (#1578). From this instant no new request can target the removed slot, and
        // its pending list stays in place because per-connection arrays are never resized.
        _connectionCount = targetShrinkCount;
        _totalMaxInFlight = targetShrinkCount * _maxInFlight;
        UpdateInFlightByteBudget(targetShrinkCount);

        // The drain gates above guarantee no in-flight batches that require routing to the
        // removed slot, so any leftover migration fences are stale — clear them so no
        // partition keeps routing outside the reduced width.
        ClearMigratingPartitions();

        _accumulator.RecordConnectionScaleEvent(
            _brokerId,
            targetShrinkCount + 1,
            targetShrinkCount,
            utilization,
            bufferPressureDelta,
            sendLoopPressureDelta);

        _lastScaleTimeTicks = now;
        _lowUtilizationStartTicks = 0; // Reset for the next scale-down cycle

        // KafkaClient shares one ConnectionPool across producers, consumers, and admin
        // clients. This sender can reduce its own routing width, but cannot prove the
        // shared pool slot is idle for every owner and therefore must not remove it.
        if (!_canPhysicallyShrinkConnections)
        {
            _pinnedConnections[targetShrinkCount] = null;
            _pendingConnections[targetShrinkCount] = null;
            ReleaseConnectionIndex(targetShrinkCount);
            LogAdaptiveScaleDown(_brokerId, targetShrinkCount + 1, targetShrinkCount);
            return targetShrinkCount;
        }

        _pendingShrinkTask = _connectionPool.ShrinkConnectionGroupAsync(
            _brokerId, targetShrinkCount, _cts.Token).AsTask();

        return 0;
    }

    private void ObservePartitionLimitedPressure(
        long now,
        double bufferUtilization,
        long bufferPressureDelta,
        long sendLoopPressureDelta)
    {
        _partitionLimitedDiagnosticObservationCount++;
        _partitionLimitedDiagnosticMaxBufferUtilization = Math.Max(
            _partitionLimitedDiagnosticMaxBufferUtilization,
            bufferUtilization);
        _partitionLimitedDiagnosticMaxBufferPressureDelta = Math.Max(
            _partitionLimitedDiagnosticMaxBufferPressureDelta,
            bufferPressureDelta);
        _partitionLimitedDiagnosticMaxSendLoopPressureDelta = Math.Max(
            _partitionLimitedDiagnosticMaxSendLoopPressureDelta,
            sendLoopPressureDelta);

        if (_lastPartitionLimitedDiagnosticMs == 0
            || now - _lastPartitionLimitedDiagnosticMs >= PartitionLimitedDiagnosticIntervalMs)
        {
            EmitPartitionLimitedDiagnostic(now);
        }
    }

    private void EndPartitionLimitedDiagnosticState(long now)
    {
        EmitPartitionLimitedDiagnostic(now);
        _lastPartitionLimitedDiagnosticMs = 0;
    }

    private void EmitPartitionLimitedDiagnostic(long now)
    {
        long observationCount = _partitionLimitedDiagnosticObservationCount;
        if (observationCount == 0)
        {
            return;
        }

        long observedDurationMs = _lastPartitionLimitedDiagnosticMs == 0
            ? 0
            : Math.Max(0, now - _lastPartitionLimitedDiagnosticMs);
        // Partition-limited pressure means no additional connection can serve a distinct
        // partition, so the connection count remains stable throughout this window.
        _accumulator.RecordConnectionScaleEvent(
            _brokerId,
            _connectionCount,
            _connectionCount,
            _partitionLimitedDiagnosticMaxBufferUtilization,
            _partitionLimitedDiagnosticMaxBufferPressureDelta,
            _partitionLimitedDiagnosticMaxSendLoopPressureDelta,
            partitionLimited: true,
            observationCount,
            observedDurationMs);

        _partitionLimitedDiagnosticObservationCount = 0;
        _partitionLimitedDiagnosticMaxBufferUtilization = 0;
        _partitionLimitedDiagnosticMaxBufferPressureDelta = 0;
        _partitionLimitedDiagnosticMaxSendLoopPressureDelta = 0;
        _lastPartitionLimitedDiagnosticMs = now;
    }

    private bool HasMutedPartitionLoad(PartitionCarryOver carryOver, bool hasUnreadEvent)
    {
        // A temporary sequence-zero mute does not indicate sustained connection pressure.
        if ((_isIdempotent && !_muteOnSend) || _mutedPartitions.IsEmpty)
        {
            return false;
        }

        // The channel is unified, so its unread tail can include wake-up signals as
        // well as batches. For the non-idempotent acks=all workload this guard targets,
        // conservatively defer until the single reader can classify the tail. Idempotent
        // producers retain their existing ability to shrink under continuous traffic.
        if (hasUnreadEvent)
        {
            return true;
        }

        foreach ((TopicPartition topicPartition, _) in _mutedPartitions)
        {
            if ((carryOver.Partitions.TryGetValue(topicPartition, out List<BatchReference>? carryOverQueue)
                 && carryOverQueue.Count > 0)
                || _accumulator.HasQueuedBatches(topicPartition))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Applies a scale-up by expanding send-loop arrays and updating the connection count.
    /// Returns the new connection count.
    /// </summary>
    private int ApplyScaleUp(int actualCount, bool slotZeroIdentitySwap)
    {
        // A shared pool's group can exceed this sender's ceiling (another producer with a
        // higher MaxConnectionsPerBroker may have grown it) — clamp to our array capacity.
        actualCount = Math.Min(actualCount, _pendingResponsesByConnection.Length);

        int oldCount = _connectionCount;
        // A true singleton comes from the endpoint cache, while the new indexed group owns
        // a different slot 0. Drop the old pin so routing adopts the group's real connection.
        if (slotZeroIdentitySwap)
        {
            _pinnedConnections[0] = null;
            _pendingConnections[0] = null;
        }

        _hasScaledConnectionGroup = true;
        _connectionCount = actualCount;
        _totalMaxInFlight = _connectionCount * _maxInFlight;
        UpdateInFlightByteBudget(_connectionCount);
        // Only reset on successful growth — intentional. If the pool returned fewer
        // connections than requested, stale pressure keeps accumulating so the next
        // cooldown window retries with the full delta rather than starting from zero.
        _lastPressureSnapshot = _accumulator.BufferPressureEvents;
        _lastPartitionLimitedBufferPressureSnapshot = _lastPressureSnapshot;
        _lastSendLoopPressureSnapshot = _sendLoopPressureEvents;
        _lastPartitionLimitedPressureSnapshot = _partitionLimitedPressureEvents;
        _lastUnackedBlockSnapshot = _unackedBudget?.AdmissionBlockEvents ?? 0;
        _lastPartitionLimitedUnackedBlockSnapshot = _lastUnackedBlockSnapshot;

        // Per-connection arrays are pre-sized at the scaling ceiling — nothing to grow.

        // Reset low utilization tracking — we just scaled up
        _lowUtilizationStartTicks = 0;

        // Ratchet serialization buffer pool to cover concurrent request serialization
        // across this broker's new connection count.
        DekafPools.RatchetSerializationBucketCapacity(
            actualCount * PoolSizing.SerializationArraysPerConnection);

        FenceAffectedPartitions(oldCount, actualCount);

        _accumulator.RecordConnectionScaleEvent(
            _brokerId,
            oldCount,
            actualCount,
            _pendingScaleBufferUtilization,
            _pendingScaleBufferPressureDelta,
            _pendingScaleSendLoopPressureDelta);

        LogAdaptiveScaleUp(_brokerId, oldCount, actualCount);
        return actualCount;
    }

    private bool IsFirstSlotZeroIdentitySwap()
    {
        if (_connectionCount != 1 || _hasScaledConnectionGroup)
        {
            return false;
        }

        IKafkaConnection? pinnedConnection = _pinnedConnections[0];
        // Custom pools cannot prove group identity, so preserve the correctness fence.
        return pinnedConnection is null
            || _connectionPool is not IConnectionGroupIdentitySource identitySource
            || !identitySource.IsConnectionAtIndex(_brokerId, 0, pinnedConnection);
    }

    /// <summary>
    /// Finalizes a scale-down after the background pool shrink completes. The routing
    /// width (<see cref="_connectionCount"/>) was already reduced when the shrink was
    /// initiated, so no request has been able to target the removed slot since then and
    /// its pending list is expected to be empty. The removed connection is parked as
    /// retiring; <see cref="MaybeDrainAndDisposeConnection"/> promotes it immediately when
    /// the slot is empty, or during Phase 0 after an unexpected pending response completes.
    /// Should a request ever be found on the removed slot (invariant breach), it is logged
    /// and the connection stays alive until the response completes: the response/timeout
    /// scans iterate the full array, so nothing is dropped. Returns the (already reduced)
    /// connection count.
    /// </summary>
    private int ApplyScaleDown(IKafkaConnection removedConnection)
    {
        int removedIdx = _connectionCount; // Width was reduced at initiation — removed slot is one past it.
        ReleaseConnectionIndex(removedIdx);

        // Reset the sustained-low-utilization timer so the next scale-down cycle
        // must observe the full sustained window from this point forward.
        _lowUtilizationStartTicks = 0;

        int pendingOnRemoved = _pendingResponsesByConnection[removedIdx].Count;
        if (pendingOnRemoved > 0)
        {
            LogScaleDownSlotNotEmpty(_brokerId, removedIdx, pendingOnRemoved);
        }

        // Safe to set without checking the previous value: a parked retiring connection
        // blocks all new scale events, so ApplyScaleDown is never called while a prior
        // retirement is in progress.
        _retiringConnection = removedConnection;
        MaybeDrainAndDisposeConnection();

        LogAdaptiveScaleDown(_brokerId, removedIdx + 1, _connectionCount);
        return _connectionCount;
    }

    /// <summary>
    /// Polls the draining connection and disposes it when ready.
    /// Non-blocking: the connection is disposed on a background task if not yet complete.
    /// </summary>
    private void MaybeDrainAndDisposeConnection()
    {
        // Promote the retiring connection (removed from the pool by scale-down) to
        // draining once its slot's pending list is confirmed empty — its slot index is
        // _connectionCount, frozen while it is parked because a parked connection blocks
        // all new scale events. Deferred while another connection is draining — retried
        // next iteration.
        if (_retiringConnection is not null
            && _drainingConnection is null
            && _pendingResponsesByConnection[_connectionCount].Count == 0)
        {
            _pinnedConnections[_connectionCount] = null;
            _pendingConnections[_connectionCount] = null;
            _drainingConnection = _retiringConnection;
            _retiringConnection = null;
        }

        if (_drainingConnection is null)
        {
            return;
        }

        IKafkaConnection connection = _drainingConnection;
        _drainingConnection = null;

        // This sender's pending list is empty. The shared retirement helper also waits for
        // any leases or operations held by other pool users before disposing in the background.
        StartRetirementDrain(connection);
    }

    private void StartRetirementDrain(IKafkaConnection connection)
    {
        Task drainTask = RetiredConnectionDisposer.DrainAndDisposeAsync(
            connection,
            CancellationToken.None).AsTask();
        _retirementDrainTasks.TryAdd(drainTask, 0);
        _ = drainTask.ContinueWith(
            static (task, state) => ((BrokerSender)state!).ObserveCompletedRetirementDrain(task),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void ObserveCompletedRetirementDrain(Task task)
    {
        _retirementDrainTasks.TryRemove(task, out _);
        _ = task.Exception;
    }

    /// <summary>
    /// Computes the target connection count for a scale-up based on pressure severity.
    /// Each pressure-threshold multiple suggests one extra connection, capped at
    /// <see cref="MaxScaleStep"/> to avoid over-provisioning from a brief spike.
    /// </summary>
    internal static int ComputeScaleTarget(long pressureDelta, int currentConnections, int maxConnections)
    {
        // Caller guarantees pressureDelta >= ScalePressureDeltaThreshold, so step >= 1.
        Debug.Assert(pressureDelta >= ScalePressureDeltaThreshold,
            $"ComputeScaleTarget called with pressureDelta {pressureDelta} < threshold {ScalePressureDeltaThreshold}");
        int step = (int)Math.Min(pressureDelta / ScalePressureDeltaThreshold, MaxScaleStep);
        return Math.Min(currentConnections + step, maxConnections);
    }

    internal static long ComputeScalePressureDelta(long bufferPressureDelta, long sendLoopPressureDelta)
    {
        return Math.Max(bufferPressureDelta, sendLoopPressureDelta);
    }

    internal static bool IsPartitionPressureScaleUseful(
        bool adaptiveScalingEnabled,
        int connectionCount,
        int maxConnectionsPerBroker,
        int knownPartitionCount)
    {
        return adaptiveScalingEnabled
        && connectionCount < maxConnectionsPerBroker
        && knownPartitionCount > connectionCount;
    }

    internal static bool IsPartitionLimitedScalePressure(
        bool adaptiveScalingEnabled,
        int connectionCount,
        int maxConnectionsPerBroker,
        int knownPartitionCount)
    {
        return adaptiveScalingEnabled
        && connectionCount < maxConnectionsPerBroker
        && knownPartitionCount > 0
        && connectionCount >= knownPartitionCount;
    }

    #region Logging

    [LoggerMessage(Level = LogLevel.Warning, Message = "[BrokerSender] Epoch bump failed for stale epoch {Epoch}; affected batches retry after backoff and re-signal if the broker rejects them again")]
    private partial void LogEpochBumpFailed(Exception ex, int epoch);

    [LoggerMessage(Level = LogLevel.Error, Message = "BrokerSender[{BrokerId}] send loop failed")]
    private partial void LogSendLoopFailed(Exception ex, int brokerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BS#{InstanceId}[broker {BrokerId}] PendingResponse arrays already returned — duplicate cleanup suppressed (would have double-returned to ArrayPool, #2187)")]
    private partial void LogPendingResponseArraysAlreadyReturned(int instanceId, int brokerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] send loop exited unexpectedly — redelivering surviving batches to a replacement sender")]
    private partial void LogSendLoopExitRedelivery(int brokerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] scale-down found {PendingCount} pending responses on removed slot {SlotIndex} — width-reduction invariant breached; deferring disposal until drained")]
    private partial void LogScaleDownSlotNotEmpty(int brokerId, int slotIndex, int pendingCount);

    [LoggerMessage(Level = LogLevel.Error, Message = "BrokerSender[{BrokerId}] response failed")]
    private partial void LogResponseFailed(Exception ex, int brokerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] request failed; retrying affected batches on a new connection")]
    private partial void LogResponseFailedRetrying(Exception ex, int brokerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] connection {ConnectionIndex} was not established within {WaitedMs}ms; the setup continues and the batches wait for it")]
    private partial void LogConnectionSetupOutlivesSendBudget(int brokerId, int connectionIndex, int waitedMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] connection {ConnectionIndex} setup is still pending after another {WaitedMs}ms")]
    private partial void LogConnectionSetupStillPending(int brokerId, int connectionIndex, int waitedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BS#{InstanceId}[{Topic}-{Partition}] No response (response has {ResponseCount} entries: [{ResponseKeys}], request had {RequestBatchCount} batches, task={TaskId}, trace={DiagTrace})")]
    private partial void LogNoResponseForPartition(int instanceId, string topic, int partition, int responseCount, string responseKeys, int requestBatchCount, int taskId, string diagTrace);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[BrokerSender] DuplicateSequenceNumber for {Topic}-{Partition} at offset {Offset}")]
    private partial void LogDuplicateSequenceNumber(string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BS#{InstanceId}[{BrokerId}] pipelined task={TaskId}: {BatchCount} batches [{PipelinedPartitions}]")]
    private partial void LogPendingResponseCreated(int instanceId, int brokerId, int taskId, int batchCount, string pipelinedPartitions);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BS#{InstanceId}[{BrokerId}] response task={TaskId}: {BatchCount} batches expected [{BatchKeys}], {ResponseCount} received [{ResponseKeys}]")]
    private partial void LogProduceResponseProcessed(int instanceId, int brokerId, int taskId, int batchCount, string batchKeys, int responseCount, string responseKeys);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Retriable error {ErrorCode} for {Topic}-{Partition} seq={Seq} count={Count} epoch={Epoch} pid={Pid}")]
    private partial void LogRetriableError(ErrorCode errorCode, string topic, int partition, int seq, int count, short epoch, long pid);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[BrokerSender] {ErrorCode} for {Topic}-{Partition} seq={Seq}, signaling epoch bump to send loop")]
    private partial void LogEpochBumpSignaled(ErrorCode errorCode, string topic, int partition, int seq);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[BrokerSender] OutOfOrderSequenceNumber for {Topic}-{Partition} seq={Seq} behind a rejected earlier batch, resending it after that batch in {BackoffMs}ms")]
    private partial void LogOutOfOrderSequenceBehindRejectedPredecessor(string topic, int partition, int seq, int backoffMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[BrokerSender] Retriable error {ErrorCode} for {Topic}-{Partition}, retrying after {BackoffMs}ms")]
    private partial void LogRetriableErrorWithBackoff(ErrorCode errorCode, string topic, int partition, int backoffMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[BrokerSender] Retriable error {ErrorCode} for {Topic}-{Partition}, inline leader update accepted; retrying without backoff")]
    private partial void LogRetriableErrorWithoutBackoff(ErrorCode errorCode, string topic, int partition);

    [LoggerMessage(Level = LogLevel.Trace, Message = "BrokerSender[{BrokerId}] send loop iteration: {CarryOverCount} carry-over, {PendingResponseCount} pending responses")]
    private partial void LogSendLoopIteration(int brokerId, int carryOverCount, int pendingResponseCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] sending coalesced request: {CoalescedCount} batches")]
    private partial void LogSendingCoalesced(int brokerId, int coalescedCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] waiting for in-flight capacity ({InFlightCount}/{MaxInFlight})")]
    private partial void LogWaitingForInFlightCapacity(int brokerId, int inFlightCount, int maxInFlight);

    [LoggerMessage(Level = LogLevel.Trace, Message = "BrokerSender[{BrokerId}] batch completed: {Topic}-{Partition} at offset {Offset}")]
    private partial void LogBatchCompleted(int brokerId, string topic, int partition, long offset);

    [LoggerMessage(Level = LogLevel.Trace, Message = "BrokerSender[{BrokerId}] partition {Topic}-{Partition} muted, carrying over")]
    private partial void LogPartitionMuted(int brokerId, string topic, int partition);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] retry batch rerouted: {Topic}-{Partition} leader changed to broker {NewLeader}")]
    private partial void LogRetryRerouted(int brokerId, string topic, int partition, int newLeader);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] delivery timeout exceeded for {Topic}-{Partition}")]
    private partial void LogDeliveryTimeoutExceeded(int brokerId, string topic, int partition);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] retries exhausted for {Topic}-{Partition} after {Retries} retries (last error: {ErrorCode})")]
    private partial void LogRetriesExhausted(int brokerId, string topic, int partition, int retries, ErrorCode errorCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] splitting oversized batch for {Topic}-{Partition} ({RecordCount} records)")]
    private partial void LogBatchSplit(int brokerId, string topic, int partition, int recordCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] re-sequencing batch {Topic}-{Partition}: stale epoch {StaleEpoch} -> current {CurrentEpoch}")]
    private partial void LogStaleEpochResequencing(int brokerId, string topic, int partition, short staleEpoch, short currentEpoch);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] producer ID reset for exhausted epoch {StaleEpoch} still pending after {WaitedMs} ms; the send loop continues so that batches past their delivery timeout can be expired")]
    private partial void LogProducerIdResetStillPending(int brokerId, int staleEpoch, long waitedMs);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] retrying {Topic}-{Partition} under its original epoch {StampedEpoch} sequence {BaseSequence}: its outcome is unknown and the partition has not restarted under epoch {CurrentEpoch}")]
    private partial void LogPreviousStateStampKept(int brokerId, string topic, int partition, short stampedEpoch, int baseSequence, short currentEpoch);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] restarting sequences of {Topic}-{Partition} at 0 under producer {ProducerId} epoch {Epoch}")]
    private partial void LogSequenceRestarted(int brokerId, string topic, int partition, long producerId, short epoch);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] stamping {Topic}-{Partition} under producer {ProducerId} epoch {Epoch} instead of epoch {SnapshotEpoch}: the partition's sequences belong to that state until its restart")]
    private partial void LogStampFollowsSequenceState(int brokerId, string topic, int partition, short snapshotEpoch, long producerId, short epoch);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] holding {Topic}-{Partition}: its sequences must restart under epoch {Epoch} once its batches under the previous epoch are answered")]
    private partial void LogSequenceRestartHeld(int brokerId, string topic, int partition, short epoch);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] request timeout: disconnecting and failing {PendingCount} pending responses (Java handleTimedOutRequests pattern)")]
    private partial void LogRequestTimeoutDisconnection(int brokerId, int pendingCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] pipelined send: {BatchCount} batches, {PendingResponseCount} pending responses")]
    private partial void LogPipelinedSend(int brokerId, int batchCount, int pendingResponseCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] disposing: cancelling send loop")]
    private partial void LogDisposing(int brokerId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] waiting for send loop to finish")]
    private partial void LogWaitingForSendLoop(int brokerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] send loop still running after disposal wait; leaving {RemainingCount} pending responses to its exit cleanup")]
    private partial void LogSkippingPendingResponseCleanup(int brokerId, int remainingCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] non-fatal exception during batch cleanup step (suppressed)")]
    private partial void LogBatchCleanupStepFailed(Exception exception, int brokerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "BrokerSender[{BrokerId}] adaptive scale-up: {OldCount} -> {NewCount} connections")]
    private partial void LogAdaptiveScaleUp(int brokerId, int oldCount, int newCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] adaptive scale-up failed (current: {CurrentCount} connections)")]
    private partial void LogAdaptiveScaleFailed(Exception exception, int brokerId, int currentCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "BrokerSender[{BrokerId}] adaptive scale-down: {OldCount} -> {NewCount} connections")]
    private partial void LogAdaptiveScaleDown(int brokerId, int oldCount, int newCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BrokerSender[{BrokerId}] adaptive scale-down failed (current: {CurrentCount} connections)")]
    private partial void LogAdaptiveScaleDownFailed(Exception exception, int brokerId, int currentCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] partition migration: {MigratingCount} partitions fenced during scale {OldCount} -> {NewCount}")]
    private partial void LogPartitionMigrationStarted(int brokerId, int migratingCount, int oldCount, int newCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "BrokerSender[{BrokerId}] partition migration complete: {MigratedCount} partitions migrated")]
    private partial void LogPartitionMigrationComplete(int brokerId, int migratedCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BS#{InstanceId} response task={ResponseTaskId}: batch already returned to pool (count={Count}, trace={DiagTrace}), skipping")]
    private partial void LogBatchAlreadyReturnedToPool(int instanceId, int responseTaskId, int count, string diagTrace);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BS#{InstanceId} broker {BrokerId}: send-failed retry batch was recycled while queued (generation mismatch), skipping")]
    private partial void LogStaleRetryBatchSkipped(int instanceId, int brokerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "BS#{InstanceId} broker {BrokerId}: batch recycled during send (generation mismatch), skipping completion")]
    private partial void LogStaleBatchInSendSkipped(int instanceId, int brokerId);

    #endregion
}
