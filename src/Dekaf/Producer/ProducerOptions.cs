using System.Diagnostics;
using System.Net.Security;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol.Records;
using Dekaf.Retry;
using Dekaf.Security;
using Dekaf.Security.Sasl;
using Dekaf.Telemetry;

namespace Dekaf.Producer;

/// <summary>
/// Controls when producer batch storage is allocated.
/// </summary>
public enum BufferMemoryAllocationStrategy
{
    /// <summary>Allocate the full batch arena when a partition batch is created.</summary>
    Full,

    /// <summary>Allocate pooled chunks as records are appended.</summary>
    Incremental
}

/// <summary>
/// Configuration options for the Kafka producer.
/// </summary>
public sealed class ProducerOptions
{
    internal const int DefaultMaxConnectionsPerBroker = 3;
    internal const int IdempotentMaxInFlightRequestsPerConnection = 5;
    internal const int NonIdempotentDefaultMaxInFlightRequestsPerConnection = 100;
    internal const int MaxAllowedMaxInFlightRequestsPerConnection = 1_000_000;
    private int _reconnectBackoffMs = 50;
    private int _reconnectBackoffMaxMs = 1000;
    private bool _isReconnectBackoffMsConfigured;
    private bool _isReconnectBackoffMaxMsConfigured;
    private TimeSpan? _connectionTimeoutMax;

    internal static bool IsBufferMemoryAllocationStrategyDefined(
        BufferMemoryAllocationStrategy strategy)
    {
#if NETSTANDARD2_0
        return Enum.IsDefined(typeof(BufferMemoryAllocationStrategy), strategy);
#else
        return Enum.IsDefined(strategy);
#endif
    }

    /// <summary>
    /// Bootstrap servers (host:port,host:port).
    /// </summary>
    public required IReadOnlyList<string> BootstrapServers
    {
        get; init;
    }

    internal const string DefaultClientId = "dekaf-producer";

    /// <summary>
    /// Client ID.
    /// </summary>
    public string? ClientId
    {
        get; init;
    } = DefaultClientId;

    /// <summary>
    /// Acknowledgment mode.
    /// </summary>
    public Acks Acks
    {
        get; init;
    } = Acks.All;

    /// <summary>
    /// Request timeout in milliseconds. Equivalent to Kafka's <c>request.timeout.ms</c>.
    /// It is sent as the <c>timeout_ms</c> of every ProduceRequest, which is how long the broker
    /// waits for <c>acks=all</c> replication, and it is how long the producer waits for a broker
    /// response unless <see cref="ResponseTimeoutMs"/> sets that separately.
    /// Default is 15000 (15 seconds); a producer created from a shared client defaults to
    /// that client's request timeout instead.
    /// </summary>
    public int RequestTimeoutMs
    {
        get;
        init
        {
            field = value;
            IsRequestTimeoutMsConfigured = true;
        }
    } = DefaultRequestTimeoutMs;

    internal bool IsRequestTimeoutMsConfigured
    {
        get; private init;
    }

    internal const int DefaultRequestTimeoutMs = 15_000;

    /// <summary>
    /// Response timeout in milliseconds: how long the producer waits for a broker response on a
    /// connection before it abandons the request, closes the connection, and retries the batch.
    /// Equivalent to librdkafka's <c>socket.timeout.ms</c>.
    /// Default is <see langword="null"/>, which uses <see cref="RequestTimeoutMs"/>. When set, it must be
    /// at least 1; the producer constructor rejects zero and negative values.
    /// Set it below <see cref="RequestTimeoutMs"/> to detect an unresponsive broker sooner without
    /// shortening the replication wait the broker is asked for. Timed-out batches are retried until
    /// <see cref="DeliveryTimeoutMs"/> expires or <see cref="Retries"/> is exhausted.
    /// </summary>
    public int? ResponseTimeoutMs
    {
        get; init;
    }

    /// <summary>
    /// The client-side response timeout in effect: <see cref="ResponseTimeoutMs"/>, or
    /// <see cref="RequestTimeoutMs"/> when it is not set.
    /// </summary>
    internal int EffectiveResponseTimeoutMs => ResponseTimeoutMs ?? RequestTimeoutMs;

    /// <summary>
    /// Initial delay in milliseconds before reconnecting to a broker after a connection failure.
    /// Equivalent to Kafka's <c>reconnect.backoff.ms</c>. Set to 0 to disable the delay.
    /// When set without <see cref="ReconnectBackoffMaxMs"/>, the maximum uses this value.
    /// </summary>
    public int ReconnectBackoffMs
    {
        get
        {
            return _reconnectBackoffMs;
        }
        init
        {
            _reconnectBackoffMs = value;
            _isReconnectBackoffMsConfigured = true;
        }
    }

    /// <summary>
    /// Maximum delay in milliseconds before reconnecting to a broker after repeated failures.
    /// Equivalent to Kafka's <c>reconnect.backoff.max.ms</c>.
    /// </summary>
    public int ReconnectBackoffMaxMs
    {
        get
        {
            return _reconnectBackoffMaxMs;
        }
        init
        {
            _reconnectBackoffMaxMs = value;
            _isReconnectBackoffMaxMsConfigured = true;
        }
    }

    internal bool IsReconnectBackoffMsConfigured => _isReconnectBackoffMsConfigured;
    internal bool IsReconnectBackoffMaxMsConfigured => _isReconnectBackoffMaxMsConfigured;

    /// <summary>
    /// Maximum idle time in milliseconds before unused broker connections are closed.
    /// Default is 9 minutes, below Kafka's default broker-side 10 minute idle timeout.
    /// Set to -1 to disable client-side idle connection reaping.
    /// </summary>
    public int ConnectionsMaxIdleMs
    {
        get; init;
    } = ConnectionOptions.DefaultConnectionsMaxIdleMs;

