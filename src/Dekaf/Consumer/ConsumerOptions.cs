using System.Net.Security;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Retry;
using Dekaf.Security;
using Dekaf.Security.Sasl;
using Dekaf.Telemetry;

namespace Dekaf.Consumer;

/// <summary>
/// Controls when a consumed record's offset is staged (stored) for commit under
/// automatic offset storage (<see cref="ConsumerOptions.EnableAutoOffsetStore"/>).
/// </summary>
public enum OffsetStoreTiming
{
    /// <summary>
    /// A record's offset is staged only once the application has demonstrably moved past it —
    /// by requesting the next record or batch, or committing explicitly.
    /// A record whose processing throws out of the consume loop is never staged and is
    /// redelivered after a restart or rebalance. This is the default and gives at-least-once
    /// delivery for sequential consume loops. Applying
    /// <see cref="ConsumerExtensions.Batch{TKey, TValue}"/> directly to
    /// <see cref="KafkaConsumer{TKey, TValue}.ConsumeAsync(CancellationToken)"/> defers proof
    /// until the next application batch is requested. Other read-ahead operators may prove
    /// records before processing; use explicit offset storage or manual commits with them.
    /// </summary>
    AfterProcessing,

    /// <summary>
    /// A record's offset is staged the moment it is delivered to the application, before
    /// processing runs. A record whose processing fails can still be committed, so it is
    /// not redelivered: at-most-once delivery. This matches the Confluent/librdkafka
    /// auto-commit convention and costs additional per-message bookkeeping.
    /// </summary>
    OnDelivery
}

/// <summary>
/// Configuration options for the Kafka consumer.
/// </summary>
public sealed class ConsumerOptions
{
    private readonly long? _fetchBufferMemoryBytes;
    private int _reconnectBackoffMs = 50;
    private int _reconnectBackoffMaxMs = 1000;
    private int _autoCommitIntervalMs = 5000;
    private bool _isReconnectBackoffMsConfigured;
    private bool _isReconnectBackoffMaxMsConfigured;
    private TimeSpan? _connectionTimeoutMax;
    internal const int DefaultMaxConnectionsPerBroker = 4;

    /// <summary>
    /// Bootstrap servers (host:port,host:port).
    /// </summary>
    public required IReadOnlyList<string> BootstrapServers
    {
        get; init;
    }

    internal const string DefaultClientId = "dekaf-consumer";

    /// <summary>
    /// Client ID.
    /// </summary>
    public string? ClientId
    {
        get; init;
    } = DefaultClientId;

    /// <summary>
    /// Consumer group ID.
    /// </summary>
    public string? GroupId
    {
        get; init;
    }

    /// <summary>
    /// Group instance ID for static membership.
    /// </summary>
    public string? GroupInstanceId
    {
        get; init;
    }

    /// <summary>
    /// The server-side partition assignor for KIP-848 group coordination.
    /// Common values are "uniform" and "range".
    /// When null, the broker uses its default assignor.
    /// </summary>
    public string? GroupRemoteAssignor
    {
        get; init;
    }

    /// <summary>
    /// Logical rack ID of this consumer. Brokers use this for rack-aware assignment and
    /// preferred read-replica selection when the cluster has rack metadata configured.
    /// </summary>
    public string? ClientRack
    {
        get; init;
    }

    /// <summary>
    /// Offset commit mode controlling how offsets are stored and committed.
    /// Default is <see cref="OffsetCommitMode.Auto"/>.
    /// </summary>
    public OffsetCommitMode OffsetCommitMode
    {
        get; init;
    } = OffsetCommitMode.Auto;

