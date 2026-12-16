using Dekaf.Consumer;
#if !DEKAF_ABSTRACTIONS
using Dekaf.Networking;
#endif
using Dekaf.Serialization;
using Dekaf.Telemetry;

namespace Dekaf.Producer;

#if DEKAF_ABSTRACTIONS
/// <summary>
/// Interface for Kafka producer.
/// </summary>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
public interface IKafkaProducer<TKey, TValue> : IInitializableKafkaClient, IAsyncDisposable
{
    /// <summary>
    /// Produces a message to Kafka.
    /// </summary>
    /// <remarks>
    /// <para><b>IMPORTANT:</b> This method returns <see cref="ValueTask{TResult}"/> which MUST be awaited
    /// immediately or converted to <see cref="Task{TResult}"/> via <c>.AsTask()</c>. Do NOT store
    /// <see cref="ValueTask{TResult}"/> instances in collections or await them later - this violates
    /// ValueTask semantics and can cause deadlocks or undefined behavior.</para>
    ///
    /// <para><b>Correct usage examples:</b></para>
    /// <code>
    /// // Single message - await immediately (recommended)
    /// var metadata = await producer.ProduceAsync(message);
    ///
    /// // Multiple messages in parallel - ProduceAllAsync (recommended, no per-message Task)
    /// var results = await producer.ProduceAllAsync(messages);
    ///
    /// // Alternatively, convert each ValueTask to Task
    /// var tasks = new List&lt;Task&lt;RecordMetadata&gt;&gt;();
    /// for (int i = 0; i &lt; count; i++)
    ///     tasks.Add(producer.ProduceAsync(message).AsTask());
    /// await Task.WhenAll(tasks);
    /// </code>
    ///
    /// <para><b>INCORRECT usage - DO NOT DO THIS:</b></para>
    /// <code>
    /// // WRONG: Storing ValueTasks in a list
    /// var valueTasks = new List&lt;ValueTask&lt;RecordMetadata&gt;&gt;();
    /// for (int i = 0; i &lt; count; i++)
    ///     valueTasks.Add(producer.ProduceAsync(message));  // DEADLOCK RISK!
    /// foreach (var vt in valueTasks)
    ///     await vt;  // Undefined behavior - may deadlock
    /// </code>
    /// </remarks>
    ValueTask<RecordMetadata> ProduceAsync(
        ProducerMessage<TKey, TValue> message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Produces a message to the specified topic.
    /// </summary>
    /// <remarks>
    /// <para>See <see cref="ProduceAsync(ProducerMessage{TKey, TValue}, CancellationToken)"/> for
    /// important information about <see cref="ValueTask{TResult}"/> usage rules.</para>
    /// <para>Implementations may optimize this overload to avoid allocating a
    /// <see cref="ProducerMessage{TKey, TValue}"/> object on the hot path.</para>
    /// </remarks>
    ValueTask<RecordMetadata> ProduceAsync(
        string topic,
        TKey? key,
        TValue value,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Produces a message without waiting for acknowledgment (fire-and-forget with async backpressure).
    /// </summary>
    /// <remarks>
    /// <para>This method queues the message for delivery without waiting for broker acknowledgment.
    /// It provides lower latency than <see cref="ProduceAsync(ProducerMessage{TKey, TValue}, CancellationToken)"/>
    /// but offers no delivery guarantees.</para>
    ///
    /// <para>When the internal buffer is full, this method applies async backpressure by awaiting
    /// until buffer space becomes available (up to <see cref="ProducerOptions.MaxBlockMs"/>).
    /// On the hot path (buffer has space), the returned <see cref="ValueTask"/> completes synchronously
    /// with zero allocation.</para>
    ///
    /// <para>To wait for pending delivery attempts to finish, call <see cref="FlushAsync"/> before disposing the producer.</para>
    ///
    /// <para>Key and value are serialized into producer-owned buffers before the returned
    /// <see cref="ValueTask"/> completes, so callers may reuse or mutate input buffers
    /// (e.g. a pooled <c>byte[]</c> value) once the returned task has been awaited.</para>
    ///
    /// <para>Errors during delivery will be logged but not thrown. For reliable delivery with error handling,
    /// use the callback overload or <see cref="ProduceAsync(ProducerMessage{TKey, TValue}, CancellationToken)"/>.</para>
    /// </remarks>
    ValueTask FireAsync(ProducerMessage<TKey, TValue> message);

    /// <summary>
    /// Produces a message to the specified topic without waiting for acknowledgment (fire-and-forget with async backpressure).
    /// </summary>
    /// <remarks>
    /// <para>This is an optimized overload that avoids allocating a <see cref="ProducerMessage{TKey, TValue}"/>
    /// object, making it ideal for high-throughput fire-and-forget scenarios.</para>
    ///
    /// <para>When the internal buffer is full, this method applies async backpressure by awaiting
    /// until buffer space becomes available (up to <see cref="ProducerOptions.MaxBlockMs"/>).
    /// On the hot path (buffer has space), the returned <see cref="ValueTask"/> completes synchronously
    /// with zero allocation.</para>
    ///
    /// <para>To wait for pending delivery attempts to finish, call <see cref="FlushAsync"/> before disposing the producer.</para>
    ///
    /// <para>Key and value are serialized into producer-owned buffers before the returned
    /// <see cref="ValueTask"/> completes, so callers may reuse or mutate input buffers
    /// (e.g. a pooled <c>byte[]</c> value) once the returned task has been awaited.</para>
    ///
    /// <para>Errors during delivery will be logged but not thrown. For reliable delivery with error handling,
    /// use the callback overload or <see cref="ProduceAsync(ProducerMessage{TKey, TValue}, CancellationToken)"/>.</para>
    /// </remarks>
    /// <param name="topic">The topic to produce to.</param>
    /// <param name="key">The message key (can be null).</param>
    /// <param name="value">The message value.</param>
    ValueTask FireAsync(string topic, TKey? key, TValue value);

    /// <summary>
    /// Produces a message without waiting for acknowledgment, with a delivery callback (async backpressure).
    /// </summary>
    /// <remarks>
    /// <para>This method queues the message for delivery and invokes the callback when delivery completes
    /// (either successfully or with an error).</para>
    ///
    /// <para>When the internal buffer is full, this method applies async backpressure by awaiting
    /// until buffer space becomes available (up to <see cref="ProducerOptions.MaxBlockMs"/>).
    /// On the hot path (buffer has space), the returned <see cref="ValueTask"/> completes synchronously
    /// with zero allocation.</para>
    ///
    /// <para>The callback is invoked on a background thread. Do not perform blocking operations in the callback.</para>
    ///
    /// <para><b>Exception handling:</b> All exceptions (including <see cref="Errors.KafkaTimeoutException"/>
    /// from buffer backpressure) are delivered to the callback rather than thrown, because the callback
    /// is the designated error delivery mechanism. This differs from the no-callback overload, which
    /// must throw <see cref="Errors.KafkaTimeoutException"/> since it has no other way to report errors.</para>
    /// </remarks>
    /// <param name="message">The message to produce.</param>
    /// <param name="deliveryHandler">Callback invoked when delivery completes. The exception parameter is null on success.</param>
    ValueTask FireAsync(ProducerMessage<TKey, TValue> message, Action<RecordMetadata, Exception?> deliveryHandler);

    /// <summary>
    /// Produces multiple messages and waits for all acknowledgments.
    /// </summary>
    /// <remarks>
    /// <para>This method is the recommended way to produce multiple messages in parallel.
    /// It awaits each message's <see cref="ValueTask{TResult}"/> internally through a single
    /// counting completion, avoiding both the error-prone pattern of storing ValueTask instances
    /// in collections and the per-message <see cref="Task{TResult}"/> allocations of
    /// <c>AsTask()</c> + <see cref="Task.WhenAll(Task[])"/>.</para>
    /// </remarks>
    /// <param name="messages">The messages to produce.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An array of record metadata for each produced message, in the same order as the input.</returns>
    Task<RecordMetadata[]> ProduceAllAsync(
        IEnumerable<ProducerMessage<TKey, TValue>> messages,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Produces multiple messages to a single topic and waits for all acknowledgments.
    /// </summary>
    /// <remarks>
    /// <para>This is a convenience overload for producing multiple messages to the same topic.
    /// It avoids allocating <see cref="ProducerMessage{TKey, TValue}"/> objects for simple key-value pairs.</para>
    /// </remarks>
    /// <param name="topic">The topic to produce to.</param>
    /// <param name="messages">The key-value pairs to produce.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An array of record metadata for each produced message, in the same order as the input.</returns>
    Task<RecordMetadata[]> ProduceAllAsync(
        string topic,
        IEnumerable<(TKey? Key, TValue Value)> messages,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits for delivery attempts captured by a flush checkpoint to complete.
    /// </summary>
    /// <remarks>
    /// Failed delivery attempts also complete a flush. Observe produce results or delivery
    /// callbacks to determine delivery success. An empty queue completes immediately without
    /// checking broker connectivity. Concurrent production can leave newer messages queued
    /// after this checkpoint completes; completion does not assert that the current queue is empty.
    /// </remarks>
    ValueTask FlushAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Purges queued and/or in-flight messages from the producer.
    /// </summary>
    /// <remarks>
    /// Queued messages are dropped before they are sent. In-flight messages may already have
    /// reached the broker; purging them only fails local delivery tasks and callbacks.
    /// Transactional producers cannot purge while a transaction is active; commit or abort first.
    /// </remarks>
    /// <param name="options">The messages to purge.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask PurgeAsync(PurgeOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers or replaces an application metric for broker telemetry subscriptions.
    /// </summary>
    /// <param name="metric">The application metric to register.</param>
    void RegisterMetricForSubscription(ApplicationTelemetryMetric metric);

    /// <summary>
    /// Unregisters an application metric from broker telemetry subscriptions.
    /// Missing names are ignored.
    /// </summary>
    /// <param name="name">The application metric name.</param>
    void UnregisterMetricFromSubscription(string name);

    /// <summary>
    /// Begins a transaction (if transactional).
    /// </summary>
    /// <remarks>
    /// Transactional produce continuations run inline on a broker sender thread shared by
    /// other partitions using that broker connection. Code after each transactional
    /// <see cref="ITransaction{TKey, TValue}.ProduceAsync(ProducerMessage{TKey, TValue}, CancellationToken)"/> call must remain non-blocking
    /// and avoid long-running synchronous work. Configure
    /// <see cref="ProducerBuilder{TKey,TValue}.WithInlineTransactionCompletions"/> with
    /// <see langword="false"/> when continuation code cannot meet this constraint.
    /// </remarks>
    ITransaction<TKey, TValue> BeginTransaction();

    /// <summary>
    /// Initializes transactions (must be called before BeginTransaction).
    /// </summary>
    ValueTask InitTransactionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Initializes transactions and optionally keeps an existing prepared transaction for completion.
    /// </summary>
    ValueTask InitTransactionsAsync(
        bool keepPreparedTransaction,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes a prepared transaction using the external coordinator decision.
    /// </summary>
    /// <remarks>
    /// The <see cref="ITransaction{TKey, TValue}"/> handle that prepared the transaction is
    /// completed too: its commit, abort, prepare, and offset methods throw
    /// <see cref="InvalidOperationException"/>, and disposing it does not affect a later transaction.
    /// If completion fails before the coordinator receives it and leaves the transaction abortable,
    /// the handle keeps the transaction, and its <see cref="ITransaction{TKey, TValue}.AbortAsync"/>
    /// or disposal aborts it.
    /// </remarks>
    /// <param name="preparedState">The prepared transaction identity returned by <see cref="ITransaction{TKey, TValue}.PrepareAsync"/>.</param>
    /// <param name="committed">True to commit the prepared transaction; false to abort it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask CompletePreparedTransactionAsync(
        PreparedTransactionState preparedState,
        bool committed,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a topic-specific producer bound to the specified topic.
    /// </summary>
    /// <remarks>
    /// <para>The returned topic producer shares connections, worker threads, and metadata cache
    /// with this producer. Multiple topic producers from the same base producer operate efficiently
    /// without duplicating resources.</para>
    /// <para>Disposing the topic producer does NOT dispose this producer. You must dispose this
    /// producer separately when done.</para>
    /// </remarks>
    /// <param name="topic">The topic to bind the producer to.</param>
    /// <returns>A producer bound to the specified topic.</returns>
    ITopicProducer<TKey, TValue> ForTopic(string topic);
}

/// <summary>
/// Optional capability exposing the non-secret settings a producer was built with.
/// </summary>
/// <remarks>
/// Dekaf's built-in producer implements this interface. Use <c>producer is IProducerConfigurationInfo info</c>
/// to inspect the configuration after builder callbacks have run.
/// </remarks>
public interface IProducerConfigurationInfo
{
    /// <summary>Gets the bootstrap servers the producer connects through.</summary>
    IReadOnlyList<string> BootstrapServers
    {
        get;
    }

    /// <summary>Gets the client ID sent to brokers, or <see langword="null"/> when no ID is sent.</summary>
    string? ClientId
    {
        get;
    }
}

/// <summary>
/// Optional producer capability for querying topic partition metadata.
/// </summary>
/// <remarks>
/// Dekaf's built-in producer implements this interface. Custom
/// <see cref="IKafkaProducer{TKey,TValue}"/> implementations can implement it to support
/// <see cref="ProducerExtensions.GetPartitionsForAsync{TKey,TValue}"/> without adding members
/// to the core producer contract.
/// </remarks>
public interface IProducerMetadata
{
    /// <summary>
    /// Gets the latest accepted partition metadata for a topic.
    /// </summary>
    /// <remarks>
    /// A cache hit completes synchronously. A cache miss refreshes metadata and is bounded by
    /// the producer's configured maximum blocking time as well as
    /// <paramref name="cancellationToken"/>.
    /// </remarks>
    /// <param name="topic">Topic name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An immutable snapshot ordered as supplied by the broker.</returns>
    ValueTask<IReadOnlyList<ProducerPartitionMetadata>> GetPartitionsForAsync(
        string topic,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Immutable producer view of one topic partition's metadata.
/// </summary>
public sealed class ProducerPartitionMetadata
{
    /// <summary>The topic and partition.</summary>
    public required TopicPartition TopicPartition
    {
        get; init;
    }

    /// <summary>Current leader broker ID, or <c>-1</c> when no leader is available.</summary>
    public int LeaderId { get; init; } = -1;

    /// <summary>Current leader epoch, or <c>-1</c> when unavailable.</summary>
    public int LeaderEpoch { get; init; } = -1;

    /// <summary>Replica broker IDs.</summary>
    public required IReadOnlyList<int> ReplicaIds
    {
        get; init;
    }

    /// <summary>In-sync replica broker IDs.</summary>
    public required IReadOnlyList<int> InSyncReplicaIds
    {
        get; init;
    }

    /// <summary>Offline replica broker IDs.</summary>
    public required IReadOnlyList<int> OfflineReplicaIds
    {
        get; init;
    }
}
#endif

#if !DEKAF_ABSTRACTIONS
/// <summary>
/// Exposes live producer delivery diagnostics for test and stress harness troubleshooting.
/// </summary>
internal interface IProducerDiagnostics
{
    /// <summary>
    /// Largest throttle delay reported by a broker in a produce response while delivery diagnostics are enabled.
    /// </summary>
    int MaxObservedBrokerThrottleTimeMs
    {
        get;
    }

    /// <summary>
    /// Captures batches still tracked inside the producer pipeline.
    /// </summary>
    ProducerDeliveryDiagnosticsSnapshot GetDeliveryDiagnosticsSnapshot();

    /// <summary>
    /// Starts a new produce-request diagnostics measurement window.
    /// </summary>
    void ResetProduceRequestDiagnostics();
}

/// <summary>
/// Snapshot of live batches still tracked by the producer delivery pipeline.
/// </summary>
internal sealed class ProducerDeliveryDiagnosticsSnapshot
{
    public bool DiagnosticsEnabled
    {
        get; init;
    }
    public DateTimeOffset CapturedAtUtc
    {
        get; init;
    }
    public long InFlightBatchCount
    {
        get; init;
    }
    public long ProduceRequestCount
    {
        get; init;
    }
    public double ProduceRequestElapsedSeconds
    {
        get; init;
    }
    public double ProduceRequestsPerSecond
    {
        get; init;
    }
    public long BatchArenaPoolMisses
    {
        get; init;
    }
    public long BatchArenaPoolDrops
    {
        get; init;
    }
    public int BatchArenaPoolCapacity
    {
        get; init;
    }
    public List<ProducerBrokerRequestDiagnostic> BrokerProduceRequests
    {
        get; init;
    } = [];
    public List<ProducerCoalesceWidthDiagnostic> CoalesceWidthHistogram
    {
        get; init;
    } = [];
    public List<ProducerBatchDeliveryDiagnostic> Batches
    {
        get; init;
    } = [];
    public List<ProducerBrokerBudgetDiagnostic> BrokerBudgets
    {
        get; init;
    } = [];
    public List<ProducerBrokerBudgetDiagnostic> BrokerBudgetSamples
    {
        get; init;
    } = [];
    public List<ProducerBudgetProbeDiagnostic> BudgetProbeEvents
    {
        get; init;
    } = [];
    public List<ConnectionReapDiagnostic> ConnectionReapEvents
    {
        get; init;
    } = [];
    public List<ProducerConnectionScaleDiagnostic> ConnectionScaleEvents
    {
        get; init;
    } = [];
}

internal sealed class ProducerBrokerRequestDiagnostic
{
    public required int BrokerId
    {
        get; init;
    }
    public required long RequestCount
    {
        get; init;
    }
    public required double RequestsPerSecond
    {
        get; init;
    }
    public required double AverageRequestBytes
    {
        get; init;
    }
}

internal sealed class ProducerCoalesceWidthDiagnostic
{
    public required int MinimumWidth
    {
        get; init;
    }
    public int? MaximumWidth
    {
        get; init;
    }
    public required long RequestCount
    {
        get; init;
    }
}

internal sealed class ProducerBrokerBudgetDiagnostic
{
    public required DateTimeOffset CapturedAtUtc
    {
        get; init;
    }
    public required int BrokerId
    {
        get; init;
    }
    public required long BudgetBytes
    {
        get; init;
    }
    public required long UnackedBytes
    {
        get; init;
    }
    public required long MinRttMicros
    {
        get; init;
    }
    public required long MaxRateBytesPerSec
    {
        get; init;
    }
    public required long AdmissionBlockCount
    {
        get; init;
    }
    // Optional for backward compatibility with persisted stress results captured before
    // probe outcomes were added; missing JSON values naturally deserialize as zero.
    public long CapacityProbeSuccessCount
    {
        get; init;
    }
    public long CapacityProbeFailureCount
    {
        get; init;
    }
    /// <summary>Controllable seal-to-send queue-latency EWMA. Name retained for diagnostic
    /// output compatibility.</summary>
    public required long DeliveryLatencyEwmaMicros
    {
        get; init;
    }
    public required double LatencyBudgetScale
    {
        get; init;
    }

    /// <summary>
    /// Log2 histogram of acked produce-request payload sizes; bucket semantics are defined
    /// by <see cref="BrokerUnackedByteBudget.CopyRequestSizeHistogram"/>. Populated only on
    /// live snapshots, not periodic samples, to keep the sample ring compact.
    /// </summary>
    public long[]? RequestSizeLog2Histogram
    {
        get; init;
    }

    /// <summary>
    /// Log2 histogram of acked produce-request round trips in microseconds; bucket semantics
    /// are defined by <see cref="BrokerUnackedByteBudget.CopyRequestRttMicrosHistogram"/>.
    /// Populated only on live snapshots.
    /// </summary>
    public long[]? RequestRttMicrosLog2Histogram
    {
        get; init;
    }

    /// <summary>Log2 histogram of completed contiguous admission-block intervals in
    /// microseconds. Populated only on live snapshots.</summary>
    public long[]? AdmissionBlockMicrosLog2Histogram
    {
        get; init;
    }

    /// <summary>Age of the currently open admission-block interval, or zero when the
    /// broker gate is presently admitting.</summary>
    public long CurrentAdmissionBlockMicros
    {
        get; init;
    }
}

internal sealed class ProducerBudgetProbeDiagnostic
{
    public required DateTimeOffset OccurredAtUtc
    {
        get; init;
    }
    public required int BrokerId
    {
        get; init;
    }
    public required string ProbeType
    {
        get; init;
    }
    public required string Outcome
    {
        get; init;
    }
    public required long DurationMilliseconds
    {
        get; init;
    }
    public required long BudgetBytes
    {
        get; init;
    }
    public required long UnackedBytes
    {
        get; init;
    }
}

internal sealed class ProducerConnectionScaleDiagnostic
{
    public required DateTimeOffset OccurredAtUtc
    {
        get; init;
    }
    public required int BrokerId
    {
        get; init;
    }
    public required int OldConnectionCount
    {
        get; init;
    }
    public required int NewConnectionCount
    {
        get; init;
    }
    public string Direction
    {
        get
        {
            if (PartitionLimited)
            {
                return "capped";
            }

            return NewConnectionCount > OldConnectionCount ? "up" : "down";
        }
    }
    public bool PartitionLimited
    {
        get; init;
    }
    public long ObservationCount
    {
        get; init;
    } = 1;
    public long ObservedDurationMs
    {
        get; init;
    }
    public required double BufferUtilization
    {
        get; init;
    }
    public required long BufferPressureDelta
    {
        get; init;
    }
    public required long SendLoopPressureDelta
    {
        get; init;
    }
}

/// <summary>
/// Diagnostic state for a single producer batch.
/// </summary>
internal sealed class ProducerBatchDeliveryDiagnostic
{
    public required string Topic
    {
        get; init;
    }
    public required int Partition
    {
        get; init;
    }
    public required int RecordCount
    {
        get; init;
    }
    public required int DataSize
    {
        get; init;
    }
    public required int EncodedSize
    {
        get; init;
    }
    public required int ReadyBatchId
    {
        get; init;
    }
    public int? RecordBatchId
    {
        get; init;
    }
    public int? ArenaId
    {
        get; init;
    }
    public required int PipelineGeneration
    {
        get; init;
    }
    public required int CurrentGeneration
    {
        get; init;
    }
    public required string LifecycleState
    {
        get; init;
    }
    public required string Trace
    {
        get; init;
    }
    public required string LastTouchedBy
    {
        get; init;
    }
    public required bool IsStale
    {
        get; init;
    }
    public required bool IsPreSerialized
    {
        get; init;
    }
    public required bool IsSendCompleted
    {
        get; init;
    }
    public required bool IsDoneTaskCompleted
    {
        get; init;
    }
    public required bool IsMemoryReleased
    {
        get; init;
    }
    public required bool IsReturnedToPool
    {
        get; init;
    }
    public required bool InFlightLinked
    {
        get; init;
    }
}
#endif

#if DEKAF_ABSTRACTIONS
/// <summary>
/// Flags controlling which producer messages are purged.
/// </summary>
[Flags]
public enum PurgeOptions
{
    /// <summary>
    /// Do not purge any messages.
    /// </summary>
    None = 0,

    /// <summary>
    /// Purge messages buffered locally that have not been sent.
    /// </summary>
    Queue = 1,

    /// <summary>
    /// Purge messages that were sent and are awaiting acknowledgement.
    /// </summary>
    InFlight = 2,

    /// <summary>
    /// Purge queued and in-flight messages.
    /// </summary>
    All = Queue | InFlight
}

/// <summary>
/// Message to produce.
/// </summary>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
public sealed record ProducerMessage<TKey, TValue>
{
    // Store partition presence separately so the trace flag fits in the same space as int?.
    private readonly int _partition;
    private readonly bool _hasPartition;

    /// <summary>
    /// The topic to produce to.
    /// </summary>
    public required string Topic
    {
        get; init;
    }

    /// <summary>
    /// The message key.
    /// </summary>
    public TKey? Key
    {
        get; init;
    }

    /// <summary>
    /// The message value.
    /// </summary>
    public required TValue Value
    {
        get; init;
    }

    /// <summary>
    /// Optional headers.
    /// </summary>
    public Headers? Headers
    {
        get; init;
    }

    /// <summary>
    /// When true, the producer records its send span without injecting or replacing
    /// <c>traceparent</c> or <c>tracestate</c> headers. Missing headers stay absent.
    /// The default is false.
    /// </summary>
    public bool PreserveTraceHeaders
    {
        get; init;
    }

    /// <summary>
    /// Optional partition. If not set, partitioner will choose.
    /// </summary>
    public int? Partition
    {
        get
        {
            return _hasPartition ? _partition : null;
        }
        init
        {
            _partition = value.GetValueOrDefault();
            _hasPartition = value.HasValue;
        }
    }

    /// <summary>
    /// Optional timestamp. If not set, current time will be used.
    /// </summary>
    public DateTimeOffset? Timestamp
    {
        get; init;
    }
}

/// <summary>
/// Metadata about a produced record.
/// This is a readonly struct to eliminate per-message heap allocations.
/// </summary>
public readonly record struct RecordMetadata
{
    /// <summary>
    /// The topic the record was produced to.
    /// </summary>
    public required string Topic
    {
        get; init;
    }

    /// <summary>
    /// The partition the record was produced to.
    /// </summary>
    public required int Partition
    {
        get; init;
    }

    /// <summary>
    /// The offset of the record.
    /// </summary>
    public required long Offset
    {
        get; init;
    }

    /// <summary>
    /// The timestamp of the record: the broker's append time on a topic with
    /// <c>message.timestamp.type=LogAppendTime</c>, otherwise the timestamp that was sent, in
    /// milliseconds. With <c>Acks.None</c> the broker returns nothing, so it is the timestamp that was sent.
    /// </summary>
    public required DateTimeOffset Timestamp
    {
        get; init;
    }

    /// <summary>
    /// Size of the serialized key in bytes. Not populated by this client — always 0
    /// (the in-memory testing cluster does populate it). Retained for compatibility;
    /// for byte accounting use the <c>dekaf.producer.sent.bytes</c> metric.
    /// </summary>
    public int KeySize
    {
        get; init;
    }

    /// <summary>
    /// Size of the serialized value in bytes. Not populated by this client — see
    /// <see cref="KeySize"/>.
    /// </summary>
    public int ValueSize
    {
        get; init;
    }
}

/// <summary>
/// Interface for a transaction.
/// </summary>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
public interface ITransaction<TKey, TValue> : IAsyncDisposable
{
    /// <summary>
    /// Produces a message within the transaction.
    /// </summary>
    /// <remarks>
    /// The continuation after awaiting this method runs inline on a broker sender thread
    /// shared by other partitions using that broker connection. Keep code between this
    /// call and the next transactional operation non-blocking and computationally cheap;
    /// synchronous waits or long-running work delay broker-wide send and response processing.
    /// Configure <see cref="ProducerBuilder{TKey,TValue}.WithInlineTransactionCompletions"/>
    /// with <see langword="false"/> to run these continuations asynchronously instead.
    /// </remarks>
    ValueTask<RecordMetadata> ProduceAsync(
        ProducerMessage<TKey, TValue> message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Produces a message to the specified topic within the transaction.
    /// </summary>
    /// <remarks>
    /// <para>See <see cref="ProduceAsync(ProducerMessage{TKey, TValue}, CancellationToken)"/> for
    /// the continuation-inlining behavior shared by all transactional produces.</para>
    /// <para>Implementations may optimize this overload to avoid allocating a
    /// <see cref="ProducerMessage{TKey, TValue}"/> object on the hot path; Dekaf's own
    /// transaction does. On modern TFMs a default implementation forwards to the
    /// <see cref="ProducerMessage{TKey, TValue}"/> overload so existing external
    /// implementations keep compiling and loading; netstandard2.0 cannot express default
    /// interface members, so implementations targeting it must add this member.</para>
    /// </remarks>
    ValueTask<RecordMetadata> ProduceAsync(
        string topic,
        TKey? key,
        TValue value,
        CancellationToken cancellationToken = default)
#if NET
    {
        return ProduceAsync(
            new ProducerMessage<TKey, TValue>
            {
                Topic = topic,
                Key = key,
                Value = value,
            },
            cancellationToken);
    }
#else
        ;
#endif

    /// <summary>
    /// Commits the transaction.
    /// </summary>
    ValueTask CommitAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Flushes all pending records and prepares the transaction for a two-phase commit.
    /// After prepare, only commit, abort, dispose, or producer-level completion are valid.
    /// </summary>
    ValueTask<PreparedTransactionState> PrepareAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Aborts the transaction.
    /// </summary>
    ValueTask AbortAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends offsets to transaction for exactly-once semantics.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// An offset or partition is negative. None of the offsets are added to the transaction.
    /// </exception>
    ValueTask SendOffsetsToTransactionAsync(
        IEnumerable<TopicPartitionOffset> offsets,
        string consumerGroupId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends offsets and current consumer membership to the transaction for exactly-once semantics.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// An offset or partition is negative. None of the offsets are added to the transaction.
    /// </exception>
    ValueTask SendOffsetsToTransactionAsync(
        IEnumerable<TopicPartitionOffset> offsets,
        ConsumerGroupMetadata consumerGroupMetadata,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Identifies a transaction that has been prepared for two-phase commit.
/// </summary>
public readonly record struct PreparedTransactionState(long ProducerId, short ProducerEpoch)
{
    /// <summary>
    /// Empty state used when there is no prepared transaction.
    /// </summary>
    public static PreparedTransactionState Empty { get; } = new(-1, -1);

    /// <summary>
    /// True when this state identifies a prepared transaction.
    /// </summary>
    public bool HasTransaction => ProducerId >= 0 && ProducerEpoch >= 0;

    /// <summary>
    /// Parses the stable string form emitted by <see cref="ToString"/>.
    /// </summary>
    public static PreparedTransactionState Parse(string value)
    {
        if (TryParse(value, out PreparedTransactionState state))
        {
            return state;
        }

        throw new FormatException("Prepared transaction state must be empty or in 'producerId:producerEpoch' form.");
    }

    /// <summary>
    /// Attempts to parse the stable string form emitted by <see cref="ToString"/>.
    /// </summary>
    public static bool TryParse(string? value, out PreparedTransactionState state)
    {
        state = Empty;

        if (string.IsNullOrEmpty(value))
        {
            return true;
        }

        string[] parts = value!.Split(':');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            return false;
        }

        if (!long.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long producerId))
        {
            return false;
        }

        if (!short.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out short producerEpoch))
        {
            return false;
        }

        state = new PreparedTransactionState(producerId, producerEpoch);
        return state.HasTransaction;
    }

    public override string ToString()
    {
        return HasTransaction
            ? string.Concat(
                ProducerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ":",
                ProducerEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture))
            : string.Empty;
    }
}
#endif