    /// <summary>
    /// Maximum time allowed for socket connection setup, including TLS/SASL handshakes.
    /// </summary>
    public TimeSpan ConnectionTimeout
    {
        get; init;
    } = ConnectionOptions.DefaultConnectionTimeout;

    /// <summary>
    /// Maximum connection setup timeout after consecutive failures. Defaults to
    /// <see cref="ConnectionTimeout"/> to preserve fixed-timeout behavior.
    /// Equivalent to Kafka's <c>socket.connection.setup.timeout.max.ms</c>.
    /// </summary>
    public TimeSpan ConnectionTimeoutMax
    {
        get
        {
            return _connectionTimeoutMax ?? ConnectionTimeout;
        }
        init
        {
            _connectionTimeoutMax = value;
        }
    }

    internal bool IsConnectionTimeoutMaxConfigured => _connectionTimeoutMax.HasValue;

    /// <summary>
    /// Whether to enable TCP keepalive on broker sockets.
    /// </summary>
    public bool EnableTcpKeepAlive
    {
        get; init;
    } = ConnectionOptions.DefaultEnableTcpKeepAlive;

    /// <summary>
    /// Idle time before TCP keepalive probes start. Unsupported platforms ignore this.
    /// </summary>
    public TimeSpan TcpKeepAliveTime
    {
        get; init;
    } = ConnectionOptions.DefaultTcpKeepAliveTime;

    /// <summary>
    /// Interval between TCP keepalive probes. Unsupported platforms ignore this.
    /// </summary>
    public TimeSpan TcpKeepAliveInterval
    {
        get; init;
    } = ConnectionOptions.DefaultTcpKeepAliveInterval;

    /// <summary>
    /// Number of TCP keepalive probes before the connection is considered dead.
    /// Unsupported platforms ignore this.
    /// </summary>
    public int TcpKeepAliveRetryCount
    {
        get; init;
    } = ConnectionOptions.DefaultTcpKeepAliveRetryCount;

    /// <summary>
    /// Linger time in milliseconds before sending a batch.
    /// Default is 0 (immediate send), matching the Java Kafka producer default.
    /// Use <see cref="ProducerBuilder{TKey,TValue}.ForHighThroughput"/> to set 100ms
    /// for throughput-oriented workloads.
    /// </summary>
    public int LingerMs
    {
        get; init;
    }

    /// <summary>
    /// Maximum batch size in bytes.
    /// Larger batches improve throughput by reducing batch rotation overhead.
    /// Default is 1MB which handles high-throughput scenarios efficiently.
    /// </summary>
    public int BatchSize
    {
        get; init;
    } = 1048576;