    /// <summary>
    /// Auto-commit interval in milliseconds. Must be positive; use
    /// <see cref="OffsetCommitMode.Manual"/> to disable automatic commits.
    /// </summary>
    public int AutoCommitIntervalMs
    {
        get
        {
            return _autoCommitIntervalMs;
        }
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _autoCommitIntervalMs = value;
        }
    }

    /// <summary>
    /// Automatically stores each consumed message's next offset for auto-commit.
    /// Disable to call <c>StoreOffset</c> after processing succeeds while keeping
    /// automatic background commits enabled.
    /// </summary>
    public bool EnableAutoOffsetStore
    {
        get; init;
    } = true;

    /// <summary>
    /// Controls when automatically stored offsets become committable.
    /// Default is <see cref="OffsetStoreTiming.AfterProcessing"/> (at-least-once for
    /// sequential consume loops). Use <see cref="OffsetStoreTiming.OnDelivery"/> for
    /// Confluent-style at-most-once staging. Ignored when
    /// <see cref="EnableAutoOffsetStore"/> is false.
    /// </summary>
    public OffsetStoreTiming OffsetStoreTiming
    {
        get; init;
    } = OffsetStoreTiming.AfterProcessing;

    /// <summary>
    /// Auto offset reset behavior.
    /// </summary>
    public AutoOffsetReset AutoOffsetReset
    {
        get; init;
    } = AutoOffsetReset.Latest;

    /// <summary>
    /// Duration used when <see cref="AutoOffsetReset"/> is <see cref="AutoOffsetReset.ByDuration"/>.
    /// </summary>
    public TimeSpan? AutoOffsetResetDuration
    {
        get; init;
    }

    /// <summary>
    /// Optional offset reset behavior for partitions that the group coordinator identifies as
    /// newly expanded through KIP-1327. When unset, <see cref="AutoOffsetReset"/> applies.
    /// Requires ConsumerGroupHeartbeat v2, which no released Kafka version ships yet (Kafka 4.4.0
    /// ships v0-1), so Dekaf does not negotiate it and the base policy currently applies.
    /// </summary>
    public AutoOffsetReset? AutoOffsetResetNewPartitions
    {
        get; init;
    }

    /// <summary>
    /// Duration used when <see cref="AutoOffsetResetNewPartitions"/> is
    /// <see cref="AutoOffsetReset.ByDuration"/>.
    /// </summary>
    public TimeSpan? AutoOffsetResetNewPartitionsDuration
    {
        get; init;
    }

    /// <summary>
    /// Fetch minimum bytes.
    /// </summary>
    public int FetchMinBytes
    {
        get; init;
    } = 1;

    /// <summary>
    /// Fetch maximum bytes.
    /// </summary>
    public int FetchMaxBytes
    {
        get; init;
    } = 52428800;

    /// <summary>
    /// Aggregate raw Fetch response memory limit in bytes across queued and in-flight
    /// requests. Memory is reserved on demand and is not preallocated. Must be at least
    /// <see cref="FetchMaxBytes"/>. Default is 100 MiB.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Kafka may return one record batch larger than the configured fetch limits so a
    /// consumer can make progress. Such an oversized response is admitted only when it is
    /// the pool's sole reservation.
    /// </para>
    /// <para>
    /// This limit counts response bytes as they arrive, which are compressed when the producer
    /// compressed them, and also each compressed batch the consumer decompresses when delivery reaches
    /// its partition's records, until those records are released. Decompressed data may take the total
    /// past the limit; the consumer then fetches no more until the application has consumed enough.
    /// No data is fetched again because of its decompressed size.
    /// </para>
    /// </remarks>
    public long FetchBufferMemoryBytes
    {
        get
        {
            return _fetchBufferMemoryBytes ?? (100L * 1024 * 1024);
        }
        init
        {
            _fetchBufferMemoryBytes = value;
        }
    }

    internal bool IsFetchBufferMemoryConfigured => _fetchBufferMemoryBytes.HasValue;

    /// <summary>
    /// Maximum bytes per partition.
    /// </summary>
    public int MaxPartitionFetchBytes
    {
        get; init;
    } = 1048576;

    /// <summary>
    /// The most bytes one fetched record batch may decompress to. Default is 100 MiB, as librdkafka.
    /// </summary>
    /// <remarks>
    /// A compressed batch is decompressed whole before its records are read, so a small batch of very
    /// compressible data can need far more memory than it takes on the wire. The records before a batch
    /// over this limit are delivered first; then the partition fails with a
    /// <see cref="Dekaf.Errors.ConsumeException"/> naming the batch's offsets, whose
    /// <see cref="Dekaf.Errors.ConsumeException.SkipOffset"/> is the offset after the batch. The partition
    /// stays at the batch until the application seeks to <c>SkipOffset</c> or the limit is raised. It does not
    /// fetch the batch again while the error waits to be delivered. After that it waits
    /// <see cref="RetryBackoffMs"/>, doubling with each repeat of the error for the same batch up to 30
    /// seconds, so an application that keeps consuming without seeking rarely decompresses it. A seek,
    /// rebalance or assignment change starts the doubling over. Under read_committed, a batch of an aborted
    /// transaction is skipped instead, as its records are never delivered. Raise it only for producers that
    /// legitimately write larger batches.
    /// </remarks>
    public int MaxDecompressedBatchBytes
    {
        get; init;
    } = RecordBatch.DefaultMaxDecompressedBatchBytes;

    /// <summary>
    /// The longest time in milliseconds that a broker holds a fetch request while it has fewer
    /// than <see cref="FetchMinBytes"/> bytes to return. Default is 500, as in the Java client
    /// and librdkafka.
    /// </summary>
    /// <remarks>
    /// With the default <see cref="FetchMinBytes"/> of 1, a broker answers as soon as a record
    /// arrives, so this value sets how often a caught-up consumer wakes, not its delivery latency.
    /// A partition that is resumed, sought or assigned while a fetch to the same broker is waiting
    /// can be fetched only after that fetch returns. Lower the value when that matters more than
    /// idle CPU.
    /// </remarks>
    public int FetchMaxWaitMs
    {
        get; init;
    } = 500;

    /// <summary>
    /// Enable KIP-227 incremental fetch sessions when supported by the broker.
    /// </summary>
    public bool EnableFetchSessions
    {
        get; init;
    } = true;

    /// <summary>
    /// Maximum poll records.
    /// </summary>
    public int MaxPollRecords
    {
        get; init;
    } = 500;

    /// <summary>
    /// Maximum poll interval in milliseconds.
    /// </summary>
    public int MaxPollIntervalMs
    {
        get; init;
    } = 300000;

    /// <summary>
    /// Local tolerance for transient heartbeat failures in milliseconds before rejoining the group.
    /// Default is 45000. With the KIP-848 consumer protocol, broker setting
    /// <c>group.consumer.session.timeout.ms</c> controls member eviction; this value is not sent to the broker.
    /// </summary>
    public int SessionTimeoutMs
    {
        get; init;
    } = 45000;

    /// <summary>
    /// Fallback heartbeat interval in milliseconds until the broker supplies an interval. Default is 3000.
    /// With the KIP-848 consumer protocol, the broker controls the heartbeat cadence through
    /// <c>group.consumer.heartbeat.interval.ms</c> and returns it in heartbeat responses.
    /// </summary>
    public int HeartbeatIntervalMs
    {
        get; init;
    } = 3000;

    /// <summary>
    /// Maximum time in milliseconds for the consumer to complete a group rebalance.
    /// Sent to the broker on the initial KIP-848 heartbeat and used to bound the
    /// automatic revoked-offset commit. Default is 60000.
    /// </summary>
    public int RebalanceTimeoutMs
    {
        get; init;
    } = 60000;

    /// <summary>
    /// Isolation level for transactional reads.
    /// </summary>
    /// <remarks>
    /// The default is <see cref="IsolationLevel.ReadUncommitted"/>, which can expose records
    /// from open or aborted transactions. Set <see cref="IsolationLevel.ReadCommitted"/>
    /// to match the default in librdkafka and Confluent.Kafka.
    /// </remarks>
    public IsolationLevel IsolationLevel
    {
        get; init;
    } = IsolationLevel.ReadUncommitted;

    /// <summary>
    /// Request timeout in milliseconds.
    /// </summary>
    public int RequestTimeoutMs
    {
        get; init;
    } = 30000;

    // Allows offset lookup tests to expire either deadline while a rejoin is in flight.
    internal Action<CancellationTokenSource, int>? ScheduleOffsetTimeoutForTest
    {
        get; init;
    }

    /// <summary>
    /// Aggregate timeout in milliseconds for finite consumer API operations.
    /// Equivalent to Kafka's <c>default.api.timeout.ms</c>. Default is 60 seconds.
    /// </summary>
    /// <remarks>
    /// This bounds the complete operation across metadata lookup, coordinator discovery,
    /// retries, and multi-broker fan-out. It does not apply to the long-lived
    /// <c>ConsumeAsync</c>, <c>ConsumeBatchAsync</c>, or <c>ConsumeRawBatchAsync</c> streams.
    /// </remarks>
    public int DefaultApiTimeoutMs
    {
        get; init;
    } = 60000;

    /// <summary>
    /// Initial delay in milliseconds for retrying failed broker requests.
    /// Equivalent to Kafka's <c>retry.backoff.ms</c>.
    /// </summary>
    public int RetryBackoffMs
    {
        get; init;
    } = 100;

    /// <summary>
    /// Maximum delay in milliseconds for retrying repeatedly failed broker requests.
    /// Equivalent to Kafka's <c>retry.backoff.max.ms</c>.
    /// </summary>
    public int RetryBackoffMaxMs
    {
        get; init;
    } = 1000;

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
    /// Whether to verify CRC-32C for consumed record batches. Enabled by default.
    /// </summary>
    public bool CheckCrcs
    {
        get; init;
    } = true;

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
    /// Rebalance listener.
    /// </summary>
    public IRebalanceListener? RebalanceListener
    {
        get; init;
    }

    /// <summary>
    /// Maximum time to await <see cref="IPartitionStopListener.OnPartitionsStoppedAsync"/>
    /// during graceful shutdown. The callback token is cancelled when this timeout expires.
    /// Default is 5 seconds.
    /// </summary>
    public TimeSpan PartitionStopTimeout
    {
        get; init;
    } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Rebalance listener that receives a callback-scoped restricted consumer view.
    /// </summary>
    /// <remarks>Takes precedence over <see cref="RebalanceListener"/> when both are set.</remarks>
    public IConsumerAwareRebalanceListener? ConsumerAwareRebalanceListener
    {
        get; init;
    }

    internal IRebalanceListener[]? AdditionalRebalanceListeners
    {
        get; init;
    }

    /// <summary>
    /// Observer called before and after each offset commit the consumer sends on the
    /// application's behalf when <see cref="OffsetCommitMode"/> is <see cref="Dekaf.Consumer.OffsetCommitMode.Auto"/>:
    /// the periodic automatic commit (<see cref="OffsetCommitReason.Periodic"/>), the commit of
    /// revoked partitions (<see cref="OffsetCommitReason.Revoke"/>) and the commit on close
    /// (<see cref="OffsetCommitReason.Stop"/>). Commits the application requests with
    /// <c>CommitAsync</c> are not observed.
    /// </summary>
    public IOffsetCommitObserver? CommitObserver
    {
        get; init;
    }

    /// <summary>
    /// Socket send buffer size in bytes. Set to 0 to use system default.
    /// </summary>
    public int SocketSendBufferBytes
    {
        get; init;
    }

    /// <summary>
    /// Socket receive buffer size in bytes. Set to 0 to use system default.
    /// Larger buffers can improve throughput for high-volume consumers.
    /// </summary>
    public int SocketReceiveBufferBytes
    {
        get; init;
    }

    internal const int DefaultQueuedMinMessages = 100000;

    /// <summary>
    /// Turns prefetching on or off: 1 turns it off (fetch on demand), and every higher value turns it on.
    /// Default is 100000 (prefetching on).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The value is not a message count: 2 and 100000 behave the same. This differs from librdkafka,
    /// where <c>queued.min.messages</c> limits how many messages are queued per partition.
    /// </para>
    /// <para>
    /// When prefetching is on, the consumer fetches messages in the background
    /// to reduce latency when calling <c>ConsumeAsync</c>. This significantly improves throughput
    /// but increases memory usage.
    /// </para>
    /// <para>
    /// To limit the memory that prefetched messages use, set <see cref="QueuedMaxMessagesKbytes"/>.
    /// </para>
    /// <para>
    /// <b>Breaking change:</b> Prior versions defaulted to 1 (prefetching disabled).
    /// </para>
    /// </remarks>
    public int QueuedMinMessages
    {
        get; init;
    } = DefaultQueuedMinMessages;

    /// <summary>
    /// Maximum total size of prefetched messages in kilobytes.
    /// Limits memory usage when prefetching is enabled.
    /// <para>
    /// <b>Default (auto-tuned):</b> When not set explicitly, this value is derived from a memory
    /// budget, which defaults to 40% of available system memory (respecting container cgroup
    /// limits). A consumer created from a <see cref="KafkaClient"/> uses that root client's own budget,
    /// set with <see cref="KafkaClientBuilder.WithMemoryBudget"/>. Any other consumer uses the
    /// process-wide <c>DekafMemoryBudget</c>, set with <c>DekafMemoryBudget.SetBudget</c>, which does
    /// not affect root clients. A budget is split across the live producers and consumers that use
    /// it: when both roles exist, consumers share 25% and producers share 75%;
    /// when only consumers exist, they get 100%. Each role's share is divided equally among
    /// its instances, and instances are rebalanced live as producers/consumers are built or
    /// disposed.
    /// </para>
    /// <para>
    /// <b>Explicit override:</b> Setting this property or calling <c>WithQueuedMaxMessagesKbytes()</c>
    /// opts this consumer out of auto-tuning. The explicit amount is subtracted from the budget the
    /// consumer would otherwise use before auto-tuned instances are sized, so explicit overrides
    /// still count against that budget.
    /// </para>
    /// </summary>
    public int QueuedMaxMessagesKbytes
    {
        get;
        init
        {
            field = value;
            IsQueuedMaxMessagesKbytesConfigured = true;
        }
    } = 65536;

    internal bool IsQueuedMaxMessagesKbytesConfigured
    {
        get; private init;
    }

    /// <summary>
    /// True when QueuedMaxMessagesKbytes was auto-tuned from a memory budget.
    /// </summary>
    internal bool IsAutoTuned
    {
        get; init;
    }

    /// <summary>
    /// Enable partition end-of-file (EOF) events.
    /// When enabled, the consumer will emit a special ConsumeResult with IsPartitionEof=true
    /// when it reaches the end of a partition: caught up to the high watermark, or to the last
    /// stable offset under <see cref="IsolationLevel.ReadCommitted"/>, because records past it
    /// belong to open transactions and are not visible yet.
    /// The EOF event fires once per "catch up" - it will fire again after new messages
    /// arrive and are consumed. Default is false.
    /// </summary>
    public bool EnablePartitionEof
    {
        get; init;
    }

    /// <summary>
    /// Optional predicate invoked after record parsing and before key/value deserialization.
    /// Rejected records advance consumer position but are not delivered.
    /// </summary>
    public IConsumerRecordFilter? RecordFilter
    {
        get; init;
    }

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
    /// <c>auto.create.topics.enable</c> is also true. Default is false.
    /// </summary>
    public bool AllowAutoCreateTopics
    {
        get; init;
    }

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

    /// <summary>
    /// DNS resolver used by connections. Internal for deterministic tests.
    /// </summary>
    internal ClientDnsEndpointResolver DnsResolver
    {
        get; init;
    } = ClientDnsEndpointResolver.Default;

    /// <summary>
    /// Application-level retry policy for message processing in hosted consumer services.
    /// The service uses it to decide the delays between retries, unless its constructor received a policy.
    /// The consumer itself does not use it.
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
    /// Maximum number of overlapping prefetch operations.
    /// With depth 1, fetches are purely sequential (no eager pipelining).
    /// With depth 2, one eager fetch overlaps with the synchronous fetch.
    /// With depth 3 (the default), two eager fetches overlap with processing, keeping the
    /// network saturated even when individual fetches stall briefly.
    /// Higher values (up to 8) allow more overlapping fetches, which can improve
    /// throughput for single-broker setups by hiding network latency. Default is 3.
    /// </summary>
    public int PrefetchPipelineDepth
    {
        get; init;
    } = 3;

    /// <summary>
    /// Number of TCP connections to maintain per broker.
    /// Using 2 connections reduces head-of-line blocking where heartbeats and
    /// offset commits contend with fetch requests for the single write lock on a connection.
    /// Default is 2, which dedicates one connection to fetch requests and another to
    /// coordination traffic (heartbeats, offset commits, group operations).
    /// Setting to 1 uses a single shared connection for all traffic.
    /// Use adaptive scaling (<see cref="EnableAdaptiveConnections"/>) for
    /// automatic connection scaling based on fetch pressure.
    /// </summary>
    public int ConnectionsPerBroker
    {
        get; init;
    } = 2;

    /// <summary>
    /// Whether to enable adaptive connection scaling based on fetch pressure.
    /// When enabled, the consumer will automatically scale the number of connections
    /// per broker between <see cref="ConnectionsPerBroker"/> and <see cref="MaxConnectionsPerBroker"/>
    /// based on demand.
    /// Default: true.
    /// </summary>
    public bool EnableAdaptiveConnections
    {
        get; init;
    } = true;

    /// <summary>
    /// Maximum connections per broker when adaptive scaling is enabled.
    /// The consumer will not scale beyond this limit regardless of fetch pressure.
    /// Must be at least 1. Default: 4.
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
    /// Whether to enable adaptive fetch sizing based on consumer throughput.
    /// When enabled, the consumer automatically adjusts <see cref="MaxPartitionFetchBytes"/>
    /// and <see cref="FetchMaxBytes"/> based on the ratio of processing time to fetch latency.
    /// Default is false.
    /// </summary>
    public bool EnableAdaptiveFetchSizing
    {
        get; init;
    }

    /// <summary>
    /// Configuration for adaptive fetch sizing. Only used when <see cref="EnableAdaptiveFetchSizing"/>
    /// is true. When null and adaptive sizing is enabled, sizing starts from
    /// <see cref="MaxPartitionFetchBytes"/> and <see cref="FetchMaxBytes"/>, and the default limits
    /// widen when needed to include them.
    /// </summary>
    public AdaptiveFetchSizingOptions? AdaptiveFetchSizingOptions
    {
        get; init;
    }

    /// <summary>
    /// Consumer interceptors, called in order during the consume pipeline.
    /// Interceptors are called on consume (OnConsume) and on commit (OnCommit).
    /// Interceptor exceptions are caught and logged, not propagated.
    /// </summary>
    internal IReadOnlyList<object>? Interceptors
    {
        get; init;
    }
}