    /// <summary>
    /// Maximum number of records in one batch, or 0 (the default) for no record-count limit.
    /// A batch is sealed for sending when it reaches either this count or <see cref="BatchSize"/>,
    /// whichever comes first, without waiting for <see cref="LingerMs"/>. Use it to bound how many
    /// records one slow or failed batch delays or fails. Equivalent to librdkafka's
    /// <c>batch.num.messages</c>.
    /// </summary>
    public int MaxRecordsPerBatch
    {
        get
        {
            return _maxRecordsPerBatch;
        }
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxRecordsPerBatch = value;
        }
    }

    private readonly int _maxRecordsPerBatch;

    /// <summary>
    /// Total memory buffer size in bytes for pending messages.
    /// When the buffer is full, <see cref="KafkaProducer{TKey,TValue}.FireAsync(ProducerMessage{TKey,TValue})"/> and
    /// <see cref="KafkaProducer{TKey,TValue}.ProduceAsync(ProducerMessage{TKey,TValue}, CancellationToken)"/>
    /// block until space is available (controlled by <see cref="MaxBlockMs"/>).
    /// <para>
    /// <b>Default (auto-tuned):</b> When not set explicitly, this value is derived from a memory
    /// budget, which defaults to 40% of available system memory (respecting container cgroup
    /// limits). A producer created from a <see cref="KafkaClient"/> uses that root client's own budget,
    /// set with <see cref="KafkaClientBuilder.WithMemoryBudget"/>. Any other producer uses the
    /// process-wide <c>DekafMemoryBudget</c>, set with <c>DekafMemoryBudget.SetBudget</c>, which does
    /// not affect root clients. A budget is split across the live producers and consumers that use
    /// it: when both roles exist, producers share 75% and consumers share 25%;
    /// when only one role exists, it gets 100%. Each role's share is divided equally among
    /// its instances, and instances are rebalanced live as producers/consumers are built or
    /// disposed. BufferMemory tracks only records pending in the accumulator, while the
    /// producer's total live footprint (pooled buffers, in-flight batches, pipeline segments)
    /// is several times larger. To keep total resident memory close to the budget target,
    /// auto-tuning assigns each producer a fraction of its per-instance share to BufferMemory
    /// rather than the full share.
    /// </para>
    /// <para>
    /// <b>Explicit override:</b> Setting this property or calling <c>WithBufferMemory()</c> opts this
    /// producer out of auto-tuning. The explicit amount is subtracted from the budget the producer
    /// would otherwise use before auto-tuned instances are sized, so explicit overrides still count
    /// against that budget.
    /// </para>
    /// <para>
    /// <b>Tuning guidance:</b> Increase this value if produce calls frequently wait for
    /// buffer space. For high-throughput scenarios, 1-2GB may be appropriate.
    /// Decrease it to limit memory usage in
    /// low-throughput or memory-constrained environments.
    /// </para>
    /// </summary>
    public ulong BufferMemory
    {
        get;
        init
        {
            field = value;
            IsBufferMemoryConfigured = true;
        }
    } = 256L * 1024 * 1024;

    internal bool IsBufferMemoryConfigured
    {
        get; private init;
    }

    /// <summary>
    /// Maximum number of records the producer buffers, or 0 (the default) for no record-count limit.
    /// A record counts from the moment it is appended until its batch is delivered or fails.
    /// When this many records are buffered,
    /// <see cref="KafkaProducer{TKey,TValue}.FireAsync(ProducerMessage{TKey,TValue})"/> and
    /// <see cref="KafkaProducer{TKey,TValue}.ProduceAsync(ProducerMessage{TKey,TValue}, CancellationToken)"/>
    /// wait exactly as when <see cref="BufferMemory"/> is full (bounded by <see cref="MaxBlockMs"/>).
    /// Use it to bound how many records are lost or resent if the process stops, independent of
    /// record size. Equivalent to librdkafka's <c>queue.buffering.max.messages</c>.
    /// </summary>
    public int MaxBufferedRecords
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }

    /// <summary>
    /// Controls whether each partition batch reserves its full arena immediately or grows
    /// from pooled chunks as records are appended. Default is <see cref="BufferMemoryAllocationStrategy.Full"/>.
    /// </summary>
    public BufferMemoryAllocationStrategy BufferMemoryAllocationStrategy
    {
        get; init;
    }

    /// <summary>
    /// True when BufferMemory was auto-tuned from a memory budget.
    /// False when the user explicitly set BufferMemory via WithBufferMemory().
    /// </summary>
    internal bool IsAutoTuned
    {
        get; init;
    }

    /// <summary>
    /// Soft target, in milliseconds, for per-broker producer delivery latency (append to
    /// broker acknowledgement). Configured <see cref="LingerMs"/> is the caller's chosen
    /// batching delay, so the controller governs the remainder (target minus linger, never
    /// below half the target) as controllable queueing latency; broker round-trip time is
    /// excluded from the governed sample. Controls a per-broker logical-byte congestion window. The controller probes upward
    /// and downward to find the smallest window that preserves acknowledged goodput; upward
    /// growth is retained only when goodput improves without controllable queue-delay growth.
    /// Persistent delay causes a fast decrease. Every record reserves the window before
    /// entering a batch, so concurrent partitions cannot overshoot it. When the window is
    /// full, admission blocks like <see cref="BufferMemory"/> exhaustion (subject to
    /// <see cref="MaxBlockMs"/> and cancellation).
    /// Before the first successful broker acknowledgement, admission is limited to one
    /// configured batch per current connection; acknowledgements then open the adaptive
    /// window by doubling once per fully acknowledged response pass. While the controller's
    /// measured queueing delay exceeds this target, window growth is withheld and
    /// goodput-guarded shrink experiments run preferentially, so standing queueing delay
    /// converges toward the target wherever the broker's drain capacity allows it.
    /// <see cref="Acks.None"/> keeps the normal controller window because no acknowledgement
    /// can end the startup phase.
    /// Set to 0 to disable the bound entirely. Default: 10.
    /// </summary>
    public int DeliveryLatencyTargetMs
    {
        get
        {
            return _deliveryLatencyTargetMs;
        }
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _deliveryLatencyTargetMs = value;
        }
    }

    private readonly int _deliveryLatencyTargetMs = 10;

    /// <summary>
    /// Compression type.
    /// </summary>
    public CompressionType CompressionType
    {
        get; init;
    } = CompressionType.None;

    /// <summary>
    /// Compression level for the configured compression codec.
    /// When null, the codec's default level is used.
    /// The level applies only to this producer and is validated during construction.
    /// Valid ranges depend on the compression type:
    /// - Gzip: 0-9 (0 = no compression, 9 = best compression)
    /// - LZ4: 0-12 (0 = fast, 12 = max compression)
    /// - Zstd: 1-22 (1 = fast, 22 = best compression)
    /// - Snappy: not supported (fixed algorithm, this value is ignored)
    /// </summary>
    public int? CompressionLevel
    {
        get; init;
    }

    private int _maxInFlightRequestsPerConnection = IdempotentMaxInFlightRequestsPerConnection;
    private bool _isMaxInFlightRequestsPerConnectionConfigured;

    /// <summary>
    /// Maximum in-flight requests per connection.
    /// For idempotent producers (the default), values greater than 1 allow multiple batches
    /// per partition to be in-flight simultaneously. Kafka caps idempotent and transactional
    /// producers at 5. When idempotence is disabled and this value is not explicitly set,
    /// Dekaf uses 100 to keep the non-idempotent pipeline full.
    /// <para>
    /// Non-idempotent producers can also pipeline same-partition batches on their affined
    /// connection. This improves throughput, but an earlier request that fails after a later
    /// request was written can be retried after that later record and reorder the partition.
    /// Enable idempotence or set this value to 1 when retry-safe ordering is required.
    /// </para>
    /// </summary>
    public int MaxInFlightRequestsPerConnection
    {
        get
        {
            return _maxInFlightRequestsPerConnection;
        }
        init
        {
            _maxInFlightRequestsPerConnection = value;
            _isMaxInFlightRequestsPerConnectionConfigured = true;
        }
    }

    internal bool IsMaxInFlightRequestsPerConnectionConfigured => _isMaxInFlightRequestsPerConnectionConfigured;

    internal static int ResolveMaxInFlightRequestsPerConnection(int? configuredMaxInFlight, bool enableIdempotence)
    {
        int maxInFlight = configuredMaxInFlight
            ?? (enableIdempotence
                ? IdempotentMaxInFlightRequestsPerConnection
                : NonIdempotentDefaultMaxInFlightRequestsPerConnection);

        return enableIdempotence
            ? Math.Min(maxInFlight, IdempotentMaxInFlightRequestsPerConnection)
            : maxInFlight;
    }

    /// <summary>
    /// Number of connections to maintain per broker for parallel request handling.
    /// When set greater than 1, dense broker-partition affinity distributes partitions
    /// across connections while preserving per-partition ordering.
    /// <para>
    /// For transactional producers (<see cref="TransactionalId"/> is set), this must be 1
    /// because transaction coordinator requests require a single connection per broker.
    /// Setting this greater than 1 with a transactional ID will throw an
    /// <see cref="InvalidOperationException"/> at build time.
    /// </para>
    /// Default is 1. Use adaptive scaling (<see cref="EnableAdaptiveConnections"/>) for
    /// automatic connection scaling based on buffer pressure.
    /// </summary>
    public int ConnectionsPerBroker
    {
        get; init;
    } = 1;

    /// <summary>
    /// Maximum number of times a batch is resent after a retriable failure of a request that
    /// reached the broker; the batch then fails with a
    /// <see cref="Dekaf.Errors.ProduceException"/> carrying the last error. <see cref="DeliveryTimeoutMs"/> still bounds the total time, and is the
    /// only bound at the default of <see cref="int.MaxValue"/>. A send that fails before the
    /// request is written does not count. Must be at least 1 when
    /// <see cref="EnableIdempotence"/> is set. With idempotence disabled and
    /// <see cref="MaxInFlightRequestsPerConnection"/> greater than 1, retries can reorder
    /// records within a partition. Enable idempotence or use one in-flight request when
    /// retry-safe ordering is required.
    /// </summary>
    public int Retries
    {
        get; init;
    } = int.MaxValue;

    /// <summary>
    /// Retry backoff in milliseconds.
    /// </summary>
    public int RetryBackoffMs
    {
        get; init;
    } = 100;

    /// <summary>
    /// Maximum retry backoff in milliseconds.
    /// </summary>
    public int RetryBackoffMaxMs
    {
        get; init;
    } = 1000;

    /// <summary>
    /// Delivery timeout in milliseconds.
    /// </summary>
    public int DeliveryTimeoutMs
    {
        get;
        init
        {
            field = value;
            IsDeliveryTimeoutMsConfigured = true;
        }
    } = 120000;

    internal bool IsDeliveryTimeoutMsConfigured
    {
        get; private init;
    }

    /// <summary>
    /// <see cref="DeliveryTimeoutMs"/> converted to <see cref="Stopwatch"/> ticks.
    /// Cached on first access to avoid repeated floating-point multiply.
    /// </summary>
    private long _deliveryTimeoutTicks;
    internal long DeliveryTimeoutTicks =>
        _deliveryTimeoutTicks != 0 ? _deliveryTimeoutTicks
        : (_deliveryTimeoutTicks = (long)(DeliveryTimeoutMs * (Stopwatch.Frequency / 1000.0)));

    /// <summary>
    /// <see cref="EffectiveResponseTimeoutMs"/> converted to <see cref="Stopwatch"/> ticks.
    /// Cached on first access to avoid repeated floating-point multiply.
    /// </summary>
    private long _responseTimeoutTicks;
    internal long ResponseTimeoutTicks =>
        _responseTimeoutTicks != 0 ? _responseTimeoutTicks
        : (_responseTimeoutTicks = (long)(EffectiveResponseTimeoutMs * (Stopwatch.Frequency / 1000.0)));

    /// <summary>
    /// Enables idempotent producer mode, which ensures that messages are delivered exactly once
    /// to a particular topic partition during the lifetime of a single producer session.
    /// <para>
    /// Idempotence is enabled by default for safety. When enabled, the producer obtains a
    /// producer ID from the broker and assigns sequence numbers to each batch, allowing the
    /// broker to deduplicate retried messages.
    /// </para>
    /// <para>
    /// Disabling idempotence reduces overhead slightly (no <c>InitProducerId</c> call during
    /// initialization, no sequence number tracking) but allows duplicate messages on retry.
    /// </para>
    /// <para>
    /// Cannot be disabled when <see cref="TransactionalId"/> is set, because transactions
    /// require idempotence for correctness.
    /// </para>
    /// </summary>
    public bool EnableIdempotence
    {
        get; init;
    } = true;

    /// <summary>
    /// Transactional ID for exactly-once semantics. Null disables transactions; a configured ID must not be empty or whitespace.
    /// </summary>
    public string? TransactionalId
    {
        get; init;
    }

    /// <summary>
    /// Whether transactional produce continuations run inline on the broker sender thread.
    /// Disable this when continuation code may block or perform long-running synchronous work.
    /// Default is true for maximum transactional throughput.
    /// </summary>
    public bool InlineTransactionCompletions
    {
        get; init;
    } = true;

    /// <summary>
    /// Enables KIP-939 two-phase commit participation for transactional producers.
    /// Requires broker support for <c>transaction.version</c> 3 and InitProducerId v6.
    /// </summary>
    public bool EnableTwoPhaseCommit
    {
        get; init;
    }

    /// <summary>
    /// Transaction timeout in milliseconds.
    /// </summary>
    public int TransactionTimeoutMs
    {
        get; init;
    } = 60000;

    /// <summary>
    /// Time budget in milliseconds for producer disposal (close).
    /// The budget is split into two phases:
    /// <list type="bullet">
    ///   <item><description>
    ///     <b>Graceful phase</b> (40% of the budget): flushes pending messages to Kafka and waits
    ///     for the sender to drain remaining batches.
    ///   </description></item>
    ///   <item><description>
    ///     <b>Forceful phase</b> (remaining time): cancels in-flight work and disposes
    ///     broker senders, with sub-phase timeouts derived from the remaining budget.
    ///   </description></item>
    /// </list>
    /// The budget is a target, not a strict deadline: cleanup still runs when the budget is used up,
    /// so disposal can take longer.
    /// Set to 0 for no timeout (wait indefinitely). Default is 30 seconds.
    /// </summary>
    public int CloseTimeoutMs
    {
        get; init;
    } = 30000;

    /// <summary>
    /// Maximum time in milliseconds that <see cref="KafkaProducer{TKey,TValue}.ProduceAsync(ProducerMessage{TKey,TValue}, CancellationToken)"/>
    /// and <see cref="KafkaProducer{TKey,TValue}.FireAsync(ProducerMessage{TKey,TValue})"/> will block
    /// when the producer's buffer is full or metadata is unavailable.
    /// <para>
    /// This controls how long the producer waits for buffer space (backpressure), initial
    /// metadata when producing to a new topic for the first time, and transaction coordinator
    /// operations such as initialization, offset commits, commit, and abort.
    /// </para>
    /// <para>
    /// If the timeout expires, a <see cref="Errors.KafkaTimeoutException"/> is thrown with a descriptive message.
    /// </para>
    /// <para>
    /// Equivalent to Kafka's <c>max.block.ms</c> configuration. Must be positive.
    /// Default is 60000ms (60 seconds).
    /// </para>
    /// </summary>
    public int MaxBlockMs
    {
        get
        {
            return _maxBlockMs;
        }
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxBlockMs = value;
        }
    }

    private readonly int _maxBlockMs = 60000;

    /// <summary>
    /// Maximum time in milliseconds that a produce call waits for a topic that brokers report as
    /// missing, or <see langword="null"/> (the default) to wait up to <see cref="MaxBlockMs"/>.
    /// <para>
    /// A new topic takes a moment to reach every broker, so a missing topic is looked up again until
    /// this time has passed. The call then fails with
    /// <see cref="Protocol.ErrorCode.UnknownTopicOrPartition"/>. <c>0</c> fails on the first such answer;
    /// with topic auto-creation enabled, allow enough time for the broker to create the topic.
    /// </para>
    /// <para>
    /// Only time during which brokers report the topic missing counts. Buffer backpressure and an
    /// unreachable cluster are bounded by <see cref="MaxBlockMs"/> alone, which also remains the upper
    /// limit of this wait. If a metadata request is unanswered when this time ends, the call waits for
    /// its outcome, so that an outage is not reported as a missing topic.
    /// </para>
    /// <para>
    /// Equivalent to librdkafka's <c>topic.metadata.propagation.max.ms</c>. Must not be negative.
    /// </para>
    /// </summary>
    public int? TopicMetadataPropagationTimeoutMs
    {
        get
        {
            return _topicMetadataPropagationTimeoutMs;
        }
        init
        {
            if (value is { } timeoutMs)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs, nameof(value));
            }

            _topicMetadataPropagationTimeoutMs = value;
        }
    }

    private readonly int? _topicMetadataPropagationTimeoutMs;

    /// <summary>
    /// Maximum size of a produce request in bytes, Kafka's <c>max.request.size</c>. Default is 1048576 (1 MiB).
    /// </summary>
    /// <remarks>
    /// <para>
    /// This also limits the size of a single record. The producer checks each record against it using the
    /// record's uncompressed encoded size, plus the batch and request overhead, before compression runs.
    /// A record that is too large fails with <see cref="Protocol.ErrorCode.MessageTooLarge"/>, even if it
    /// would compress to well below the broker's limits. Java's <c>max.request.size</c> behaves the same way.
    /// </para>
    /// <para>
    /// The broker's <c>message.max.bytes</c> and the topic's <c>max.message.bytes</c> apply to the record
    /// batch as the broker receives it, which is after compression. Compression therefore helps a record pass
    /// the broker limits but not this one: to send records whose uncompressed size is larger than this value,
    /// raise it, even when compression brings them under the broker limits.
    /// </para>
    /// </remarks>
    public int MaxRequestSize
    {
        get; init;
    } = 1048576;

    internal Func<string, bool>? HashEmptyKeysForTopic
    {
        get; init;
    }

    /// <summary>
    /// Partitioner type.
    /// </summary>
    public PartitionerType Partitioner
    {
        get; init;
    } = PartitionerType.Default;

    /// <summary>
    /// Custom partitioner instance. When set, this takes precedence over <see cref="Partitioner"/>.
    /// </summary>
    public IPartitioner? CustomPartitioner
    {
        get; init;
    }

    /// <summary>
    /// Whether built-in sticky partitioning adapts partition choice to queued broker load.
    /// Equivalent to Kafka's <c>partitioner.adaptive.partitioning.enable</c>. Default is true.
    /// Has no effect when <see cref="CustomPartitioner"/> is set.
    /// </summary>
    public bool EnableAdaptivePartitioning
    {
        get; init;
    } = true;

    /// <summary>
    /// Milliseconds a partition may stay backed up before adaptive partitioning treats it as unavailable.
    /// Set to 0 to disable availability exclusion. Equivalent to Kafka's
    /// <c>partitioner.availability.timeout.ms</c>. Default is 0.
    /// </summary>
    public int PartitionerAvailabilityTimeoutMs
    {
        get; init;
    }

    /// <summary>
    /// When true, built-in default partitioning ignores message keys and uses uniform sticky partitioning.
    /// Equivalent to Kafka's <c>partitioner.ignore.keys</c>. Default is false.
    /// Has no effect when <see cref="CustomPartitioner"/> is set.
    /// </summary>
    public bool IgnorePartitionerKeys
    {
        get; init;
    }

    /// <summary>
    /// Logical rack ID of this producer. Used by rack-aware built-in partitioning.
    /// Equivalent to Kafka's <c>client.rack</c> configuration.
    /// </summary>
    public string? ClientRack
    {
        get; init;
    }

    /// <summary>
    /// Whether built-in default and sticky partitioners prefer partitions whose leaders
    /// are in <see cref="ClientRack"/>. Falls back to all partitions when no local leader is usable.
    /// Equivalent to Kafka's <c>partitioner.rack.aware</c>. Default is false.
    /// Has no effect when <see cref="CustomPartitioner"/> is set.
    /// </summary>
    public bool EnableRackAwarePartitioning
    {
        get; init;
    }

    /// <summary>
    /// Use TLS.
    /// </summary>
    public bool UseTls
    {
        get; init;
    }

    /// <summary>
    /// TLS configuration for SSL/mTLS connections.
    /// When set, <see cref="UseTls"/> is automatically enabled.
    /// </summary>
    public TlsConfig? TlsConfig
    {
        get; init;
    }

    /// <summary>
    /// Custom TLS certificate validation callback.
    /// </summary>
    public RemoteCertificateValidationCallback? RemoteCertificateValidationCallback
    {
        get; init;
    }

    /// <summary>
    /// SASL authentication mechanism.
    /// </summary>
    public SaslMechanism SaslMechanism
    {
        get; init;
    } = SaslMechanism.None;

    /// <summary>
    /// SASL username for PLAIN and SCRAM authentication.
    /// </summary>
    public string? SaslUsername
    {
        get; init;
    }

    /// <summary>
    /// SASL password for PLAIN and SCRAM authentication.
    /// </summary>
    public string? SaslPassword
    {
        get; init;
    }

    /// <summary>
    /// Dynamic credential provider for PLAIN and SCRAM authentication.
    /// </summary>
    public Func<CancellationToken, ValueTask<SaslCredentials>>? SaslCredentialProvider
    {
        get; init;
    }

    internal bool UsesClientOwnedDynamicSaslCredentials
    {
        get; init;
    }
    internal bool UsesDynamicSaslCredentials =>
        SaslCredentialProvider is not null || UsesClientOwnedDynamicSaslCredentials;

    /// <summary>
    /// Whether SCRAM authentication uses Kafka delegation token credentials.
    /// </summary>
    public bool SaslScramTokenAuth
    {
        get; init;
    }

    private int _saslScramMaxIterations = ScramAuthenticator.DefaultMaxIterations;

    /// <summary>
    /// Maximum server-requested SCRAM PBKDF2 iterations. Defaults to 1,000,000.
    /// Must be positive; raise deliberately when a broker uses a higher count.
    /// Applies to both password and delegation-token SCRAM authentication.
    /// </summary>
    public int SaslScramMaxIterations
    {
        get
        {
            return _saslScramMaxIterations;
        }
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _saslScramMaxIterations = value;
        }
    }

    /// <summary>
    /// GSSAPI (Kerberos) configuration. Required when SaslMechanism is Gssapi.
    /// </summary>
    public GssapiConfig? GssapiConfig
    {
        get; init;
    }

    /// <summary>
    /// OAuth bearer token configuration for OAUTHBEARER authentication.
    /// </summary>
    public OAuthBearerConfig? OAuthBearerConfig
    {
        get; init;
    }

    /// <summary>
    /// Custom OAuth bearer token provider function for OAUTHBEARER authentication.
    /// Takes precedence over <see cref="OAuthBearerConfig"/> if both are specified.
    /// </summary>
    public Func<CancellationToken, ValueTask<OAuthBearerToken>>? OAuthBearerTokenProvider
    {
        get; init;
    }

    /// <summary>
    /// AWS_MSK_IAM configuration.
    /// </summary>
    public AwsMskIamConfig? AwsMskIamConfig
    {
        get; init;
    }

    /// <summary>
    /// Socket send buffer size in bytes. Set to 0 to use system default.
    /// Larger buffers can improve throughput for high-volume producers.
    /// </summary>
    public int SocketSendBufferBytes
    {
        get; init;
    }

    /// <summary>
    /// Socket receive buffer size in bytes. Set to 0 to use system default.
    /// </summary>
    public int SocketReceiveBufferBytes
    {
        get; init;
    }

    /// <summary>
    /// Maximum size of the internal ValueTaskSource pool.
    /// Higher values reduce allocations in high-throughput scenarios but use more memory.
    /// Default is 0, which auto-calculates from <see cref="BufferMemory"/> / <see cref="BatchSize"/>
    /// to scale with the expected concurrency level. Set an explicit positive value to override.
    /// For the default BufferMemory and BatchSize settings, the auto-calculated value is 65,536 (MaxAutoPoolSize).
    /// </summary>
    public int ValueTaskSourcePoolSize
    {
        get; init;
    }

    /// <summary>
    /// Capacity in bytes of the per-batch arena that records are encoded into at append time.
    /// Default is 0, which uses BatchSize + 12.5% margin as the arena capacity — the margin
    /// provides headroom so a record appended near the batch-size boundary still fits.
    /// Values below the default are rejected (records encode directly into the arena, so a
    /// smaller arena would silently cap batch fill below BatchSize). Set a larger value for
    /// workloads where individual records regularly exceed BatchSize, to avoid re-renting a
    /// larger arena for those batches.
    /// </summary>
    public int ArenaCapacity
    {
        get; init;
    } = 0;

    internal const int ArenaOverflowMarginDivisor = 8;

    internal static int GetMinimumArenaCapacity(int batchSize)
    {
        return (int)Math.Min((long)batchSize + batchSize / ArenaOverflowMarginDivisor, int.MaxValue);
    }

    internal static int GetEffectiveArenaCapacity(int batchSize, int arenaCapacity)
    {
        int minimum = GetMinimumArenaCapacity(batchSize);
        return arenaCapacity > 0 ? arenaCapacity : minimum;
    }

    internal static void ValidateRetries(bool enableIdempotence, int retries)
    {
        if (enableIdempotence && retries < 1)
        {
            throw new InvalidOperationException("Retries must be at least 1 when idempotence is enabled. Idempotence relies on retries to deliver each batch exactly once; disable idempotence to send without retries.");
        }
    }

    internal static void ValidateResponseTimeout(int? responseTimeoutMs)
    {
        if (responseTimeoutMs is int value)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, nameof(ResponseTimeoutMs));
        }
    }

    internal static void ValidateArenaCapacity(int batchSize, int arenaCapacity)
    {
        if (arenaCapacity == 0)
        {
            return;
        }

        int minimum = GetMinimumArenaCapacity(batchSize);
        if (arenaCapacity < minimum)
        {
            throw new InvalidOperationException(
                $"ArenaCapacity ({arenaCapacity}) must be 0 or at least {minimum} bytes for BatchSize {batchSize}. " +
                "Records are encoded directly into the arena, so smaller arenas can cap batch fill below BatchSize.");
        }
    }

    /// <summary>
    /// Initial capacity for record arrays in partition batches.
    /// When 0 (default), automatically computed from <see cref="BatchSize"/> to minimize
    /// array resizing. Set explicitly to override: lower values reduce memory for applications
    /// with many small batches, higher values reduce resizing for high-throughput scenarios.
    /// </summary>
    public int InitialBatchRecordCapacity
    {
        get; init;
    } = 0;

    internal const int DefaultMetadataMaxIdleMs = 300_000;

    /// <summary>
    /// How long this producer retains its interest in an unused topic. Pending deliveries retain their routes. Defaults to five minutes.
    /// </summary>
    public int MetadataMaxIdleMs
    {
        get; init;
    } = DefaultMetadataMaxIdleMs;

    /// <summary>
    /// Maximum age of cluster metadata in milliseconds before the client refreshes it in the background.
    /// Equivalent to Kafka's <c>metadata.max.age.ms</c>. Must be between 1 and 4294967294 (about 49.7 days);
    /// the .NET Standard 2.0 build allows at most 2147483647 (about 24.8 days).
    /// Default is 900000 (15 minutes).
    /// </summary>
    /// <remarks>
    /// A <see cref="MetadataOptions"/> passed to the client constructor overrides this value.
    /// </remarks>
    public long MetadataMaxAgeMs
    {
        get; init;
    } = ConnectionOptionValidation.DefaultMetadataMaxAgeMs;

    /// <summary>
    /// Strategy for recovering cluster metadata when all known brokers become unavailable.
    /// <see cref="MetadataRecoveryStrategy.Rebootstrap"/> re-resolves bootstrap server DNS
    /// to discover new broker IPs, which is critical in cloud environments where broker IPs
    /// change during rolling upgrades.
    /// Default is <see cref="MetadataRecoveryStrategy.Rebootstrap"/>.
    /// </summary>
    public MetadataRecoveryStrategy MetadataRecoveryStrategy
    {
        get; init;
    } = MetadataRecoveryStrategy.Rebootstrap;

    /// <summary>
    /// Whether new broker connections verify the expected cluster and node identity (KIP-1242).
    /// Default is true; ignored when <see cref="MetadataRecoveryStrategy"/> is
    /// <see cref="MetadataRecoveryStrategy.None"/>.
    /// </summary>
    public bool MetadataClusterCheckEnabled
    {
        get; init;
    } = true;

    /// <summary>
    /// Whether topic metadata lookups ask the broker to auto-create missing topics
    /// (Java's <c>allow.auto.create.topics</c>). The broker creates a topic only when its
    /// <c>auto.create.topics.enable</c> is also true. Default is true.
    /// </summary>
    public bool AllowAutoCreateTopics
    {
        get; init;
    } = true;

    /// <summary>
    /// How long in milliseconds to wait before triggering a rebootstrap when all known brokers
    /// are unavailable. Only applies when <see cref="MetadataRecoveryStrategy"/> is
    /// <see cref="MetadataRecoveryStrategy.Rebootstrap"/>.
    /// Default is 300000 (5 minutes).
    /// </summary>
    public int MetadataRecoveryRebootstrapTriggerMs
    {
        get; init;
    } = 300000;

    /// <summary>
    /// Controls how broker hostnames are resolved before connecting.
    /// </summary>
    public ClientDnsLookup ClientDnsLookup
    {
        get; init;
    } = ClientDnsLookup.UseAllDnsIps;

    /// <summary>
    /// Maximum time in milliseconds spent retrying initial bootstrap DNS resolution.
    /// Corresponds to Kafka's <c>bootstrap.resolve.timeout.ms</c>, but defaults to 120000 (the original
    /// KIP-909 value) where Kafka 4.4 defaults to 0. Zero resolves once with no deadline.
    /// </summary>
    public int BootstrapResolveTimeoutMs
    {
        get; init;
    } = 120000;

    /// <summary>
    /// Proxy used to reach brokers, or null to connect directly. See <see cref="ProxyConfig"/>.
    /// </summary>
    public ProxyConfig? Proxy
    {
        get; init;
    }

    internal ClientDnsEndpointResolver DnsResolver
    {
        get; init;
    } = ClientDnsEndpointResolver.Default;

    /// <summary>
    /// Application-level retry policy for <see cref="KafkaProducer{TKey,TValue}.ProduceAsync(ProducerMessage{TKey,TValue}, CancellationToken)"/>.
    /// When set, retriable exceptions that escape the internal protocol-level retries will be
    /// retried according to this policy. When <c>null</c>, no application-level retries occur.
    /// </summary>
    public IRetryPolicy? RetryPolicy
    {
        get; init;
    }

    /// <summary>
    /// Application metrics registered for broker telemetry subscriptions.
    /// </summary>
    public IReadOnlyList<ApplicationTelemetryMetric> ApplicationMetrics
    {
        get; init;
    } = [];

    /// <summary>
    /// Listener notified when broker connectivity changes or the client hits a fatal error, or
    /// <see langword="null"/> for none. See <see cref="Dekaf.Diagnostics.IClientStateListener"/>.
    /// </summary>
    public Dekaf.Diagnostics.IClientStateListener? ClientStateListener
    {
        get; init;
    }

    /// <summary>
    /// Whether the client pushes its metrics to the cluster through KIP-714 client telemetry
    /// (Java's <c>enable.metrics.push</c>). When false, the client sends no
    /// <c>GetTelemetrySubscriptions</c> or <c>PushTelemetry</c> requests. Default is true.
    /// </summary>
    public bool EnableMetricsPush
    {
        get; init;
    } = true;

    /// <summary>
    /// Enables troubleshooting-only delivery diagnostics for live producer batches.
    /// Disabled by default to avoid diagnostic bookkeeping in normal producer runs.
    /// </summary>
    internal bool EnableDeliveryDiagnostics
    {
        get; init;
    }

    /// <summary>
    /// Test seam for broker-free allocation gates: skips the ActivitySource listener check on
    /// the componentwise produce path so a gate can pin the no-listener fast path (the shape
    /// the stress lanes measure) even when the test host installs a process-wide
    /// sample-everything ActivityListener (e.g. TUnit's OTel span tracker). Never set outside
    /// allocation-gate tests; setting it suppresses produce span creation for the componentwise
    /// overloads.
    /// </summary>
    internal bool SkipProduceActivityListenerCheckForTesting
    {
        get; init;
    }

    /// <summary>
    /// Enable adaptive connection scaling based on buffer pressure.
    /// When enabled, the producer will automatically increase connections per broker
    /// when sustained buffer backpressure is detected, improving drain throughput.
    /// <para>
    /// Applies to idempotent and acknowledged non-idempotent producers. Idempotent producers
    /// use dense broker-partition affinity to preserve per-partition sequence ordering
    /// across multiple connections, so adaptive scaling is safe.
    /// </para>
    /// <para>
    /// Automatically disabled for transactional producers (<see cref="TransactionalId"/> is set),
    /// because transaction coordinator requests require a single connection per broker, and for
    /// <c>Acks.None</c>, because no broker acknowledgement establishes a safe remapping boundary.
    /// </para>
    /// Default: true.
    /// </summary>
    public bool EnableAdaptiveConnections
    {
        get; init;
    } = true;

    /// <summary>
    /// Maximum connections per broker when adaptive scaling is enabled.
    /// The producer will not scale beyond this limit regardless of buffer pressure.
    /// Must be at least 1. Default: 3.
    /// </summary>
    public int MaxConnectionsPerBroker
    {
        get
        {
            return _maxConnectionsPerBroker ?? DefaultMaxConnectionsPerBroker;
        }
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxConnectionsPerBroker = value;
        }
    }

    private readonly int? _maxConnectionsPerBroker;

    internal bool IsMaxConnectionsPerBrokerConfigured => _maxConnectionsPerBroker.HasValue;

    /// <summary>
    /// Test-only override for the adaptive-scaling cooldown window (milliseconds).
    /// Null uses the production constant. Internal so unit tests can drive scale
    /// cycles without waiting minutes; not part of the public API.
    /// </summary>
    internal long? ScaleCooldownMsOverride
    {
        get; init;
    }

    /// <summary>
    /// Test-only override for the sustained-low-utilization window (milliseconds)
    /// required before a scale-down. Null uses the production constant.
    /// </summary>
    internal long? ScaleDownSustainedMsOverride
    {
        get; init;
    }

    /// <summary>
    /// Test-only override for the unacked-byte budget ceiling (bytes). Null derives the
    /// ceiling from <see cref="BatchSize"/> and the connection count. Internal so unit
    /// tests can bind the admission gate with small payloads; not part of the public API.
    /// </summary>
    internal long? UnackedByteBudgetCapOverride
    {
        get; init;
    }

    /// <summary>
    /// Producer interceptors, called in order during the produce pipeline.
    /// Interceptors are called on the hot path (OnSend) and on acknowledgement (OnAcknowledgement).
    /// Interceptor exceptions are caught and logged, not propagated.
    /// </summary>
    internal IReadOnlyList<object>? Interceptors
    {
        get; init;
    }
}

/// <summary>
/// Acknowledgment modes.
/// </summary>
public enum Acks
{
    /// <summary>
    /// No acknowledgment (fire and forget).
    /// </summary>
    None = 0,

    /// <summary>
    /// Leader acknowledgment only.
    /// </summary>
    Leader = 1,

    /// <summary>
    /// All in-sync replicas must acknowledge.
    /// </summary>
    All = -1
}

/// <summary>
/// Partitioner types.
/// </summary>
public enum PartitionerType
{
    /// <summary>
    /// Default partitioner (hash key or sticky null keys).
    /// </summary>
    Default,

    /// <summary>
    /// Sticky partitioner (sticks to partition for null keys).
    /// </summary>
    Sticky,

    /// <summary>
    /// Round-robin partitioner.
    /// </summary>
    RoundRobin,

    /// <summary>
    /// Random partitioner.
    /// </summary>
    Random,

    /// <summary>
    /// librdkafka consistent partitioner (CRC32 hash; null and empty keys map to one partition).
    /// </summary>
    Consistent,

    /// <summary>
    /// librdkafka consistent_random partitioner (CRC32 hash; null and empty keys are random).
    /// </summary>
    ConsistentRandom,

    /// <summary>
    /// librdkafka murmur2 partitioner (Java-compatible Murmur2 hash; null keys map to one partition).
    /// </summary>
    Murmur2,

    /// <summary>
    /// librdkafka murmur2_random partitioner (Java-compatible Murmur2 hash; null keys are random).
    /// </summary>
    Murmur2Random,

    /// <summary>
    /// librdkafka fnv1a partitioner (Sarama-compatible FNV-1a hash; null keys map to one partition).
    /// </summary>
    Fnv1A,

    /// <summary>
    /// librdkafka fnv1a_random partitioner (Sarama-compatible FNV-1a hash; null keys are random).
    /// </summary>
    Fnv1ARandom
}