/// <summary>
/// Auto offset reset behavior.
/// </summary>
public enum AutoOffsetReset
{
    /// <summary>
    /// Start from earliest available offset.
    /// </summary>
    Earliest,

    /// <summary>
    /// Start from latest offset.
    /// </summary>
    Latest,

    /// <summary>
    /// Throw exception if no offset is found.
    /// </summary>
    None,

    /// <summary>
    /// Start from the first offset at or after the current UTC time minus a configured duration.
    /// </summary>
    ByDuration
}

/// <summary>
/// Interface for rebalance callbacks.
/// <para>
/// Non-cancellation exceptions thrown by these callbacks are caught and logged at
/// <c>Error</c> level; they do not abort the rebalance or crash the consume loop.
/// <see cref="OperationCanceledException"/> follows the supplied cancellation token.
/// While the consumer closes or leaves its group, one thrown without that token being
/// cancelled is logged like any other exception, so the consumer still leaves the group.
/// If your callback cannot set up required state, throw and monitor logs for the
/// <c>{CallbackName} rebalance listener callback threw an exception</c> message,
/// or handle the failure inside the callback itself.
/// </para>
/// <para>
/// Callbacks run inside a read (<c>ConsumeAsync</c>, <c>ConsumeOneAsync</c> and the other consume
/// methods), on the task that calls it, as in Confluent.Kafka and the Java client. A callback that
/// becomes due while the application handles a record waits until the application reads again, so
/// it never runs concurrently with that code. A read that starts after
/// <see cref="OnPartitionsRevokedAsync"/> returns never returns a record of a revoked partition.
/// Slow processing delays a revocation; <see cref="ConsumerOptions.RebalanceTimeoutMs"/> bounds how
/// long the group waits. <c>Unsubscribe</c> delivers its revocation in the background, and
/// <c>CloseAsync</c> and <c>DisposeAsync</c> deliver pending callbacks while they run.
/// </para>
/// <para>
/// A callback must not make the consumer rejoin its group (for example by polling after it has
/// been fenced, or by fetching committed offsets that need a rejoin): such a call throws
/// <see cref="InvalidOperationException"/>, because the rejoin's own callbacks would wait for
/// the one still running. The consumer rejoins on its next poll after the callback returns.
/// </para>
/// </summary>
public interface IRebalanceListener
{
    /// <summary>
    /// Called when partitions are assigned after a rebalance completes.
    /// </summary>
    ValueTask OnPartitionsAssignedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken);

    /// <summary>
    /// Called when partitions are revoked during a cooperative rebalance.
    /// </summary>
    ValueTask OnPartitionsRevokedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken);

    /// <summary>
    /// Called when partitions are lost due to an involuntary group removal (e.g., heartbeat timeout).
    /// </summary>
    ValueTask OnPartitionsLostAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken);
}

internal interface IConsumerRebalanceEventSource
{
    IDisposable RegisterRuntimeRebalanceListener(IRebalanceListener listener);

    /// <summary>
    /// True while the consumer leaves its group (unsubscribe, close, or a switch to manual
    /// assignment). Revocations delivered meanwhile end the membership.
    /// </summary>
    bool IsLeavingGroup
    {
        get;
    }
}

/// <summary>Whether the member still owns a delivered record's partition under the ownership the record was fetched in.</summary>
internal enum RecordOwnership
{
    /// <summary>The record was fetched under the partition's current ownership.</summary>
    Owned,

    /// <summary>
    /// The coordinator has revoked or lost the partition, but the consumer has not synchronized
    /// that yet: the member still holds the partition's position and pause state.
    /// </summary>
    RevocationPending,

    /// <summary>The partition is unassigned, or the record was fetched under an earlier ownership.</summary>
    Ended
}

/// <summary>
/// Decides record ownership from the consumer's own state: the fetch a record came from and the
/// partition's current ownership. Failure paths and offset storage only; O(1) in steady state.
/// </summary>
internal interface IConsumerRecordOwnership<TKey, TValue>
{
    RecordOwnership GetRecordOwnership(in ConsumeResult<TKey, TValue> result);

    /// <summary>
    /// Pauses the record's partition and seeks it to <paramref name="rewindTo"/>, in one step with
    /// the ownership check, if the record is Owned (or RevocationPending, when
    /// <paramref name="whileRevocationPending"/>). Returns the ownership found; nothing is applied
    /// otherwise.
    /// </summary>
    RecordOwnership RewindIfOwned(
        in ConsumeResult<TKey, TValue> result,
        TopicPartitionOffset rewindTo,
        bool whileRevocationPending);

    /// <summary>
    /// Moves the partition past a record that was never delivered because its deserializer rejected
    /// it, and stages the next offset for commit, in one step with the ownership check, if the record
    /// is Owned. A position the application set meanwhile is kept, and nothing is staged over it.
    /// Returns the ownership found; nothing is applied otherwise.
    /// </summary>
    RecordOwnership SkipIfOwned(in ConsumeResult<TKey, TValue> result);
}

/// <summary>
/// Lets the hosted service finish the records a consumer has buffered without fetching more.
/// </summary>
internal interface IConsumerFetchControl
{
    /// <summary>
    /// Stops fetching records and cancels the background fetches in flight. Until the next streaming
    /// consume call, ConsumeOneAsync returns only buffered records, and null once there are none.
    /// Heartbeats, assignment changes and commits continue. Idempotent; safe to call while a
    /// consume call runs.
    /// </summary>
    void StopFetching();
}

/// <summary>
/// Optional companion interface for observing graceful partition stop during
/// <see cref="IKafkaConsumer{TKey,TValue}.CloseAsync(CancellationToken)"/> or
/// <see cref="IAsyncDisposable.DisposeAsync"/>.
/// </summary>
/// <remarks>
/// Implement this on the same object passed to
/// <see cref="ConsumerBuilder{TKey,TValue}.WithRebalanceListener(IRebalanceListener)"/>
/// when partition-scoped resources need a normal-shutdown hook in addition to
/// assign/revoke/lost callbacks. Dekaf calls <see cref="OnPartitionsStoppedAsync"/>
/// after heartbeat, leader-refresh, auto-commit, and prefetch tasks have stopped,
/// and before the final auto-commit, <c>LeaveGroup</c>, assignment/resource cleanup,
/// and disposal. The callback receives the current assigned partitions.
///
/// Non-cancellation exceptions follow the rebalance listener policy: they are caught
/// and logged at <c>Error</c> level. Cancellation caused by
/// <see cref="ConsumerOptions.PartitionStopTimeout"/> is logged and suppressed so shutdown can
/// continue. Cancellation from the <see cref="IKafkaConsumer{TKey,TValue}.CloseAsync(CancellationToken)"/>
/// token or internal disposal shutdown token is deferred until teardown completes, then rethrown
/// by <c>CloseAsync</c>. The callback token is cancelled after the configured timeout, which
/// defaults to five seconds.
/// </remarks>
public interface IPartitionStopListener
{
    /// <summary>
    /// Called once during graceful close/disposal while the consumer still owns its current assignment.
    /// </summary>
    ValueTask OnPartitionsStoppedAsync(IEnumerable<TopicPartition> partitions, CancellationToken cancellationToken);
}
