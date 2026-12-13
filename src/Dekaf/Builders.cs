using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Dekaf.Consumer;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Retry;
using Dekaf.Security;
using Dekaf.Security.Sasl;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Dekaf.Telemetry;
using Microsoft.Extensions.Logging;

namespace Dekaf;

/// <summary>
/// Fluent builder for creating producers.
/// </summary>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
public sealed class ProducerBuilder<TKey, TValue>
{
    private readonly KafkaClientInfrastructure? _clientInfrastructure;
    private IReadOnlyList<string> _bootstrapServers = [];
    private string? _clientId;
    private Acks _acks = Acks.All;
    private int _lingerMs;
    private int _batchSize = 1048576;
    private int _maxRecordsPerBatch;
    private BufferMemoryAllocationStrategy _bufferMemoryAllocationStrategy;
    private int _maxBufferedRecords;
    private string? _transactionalId;
    private bool _inlineTransactionCompletions = true;
    private int? _transactionTimeoutMs;
    private bool _enableTwoPhaseCommit;
    private Protocol.Records.CompressionType _compressionType = Protocol.Records.CompressionType.None;
    private int? _compressionLevel;
    private int? _maxInFlightRequestsPerConnection;
    private int _retries = int.MaxValue;
    private int _retryBackoffMs = 100;
    private int _retryBackoffMaxMs = 1000;
    private int _closeTimeoutMs = 30000;
    private int _maxRequestSize = 1048576;
    private int _valueTaskSourcePoolSize;
    private int _arenaCapacity;
    private int _initialBatchRecordCapacity;
    private PartitionerType _partitionerType = PartitionerType.Default;
    private IPartitioner? _customPartitioner;
    private bool _enableAdaptivePartitioning = true;
    private int _partitionerAvailabilityTimeoutMs;
    private bool _ignorePartitionerKeys;
    private string? _clientRack;
    private bool _enableRackAwarePartitioning;
    private bool _useTls;
    private TlsConfig? _tlsConfig;
    private SaslMechanism _saslMechanism = SaslMechanism.None;
    private string? _saslUsername;
    private string? _saslPassword;
    private Func<CancellationToken, ValueTask<SaslCredentials>>? _saslCredentialProvider;
    private bool _saslScramTokenAuth;
    private int _saslScramMaxIterations = ScramAuthenticator.DefaultMaxIterations;
    private GssapiConfig? _gssapiConfig;
    private OAuthBearerConfig? _oauthConfig;
    private Func<CancellationToken, ValueTask<OAuthBearerToken>>? _oauthTokenProvider;
    private AwsMskIamConfig? _awsMskIamConfig;
    private ISerializer<TKey>? _keySerializer;
    private ISerializer<TValue>? _valueSerializer;
    private IAsyncSerializer<TKey>? _asyncKeySerializer;
    private IAsyncSerializer<TValue>? _asyncValueSerializer;
    private Microsoft.Extensions.Logging.ILoggerFactory? _loggerFactory;
    private Dekaf.Diagnostics.IClientStateListener? _clientStateListener;
    private ulong? _bufferMemory;
    private int? _maxBlockMs;
    private int? _topicMetadataPropagationTimeoutMs;
    private int? _deliveryLatencyTargetMs;
    private MetadataRecoveryStrategy _metadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap;
    private bool _metadataClusterCheckEnabled = true;
    private bool _allowAutoCreateTopics = true;
    private int _metadataRecoveryRebootstrapTriggerMs = 300000;
    private ClientDnsLookup _clientDnsLookup = ClientDnsLookup.UseAllDnsIps;
    private int _bootstrapResolveTimeoutMs = 120000;
    private ProxyConfig? _proxy;
    private ClientDnsEndpointResolver _dnsResolver = ClientDnsEndpointResolver.Default;
    private bool _enableIdempotence = true;
    private int _connectionsPerBroker = 1;
    private int _socketSendBufferBytes;
    private int _socketReceiveBufferBytes;
    private List<IProducerInterceptor<TKey, TValue>>? _interceptors;
    private TimeSpan _metadataMaxAge = TimeSpan.FromMilliseconds(ConnectionOptionValidation.DefaultMetadataMaxAgeMs);
    private int _metadataMaxIdleMs = ProducerOptions.DefaultMetadataMaxIdleMs;
    private int? _deliveryTimeoutMs;
    private int? _requestTimeoutMs;
    private int? _responseTimeoutMs;
    private int _reconnectBackoffMs = 50;
    private int _reconnectBackoffMaxMs = 1000;
    private bool _reconnectBackoffConfigured;
    private bool _reconnectBackoffMaxConfigured;
    private int _connectionsMaxIdleMs = ConnectionOptions.DefaultConnectionsMaxIdleMs;
    private TimeSpan _connectionTimeout = ConnectionOptions.DefaultConnectionTimeout;
    private TimeSpan? _connectionTimeoutMax;
    private bool _enableTcpKeepAlive = ConnectionOptions.DefaultEnableTcpKeepAlive;
    private TimeSpan _tcpKeepAliveTime = ConnectionOptions.DefaultTcpKeepAliveTime;
    private TimeSpan _tcpKeepAliveInterval = ConnectionOptions.DefaultTcpKeepAliveInterval;
    private int _tcpKeepAliveRetryCount = ConnectionOptions.DefaultTcpKeepAliveRetryCount;
    private RemoteCertificateValidationCallback? _remoteCertificateValidationCallback;
    private IRetryPolicy? _retryPolicy;
    private bool _enableAdaptiveConnections = true;
    private int _maxConnectionsPerBroker = ProducerOptions.DefaultMaxConnectionsPerBroker;
    private bool _isMaxConnectionsPerBrokerConfigured;
    private long? _scaleCooldownMsOverride;
    private bool _enableDeliveryDiagnostics;
    private readonly Dictionary<string, ApplicationTelemetryMetric> _applicationMetrics = new(StringComparer.Ordinal);
    private bool _enableMetricsPush = true;

    internal Func<string, bool>? HashEmptyKeysForTopic
    {
        get; set;
    }

    public ProducerBuilder()
    {
    }

    internal ProducerBuilder(KafkaClientInfrastructure clientInfrastructure)
    {
        _clientInfrastructure = clientInfrastructure;
        _enableMetricsPush = clientInfrastructure.EnableMetricsPush;
        _bootstrapServers = clientInfrastructure.BootstrapServers;
        _loggerFactory = clientInfrastructure.LoggerFactory;
        _connectionsPerBroker = clientInfrastructure.ConnectionsPerBroker;
        _maxInFlightRequestsPerConnection = clientInfrastructure.MaxInFlightRequestsPerConnection;
        _maxConnectionsPerBroker = clientInfrastructure.ProducerMaxConnectionsPerBroker;
        _isMaxConnectionsPerBrokerConfigured = true;
        _retryBackoffMs = clientInfrastructure.RetryBackoffMs;
        _retryBackoffMaxMs = clientInfrastructure.RetryBackoffMaxMs;
        _bootstrapResolveTimeoutMs = clientInfrastructure.BootstrapResolveTimeoutMs;
        _saslMechanism = clientInfrastructure.SaslMechanism;
    }

    public ProducerBuilder<TKey, TValue> WithBootstrapServers(string servers)
    {
        ThrowIfClientOwnedBootstrap();
        _bootstrapServers = BootstrapServerList.FromCommaSeparated(servers);
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithBootstrapServers(params string[] servers)
    {
        ThrowIfClientOwnedBootstrap();
        _bootstrapServers = BootstrapServerList.FromValues(servers);
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithClientId(string clientId)
    {
        _clientId = clientId;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithAcks(Acks acks)
    {
        _acks = acks;
        return this;
    }

    /// <summary>
    /// Sets the linger time for batching messages.
    /// </summary>
    /// <param name="linger">The time to wait before sending a batch. Must not be negative.</param>
    public ProducerBuilder<TKey, TValue> WithLinger(TimeSpan linger)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(linger.TotalMilliseconds, nameof(linger));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(linger.TotalMilliseconds, int.MaxValue, nameof(linger));
        _lingerMs = (int)linger.TotalMilliseconds;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithBatchSize(int batchSize)
    {
        _batchSize = batchSize;
        return this;
    }

    /// <summary>
    /// Limits how many records one batch can hold. A batch is sealed for sending when it reaches
    /// this count or the batch size in bytes, whichever comes first. By default there is no
    /// record-count limit. See <see cref="ProducerOptions.MaxRecordsPerBatch"/>.
    /// </summary>
    /// <param name="maxRecordsPerBatch">The maximum number of records in one batch. Must be at least 1.</param>
    public ProducerBuilder<TKey, TValue> WithMaxRecordsPerBatch(int maxRecordsPerBatch)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecordsPerBatch, 1);
        _maxRecordsPerBatch = maxRecordsPerBatch;
        return this;
    }

    /// <summary>
    /// Sets the total bytes of memory the producer can use to buffer records waiting to be sent.
    /// </summary>
    /// <param name="bufferMemory">The buffer memory limit in bytes.</param>
    /// <remarks>
    /// When the buffer is full, <see cref="KafkaProducer{TKey,TValue}.ProduceAsync(ProducerMessage{TKey,TValue}, CancellationToken)"/>
    /// will block until space becomes available or <see cref="ProducerOptions.MaxBlockMs"/> expires.
    /// Records larger than the current limit fail immediately. By default, the limit is auto-tuned
    /// from a memory budget; an explicit value overrides auto-tuning. See
    /// <see cref="ProducerOptions.BufferMemory"/>.
    /// </remarks>
    public ProducerBuilder<TKey, TValue> WithBufferMemory(ulong bufferMemory)
    {
        _bufferMemory = bufferMemory;
        return this;
    }

    /// <summary>
    /// Limits how many records the producer buffers (appended and not yet delivered or failed),
    /// next to the byte limit of <see cref="WithBufferMemory"/>. By default there is no
    /// record-count limit. See <see cref="ProducerOptions.MaxBufferedRecords"/>.
    /// </summary>
    /// <param name="maxBufferedRecords">The maximum number of buffered records. Must be at least 1.</param>
    /// <remarks>
    /// When the limit is reached, <see cref="KafkaProducer{TKey,TValue}.ProduceAsync(ProducerMessage{TKey,TValue}, CancellationToken)"/>
    /// and <see cref="KafkaProducer{TKey,TValue}.FireAsync(ProducerMessage{TKey,TValue})"/> wait until
    /// a record is delivered or fails, or until <see cref="ProducerOptions.MaxBlockMs"/> expires.
    /// Equivalent to librdkafka's <c>queue.buffering.max.messages</c>.
    /// </remarks>
    public ProducerBuilder<TKey, TValue> WithMaxBufferedRecords(int maxBufferedRecords)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBufferedRecords, 1);
        _maxBufferedRecords = maxBufferedRecords;
        return this;
    }

    /// <summary>
    /// Sets how producer batch memory is allocated. Incremental allocation grows batches
    /// from pooled chunks and reduces retained memory when many partitions have small batches.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithBufferMemoryAllocationStrategy(
        BufferMemoryAllocationStrategy strategy)
    {
        if (!ProducerOptions.IsBufferMemoryAllocationStrategyDefined(strategy))
        {
            throw new ArgumentOutOfRangeException(nameof(strategy));
        }

        _bufferMemoryAllocationStrategy = strategy;
        return this;
    }

    /// <summary>
    /// Sets the maximum time that produce operations will block when the buffer
    /// is full or metadata is unavailable.
    /// </summary>
    /// <param name="maxBlock">The maximum block time. Must be at least one millisecond.</param>
    /// <remarks>
    /// <para>
    /// Equivalent to Kafka's <c>max.block.ms</c> configuration.
    /// Default is 60 seconds.
    /// </para>
    /// </remarks>
    public ProducerBuilder<TKey, TValue> WithMaxBlock(TimeSpan maxBlock)
    {
        if (maxBlock < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(maxBlock), "MaxBlock must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBlock.TotalMilliseconds, int.MaxValue, nameof(maxBlock));

        _maxBlockMs = (int)maxBlock.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the maximum time a produce call waits for a topic that brokers report as missing before
    /// it fails with <see cref="Protocol.ErrorCode.UnknownTopicOrPartition"/>.
    /// </summary>
    /// <param name="timeout">
    /// The maximum wait. Must be at least one millisecond, or <see cref="TimeSpan.Zero"/> to fail on the
    /// first answer that the topic is missing.
    /// </param>
    /// <remarks>
    /// <para>
    /// Equivalent to librdkafka's <c>topic.metadata.propagation.max.ms</c>. By default a missing topic
    /// is waited for until <see cref="WithMaxBlock"/> expires, which also caps this wait. Buffer
    /// backpressure and an unreachable cluster are bounded by <see cref="WithMaxBlock"/> alone.
    /// </para>
    /// </remarks>
    public ProducerBuilder<TKey, TValue> WithTopicMetadataPropagationTimeout(TimeSpan timeout)
    {
        // Zero fails on the first missing-topic answer, so a positive value must not truncate to 0 ms.
        if (timeout != TimeSpan.Zero && timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Topic metadata propagation timeout must be zero or at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        _topicMetadataPropagationTimeoutMs = (int)timeout.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the soft target for per-broker producer delivery latency (append to ack).
    /// The configured linger is the caller's chosen batching delay, so the controller
    /// governs the remainder (target minus linger, never below half the target) as
    /// controllable queueing latency. The producer bounds each broker's unacknowledged
    /// bytes to a preferred measured bandwidth-delay product safety horizon, capped by that
    /// budget but never below one bandwidth-delay product. This avoids standing queueing
    /// under sustained overload without making throughput window-limited.
    /// </summary>
    /// <param name="target">The latency target. Must be at least one millisecond, or <see cref="TimeSpan.Zero"/> to disable the bound.</param>
    /// <remarks>
    /// Default is 10 milliseconds.
    /// </remarks>
    public ProducerBuilder<TKey, TValue> WithDeliveryLatencyTarget(TimeSpan target)
    {
        // Zero disables the bound, so a positive value must not truncate to 0 ms.
        if (target != TimeSpan.Zero && target < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(target), "DeliveryLatencyTarget must be zero (disabled) or at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(target.TotalMilliseconds, int.MaxValue, nameof(target));

        _deliveryLatencyTargetMs = (int)target.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the transactional ID for exactly-once semantics.
    /// </summary>
    /// <exception cref="ArgumentNullException">The transactional ID is null.</exception>
    /// <exception cref="ArgumentException">The transactional ID is empty or whitespace.</exception>
    public ProducerBuilder<TKey, TValue> WithTransactionalId(string transactionalId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionalId);
        _transactionalId = transactionalId;
        return this;
    }

    internal ProducerBuilder<TKey, TValue> WithoutTransactions()
    {
        _transactionalId = null;
        _enableTwoPhaseCommit = false;
        return this;
    }

    /// <summary>
    /// Controls whether transactional produce continuations run inline on the broker sender thread.
    /// </summary>
    /// <param name="enable">
    /// <see langword="true"/> for maximum throughput; <see langword="false"/> to isolate
    /// blocking or long-running continuation code from broker send processing.
    /// </param>
    /// <remarks>Enabled by default. This setting only affects transactional produce operations.</remarks>
    public ProducerBuilder<TKey, TValue> WithInlineTransactionCompletions(bool enable = true)
    {
        _inlineTransactionCompletions = enable;
        return this;
    }

    /// <summary>
    /// Enables or disables KIP-939 two-phase commit participation.
    /// Requires a transactional producer and broker support for <c>transaction.version</c> 3.
    /// </summary>
    /// <param name="enable">Whether to enable two-phase commit participation.</param>
    public ProducerBuilder<TKey, TValue> WithTwoPhaseCommit(bool enable = true)
    {
        _enableTwoPhaseCommit = enable;
        return this;
    }

    /// <summary>
    /// Enables or disables idempotent producer mode.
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
    /// Cannot be disabled when <see cref="WithTransactionalId"/> is set, because transactions
    /// require idempotence for correctness.
    /// </para>
    /// </summary>
    /// <param name="enable">Whether to enable idempotence.</param>
    public ProducerBuilder<TKey, TValue> WithIdempotence(bool enable)
    {
        _enableIdempotence = enable;
        return this;
    }

    /// <summary>
    /// Sets the number of TCP connections to maintain per broker.
    /// Multiple connections enable parallel request handling, improving throughput by
    /// reducing write lock contention. Idempotent producers use partition affinity
    /// (dense broker-partition ordinal % connectionCount) to preserve sequence ordering.
    /// </summary>
    /// <param name="connectionsPerBroker">
    /// Number of connections per broker. Must be between 1 and 32.
    /// Cannot be greater than 1 when TransactionalId is set.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="connectionsPerBroker"/> is less than 1 or greater than 32.
    /// </exception>
    public ProducerBuilder<TKey, TValue> WithConnectionsPerBroker(int connectionsPerBroker)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfLessThan(connectionsPerBroker, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(connectionsPerBroker, 32);
        _connectionsPerBroker = connectionsPerBroker;
        if (!_isMaxConnectionsPerBrokerConfigured)
        {
            _maxConnectionsPerBroker = Math.Max(_maxConnectionsPerBroker, connectionsPerBroker);
        }

        return this;
    }

    /// <summary>
    /// Configures the maximum connections for adaptive connection scaling.
    /// Adaptive scaling is enabled by default — this method only needs to be called
    /// to change the maximum from the default of 3.
    /// <para>
    /// When sustained backpressure is detected, the producer will automatically add connections
    /// per broker (up to <paramref name="maxConnections"/>) to increase drain throughput.
    /// Idempotent producers use partition affinity to preserve sequence ordering across
    /// connections. Transactional producers ignore this setting.
    /// </para>
    /// <para>
    /// Connections scale both up and down. Connections added during a traffic spike
    /// are removed after sustained low utilization.
    /// </para>
    /// </summary>
    /// <param name="maxConnections">Maximum connections per broker. Default: 3.</param>
    public ProducerBuilder<TKey, TValue> WithAdaptiveConnections(
        int maxConnections = ProducerOptions.DefaultMaxConnectionsPerBroker)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConnections, 1);
        _enableAdaptiveConnections = true;
        _maxConnectionsPerBroker = maxConnections;
        _isMaxConnectionsPerBrokerConfigured = true;
        return this;
    }

    internal ProducerBuilder<TKey, TValue> WithAdaptiveScaleCooldownForTesting(TimeSpan cooldown)
    {
        if (cooldown < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cooldown), "Adaptive scale cooldown cannot be negative");
        }

        _scaleCooldownMsOverride = (long)cooldown.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Disables adaptive connection scaling. The producer will use a fixed number of connections
    /// per broker as configured by <see cref="WithConnectionsPerBroker"/>.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithoutAdaptiveConnections()
    {
        ThrowIfClientOwnedConnectionSettings();
        _enableAdaptiveConnections = false;
        return this;
    }

    /// <summary>
    /// Sets the socket send buffer size in bytes.
    /// Larger buffers can reduce the number of syscalls for high-throughput producers.
    /// </summary>
    /// <param name="bytes">The send buffer size in bytes. Set to 0 to use system default.</param>
    public ProducerBuilder<TKey, TValue> WithSocketSendBufferBytes(int bytes)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        _socketSendBufferBytes = bytes;
        return this;
    }

    /// <summary>
    /// Sets the socket receive buffer size in bytes.
    /// Larger buffers can improve throughput for high-volume producers receiving acknowledgements.
    /// </summary>
    /// <param name="bytes">The receive buffer size in bytes. Set to 0 to use system default.</param>
    public ProducerBuilder<TKey, TValue> WithSocketReceiveBufferBytes(int bytes)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        _socketReceiveBufferBytes = bytes;
        return this;
    }

    /// <summary>
    /// Sets the maximum time allowed for socket connection setup, including TLS/SASL handshakes.
    /// Equivalent to Kafka's <c>socket.connection.setup.timeout.ms</c>.
    /// </summary>
    /// <param name="timeout">The connection setup timeout. Must be positive.</param>
    public ProducerBuilder<TKey, TValue> WithConnectionTimeout(TimeSpan timeout)
    {
        ThrowIfClientOwnedConnectionSettings();
        _connectionTimeout = ConnectionOptionValidation.ValidatePositiveTimeout(
            timeout,
            nameof(timeout),
            "Connection timeout must be positive");
        return this;
    }

    /// <summary>
    /// Sets the maximum connection setup timeout after consecutive failures.
    /// Equivalent to Kafka's <c>socket.connection.setup.timeout.max.ms</c>.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithConnectionTimeoutMax(TimeSpan timeout)
    {
        ThrowIfClientOwnedConnectionSettings();
        _connectionTimeoutMax = ConnectionOptionValidation.ValidatePositiveTimeout(
            timeout,
            nameof(timeout),
            "Maximum connection timeout must be positive");
        return this;
    }

    /// <summary>
    /// Enables or disables TCP keepalive on broker sockets.
    /// Equivalent to Kafka's <c>socket.keepalive.enable</c>.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithTcpKeepAlive(bool enabled = true)
    {
        ThrowIfClientOwnedConnectionSettings();
        _enableTcpKeepAlive = enabled;
        return this;
    }

    /// <summary>
    /// Configures TCP keepalive probe timing on broker sockets and enables TCP keepalive.
    /// Unsupported platforms ignore individual probe options.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithTcpKeepAlive(
        TimeSpan time,
        TimeSpan interval,
        int retryCount = ConnectionOptions.DefaultTcpKeepAliveRetryCount)
    {
        ThrowIfClientOwnedConnectionSettings();
        ConnectionOptionValidation.ValidateTcpKeepAlive(time, interval, retryCount);
        _enableTcpKeepAlive = true;
        _tcpKeepAliveTime = time;
        _tcpKeepAliveInterval = interval;
        _tcpKeepAliveRetryCount = retryCount;
        return this;
    }

    /// <summary>
    /// Sets a custom TLS certificate validation callback and enables TLS.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithRemoteCertificateValidationCallback(
        RemoteCertificateValidationCallback callback)
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        _remoteCertificateValidationCallback = callback ?? throw new ArgumentNullException(nameof(callback));
        return this;
    }

    /// <summary>
    /// Sets the transaction timeout. If a transaction is not committed or aborted
    /// within this duration, the coordinator will proactively abort it.
    /// </summary>
    /// <param name="timeout">The transaction timeout. Must be at least one millisecond.</param>
    /// <remarks>
    /// <para>
    /// Equivalent to Kafka's <c>transaction.timeout.ms</c> configuration.
    /// Default is 60 seconds. The value must not exceed the broker's
    /// <c>transaction.max.timeout.ms</c> setting (default 15 minutes).
    /// </para>
    /// </remarks>
    public ProducerBuilder<TKey, TValue> WithTransactionTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Transaction timeout must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        _transactionTimeoutMs = (int)timeout.TotalMilliseconds;
        return this;
    }

    public ProducerBuilder<TKey, TValue> UseGzipCompression()
    {
        _compressionType = Protocol.Records.CompressionType.Gzip;
        return this;
    }

    public ProducerBuilder<TKey, TValue> UseCompression(Protocol.Records.CompressionType compressionType)
    {
        _compressionType = compressionType;
        return this;
    }

    /// <summary>
    /// Sets the compression level for the configured compression codec.
    /// Valid ranges depend on the compression type:
    /// Gzip: 0-9, LZ4: 0-12, Zstd: 1-22. Snappy does not support levels.
    /// When not set, the codec's default level is used.
    /// The level applies only to this producer and is validated when the producer is built.
    /// </summary>
    /// <param name="level">The compression level.</param>
    public ProducerBuilder<TKey, TValue> WithCompressionLevel(int level)
    {
        _compressionLevel = level;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithPartitioner(PartitionerType partitionerType)
    {
        _partitionerType = partitionerType;
        _customPartitioner = null;
        return this;
    }

    /// <summary>
    /// Enables or disables KIP-794 adaptive partitioning for built-in sticky partitioners.
    /// </summary>
    /// <param name="enable">Whether partition choice should adapt to queued broker load.</param>
    public ProducerBuilder<TKey, TValue> WithAdaptivePartitioning(bool enable = true)
    {
        _enableAdaptivePartitioning = enable;
        return this;
    }

    /// <summary>
    /// Sets how long a backed-up partition may remain unavailable to send before adaptive
    /// partitioning excludes it from new sticky choices. Set to zero to disable exclusion.
    /// </summary>
    /// <param name="timeout">Availability timeout. Must be zero or at least one millisecond.</param>
    public ProducerBuilder<TKey, TValue> WithPartitionerAvailabilityTimeout(TimeSpan timeout)
    {
        // Zero disables exclusion, so a positive value must not truncate to 0 ms.
        if (timeout != TimeSpan.Zero && timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Partitioner availability timeout must be zero (disabled) or at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        _partitionerAvailabilityTimeoutMs = (int)timeout.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Configures the built-in default partitioner to ignore message keys and use uniform
    /// sticky partitioning for all records.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithPartitionerIgnoreKeys(bool ignoreKeys = true)
    {
        _ignorePartitionerKeys = ignoreKeys;
        return this;
    }

    /// <summary>
    /// Sets the producer rack used by rack-aware built-in partitioning.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithClientRack(string clientRack)
    {
        _clientRack = clientRack ?? throw new ArgumentNullException(nameof(clientRack));
        return this;
    }

    /// <summary>
    /// Enables or disables KIP-1123 rack-aware behavior for built-in default and sticky partitioners.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithRackAwarePartitioning(bool enable = true)
    {
        _enableRackAwarePartitioning = enable;
        return this;
    }

    /// <summary>
    /// Sets a custom partitioner implementation.
    /// When set, this takes precedence over <see cref="WithPartitioner(PartitionerType)"/>.
    /// </summary>
    /// <param name="partitioner">The custom partitioner to use.</param>
    public ProducerBuilder<TKey, TValue> WithCustomPartitioner(IPartitioner partitioner)
    {
        _customPartitioner = partitioner ?? throw new ArgumentNullException(nameof(partitioner));
        return this;
    }

    /// <summary>
    /// Enables TLS for secure connections.
    /// </summary>
    public ProducerBuilder<TKey, TValue> UseTls()
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        return this;
    }

    /// <summary>
    /// Configures TLS with custom settings.
    /// </summary>
    /// <param name="config">The TLS configuration.</param>
    public ProducerBuilder<TKey, TValue> UseTls(TlsConfig config)
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        _tlsConfig = config;
        return this;
    }

    /// <summary>
    /// Configures mutual TLS (mTLS) authentication using certificate files.
    /// </summary>
    /// <param name="caCertPath">Path to the CA certificate file (PEM format).</param>
    /// <param name="clientCertPath">Path to the client certificate file (PEM format).</param>
    /// <param name="clientKeyPath">Path to the client private key file (PEM format).</param>
    /// <param name="keyPassword">Optional password for the private key.</param>
    public ProducerBuilder<TKey, TValue> UseMutualTls(
        string caCertPath,
        string clientCertPath,
        string clientKeyPath,
        string? keyPassword = null)
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        _tlsConfig = TlsConfig.CreateMutualTls(caCertPath, clientCertPath, clientKeyPath, keyPassword);
        return this;
    }

    /// <summary>
    /// Configures mutual TLS (mTLS) authentication using in-memory certificates.
    /// </summary>
    /// <param name="clientCertificate">The client certificate with private key.</param>
    /// <param name="caCertificate">Optional CA certificate for server validation.</param>
    public ProducerBuilder<TKey, TValue> UseMutualTls(
        X509Certificate2 clientCertificate,
        X509Certificate2? caCertificate = null)
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        _tlsConfig = TlsConfig.CreateMutualTls(clientCertificate, caCertificate);
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithSaslPlain(string username, string password)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.Plain;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithSaslPlain(
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.Plain;
        _saslCredentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _saslUsername = null;
        _saslPassword = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithSaslScramSha256(string username, string password)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>Sets the maximum server-requested SCRAM PBKDF2 iteration count.</summary>
    /// <param name="maxIterations">Positive limit; the default is 1,000,000.</param>
    public ProducerBuilder<TKey, TValue> WithSaslScramMaxIterations(int maxIterations)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIterations, 1);
        _saslScramMaxIterations = maxIterations;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithSaslScramSha256(
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslCredentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _saslUsername = null;
        _saslPassword = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithSaslScramSha512(string username, string password)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithSaslScramSha512(
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslCredentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _saslUsername = null;
        _saslPassword = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithSaslScramSha256DelegationToken(string tokenId, string tokenHmac)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslUsername = tokenId;
        _saslPassword = tokenHmac;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = true;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithSaslScramSha512DelegationToken(string tokenId, string tokenHmac)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslUsername = tokenId;
        _saslPassword = tokenHmac;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = true;
        return this;
    }

    /// <summary>
    /// Configures GSSAPI (Kerberos) authentication.
    /// </summary>
    /// <param name="config">The GSSAPI configuration.</param>
    /// <returns>This builder for chaining.</returns>
    public ProducerBuilder<TKey, TValue> WithGssapi(GssapiConfig config)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.Gssapi;
        _gssapiConfig = config ?? throw new ArgumentNullException(nameof(config));
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures OAUTHBEARER authentication using OAuth 2.0 client credentials flow.
    /// </summary>
    /// <param name="config">The OAuth bearer configuration.</param>
    public ProducerBuilder<TKey, TValue> WithOAuthBearer(OAuthBearerConfig config)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = config ?? throw new ArgumentNullException(nameof(config));
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures OAUTHBEARER authentication using OAuth 2.0 JWT-bearer assertion flow.
    /// </summary>
    /// <param name="options">The JWT-bearer OAuth options.</param>
    public ProducerBuilder<TKey, TValue> WithOAuthBearerJwtBearer(OAuthBearerJwtBearerOptions options)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(options);
        var oauthConfig = options.ToOAuthBearerConfig();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = oauthConfig;
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures OAUTHBEARER authentication using OAuth 2.0 JWT-bearer assertion flow.
    /// </summary>
    /// <param name="configure">Callback that configures the JWT-bearer OAuth options.</param>
    public ProducerBuilder<TKey, TValue> WithOAuthBearerJwtBearer(Action<OAuthBearerJwtBearerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerJwtBearerOptions();
        configure(options);
        return WithOAuthBearerJwtBearer(options);
    }

    /// <summary>Configures private-key JWT client authentication for <c>client_credentials</c>.</summary>
    public ProducerBuilder<TKey, TValue> WithOAuthBearerClientAssertion(OAuthBearerClientAssertionOptions options)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(options);
        var oauthConfig = options.ToOAuthBearerConfig();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = oauthConfig;
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>Configures private-key JWT client authentication for <c>client_credentials</c>.</summary>
    public ProducerBuilder<TKey, TValue> WithOAuthBearerClientAssertion(Action<OAuthBearerClientAssertionOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerClientAssertionOptions();
        configure(options);
        return WithOAuthBearerClientAssertion(options);
    }

    /// <summary>
    /// Configures OAUTHBEARER authentication using Azure IMDS managed identity.
    /// </summary>
    /// <param name="options">The Azure IMDS OAuth options.</param>
    public ProducerBuilder<TKey, TValue> WithOAuthBearerAzureImds(OAuthBearerAzureImdsOptions options)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(options);
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = options.ToOAuthBearerConfig();
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures OAUTHBEARER authentication using Azure IMDS managed identity.
    /// </summary>
    /// <param name="configure">Callback that configures the Azure IMDS OAuth options.</param>
    public ProducerBuilder<TKey, TValue> WithOAuthBearerAzureImds(Action<OAuthBearerAzureImdsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerAzureImdsOptions { Resource = string.Empty };
        configure(options);
        return WithOAuthBearerAzureImds(options);
    }

    /// <summary>
    /// Configures OAUTHBEARER authentication using a custom token provider.
    /// </summary>
    /// <param name="tokenProvider">A function that provides OAuth tokens on demand.</param>
    public ProducerBuilder<TKey, TValue> WithOAuthBearer(Func<CancellationToken, ValueTask<OAuthBearerToken>> tokenProvider)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthTokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _oauthConfig = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures Amazon MSK IAM authentication using the AWS_MSK_IAM SASL mechanism.
    /// </summary>
    /// <param name="config">Optional AWS_MSK_IAM configuration. Defaults to the AWS credential chain and broker-derived region.</param>
    public ProducerBuilder<TKey, TValue> WithAwsMskIam(AwsMskIamConfig? config = null)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.AwsMskIam;
        _awsMskIamConfig = config ?? new AwsMskIamConfig();
        _saslScramTokenAuth = false;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithKeySerializer(ISerializer<TKey> serializer)
    {
        _keySerializer = serializer;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithValueSerializer(ISerializer<TValue> serializer)
    {
        _valueSerializer = serializer;
        return this;
    }

    /// <summary>
    /// Configures an asynchronous key serializer for serializers that perform per-message I/O
    /// (e.g. envelope encryption with short-lived keys). Messages are serialized on the
    /// asynchronous produce path instead of the synchronous zero-allocation fast path — prefer
    /// <see cref="WithKeySerializer(ISerializer{TKey})"/> when serialization can run synchronously.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithKeySerializer(IAsyncSerializer<TKey> serializer)
    {
        _asyncKeySerializer = serializer;
        return this;
    }

    /// <summary>
    /// Configures an asynchronous value serializer for serializers that perform per-message I/O
    /// (e.g. envelope encryption with short-lived keys). Messages are serialized on the
    /// asynchronous produce path instead of the synchronous zero-allocation fast path — prefer
    /// <see cref="WithValueSerializer(ISerializer{TValue})"/> when serialization can run synchronously.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithValueSerializer(IAsyncSerializer<TValue> serializer)
    {
        _asyncValueSerializer = serializer;
        return this;
    }

    public ProducerBuilder<TKey, TValue> WithLoggerFactory(Microsoft.Extensions.Logging.ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
        return this;
    }

    /// <summary>
    /// Registers a listener notified when the client loses or regains broker connections, loses
    /// every broker, or hits a fatal error, so the application can react without polling
    /// <see cref="Dekaf.Diagnostics.IKafkaClientStatusProvider.GetStatus"/>. Callbacks run on a
    /// background task, never inline on the client's network loops; exceptions they throw are
    /// logged and ignored. See <see cref="Dekaf.Diagnostics.IClientStateListener"/>.
    /// </summary>
    /// <param name="listener">The listener. A later call replaces it.</param>
    /// <exception cref="InvalidOperationException">The builder creates a client that shares a <c>KafkaClient</c>'s connections.</exception>
    public ProducerBuilder<TKey, TValue> WithClientStateListener(Dekaf.Diagnostics.IClientStateListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        ThrowIfClientOwnedConnectionSettings();
        _clientStateListener = listener;
        return this;
    }

    /// <summary>
    /// Sets the metadata recovery strategy for when all known brokers become unavailable.
    /// </summary>
    /// <param name="strategy">The recovery strategy to use.</param>
    public ProducerBuilder<TKey, TValue> WithMetadataRecoveryStrategy(MetadataRecoveryStrategy strategy)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataRecoveryStrategy = strategy;
        return this;
    }

    /// <summary>
    /// Controls KIP-1242 cluster and broker identity checks on new connections.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithMetadataClusterCheck(bool enabled = true)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataClusterCheckEnabled = enabled;
        return this;
    }

    /// <summary>
    /// Controls whether topic metadata lookups ask the broker to auto-create missing topics
    /// (Java's <c>allow.auto.create.topics</c>). Default is true. The broker creates a topic
    /// only when its <c>auto.create.topics.enable</c> is also true.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithAllowAutoCreateTopics(bool allow = true)
    {
        ThrowIfClientOwnedConnectionSettings();
        _allowAutoCreateTopics = allow;
        return this;
    }

    /// <summary>
    /// Sets how long to wait before triggering a rebootstrap when all known
    /// brokers are unavailable.
    /// </summary>
    /// <param name="trigger">The trigger delay. Default is 5 minutes.</param>
    public ProducerBuilder<TKey, TValue> WithMetadataRecoveryRebootstrapTrigger(TimeSpan trigger)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataRecoveryRebootstrapTriggerMs = ConnectionOptionValidation.ToNonNegativeMilliseconds(
            trigger,
            nameof(trigger),
            "Metadata recovery rebootstrap trigger cannot be negative");
        return this;
    }

    /// <summary>
    /// Sets how broker DNS names are resolved before connecting.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithClientDnsLookup(ClientDnsLookup lookup)
    {
        ThrowIfClientOwnedConnectionSettings();
        _clientDnsLookup = lookup;
        return this;
    }

    /// <summary>
    /// Routes every broker connection through <paramref name="proxy"/>. The proxy resolves broker
    /// hostnames; TLS SNI and certificate validation still use the broker hostname. Use
    /// <see cref="ProxyConfig.FromEnvironment"/> to read <c>ALL_PROXY</c>.
    /// </summary>
    /// <remarks>
    /// Both <c>socks5://</c> and <c>socks5h://</c> send broker hostnames to the proxy unresolved, unlike
    /// curl, where <c>socks5://</c> resolves on the client. Advertised broker hostnames often resolve only
    /// on the proxy's side of the network.
    /// </remarks>
    public ProducerBuilder<TKey, TValue> WithProxy(ProxyConfig proxy)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(proxy);
        _proxy = proxy;
        return this;
    }

    /// <summary>
    /// Sets the KIP-909 deadline for resolving an initial bootstrap server DNS name.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithBootstrapResolveTimeout(TimeSpan timeout)
    {
        ThrowIfClientOwnedConnectionSettings();
        _bootstrapResolveTimeoutMs = ConnectionOptionValidation.ToNonNegativeMilliseconds(
            timeout,
            nameof(timeout),
            "Bootstrap resolution timeout cannot be negative");
        return this;
    }

    internal ProducerBuilder<TKey, TValue> WithDnsResolver(ClientDnsEndpointResolver resolver)
    {
        ThrowIfClientOwnedConnectionSettings();
        _dnsResolver = resolver;
        return this;
    }

    /// <summary>
    /// Sets the maximum age of metadata before it is refreshed.
    /// This controls how frequently the client refreshes its view of the cluster topology.
    /// Equivalent to Kafka's <c>metadata.max.age.ms</c> configuration.
    /// Default is 15 minutes.
    /// </summary>
    /// <param name="interval">
    /// The maximum age of metadata. Must be at least one millisecond and at most 4,294,967,294 milliseconds
    /// (about 49.7 days). The .NET Standard 2.0 build allows at most 2,147,483,647 milliseconds (about 24.8 days).
    /// </param>
    /// <returns>The builder instance for method chaining.</returns>
    public ProducerBuilder<TKey, TValue> WithMetadataMaxAge(TimeSpan interval)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataMaxAge = ConnectionOptionValidation.ValidateMetadataMaxAge(interval, nameof(interval));
        return this;
    }

    /// <summary>
    /// Sets how long this producer retains its interest in an unused topic.
    /// Refreshes expire idle topics after this interval. Defaults to five minutes.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithMetadataMaxIdle(TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval.TotalMilliseconds, 1, nameof(interval));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(interval.TotalMilliseconds, int.MaxValue, nameof(interval));
        _metadataMaxIdleMs = (int)interval.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Configures the producer for high throughput scenarios.
    /// </summary>
    /// <remarks>
    /// <para>Settings applied:</para>
    /// <list type="bullet">
    /// <item><description>Acks: Leader (Build() overrides to All when idempotence is enabled)</description></item>
    /// <item><description>LingerMs: 100ms (matches Kafka Streams default for throughput)</description></item>
    /// <item><description>BatchSize: 2MB (larger batches for maximum throughput)</description></item>
    /// <item><description>Compression: LZ4 (fast compression)</description></item>
    /// </list>
    /// <para>These settings can be overridden by calling other builder methods after this one.</para>
    /// </remarks>
    /// <returns>The builder instance for method chaining.</returns>
    public ProducerBuilder<TKey, TValue> ForHighThroughput()
    {
        _acks = Acks.Leader;
        _lingerMs = 100;
        _batchSize = 2097152;
        _compressionType = Protocol.Records.CompressionType.Lz4;
        return this;
    }

    /// <summary>
    /// Configures the producer for low latency scenarios.
    /// </summary>
    /// <remarks>
    /// <para>Settings applied:</para>
    /// <list type="bullet">
    /// <item><description>Acks: Leader (Build() overrides to All when idempotence is enabled)</description></item>
    /// <item><description>LingerMs: 0ms (no batching delay)</description></item>
    /// <item><description>BatchSize: 256KB (smaller batches for lower latency)</description></item>
    /// </list>
    /// <para>These settings can be overridden by calling other builder methods after this one.</para>
    /// </remarks>
    /// <returns>The builder instance for method chaining.</returns>
    public ProducerBuilder<TKey, TValue> ForLowLatency()
    {
        _acks = Acks.Leader;
        _lingerMs = 0;
        _batchSize = 262144;
        return this;
    }

    /// <summary>
    /// Configures the producer for maximum reliability.
    /// </summary>
    /// <remarks>
    /// <para>Settings applied:</para>
    /// <list type="bullet">
    /// <item><description>Acks: All (wait for all in-sync replicas)</description></item>
    /// </list>
    /// <para>Idempotence is enabled by default; this method preserves the current idempotence setting.
    /// The acknowledgement setting can be overridden by calling other builder methods after this one.</para>
    /// </remarks>
    /// <returns>The builder instance for method chaining.</returns>
    public ProducerBuilder<TKey, TValue> ForReliability()
    {
        _acks = Acks.All;
        return this;
    }

    /// <summary>
    /// Adds a producer interceptor to the pipeline.
    /// Interceptors are called in the order they are added.
    /// </summary>
    /// <param name="interceptor">The interceptor to add.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public ProducerBuilder<TKey, TValue> AddInterceptor(IProducerInterceptor<TKey, TValue> interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        _interceptors ??= [];
        _interceptors.Add(interceptor);
        return this;
    }

    internal IKafkaProducer<TKey, TValue> BuildForServiceProvider(
        ILoggerFactory? loggerFactory,
        IReadOnlyList<IProducerInterceptor<TKey, TValue>>? globalInterceptors)
    {
        // Keep registration-time configuration reusable across providers. Build can also
        // normalize scalar options, so run it on a copy even without global interceptors.
        var builder = (ProducerBuilder<TKey, TValue>)MemberwiseClone();
        builder._loggerFactory = loggerFactory ?? _loggerFactory;
        if (globalInterceptors is { Count: > 0 })
        {
            builder._interceptors = new List<IProducerInterceptor<TKey, TValue>>(
                globalInterceptors.Count + (_interceptors?.Count ?? 0));
            builder._interceptors.AddRange(globalInterceptors);
            if (_interceptors is not null)
            {
                builder._interceptors.AddRange(_interceptors);
            }
        }

        return builder.Build();
    }

    /// <summary>
    /// Sets the delivery timeout - the upper bound on the time to report success or failure
    /// after a call to <c>ProduceAsync</c>. This limits the total time a message can spend
    /// being retried. Equivalent to Kafka's <c>delivery.timeout.ms</c>.
    /// Default is 120 seconds.
    /// </summary>
    /// <param name="timeout">The delivery timeout. Must be at least one millisecond.</param>
    public ProducerBuilder<TKey, TValue> WithDeliveryTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Delivery timeout must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        _deliveryTimeoutMs = (int)timeout.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Enables or disables live producer delivery diagnostics.
    /// Disabled by default to avoid diagnostic bookkeeping in normal producer runs.
    /// </summary>
    /// <param name="enable">Whether to enable delivery diagnostics.</param>
    internal ProducerBuilder<TKey, TValue> WithDeliveryDiagnostics(bool enable = true)
    {
        _enableDeliveryDiagnostics = enable;
        return this;
    }

    /// <summary>
    /// Sets the request timeout for individual broker requests.
    /// Equivalent to Kafka's <c>request.timeout.ms</c>: it is sent as the <c>timeout_ms</c> of every
    /// ProduceRequest, which is how long the broker waits for <c>acks=all</c> replication, and it is how
    /// long the producer waits for a response unless <see cref="WithResponseTimeout"/> sets that separately.
    /// Default is 15 seconds, or the client's request timeout for a producer created from a shared <see cref="KafkaClient"/>.
    /// </summary>
    /// <param name="timeout">The request timeout. Must be at least one millisecond.</param>
    public ProducerBuilder<TKey, TValue> WithRequestTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Request timeout must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        _requestTimeoutMs = (int)timeout.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets how long the producer waits for a broker response on a connection before it abandons
    /// the request, closes the connection, and retries the batch.
    /// Equivalent to librdkafka's <c>socket.timeout.ms</c>.
    /// Defaults to the request timeout (<see cref="WithRequestTimeout"/>), which is still sent to the
    /// broker as the <c>timeout_ms</c> of every ProduceRequest, so a shorter response timeout detects an
    /// unresponsive broker sooner without shortening the replication wait the broker is asked for.
    /// The delivery timeout must be at least this value plus the linger time.
    /// </summary>
    /// <remarks>
    /// A producer created from a shared <see cref="KafkaClient"/> uses the client's connections, which
    /// still time out after the client's request timeout; this value bounds how long the producer itself
    /// waits for each produce response.
    /// </remarks>
    /// <param name="timeout">The response timeout. Must be at least one millisecond.</param>
    public ProducerBuilder<TKey, TValue> WithResponseTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Response timeout must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        _responseTimeoutMs = (int)timeout.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the initial delay before reconnecting to a broker after a connection failure.
    /// Equivalent to Kafka's <c>reconnect.backoff.ms</c>. Set to zero to disable the delay.
    /// When the maximum is not configured, it uses this value and disables exponential growth.
    /// </summary>
    /// <param name="backoff">The reconnect backoff. Cannot be negative.</param>
    public ProducerBuilder<TKey, TValue> WithReconnectBackoff(TimeSpan backoff)
    {
        ThrowIfClientOwnedConnectionSettings();
        _reconnectBackoffMs = ReconnectBackoffValidation.ToMilliseconds(
            backoff,
            nameof(backoff),
            "Reconnect backoff cannot be negative");
        _reconnectBackoffConfigured = true;
        return this;
    }

    /// <summary>
    /// Sets the maximum delay before reconnecting to a broker after repeated connection failures.
    /// Equivalent to Kafka's <c>reconnect.backoff.max.ms</c>.
    /// </summary>
    /// <param name="backoff">The maximum reconnect backoff. Cannot be negative.</param>
    public ProducerBuilder<TKey, TValue> WithReconnectBackoffMax(TimeSpan backoff)
    {
        ThrowIfClientOwnedConnectionSettings();
        _reconnectBackoffMaxMs = ReconnectBackoffValidation.ToMilliseconds(
            backoff,
            nameof(backoff),
            "Maximum reconnect backoff cannot be negative");
        _reconnectBackoffMaxConfigured = true;
        return this;
    }

    /// <summary>
    /// Sets the maximum idle time before unused broker connections are closed.
    /// Equivalent to Kafka's <c>connections.max.idle.ms</c>. Use <see cref="Timeout.InfiniteTimeSpan"/> to disable.
    /// </summary>
    /// <param name="idle">The maximum idle time. Must be non-negative, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    public ProducerBuilder<TKey, TValue> WithConnectionsMaxIdle(TimeSpan idle)
    {
        ThrowIfClientOwnedConnectionSettings();
        _connectionsMaxIdleMs = ConnectionOptions.ToConnectionsMaxIdleMs(idle, nameof(idle));
        return this;
    }

    /// <summary>
    /// Sets the application-level retry policy for produce operations.
    /// When set, retriable exceptions from <see cref="IKafkaProducer{TKey,TValue}.ProduceAsync(ProducerMessage{TKey,TValue}, CancellationToken)"/>
    /// will be retried according to this policy.
    /// </summary>
    /// <param name="retryPolicy">The retry policy to use.</param>
    public ProducerBuilder<TKey, TValue> WithRetryPolicy(IRetryPolicy retryPolicy)
    {
        _retryPolicy = retryPolicy ?? throw new ArgumentNullException(nameof(retryPolicy));
        return this;
    }

    /// <summary>
    /// Registers an application metric for broker telemetry subscriptions on built producers.
    /// Duplicate names replace the previous metric.
    /// </summary>
    /// <param name="metric">The application metric to register.</param>
    public ProducerBuilder<TKey, TValue> RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);
        _applicationMetrics[metric.Name] = metric;
        return this;
    }

    /// <summary>
    /// Removes an application metric registration from this builder.
    /// Missing names are ignored.
    /// </summary>
    /// <param name="name">The application metric name.</param>
    public ProducerBuilder<TKey, TValue> UnregisterMetricFromSubscription(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _applicationMetrics.Remove(name);
        return this;
    }

    /// <summary>
    /// Controls whether built clients push their metrics to the cluster through KIP-714 client
    /// telemetry (Java's <c>enable.metrics.push</c>). Default is true. When false, the client sends
    /// no <c>GetTelemetrySubscriptions</c> or <c>PushTelemetry</c> requests and its client instance
    /// ID stays null.
    /// </summary>
    /// <param name="enabled">Whether to push client metrics when the broker requests them.</param>
    public ProducerBuilder<TKey, TValue> WithMetricsPush(bool enabled = true)
    {
        _enableMetricsPush = enabled;
        return this;
    }

    /// <summary>
    /// Sets the maximum number of in-flight produce requests per broker connection, Kafka's
    /// <c>max.in.flight.requests.per.connection</c>. Default is 5 with idempotence enabled and
    /// 100 with idempotence disabled.
    /// </summary>
    /// <remarks>
    /// Idempotent and transactional producers cap this value at 5. With idempotence disabled and a
    /// value greater than 1, a retry can reorder records within a partition; enable idempotence or
    /// use 1 when retry-safe ordering is required.
    /// </remarks>
    /// <param name="maxInFlightRequestsPerConnection">The limit, from 1 to 1,000,000.</param>
    /// <exception cref="InvalidOperationException">
    /// The producer is created from a shared <see cref="KafkaClient"/>. Use
    /// <see cref="KafkaClientBuilder.WithMaxInFlightRequestsPerConnection"/> instead.
    /// </exception>
    public ProducerBuilder<TKey, TValue> WithMaxInFlightRequestsPerConnection(int maxInFlightRequestsPerConnection)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInFlightRequestsPerConnection, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            maxInFlightRequestsPerConnection,
            ProducerOptions.MaxAllowedMaxInFlightRequestsPerConnection);
        _maxInFlightRequestsPerConnection = maxInFlightRequestsPerConnection;
        return this;
    }

    /// <summary>
    /// Sets how many times a batch is resent after a retriable failure of a request that reached
    /// the broker, Kafka's <c>retries</c>. Default is <see cref="int.MaxValue"/>, which leaves the
    /// delivery timeout (<see cref="WithDeliveryTimeout"/>) as the only bound.
    /// </summary>
    /// <remarks>
    /// When the retries are used up, the batch fails with a <see cref="Errors.ProduceException"/>
    /// that carries the last error. The delivery timeout still bounds the total time. A send that
    /// fails before the request is written does not count as a retry.
    /// </remarks>
    /// <param name="retries">
    /// The maximum number of resends. Cannot be negative, and must be at least 1 when idempotence is
    /// enabled (the default); building the producer fails otherwise.
    /// </param>
    public ProducerBuilder<TKey, TValue> WithRetries(int retries)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retries);
        _retries = retries;
        return this;
    }

    /// <summary>
    /// Sets the initial delay for retrying failed broker requests.
    /// Equivalent to Kafka's <c>retry.backoff.ms</c>.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithRetryBackoff(TimeSpan backoff)
    {
        ThrowIfClientOwnedConnectionSettings();
        if (backoff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(backoff), "Retry backoff cannot be negative");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(backoff.TotalMilliseconds, int.MaxValue, nameof(backoff));

        _retryBackoffMs = (int)backoff.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the maximum delay for retrying repeatedly failed broker requests.
    /// Equivalent to Kafka's <c>retry.backoff.max.ms</c>.
    /// </summary>
    public ProducerBuilder<TKey, TValue> WithRetryBackoffMax(TimeSpan backoff)
    {
        ThrowIfClientOwnedConnectionSettings();
        if (backoff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(backoff), "Maximum retry backoff cannot be negative");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(backoff.TotalMilliseconds, int.MaxValue, nameof(backoff));

        _retryBackoffMaxMs = (int)backoff.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the time budget for disposing the producer. Default is 30 seconds.
    /// </summary>
    /// <remarks>
    /// Disposal spends up to 40% of this time flushing pending messages. It then cancels the work
    /// that is still in flight and releases resources in the time that is left, so messages that
    /// were not delivered in the first phase can fail. The budget is a target, not a strict
    /// deadline: cleanup still runs when the budget is used up, so disposal can take longer.
    /// </remarks>
    /// <param name="timeout">
    /// The close timeout. Must be at least one millisecond, or <see cref="TimeSpan.Zero"/> to wait
    /// without a limit.
    /// </param>
    public ProducerBuilder<TKey, TValue> WithCloseTimeout(TimeSpan timeout)
    {
        // Zero disables the limit, so a positive value must not truncate to 0 ms.
        if (timeout != TimeSpan.Zero && timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Close timeout must be zero (no limit) or at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        _closeTimeoutMs = (int)timeout.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the maximum size of a produce request in bytes, Kafka's <c>max.request.size</c>.
    /// Default is 1048576 (1 MiB).
    /// </summary>
    /// <remarks>
    /// <para>
    /// This also limits the size of a single record, measured before compression: a record whose
    /// uncompressed request would be larger fails with <see cref="Protocol.ErrorCode.MessageTooLarge"/>,
    /// even if it would compress to well below the broker's limits. Java's <c>max.request.size</c> behaves
    /// the same way.
    /// </para>
    /// <para>
    /// The broker's <c>message.max.bytes</c> and the topic's <c>max.message.bytes</c> apply to the record
    /// batch after compression. When you rely on compression to fit large records under those limits, raise
    /// this value to at least the records' uncompressed size as well. When the compressed records are still
    /// too large, raise the topic's <c>max.message.bytes</c> too. The batch size
    /// (<see cref="WithBatchSize"/>) does not have to be raised, because a record larger than the
    /// batch size is sent in a batch of its own.
    /// </para>
    /// </remarks>
    /// <param name="maxRequestSize">The maximum request size in bytes. Must be at least 1.</param>
    public ProducerBuilder<TKey, TValue> WithMaxRequestSize(int maxRequestSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRequestSize, 1);
        _maxRequestSize = maxRequestSize;
        return this;
    }

    internal ProducerBuilder<TKey, TValue> WithValueTaskSourcePoolSize(int poolSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(poolSize);
        _valueTaskSourcePoolSize = poolSize;
        return this;
    }

    internal ProducerBuilder<TKey, TValue> WithArenaCapacity(int arenaCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(arenaCapacity);
        _arenaCapacity = arenaCapacity;
        return this;
    }

    internal ProducerBuilder<TKey, TValue> WithInitialBatchRecordCapacity(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        _initialBatchRecordCapacity = capacity;
        return this;
    }

    internal ProducerBuilder<TKey, TValue> WithSaslOptions(
        SaslMechanism mechanism,
        string? username,
        string? password,
        GssapiConfig? gssapiConfig,
        OAuthBearerConfig? oauthConfig,
        AwsMskIamConfig? awsMskIamConfig = null,
        bool saslScramTokenAuth = false,
        Func<CancellationToken, ValueTask<SaslCredentials>>? credentialProvider = null)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = mechanism;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = credentialProvider;
        _gssapiConfig = gssapiConfig;
        _oauthConfig = oauthConfig;
        _saslScramTokenAuth = saslScramTokenAuth;
        _awsMskIamConfig = awsMskIamConfig ?? (mechanism == SaslMechanism.AwsMskIam ? new AwsMskIamConfig() : null);
        _oauthTokenProvider = null;
        return this;
    }

    /// <summary>
    /// Builds and initializes the producer, ready for immediate use.
    /// This is equivalent to calling <see cref="Build"/> followed by <see cref="IInitializableKafkaClient.InitializeAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the initialization.</param>
    /// <returns>An initialized producer ready to produce messages.</returns>
    public async ValueTask<IKafkaProducer<TKey, TValue>> BuildAsync(
        CancellationToken cancellationToken = default)
    {
        IKafkaProducer<TKey, TValue> producer = Build();
        try
        {
            await producer.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return producer;
        }
        catch
        {
            await producer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Builds and initializes a topic-specific producer bound to the specified topic, ready for immediate use.
    /// </summary>
    /// <param name="topic">The topic to bind the producer to.</param>
    /// <param name="cancellationToken">Cancellation token for the initialization.</param>
    /// <returns>An initialized producer bound to the specified topic.</returns>
    public async ValueTask<ITopicProducer<TKey, TValue>> BuildForTopicAsync(
        string topic,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topic);
        IKafkaProducer<TKey, TValue> producer = await BuildAsync(cancellationToken).ConfigureAwait(false);
        return new TopicProducer<TKey, TValue>(producer, topic, ownsProducer: true);
    }

    public IKafkaProducer<TKey, TValue> Build()
    {
        if (_bootstrapServers.Count == 0)
        {
            throw new InvalidOperationException("Bootstrap servers must be specified. Call WithBootstrapServers() before Build().");
        }

        if (_compressionType == Protocol.Records.CompressionType.Brotli)
        {
            throw new NotSupportedException(
                "Brotli compression (CompressionType.Brotli = 5) is not part of the Apache Kafka protocol specification. " +
                "Standard Kafka brokers will reject produce requests using this compression type. " +
                "Installing Dekaf.Compression.Brotli on both clients does not change this; use BrotliCompressionCodec " +
                "directly for client-side use cases such as local or custom storage. " +
                "For standard Kafka broker communication, use Gzip, Snappy, Lz4, or Zstd instead.");
        }

        if (_transactionalId is not null && !_enableIdempotence)
        {
            throw new InvalidOperationException("Idempotence cannot be disabled when TransactionalId is set. Transactions require idempotence for correctness.");
        }

        if (_transactionalId is not null && _connectionsPerBroker > 1)
        {
            throw new InvalidOperationException(
                "ConnectionsPerBroker cannot be greater than 1 when TransactionalId is set. " +
                "Transaction coordination requests require a single connection per broker. " +
                "Either remove WithTransactionalId() or use ConnectionsPerBroker = 1.");
        }

        if (_enableTwoPhaseCommit && _transactionalId is null)
        {
            throw new InvalidOperationException("Two-phase commit requires TransactionalId to be set.");
        }

        if (_enableIdempotence && _acks == Acks.None)
        {
            throw new InvalidOperationException("Acks.None is incompatible with idempotence because the broker cannot acknowledge sequence numbers without sending a response.");
        }

        ProducerOptions.ValidateRetries(_enableIdempotence, _retries);

        if (_enableAdaptiveConnections && _maxConnectionsPerBroker < _connectionsPerBroker)
        {
            throw new InvalidOperationException(
                $"MaxConnectionsPerBroker ({_maxConnectionsPerBroker}) must be >= ConnectionsPerBroker ({_connectionsPerBroker}). " +
                $"Adaptive scaling would be permanently disabled since the initial connection count already exceeds the maximum.");
        }

        int reconnectBackoffMaxMs = ReconnectBackoffValidation.ResolveMaximumMilliseconds(
            _reconnectBackoffMs,
            _reconnectBackoffMaxMs,
            _reconnectBackoffConfigured,
            _reconnectBackoffMaxConfigured);
        ExponentialRetryBackoff.Validate(_retryBackoffMs, _retryBackoffMaxMs);

        ProducerOptions.ValidateArenaCapacity(_batchSize, _arenaCapacity);

        // A shared client's connections time out on the client's request timeout, so a
        // producer deadline that expired first would retry into the same connection.
        int requestTimeoutMs = _requestTimeoutMs
            ?? _clientInfrastructure?.RequestTimeoutMs
            ?? ProducerOptions.DefaultRequestTimeoutMs;

        // The delivery timeout must outlast one client-side wait for a response, which is the
        // response timeout when set; the request timeout then only bounds the broker's wait.
        int responseTimeoutMs = _responseTimeoutMs ?? requestTimeoutMs;
        string responseTimeoutName = _responseTimeoutMs is null ? "RequestTimeoutMs" : "ResponseTimeoutMs";
        long minimumDeliveryTimeoutMs = (long)responseTimeoutMs + _lingerMs;
        int deliveryTimeoutMs = _deliveryTimeoutMs ?? 120_000;
        if (_deliveryTimeoutMs is null
            && _requestTimeoutMs is null
            && _responseTimeoutMs is null
            && deliveryTimeoutMs < minimumDeliveryTimeoutMs)
        {
            // An inherited client request timeout longer than the default delivery timeout
            // raises the default instead of failing a build that sets neither value.
            deliveryTimeoutMs = (int)Math.Min(minimumDeliveryTimeoutMs, int.MaxValue);
        }

        if (deliveryTimeoutMs < minimumDeliveryTimeoutMs)
        {
            throw new InvalidOperationException(
                $"DeliveryTimeoutMs ({deliveryTimeoutMs}) must be greater than or equal to " +
                $"{responseTimeoutName} ({responseTimeoutMs}) + LingerMs ({_lingerMs}) = {minimumDeliveryTimeoutMs}.");
        }

        // Java Kafka client enforces acks=all when enable.idempotence=true.
        // With acks=leader, the leader acknowledges before ISR replication completes,
        // which can cause OutOfOrderSequenceNumber on leader failover and makes the
        // idempotent guarantee weaker. Override to match Java client behavior.
        Acks effectiveAcks = _acks;
        if (_enableIdempotence && effectiveAcks != Acks.All)
        {
            _loggerFactory?.CreateLogger<KafkaProducer<TKey, TValue>>()
                .LogWarning("Idempotence is enabled but acks was set to {Acks}. " +
                            "Overriding to Acks.All as required by the Kafka protocol for idempotent producers.",
                            _acks);
            effectiveAcks = Acks.All;
        }

        if (_clientInfrastructure is null)
        {
            GssapiConfig.ValidateForBuild(_saslMechanism, _gssapiConfig);
        }

        if (_keySerializer is not null && _asyncKeySerializer is not null)
        {
            throw new InvalidOperationException(
                "Both a synchronous and an asynchronous key serializer are configured. Configure only one of " +
                "WithKeySerializer(ISerializer<TKey>) or WithKeySerializer(IAsyncSerializer<TKey>).");
        }

        if (_valueSerializer is not null && _asyncValueSerializer is not null)
        {
            throw new InvalidOperationException(
                "Both a synchronous and an asynchronous value serializer are configured. Configure only one of " +
                "WithValueSerializer(ISerializer<TValue>) or WithValueSerializer(IAsyncSerializer<TValue>).");
        }

        // A component with an async serializer never reaches the synchronous serialize path;
        // its sync slot holds a throwing placeholder as defense in depth.
        ISerializer<TKey> keySerializer = _asyncKeySerializer is not null
            ? AsyncOnlySerializerPlaceholder<TKey>.Instance
            : _keySerializer ?? GetDefaultSerializer<TKey>("key", "WithKeySerializer");
        ISerializer<TValue> valueSerializer = _asyncValueSerializer is not null
            ? AsyncOnlySerializerPlaceholder<TValue>.Instance
            : _valueSerializer ?? GetDefaultSerializer<TValue>("value", "WithValueSerializer");

        IDekafMemoryBudget memoryBudget = _clientInfrastructure?.MemoryBudget ?? DekafMemoryBudget.Global;

        int maxInFlightRequestsPerConnection = ProducerOptions.ResolveMaxInFlightRequestsPerConnection(
            _maxInFlightRequestsPerConnection,
            _enableIdempotence);

        var options = new ProducerOptions
        {
            BootstrapServers = _bootstrapServers,
            ClientId = _clientId ?? ProducerOptions.DefaultClientId,
            Acks = effectiveAcks,
            LingerMs = _lingerMs,
            BatchSize = _batchSize,
            MaxRecordsPerBatch = _maxRecordsPerBatch,
            BufferMemory = _bufferMemory ?? memoryBudget.PreviewProducerLimit(),
            BufferMemoryAllocationStrategy = _bufferMemoryAllocationStrategy,
            IsAutoTuned = _bufferMemory is null,
            MaxBufferedRecords = _maxBufferedRecords,
            MaxInFlightRequestsPerConnection = maxInFlightRequestsPerConnection,
            Retries = _retries,
            RetryBackoffMs = _retryBackoffMs,
            RetryBackoffMaxMs = _retryBackoffMaxMs,
            MaxBlockMs = _maxBlockMs ?? 60000, // 60 seconds default
            TopicMetadataPropagationTimeoutMs = _topicMetadataPropagationTimeoutMs,
            DeliveryLatencyTargetMs = _deliveryLatencyTargetMs ?? 10,
            DeliveryTimeoutMs = deliveryTimeoutMs,
            RequestTimeoutMs = requestTimeoutMs,
            ResponseTimeoutMs = _responseTimeoutMs,
            ReconnectBackoffMs = _reconnectBackoffMs,
            ReconnectBackoffMaxMs = reconnectBackoffMaxMs,
            ConnectionsMaxIdleMs = _connectionsMaxIdleMs,
            ConnectionTimeout = _connectionTimeout,
            ConnectionTimeoutMax = _connectionTimeoutMax ?? _connectionTimeout,
            EnableTcpKeepAlive = _enableTcpKeepAlive,
            TcpKeepAliveTime = _tcpKeepAliveTime,
            TcpKeepAliveInterval = _tcpKeepAliveInterval,
            TcpKeepAliveRetryCount = _tcpKeepAliveRetryCount,
            EnableIdempotence = _enableIdempotence,
            ConnectionsPerBroker = _connectionsPerBroker,
            TransactionalId = _transactionalId,
            InlineTransactionCompletions = _inlineTransactionCompletions,
            EnableTwoPhaseCommit = _enableTwoPhaseCommit,
            TransactionTimeoutMs = _transactionTimeoutMs ?? 60000,
            CloseTimeoutMs = _closeTimeoutMs,
            MaxRequestSize = _maxRequestSize,
            CompressionType = _compressionType,
            CompressionLevel = _compressionLevel,
            Partitioner = _partitionerType,
            HashEmptyKeysForTopic = HashEmptyKeysForTopic,
            CustomPartitioner = _customPartitioner,
            EnableAdaptivePartitioning = _enableAdaptivePartitioning,
            PartitionerAvailabilityTimeoutMs = _partitionerAvailabilityTimeoutMs,
            IgnorePartitionerKeys = _ignorePartitionerKeys,
            ClientRack = _clientRack,
            EnableRackAwarePartitioning = _enableRackAwarePartitioning,
            UseTls = _useTls,
            TlsConfig = _tlsConfig,
            RemoteCertificateValidationCallback = _remoteCertificateValidationCallback,
            SaslMechanism = _saslMechanism,
            SaslUsername = _saslUsername,
            SaslPassword = _saslPassword,
            SaslCredentialProvider = _saslCredentialProvider,
            UsesClientOwnedDynamicSaslCredentials =
                _clientInfrastructure?.UsesDynamicSaslCredentials == true,
            SaslScramTokenAuth = _saslScramTokenAuth,
            SaslScramMaxIterations = _saslScramMaxIterations,
            GssapiConfig = _gssapiConfig,
            OAuthBearerConfig = _oauthConfig,
            OAuthBearerTokenProvider = _oauthTokenProvider,
            AwsMskIamConfig = _awsMskIamConfig,
            MetadataMaxIdleMs = _metadataMaxIdleMs,
            MetadataMaxAgeMs = (long)_metadataMaxAge.TotalMilliseconds,
            MetadataRecoveryStrategy = _metadataRecoveryStrategy,
            MetadataClusterCheckEnabled = _metadataClusterCheckEnabled,
            AllowAutoCreateTopics = _allowAutoCreateTopics,
            MetadataRecoveryRebootstrapTriggerMs = _metadataRecoveryRebootstrapTriggerMs,
            ClientDnsLookup = _clientDnsLookup,
            Proxy = _proxy,
            BootstrapResolveTimeoutMs = _bootstrapResolveTimeoutMs,
            DnsResolver = _dnsResolver,
            SocketSendBufferBytes = _socketSendBufferBytes,
            SocketReceiveBufferBytes = _socketReceiveBufferBytes,
            ValueTaskSourcePoolSize = _valueTaskSourcePoolSize,
            ArenaCapacity = _arenaCapacity,
            InitialBatchRecordCapacity = _initialBatchRecordCapacity,
            Interceptors = _interceptors?.Count > 0 ? _interceptors.ToArray() : null,
            RetryPolicy = _retryPolicy,
            EnableAdaptiveConnections = _enableAdaptiveConnections,
            MaxConnectionsPerBroker = _maxConnectionsPerBroker,
            ScaleCooldownMsOverride = _scaleCooldownMsOverride,
            EnableDeliveryDiagnostics = _enableDeliveryDiagnostics,
            EnableMetricsPush = _enableMetricsPush,
            ApplicationMetrics = _applicationMetrics.Count > 0 ? _applicationMetrics.Values.ToArray() : [],
            ClientStateListener = _clientStateListener
        };

        var metadataOptions = new MetadataOptions
        {
            MetadataRefreshInterval = _metadataMaxAge,
            MetadataRecoveryStrategy = _metadataRecoveryStrategy,
            MetadataClusterCheckEnabled = _metadataClusterCheckEnabled,
            AllowAutoTopicCreation = _allowAutoCreateTopics,
            MetadataRecoveryRebootstrapTriggerMs = _metadataRecoveryRebootstrapTriggerMs,
            ClientDnsLookup = _clientDnsLookup,
            ResolveDnsThroughProxy = options.Proxy is not null,
            BootstrapResolveTimeoutMs = _bootstrapResolveTimeoutMs,
            DnsResolver = _dnsResolver,
            RetryBackoffMs = _retryBackoffMs,
            RetryBackoffMaxMs = _retryBackoffMaxMs,
            // Java parity: initial metadata blocks up to max.block.ms, retrying throughout.
            InitTimeoutMs = options.MaxBlockMs
        };

        KafkaProducer<TKey, TValue> producer = _clientInfrastructure is null
            ? new KafkaProducer<TKey, TValue>(
                options,
                keySerializer,
                valueSerializer,
                _loggerFactory,
                metadataOptions,
                asyncKeySerializer: _asyncKeySerializer,
                asyncValueSerializer: _asyncValueSerializer)
            : new KafkaProducer<TKey, TValue>(
                options,
                keySerializer,
                valueSerializer,
                _clientInfrastructure.ConnectionPool,
                _clientInfrastructure.MetadataManager,
                memoryBudget,
                _loggerFactory,
                asyncKeySerializer: _asyncKeySerializer,
                asyncValueSerializer: _asyncValueSerializer);

        // BufferMemory is seeded from PreviewProducerLimit(), including this producer's share.
        // Concurrent budget changes can invalidate that preview. RegisterProducer publishes a
        // new snapshot and applies it inline when no dispatcher is active. Otherwise Build() can
        // return with the preview limit; the active dispatcher applies the latest snapshot after
        // its current callbacks finish. Auto-tuned limits are eventually consistent in that case.
        if (options.IsAutoTuned)
        {
            memoryBudget.RegisterProducer(producer);
        }
        else
        {
            memoryBudget.ReserveExplicit(_bufferMemory!.Value);
        }

        return producer;
    }

    /// <summary>
    /// Builds a topic-specific producer bound to the specified topic.
    /// </summary>
    /// <remarks>
    /// <para>The returned topic producer owns the underlying producer and will dispose it
    /// when the topic producer is disposed.</para>
    /// </remarks>
    /// <param name="topic">The topic to bind the producer to.</param>
    /// <returns>A producer bound to the specified topic.</returns>
    public ITopicProducer<TKey, TValue> BuildForTopic(string topic)
    {
        ArgumentNullException.ThrowIfNull(topic);
        IKafkaProducer<TKey, TValue> producer = Build();
        return new TopicProducer<TKey, TValue>(producer, topic, ownsProducer: true);
    }

    private static ISerializer<T> GetDefaultSerializer<T>(string componentName, string configureMethod)
    {
        if (typeof(T) == typeof(string))
        {
            return (ISerializer<T>)(object)Serializers.String;
        }

        if (typeof(T) == typeof(byte[]))
        {
            return (ISerializer<T>)(object)Serializers.ByteArray;
        }

        if (typeof(T) == typeof(ReadOnlyMemory<byte>))
        {
            return (ISerializer<T>)(object)Serializers.RawBytes;
        }

        if (typeof(T) == typeof(int))
        {
            return (ISerializer<T>)(object)Serializers.Int32;
        }

        if (typeof(T) == typeof(long))
        {
            return (ISerializer<T>)(object)Serializers.Int64;
        }

        if (typeof(T) == typeof(Guid))
        {
            return (ISerializer<T>)(object)Serializers.Guid;
        }

        if (typeof(T) == typeof(Ignore))
        {
            return (ISerializer<T>)(object)Serializers.Ignore;
        }

        throw new InvalidOperationException(
            $"No built-in {componentName} serializer exists for type '{typeof(T).FullName}'. " +
            $"Configure .{configureMethod}(...) on the producer builder, or use a supported built-in type: " +
            "string, byte[], ReadOnlyMemory<byte>, int, long, Guid, or Ignore.");
    }

    private void ThrowIfClientOwnedBootstrap()
    {
        if (_clientInfrastructure is not null)
        {
            throw new InvalidOperationException("Bootstrap servers are owned by KafkaClient. Configure them on Kafka.Connect(...).");
        }
    }

    private void ThrowIfClientOwnedConnectionSettings()
    {
        if (_clientInfrastructure is not null)
        {
            throw new InvalidOperationException("Connection settings are owned by KafkaClient. Configure them on Kafka.Connect(...).");
        }
    }
}

/// <summary>
/// Fluent builder for creating consumers.
/// </summary>
/// <typeparam name="TKey">Key type.</typeparam>
/// <typeparam name="TValue">Value type.</typeparam>
public sealed class ConsumerBuilder<TKey, TValue>
{
    private const int DefaultMaxCachedStringValueBytes = 4 * 1024;
    private const int DefaultMaxCachedStringValueEntries = 128;

    private readonly KafkaClientInfrastructure? _clientInfrastructure;
    private IReadOnlyList<string> _bootstrapServers = [];
    private string? _clientId;
    private string? _groupId;
    private string? _groupInstanceId;
    private string? _groupRemoteAssignor;
    private string? _clientRack;
    private OffsetCommitMode _offsetCommitMode = OffsetCommitMode.Auto;
    private int _autoCommitIntervalMs = 5000;
    private bool _enableAutoOffsetStore = true;
    private OffsetStoreTiming _offsetStoreTiming = OffsetStoreTiming.AfterProcessing;
    private AutoOffsetReset _autoOffsetReset = AutoOffsetReset.Latest;
    private TimeSpan? _autoOffsetResetDuration;
    private AutoOffsetReset? _autoOffsetResetNewPartitions;
    private TimeSpan? _autoOffsetResetNewPartitionsDuration;
    private int _fetchMinBytes = 1;
    private int _fetchMaxBytes = 52428800;
    private long _fetchBufferMemoryBytes = 100L * 1024 * 1024;
    private bool _isFetchBufferMemoryConfigured;
    private int _maxPartitionFetchBytes = 1048576;
    private int _maxDecompressedBatchBytes = RecordBatch.DefaultMaxDecompressedBatchBytes;
    private int _fetchMaxWaitMs = 500;
    private int _maxPollRecords = 500;
    private int _maxPollIntervalMs = 300000;
    private int _sessionTimeoutMs = 45000;
    private int? _heartbeatIntervalMs;
    private int _rebalanceTimeoutMs = 60000;
    private int _requestTimeoutMs = 30000;
    private int _defaultApiTimeoutMs = 60000;
    private int _retryBackoffMs = 100;
    private int _retryBackoffMaxMs = 1000;
    private bool _checkCrcs = true;
    private bool _useTls;
    private TlsConfig? _tlsConfig;
    private List<IConsumerInterceptor<TKey, TValue>>? _interceptors;
    private SaslMechanism _saslMechanism = SaslMechanism.None;
    private string? _saslUsername;
    private string? _saslPassword;
    private Func<CancellationToken, ValueTask<SaslCredentials>>? _saslCredentialProvider;
    private bool _saslScramTokenAuth;
    private int _saslScramMaxIterations = ScramAuthenticator.DefaultMaxIterations;
    private GssapiConfig? _gssapiConfig;
    private OAuthBearerConfig? _oauthConfig;
    private Func<CancellationToken, ValueTask<OAuthBearerToken>>? _oauthTokenProvider;
    private AwsMskIamConfig? _awsMskIamConfig;
    private IDeserializer<TKey>? _keyDeserializer;
    private IDeserializer<TValue>? _valueDeserializer;
    private IAsyncDeserializer<TKey>? _asyncKeyDeserializer;
    private IAsyncDeserializer<TValue>? _asyncValueDeserializer;
    private IConsumerRecordFilter? _recordFilter;
    private bool _cacheStringValues;
    private int _maxCachedStringValueBytes = DefaultMaxCachedStringValueBytes;
    private int _maxCachedStringValueEntries = DefaultMaxCachedStringValueEntries;
    private IRebalanceListener? _rebalanceListener;
    private IConsumerAwareRebalanceListener? _consumerAwareRebalanceListener;
    private List<IRebalanceListener>? _additionalRebalanceListeners;
    private TimeSpan _partitionStopTimeout = TimeSpan.FromSeconds(5);
    private IOffsetCommitObserver? _commitObserver;
    private Microsoft.Extensions.Logging.ILoggerFactory? _loggerFactory;
    private Dekaf.Diagnostics.IClientStateListener? _clientStateListener;
    private bool _enablePartitionEof;
    private int _socketSendBufferBytes;
    private int _socketReceiveBufferBytes;
    private int _queuedMinMessages = ConsumerOptions.DefaultQueuedMinMessages;
    private bool _queuedMinMessagesFromConfluent;
    private int? _queuedMaxMessagesKbytes;
    private MetadataRecoveryStrategy _metadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap;
    private bool _metadataClusterCheckEnabled = true;
    private bool _allowAutoCreateTopics;
    private int _metadataRecoveryRebootstrapTriggerMs = 300000;
    private ClientDnsLookup _clientDnsLookup = ClientDnsLookup.UseAllDnsIps;
    private int _bootstrapResolveTimeoutMs = 120000;
    private ProxyConfig? _proxy;
    private ClientDnsEndpointResolver _dnsResolver = ClientDnsEndpointResolver.Default;
    private readonly List<string> _topicsToSubscribe = [];
    private string? _topicPatternToSubscribe;
    private TimeSpan _metadataMaxAge = TimeSpan.FromMilliseconds(ConnectionOptionValidation.DefaultMetadataMaxAgeMs);
    private IsolationLevel _isolationLevel = IsolationLevel.ReadUncommitted;
    private IRetryPolicy? _retryPolicy;
    private int _prefetchPipelineDepth = 3;
    private int _connectionsPerBroker = 2;
    private bool _enableAdaptiveConnections = true;
    private int _maxConnectionsPerBroker = ConsumerOptions.DefaultMaxConnectionsPerBroker;
    private bool _isMaxConnectionsPerBrokerConfigured;
    private int _reconnectBackoffMs = 50;
    private int _reconnectBackoffMaxMs = 1000;
    private bool _reconnectBackoffConfigured;
    private bool _reconnectBackoffMaxConfigured;
    private int _connectionsMaxIdleMs = ConnectionOptions.DefaultConnectionsMaxIdleMs;
    private TimeSpan _connectionTimeout = ConnectionOptions.DefaultConnectionTimeout;
    private TimeSpan? _connectionTimeoutMax;
    private bool _enableTcpKeepAlive = ConnectionOptions.DefaultEnableTcpKeepAlive;
    private TimeSpan _tcpKeepAliveTime = ConnectionOptions.DefaultTcpKeepAliveTime;
    private TimeSpan _tcpKeepAliveInterval = ConnectionOptions.DefaultTcpKeepAliveInterval;
    private int _tcpKeepAliveRetryCount = ConnectionOptions.DefaultTcpKeepAliveRetryCount;
    private RemoteCertificateValidationCallback? _remoteCertificateValidationCallback;
    private bool _enableAdaptiveFetchSizing;
    private AdaptiveFetchSizingOptions? _adaptiveFetchSizingOptions;
    private bool _usesHighThroughputAdaptiveDefaults;
    private bool _enableFetchSessions = true;
    private readonly Dictionary<string, ApplicationTelemetryMetric> _applicationMetrics = new(StringComparer.Ordinal);
    private bool _enableMetricsPush = true;

    public ConsumerBuilder()
    {
    }

    internal ConsumerBuilder(KafkaClientInfrastructure clientInfrastructure)
    {
        _clientInfrastructure = clientInfrastructure;
        _allowAutoCreateTopics = clientInfrastructure.MetadataManager.Options.ConfiguredAllowAutoTopicCreation ?? false;
        _enableMetricsPush = clientInfrastructure.EnableMetricsPush;
        _bootstrapServers = clientInfrastructure.BootstrapServers;
        _loggerFactory = clientInfrastructure.LoggerFactory;
        _connectionsPerBroker = clientInfrastructure.ConnectionsPerBroker;
        _maxConnectionsPerBroker = clientInfrastructure.MaxConnectionsPerBroker;
        _isMaxConnectionsPerBrokerConfigured = true;
        _retryBackoffMs = clientInfrastructure.RetryBackoffMs;
        _retryBackoffMaxMs = clientInfrastructure.RetryBackoffMaxMs;
        _bootstrapResolveTimeoutMs = clientInfrastructure.BootstrapResolveTimeoutMs;
    }

    public ConsumerBuilder<TKey, TValue> WithBootstrapServers(string servers)
    {
        ThrowIfClientOwnedBootstrap();
        _bootstrapServers = BootstrapServerList.FromCommaSeparated(servers);
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithBootstrapServers(params string[] servers)
    {
        ThrowIfClientOwnedBootstrap();
        _bootstrapServers = BootstrapServerList.FromValues(servers);
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithClientId(string clientId)
    {
        _clientId = clientId;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithGroupId(string groupId)
    {
        _groupId = groupId;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithGroupInstanceId(string groupInstanceId)
    {
        _groupInstanceId = groupInstanceId;
        return this;
    }

    /// <summary>
    /// Sets the consumer rack ID used for rack-aware assignment and preferred read-replica fetching.
    /// </summary>
    /// <param name="clientRack">The logical rack ID for this consumer.</param>
    public ConsumerBuilder<TKey, TValue> WithClientRack(string clientRack)
    {
        _clientRack = clientRack ?? throw new ArgumentNullException(nameof(clientRack));
        return this;
    }

    /// <summary>
    /// Sets the server-side partition assignor for KIP-848 group coordination.
    /// Common values are "uniform" and "range".
    /// </summary>
    /// <param name="assignor">The server-side assignor name.</param>
    /// <remarks>
    /// When not set, the broker uses its default assignor.
    /// </remarks>
    public ConsumerBuilder<TKey, TValue> WithGroupRemoteAssignor(string assignor)
    {
        _groupRemoteAssignor = assignor ?? throw new ArgumentNullException(nameof(assignor));
        return this;
    }

    /// <summary>
    /// Subscribes the consumer to the specified topic when built.
    /// This is equivalent to calling Subscribe() on the built consumer.
    /// </summary>
    /// <remarks>Requires <see cref="WithGroupId"/>. Without it, building the consumer throws <see cref="InvalidOperationException"/>.</remarks>
    /// <param name="topic">The topic to subscribe to.</param>
    public ConsumerBuilder<TKey, TValue> SubscribeTo(string topic)
    {
        _topicPatternToSubscribe = null;
        _topicsToSubscribe.Add(topic);
        return this;
    }

    /// <summary>
    /// Subscribes the consumer to the specified topics when built.
    /// This is equivalent to calling Subscribe() on the built consumer.
    /// </summary>
    /// <remarks>Requires <see cref="WithGroupId"/>. Without it, building the consumer throws <see cref="InvalidOperationException"/>.</remarks>
    /// <param name="topics">The topics to subscribe to.</param>
    public ConsumerBuilder<TKey, TValue> SubscribeTo(params string[] topics)
    {
        _topicPatternToSubscribe = null;
        _topicsToSubscribe.AddRange(topics);
        return this;
    }

    /// <summary>
    /// Subscribes the consumer to topics matching a broker-side RE2/J regular expression when built.
    /// </summary>
    /// <remarks>
    /// The pattern is sent to Kafka as-is. .NET regular expression syntax is not translated to RE2/J.
    /// Requires ConsumerGroupHeartbeat v1, available on Kafka 4.1+ brokers.
    /// </remarks>
    /// <param name="pattern">The RE2/J topic regex pattern.</param>
    public ConsumerBuilder<TKey, TValue> SubscribeToPattern(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (string.IsNullOrWhiteSpace(pattern))
        {
            throw new ArgumentException("Subscription pattern must be specified.", nameof(pattern));
        }

        _topicsToSubscribe.Clear();
        _topicPatternToSubscribe = pattern;
        return this;
    }

    /// <summary>
    /// Sets the interval for automatic offset commits.
    /// </summary>
    /// <param name="interval">The interval between automatic commits. Must be at least one millisecond.</param>
    public ConsumerBuilder<TKey, TValue> WithAutoCommitInterval(TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval.TotalMilliseconds, 1, nameof(interval));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(interval.TotalMilliseconds, int.MaxValue, nameof(interval));
        _autoCommitIntervalMs = (int)interval.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the offset commit mode, controlling how offsets are stored and committed.
    /// </summary>
    /// <param name="mode">The offset commit mode to use.</param>
    /// <returns>The builder instance for method chaining.</returns>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><see cref="OffsetCommitMode.Auto"/>: Offsets committed automatically in the background (default)</description></item>
    /// <item><description><see cref="OffsetCommitMode.Manual"/>: You must call CommitAsync() explicitly</description></item>
    /// </list>
    /// </remarks>
    public ConsumerBuilder<TKey, TValue> WithOffsetCommitMode(OffsetCommitMode mode)
    {
        _offsetCommitMode = mode;
        return this;
    }

    /// <summary>
    /// Configures at-least-once processing: offsets are committed in the background, but a
    /// record's offset only becomes committable once the application has demonstrably moved
    /// past it. This is Dekaf's default — call this method to make the intent explicit.
    /// </summary>
    /// <returns>The builder instance for method chaining.</returns>
    /// <remarks>
    /// Sets <see cref="OffsetCommitMode.Auto"/>, automatic offset storage, and
    /// <see cref="OffsetStoreTiming.AfterProcessing"/>. In a sequential consume loop
    /// (<c>await foreach</c>), requesting the next record proves the previous one was
    /// processed; an exception that exits the loop leaves the failing record uncommitted so
    /// it is redelivered after a restart or rebalance. Duplicates are possible — processing
    /// must be idempotent. A caught-and-swallowed exception inside the loop body still counts
    /// as processed once the loop continues; for strict per-record acknowledgment use
    /// <see cref="WithAutoOffsetStore"/> (false) with
    /// <see cref="IKafkaConsumer{TKey,TValue}.StoreOffset(ConsumeResult{TKey,TValue})"/>.
    /// </remarks>
    public ConsumerBuilder<TKey, TValue> WithAtLeastOnceProcessing()
    {
        return WithOffsetCommitMode(OffsetCommitMode.Auto)
            .WithAutoOffsetStore(true)
            .WithOffsetStoreTiming(OffsetStoreTiming.AfterProcessing);
    }

    /// <summary>
    /// Configures at-most-once processing: a record's offset is staged for background commit
    /// the moment it is delivered, before processing runs. A record whose processing fails may
    /// already be committed and is then never redelivered.
    /// </summary>
    /// <returns>The builder instance for method chaining.</returns>
    /// <remarks>
    /// Sets <see cref="OffsetCommitMode.Auto"/>, automatic offset storage, and
    /// <see cref="OffsetStoreTiming.OnDelivery"/>. This matches the Confluent/librdkafka
    /// auto-commit convention. Use when occasional message loss is preferable to duplicate
    /// processing.
    /// </remarks>
    public ConsumerBuilder<TKey, TValue> WithAtMostOnceProcessing()
    {
        return WithOffsetCommitMode(OffsetCommitMode.Auto)
            .WithAutoOffsetStore(true)
            .WithOffsetStoreTiming(OffsetStoreTiming.OnDelivery);
    }

    /// <summary>
    /// Controls when automatically stored offsets become committable. Prefer the intent-level
    /// <see cref="WithAtLeastOnceProcessing"/> / <see cref="WithAtMostOnceProcessing"/> methods.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithOffsetStoreTiming(OffsetStoreTiming timing)
    {
        _offsetStoreTiming = timing;
        return this;
    }

    /// <summary>
    /// Controls whether consumed offsets are stored automatically for background auto-commit.
    /// Disable this and call <see cref="IKafkaConsumer{TKey,TValue}.StoreOffset(ConsumeResult{TKey,TValue})"/>
    /// after processing succeeds to get strict per-record acknowledgment: only explicitly
    /// stored offsets are ever committed, so a record that fails before its
    /// <c>StoreOffset</c> call is always redelivered — even when the failure is caught and
    /// the loop continues.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithAutoOffsetStore(bool enabled = true)
    {
        _enableAutoOffsetStore = enabled;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithAutoOffsetReset(AutoOffsetReset autoOffsetReset)
    {
        if (autoOffsetReset == AutoOffsetReset.ByDuration)
        {
            throw new ArgumentException(
                "Use WithAutoOffsetResetByDuration(TimeSpan) to configure duration-based offset reset.",
                nameof(autoOffsetReset));
        }

        _autoOffsetReset = autoOffsetReset;
        _autoOffsetResetDuration = null;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithAutoOffsetResetByDuration(TimeSpan duration)
    {
        AutoOffsetResetStrategy.ValidateDuration(duration);
        _autoOffsetReset = AutoOffsetReset.ByDuration;
        _autoOffsetResetDuration = duration;
        return this;
    }

    /// <summary>
    /// Sets the KIP-1327 offset reset policy for newly expanded partitions.
    /// The base policy continues to apply to pre-existing partitions and out-of-range
    /// committed offsets. No released Kafka version ships KIP-1327 yet, so the base policy
    /// currently applies to newly expanded partitions too.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithAutoOffsetResetNewPartitions(AutoOffsetReset autoOffsetReset)
    {
        if (autoOffsetReset == AutoOffsetReset.ByDuration)
        {
            throw new ArgumentException(
                "Use WithAutoOffsetResetNewPartitionsByDuration(TimeSpan) to configure duration-based offset reset.",
                nameof(autoOffsetReset));
        }

        if (autoOffsetReset == AutoOffsetReset.None)
        {
            throw new ArgumentException(
                "KIP-1327 supports Earliest, Latest, or ByDuration for newly expanded partitions.",
                nameof(autoOffsetReset));
        }

        _autoOffsetResetNewPartitions = autoOffsetReset;
        _autoOffsetResetNewPartitionsDuration = null;
        return this;
    }

    /// <summary>
    /// Sets a duration-based KIP-1327 offset reset policy for newly expanded partitions.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithAutoOffsetResetNewPartitionsByDuration(TimeSpan duration)
    {
        AutoOffsetResetStrategy.ValidateDuration(duration);
        _autoOffsetResetNewPartitions = AutoOffsetReset.ByDuration;
        _autoOffsetResetNewPartitionsDuration = duration;
        return this;
    }

    /// <summary>
    /// Sets the isolation level for transactional reads.
    /// </summary>
    /// <param name="isolationLevel">The isolation level to use.</param>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><see cref="IsolationLevel.ReadUncommitted"/>: Read all records including uncommitted transactions (default)</description></item>
    /// <item><description><see cref="IsolationLevel.ReadCommitted"/>: Only read committed records, filtering out aborted transactional messages</description></item>
    /// </list>
    /// Pass <see cref="IsolationLevel.ReadCommitted"/> to match the default in librdkafka
    /// and Confluent.Kafka.
    /// </remarks>
    public ConsumerBuilder<TKey, TValue> WithIsolationLevel(IsolationLevel isolationLevel)
    {
        _isolationLevel = isolationLevel;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithMaxPollRecords(int maxPollRecords)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPollRecords, 1);
        _maxPollRecords = maxPollRecords;
        return this;
    }

    /// <summary>
    /// Sets the minimum amount of data the server should return for a fetch request.
    /// If insufficient data is available, the request will wait up to <see cref="WithFetchMaxWait"/>
    /// before responding. Equivalent to Kafka's <c>fetch.min.bytes</c> configuration.
    /// Default is 1 byte.
    /// </summary>
    /// <param name="minBytes">The minimum number of bytes to return. Must be at least 1.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public ConsumerBuilder<TKey, TValue> WithFetchMinBytes(int minBytes)
    {
        if (minBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(minBytes), "Fetch min bytes must be at least 1");
        }

        _fetchMinBytes = minBytes;
        return this;
    }

    /// <summary>
    /// Sets the maximum amount of data the server should return for a fetch request.
    /// Equivalent to Kafka's <c>fetch.max.bytes</c> configuration.
    /// Default is 52428800 (50 MiB).
    /// </summary>
    /// <param name="maxBytes">The maximum number of bytes to return. Must be at least 1.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public ConsumerBuilder<TKey, TValue> WithFetchMaxBytes(int maxBytes)
    {
        if (maxBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "Fetch max bytes must be at least 1");
        }

        _fetchMaxBytes = maxBytes;
        if (_usesHighThroughputAdaptiveDefaults)
        {
            ApplyHighThroughputAdaptiveDefaults();
        }

        return this;
    }

    /// <summary>
    /// Sets the aggregate raw Fetch response memory limit across queued and in-flight
    /// requests. Equivalent to Kafka consumer <c>buffer.memory</c>. Default is 100 MiB.
    /// </summary>
    /// <param name="bytes">
    /// Maximum raw Fetch response bytes. Must cover <see cref="WithFetchMaxBytes"/>.
    /// </param>
    public ConsumerBuilder<TKey, TValue> WithFetchBufferMemory(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bytes, 1);
        _fetchBufferMemoryBytes = bytes;
        _isFetchBufferMemoryConfigured = true;
        return this;
    }

    /// <summary>
    /// Sets the maximum amount of data per-partition the server should return for a fetch request.
    /// Equivalent to Kafka's <c>max.partition.fetch.bytes</c> configuration.
    /// Default is 1048576 (1 MiB).
    /// </summary>
    /// <param name="maxBytes">The maximum number of bytes per partition. Must be at least 1.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public ConsumerBuilder<TKey, TValue> WithMaxPartitionFetchBytes(int maxBytes)
    {
        if (maxBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "Max partition fetch bytes must be at least 1");
        }

        _maxPartitionFetchBytes = maxBytes;
        if (_usesHighThroughputAdaptiveDefaults)
        {
            ApplyHighThroughputAdaptiveDefaults();
        }

        return this;
    }

    /// <summary>
    /// Sets the most bytes one fetched record batch may decompress to. Default is 100 MiB.
    /// </summary>
    /// <remarks>
    /// A compressed batch is decompressed whole before its records are read. This limit stops a small,
    /// highly compressed batch from making the consumer allocate gigabytes.
    /// </remarks>
    /// <param name="maxDecompressedBatchBytes">The limit in bytes. Must be at least 1.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public ConsumerBuilder<TKey, TValue> WithMaxDecompressedBatchBytes(int maxDecompressedBatchBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDecompressedBatchBytes, 1);
        _maxDecompressedBatchBytes = maxDecompressedBatchBytes;
        return this;
    }

    /// <summary>
    /// Enables adaptive fetch sizing, which automatically adjusts <c>MaxPartitionFetchBytes</c>
    /// and <c>FetchMaxBytes</c> based on consumer throughput. When the consumer is keeping up
    /// (processing faster than fetching), fetch sizes grow to reduce round-trip overhead.
    /// Under sustained prefetch memory pressure, fetch sizes shrink.
    /// </summary>
    /// <param name="options">
    /// Optional configuration for the adaptive sizing algorithm. When null, sizing starts from the
    /// configured fetch sizes, and the default limits widen when needed to include them.
    /// </param>
    /// <returns>The builder instance for method chaining.</returns>
    public ConsumerBuilder<TKey, TValue> WithAdaptiveFetchSizing(AdaptiveFetchSizingOptions? options = null)
    {
        _enableAdaptiveFetchSizing = true;
        _adaptiveFetchSizingOptions = options;
        _usesHighThroughputAdaptiveDefaults = false;
        return this;
    }

    /// <summary>
    /// Sets the maximum time the server will block before responding to a fetch request
    /// if there isn't sufficient data to satisfy <see cref="WithFetchMinBytes"/>.
    /// Equivalent to Kafka's <c>fetch.max.wait.ms</c> configuration.
    /// Default is 500ms.
    /// </summary>
    /// <param name="maxWait">The maximum wait duration. Must be at least one millisecond.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public ConsumerBuilder<TKey, TValue> WithFetchMaxWait(TimeSpan maxWait)
    {
        if (maxWait < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(maxWait), "Fetch max wait must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxWait.TotalMilliseconds, int.MaxValue, nameof(maxWait));
        _fetchMaxWaitMs = (int)maxWait.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Enables or disables KIP-227 incremental fetch sessions.
    /// Enabled by default.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithFetchSessions(bool enabled = true)
    {
        _enableFetchSessions = enabled;
        return this;
    }

    /// <summary>
    /// Sets how long the client tolerates transient heartbeat failures before rejoining the group.
    /// Default is 45 seconds.
    /// </summary>
    /// <remarks>
    /// Dekaf uses the KIP-848 consumer protocol. The broker's <c>group.consumer.session.timeout.ms</c>
    /// controls member eviction; this client timeout is not sent to the broker.
    /// </remarks>
    /// <param name="timeout">The local heartbeat retry timeout. Must be at least one millisecond.</param>
    public ConsumerBuilder<TKey, TValue> WithSessionTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Session timeout must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));
        _sessionTimeoutMs = (int)timeout.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the aggregate timeout for finite consumer API operations such as initialization,
    /// commits, committed-offset lookup, watermark lookup, timestamp-offset lookup, and close.
    /// Equivalent to Kafka's <c>default.api.timeout.ms</c>. Default is 60 seconds.
    /// Streaming consume APIs remain long-lived and are controlled by their cancellation token.
    /// </summary>
    /// <param name="timeout">The aggregate API timeout. Must be at least one millisecond.</param>
    public ConsumerBuilder<TKey, TValue> WithDefaultApiTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Default API timeout must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        _defaultApiTimeoutMs = (int)timeout.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the fallback heartbeat interval until the broker supplies an interval.
    /// Default is 3 seconds.
    /// </summary>
    /// <remarks>
    /// Dekaf uses the KIP-848 consumer protocol. The broker controls the heartbeat cadence
    /// through <c>group.consumer.heartbeat.interval.ms</c> and returns it in heartbeat responses.
    /// This value is not sent to the broker and does not need to be lower than
    /// <see cref="WithSessionTimeout"/>.
    /// </remarks>
    /// <param name="interval">The heartbeat interval. Must be at least one millisecond.</param>
    public ConsumerBuilder<TKey, TValue> WithHeartbeatInterval(TimeSpan interval)
    {
        if (interval < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(interval), "Heartbeat interval must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(interval.TotalMilliseconds, int.MaxValue, nameof(interval));

        _heartbeatIntervalMs = (int)interval.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Enables TLS for secure connections.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> UseTls()
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        return this;
    }

    /// <summary>
    /// Configures TLS with custom settings.
    /// </summary>
    /// <param name="config">The TLS configuration.</param>
    public ConsumerBuilder<TKey, TValue> UseTls(TlsConfig config)
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        _tlsConfig = config;
        return this;
    }

    /// <summary>
    /// Configures mutual TLS (mTLS) authentication using certificate files.
    /// </summary>
    /// <param name="caCertPath">Path to the CA certificate file (PEM format).</param>
    /// <param name="clientCertPath">Path to the client certificate file (PEM format).</param>
    /// <param name="clientKeyPath">Path to the client private key file (PEM format).</param>
    /// <param name="keyPassword">Optional password for the private key.</param>
    public ConsumerBuilder<TKey, TValue> UseMutualTls(
        string caCertPath,
        string clientCertPath,
        string clientKeyPath,
        string? keyPassword = null)
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        _tlsConfig = TlsConfig.CreateMutualTls(caCertPath, clientCertPath, clientKeyPath, keyPassword);
        return this;
    }

    /// <summary>
    /// Configures mutual TLS (mTLS) authentication using in-memory certificates.
    /// </summary>
    /// <param name="clientCertificate">The client certificate with private key.</param>
    /// <param name="caCertificate">Optional CA certificate for server validation.</param>
    public ConsumerBuilder<TKey, TValue> UseMutualTls(
        X509Certificate2 clientCertificate,
        X509Certificate2? caCertificate = null)
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        _tlsConfig = TlsConfig.CreateMutualTls(clientCertificate, caCertificate);
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithSaslPlain(string username, string password)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.Plain;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithSaslPlain(
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.Plain;
        _saslCredentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _saslUsername = null;
        _saslPassword = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithSaslScramSha256(string username, string password)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>Sets the maximum server-requested SCRAM PBKDF2 iteration count.</summary>
    /// <param name="maxIterations">Positive limit; the default is 1,000,000.</param>
    public ConsumerBuilder<TKey, TValue> WithSaslScramMaxIterations(int maxIterations)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIterations, 1);
        _saslScramMaxIterations = maxIterations;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithSaslScramSha256(
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslCredentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _saslUsername = null;
        _saslPassword = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithSaslScramSha512(string username, string password)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithSaslScramSha512(
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslCredentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _saslUsername = null;
        _saslPassword = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithSaslScramSha256DelegationToken(string tokenId, string tokenHmac)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslUsername = tokenId;
        _saslPassword = tokenHmac;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = true;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithSaslScramSha512DelegationToken(string tokenId, string tokenHmac)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslUsername = tokenId;
        _saslPassword = tokenHmac;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = true;
        return this;
    }

    /// <summary>
    /// Configures GSSAPI (Kerberos) authentication.
    /// </summary>
    /// <param name="config">The GSSAPI configuration.</param>
    /// <returns>This builder for chaining.</returns>
    public ConsumerBuilder<TKey, TValue> WithGssapi(GssapiConfig config)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.Gssapi;
        _gssapiConfig = config ?? throw new ArgumentNullException(nameof(config));
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures OAUTHBEARER authentication using OAuth 2.0 client credentials flow.
    /// </summary>
    /// <param name="config">The OAuth bearer configuration.</param>
    public ConsumerBuilder<TKey, TValue> WithOAuthBearer(OAuthBearerConfig config)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = config ?? throw new ArgumentNullException(nameof(config));
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures OAUTHBEARER authentication using OAuth 2.0 JWT-bearer assertion flow.
    /// </summary>
    /// <param name="options">The JWT-bearer OAuth options.</param>
    public ConsumerBuilder<TKey, TValue> WithOAuthBearerJwtBearer(OAuthBearerJwtBearerOptions options)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(options);
        var oauthConfig = options.ToOAuthBearerConfig();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = oauthConfig;
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures OAUTHBEARER authentication using OAuth 2.0 JWT-bearer assertion flow.
    /// </summary>
    /// <param name="configure">Callback that configures the JWT-bearer OAuth options.</param>
    public ConsumerBuilder<TKey, TValue> WithOAuthBearerJwtBearer(Action<OAuthBearerJwtBearerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerJwtBearerOptions();
        configure(options);
        return WithOAuthBearerJwtBearer(options);
    }

    /// <summary>Configures private-key JWT client authentication for <c>client_credentials</c>.</summary>
    public ConsumerBuilder<TKey, TValue> WithOAuthBearerClientAssertion(OAuthBearerClientAssertionOptions options)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(options);
        var oauthConfig = options.ToOAuthBearerConfig();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = oauthConfig;
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>Configures private-key JWT client authentication for <c>client_credentials</c>.</summary>
    public ConsumerBuilder<TKey, TValue> WithOAuthBearerClientAssertion(Action<OAuthBearerClientAssertionOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerClientAssertionOptions();
        configure(options);
        return WithOAuthBearerClientAssertion(options);
    }

    /// <summary>
    /// Configures OAUTHBEARER authentication using Azure IMDS managed identity.
    /// </summary>
    /// <param name="options">The Azure IMDS OAuth options.</param>
    public ConsumerBuilder<TKey, TValue> WithOAuthBearerAzureImds(OAuthBearerAzureImdsOptions options)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(options);
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = options.ToOAuthBearerConfig();
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures OAUTHBEARER authentication using Azure IMDS managed identity.
    /// </summary>
    /// <param name="configure">Callback that configures the Azure IMDS OAuth options.</param>
    public ConsumerBuilder<TKey, TValue> WithOAuthBearerAzureImds(Action<OAuthBearerAzureImdsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerAzureImdsOptions { Resource = string.Empty };
        configure(options);
        return WithOAuthBearerAzureImds(options);
    }

    /// <summary>
    /// Configures OAUTHBEARER authentication using a custom token provider.
    /// </summary>
    /// <param name="tokenProvider">A function that provides OAuth tokens on demand.</param>
    public ConsumerBuilder<TKey, TValue> WithOAuthBearer(Func<CancellationToken, ValueTask<OAuthBearerToken>> tokenProvider)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthTokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _oauthConfig = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures Amazon MSK IAM authentication using the AWS_MSK_IAM SASL mechanism.
    /// </summary>
    /// <param name="config">Optional AWS_MSK_IAM configuration. Defaults to the AWS credential chain and broker-derived region.</param>
    public ConsumerBuilder<TKey, TValue> WithAwsMskIam(AwsMskIamConfig? config = null)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.AwsMskIam;
        _awsMskIamConfig = config ?? new AwsMskIamConfig();
        _saslScramTokenAuth = false;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithKeyDeserializer(IDeserializer<TKey> deserializer)
    {
        _keyDeserializer = deserializer;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithValueDeserializer(IDeserializer<TValue> deserializer)
    {
        _valueDeserializer = deserializer;
        return this;
    }

    /// <summary>
    /// Configures an asynchronous key deserializer for deserializers that perform per-record I/O
    /// (e.g. envelope decryption with short-lived keys). Records are delivered via ConsumeAsync
    /// and ConsumeOneAsync; ConsumeBatchAsync throws <see cref="NotSupportedException"/> because
    /// batch records are deserialized during synchronous iteration. Prefer
    /// <see cref="WithKeyDeserializer(IDeserializer{TKey})"/> when decoding can run synchronously.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithKeyDeserializer(IAsyncDeserializer<TKey> deserializer)
    {
        _asyncKeyDeserializer = deserializer;
        return this;
    }

    /// <summary>
    /// Configures an asynchronous value deserializer for deserializers that perform per-record I/O
    /// (e.g. envelope decryption with short-lived keys). Records are delivered via ConsumeAsync
    /// and ConsumeOneAsync; ConsumeBatchAsync throws <see cref="NotSupportedException"/> because
    /// batch records are deserialized during synchronous iteration. Prefer
    /// <see cref="WithValueDeserializer(IDeserializer{TValue})"/> when decoding can run synchronously.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithValueDeserializer(IAsyncDeserializer<TValue> deserializer)
    {
        _asyncValueDeserializer = deserializer;
        return this;
    }

    /// <summary>
    /// Configures a synchronous, allocation-free predicate that runs before deserialization.
    /// </summary>
    /// <remarks>
    /// Returning <see langword="false"/> skips delivery and advances the consumed position.
    /// Filter exceptions propagate and leave the failed record unconsumed.
    /// </remarks>
    public ConsumerBuilder<TKey, TValue> WithRecordFilter(IConsumerRecordFilter filter)
    {
        _recordFilter = filter ?? throw new ArgumentNullException(nameof(filter));
        return this;
    }

    /// <summary>
    /// Enables bounded caching for repeated built-in string values.
    /// </summary>
    /// <remarks>
    /// This only wraps the built-in string value deserializer. Custom value deserializers are not wrapped.
    /// Use this for workloads that intentionally replay a small set of string payloads, such as stress or telemetry topics.
    /// The cache is evidence-first: payloads are plain-decoded until sampled reuse proves a bounded
    /// working set, so enabling this on high-cardinality traffic costs no more than plain decoding.
    /// </remarks>
    /// <param name="maxCachedBytes">Maximum UTF-8 payload size eligible for caching.</param>
    /// <param name="maxCachedEntries">Maximum number of distinct payloads retained by the cache.</param>
    public ConsumerBuilder<TKey, TValue> WithCachedStringValues(
        int maxCachedBytes = DefaultMaxCachedStringValueBytes,
        int maxCachedEntries = DefaultMaxCachedStringValueEntries)
    {
        if (maxCachedBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCachedBytes), maxCachedBytes, "Value must be positive.");
        }

        if (maxCachedEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCachedEntries), maxCachedEntries, "Value must be positive.");
        }

        _cacheStringValues = true;
        _maxCachedStringValueBytes = maxCachedBytes;
        _maxCachedStringValueEntries = maxCachedEntries;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithRebalanceListener(IRebalanceListener listener)
    {
        _rebalanceListener = listener;
        _consumerAwareRebalanceListener = null;
        return this;
    }

    /// <summary>
    /// Configures a rebalance listener with callback-scoped access to safe consumer operations.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithRebalanceListener(IConsumerAwareRebalanceListener listener)
    {
        _consumerAwareRebalanceListener = listener;
        _rebalanceListener = null;
        return this;
    }

    /// <summary>
    /// Adds a rebalance listener without replacing the listener configured by
    /// <see cref="WithRebalanceListener(IRebalanceListener)"/> or
    /// <see cref="WithRebalanceListener(IConsumerAwareRebalanceListener)"/>.
    /// </summary>
    /// <remarks>
    /// Additive listeners run after the configured listener, in registration order.
    /// Each callback is awaited before the next listener runs. Non-cancellation exceptions
    /// are logged and do not prevent later listeners from running.
    /// </remarks>
    /// <param name="listener">The listener to add.</param>
    /// <returns>This builder.</returns>
    public ConsumerBuilder<TKey, TValue> AddRebalanceListener(IRebalanceListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        (_additionalRebalanceListeners ??= []).Add(listener);
        return this;
    }

    /// <summary>
    /// Sets the maximum time to await an <see cref="IPartitionStopListener"/> during
    /// graceful <c>CloseAsync</c> or <c>DisposeAsync</c>. Default is 5 seconds.
    /// </summary>
    /// <param name="timeout">The partition-stop callback timeout. Must be at least one millisecond.</param>
    public ConsumerBuilder<TKey, TValue> WithPartitionStopTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Partition stop timeout must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        _partitionStopTimeout = timeout;
        return this;
    }

    /// <summary>
    /// Sets an observer called before and after each offset commit the consumer sends on the
    /// application's behalf in <see cref="OffsetCommitMode.Auto"/> mode: the periodic automatic
    /// commit, the commit of revoked partitions and the commit on close. Commits the application
    /// requests with <c>CommitAsync</c> are not observed.
    /// </summary>
    /// <param name="observer">The commit observer.</param>
    /// <returns>This builder.</returns>
    public ConsumerBuilder<TKey, TValue> WithCommitObserver(IOffsetCommitObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        _commitObserver = observer;
        return this;
    }

    public ConsumerBuilder<TKey, TValue> WithLoggerFactory(Microsoft.Extensions.Logging.ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
        return this;
    }

    /// <summary>
    /// Registers a listener notified when the client loses or regains broker connections, loses
    /// every broker, or hits a fatal error, so the application can react without polling
    /// <see cref="Dekaf.Diagnostics.IKafkaClientStatusProvider.GetStatus"/>. Callbacks run on a
    /// background task, never inline on the client's network loops; exceptions they throw are
    /// logged and ignored. See <see cref="Dekaf.Diagnostics.IClientStateListener"/>.
    /// </summary>
    /// <param name="listener">The listener. A later call replaces it.</param>
    /// <exception cref="InvalidOperationException">The builder creates a client that shares a <c>KafkaClient</c>'s connections.</exception>
    public ConsumerBuilder<TKey, TValue> WithClientStateListener(Dekaf.Diagnostics.IClientStateListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        ThrowIfClientOwnedConnectionSettings();
        _clientStateListener = listener;
        return this;
    }

    /// <summary>
    /// Enables partition end-of-file (EOF) events.
    /// When enabled, the consumer will emit a special ConsumeResult with IsPartitionEof=true
    /// when it reaches the end of a partition: caught up to the high watermark, or to the last
    /// stable offset under read_committed.
    /// </summary>
    /// <param name="enabled">Whether to enable partition EOF events. Default is true.</param>
    public ConsumerBuilder<TKey, TValue> WithPartitionEof(bool enabled = true)
    {
        _enablePartitionEof = enabled;
        return this;
    }

    /// <summary>
    /// Turns prefetching on or off: 1 turns it off (fetch on demand), and every higher value turns it on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The value is not a message count: 2 and 100000 behave the same. This differs from librdkafka,
    /// where <c>queued.min.messages</c> limits how many messages are queued per partition.
    /// </para>
    /// <para>
    /// Prefetching fetches messages in the background, which improves throughput. Limit the memory it uses with
    /// <see cref="WithQueuedMaxMessagesKbytes"/>.
    /// </para>
    /// <para>Default is 100000 (prefetching on).</para>
    /// </remarks>
    /// <param name="count">1 to turn prefetching off, or any higher value to turn it on. Must be at least 1.</param>
    public ConsumerBuilder<TKey, TValue> WithQueuedMinMessages(int count)
    {
        if (count < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Queued min messages must be at least 1");
        }

        _queuedMinMessages = count;
        _queuedMinMessagesFromConfluent = false;
        return this;
    }

    /// <summary>
    /// Applies a Confluent <c>QueuedMinMessages</c>, which librdkafka treats as a message count per partition.
    /// <see cref="Build"/> logs a warning when that count has no effect, unless
    /// <see cref="WithQueuedMinMessages"/> replaces it first.
    /// </summary>
    internal ConsumerBuilder<TKey, TValue> WithConfluentQueuedMinMessages(int count)
    {
        WithQueuedMinMessages(count);
        _queuedMinMessagesFromConfluent = true;
        return this;
    }

    /// <summary>
    /// Sets an explicit upper bound on prefetched message bytes (in kilobytes),
    /// overriding the auto-tuned share of the memory budget. See
    /// <see cref="ConsumerOptions.QueuedMaxMessagesKbytes"/>.
    /// </summary>
    /// <param name="kbytes">Maximum prefetched bytes in KB. Must be at least 1.</param>
    public ConsumerBuilder<TKey, TValue> WithQueuedMaxMessagesKbytes(int kbytes)
    {
        if (kbytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(kbytes), "Queued max messages kbytes must be at least 1");
        }

        _queuedMaxMessagesKbytes = kbytes;
        return this;
    }

    /// <summary>
    /// Sets the maximum number of overlapping prefetch operations.
    /// With depth 1, fetches are purely sequential. With depth 2, one eager fetch
    /// overlaps with the synchronous fetch. Higher values allow more overlapping
    /// fetches, improving throughput for single-broker setups.
    /// The upper bound of 8 prevents excessive in-flight fetch requests per consumer,
    /// which would saturate broker connections and increase memory usage from buffered
    /// responses without proportional throughput gain.
    /// </summary>
    /// <param name="depth">The pipeline depth (1-8). Default is 3.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public ConsumerBuilder<TKey, TValue> WithPrefetchPipelineDepth(int depth)
    {
        // Capped at 8: beyond this, additional in-flight fetches saturate broker
        // connections and buffer memory without meaningful throughput improvement.
        if (depth is < 1 or > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(depth), "Prefetch pipeline depth must be between 1 and 8");
        }

        _prefetchPipelineDepth = depth;
        return this;
    }

    /// <summary>
    /// Sets the number of TCP connections per broker.
    /// Multiple connections reduce head-of-line blocking where heartbeats and offset commits
    /// contend with fetch requests for the write lock on a single connection.
    /// Default is 2. With the default, fetch requests use connection index 0 and coordination
    /// traffic (heartbeats, offset commits, JoinGroup/SyncGroup) uses connection index 1,
    /// providing guaranteed isolation between data-plane and control-plane operations.
    /// </summary>
    /// <param name="connectionsPerBroker">
    /// The initial number of connections per broker.
    /// The consumer uses one connection for fetch requests and one for coordination traffic.
    /// With adaptive connections enabled, additional connections may be added up to <see cref="WithAdaptiveConnections"/>.
    /// Raises the default adaptive maximum to this value unless a maximum was explicitly configured.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="connectionsPerBroker"/> is less than 1.
    /// </exception>
    public ConsumerBuilder<TKey, TValue> WithConnectionsPerBroker(int connectionsPerBroker)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfLessThan(connectionsPerBroker, 1);
        _connectionsPerBroker = connectionsPerBroker;
        if (!_isMaxConnectionsPerBrokerConfigured)
        {
            _maxConnectionsPerBroker = Math.Max(_maxConnectionsPerBroker, connectionsPerBroker);
        }

        return this;
    }

    /// <summary>
    /// Enables adaptive connection scaling based on prefetch pipeline saturation.
    /// When the prefetch pipeline is consistently saturated, the consumer will add
    /// connections per broker (up to <paramref name="maxConnections"/>) to increase fetch throughput.
    /// Connections scale both up and down based on pipeline utilization.
    /// </summary>
    /// <param name="maxConnections">Maximum connections per broker. Default: 4.</param>
    public ConsumerBuilder<TKey, TValue> WithAdaptiveConnections(int maxConnections = 4)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConnections, 1);
        _enableAdaptiveConnections = true;
        _maxConnectionsPerBroker = maxConnections;
        _isMaxConnectionsPerBrokerConfigured = true;
        return this;
    }

    /// <summary>
    /// Disables adaptive connection scaling. The consumer will use a fixed number of connections
    /// per broker as configured by <see cref="WithConnectionsPerBroker"/>.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithoutAdaptiveConnections()
    {
        ThrowIfClientOwnedConnectionSettings();
        _enableAdaptiveConnections = false;
        return this;
    }

    /// <summary>
    /// Sets the metadata recovery strategy for when all known brokers become unavailable.
    /// </summary>
    /// <param name="strategy">The recovery strategy to use.</param>
    public ConsumerBuilder<TKey, TValue> WithMetadataRecoveryStrategy(MetadataRecoveryStrategy strategy)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataRecoveryStrategy = strategy;
        return this;
    }

    /// <summary>
    /// Controls KIP-1242 cluster and broker identity checks on new connections.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithMetadataClusterCheck(bool enabled = true)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataClusterCheckEnabled = enabled;
        return this;
    }

    /// <summary>
    /// Controls whether topic metadata lookups ask the broker to auto-create missing topics
    /// (Kafka's <c>allow.auto.create.topics</c>). Defaults to false. Opting in also requires
    /// <c>auto.create.topics.enable</c> on the broker.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithAllowAutoCreateTopics(bool allow = true)
    {
        ThrowIfClientOwnedConnectionSettings();
        _allowAutoCreateTopics = allow;
        return this;
    }

    /// <summary>
    /// Sets how long to wait before triggering a rebootstrap when all known
    /// brokers are unavailable.
    /// </summary>
    /// <param name="trigger">The trigger delay. Default is 5 minutes.</param>
    public ConsumerBuilder<TKey, TValue> WithMetadataRecoveryRebootstrapTrigger(TimeSpan trigger)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataRecoveryRebootstrapTriggerMs = ConnectionOptionValidation.ToNonNegativeMilliseconds(
            trigger,
            nameof(trigger),
            "Metadata recovery rebootstrap trigger cannot be negative");
        return this;
    }

    /// <summary>
    /// Sets how broker DNS names are resolved before connecting.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithClientDnsLookup(ClientDnsLookup lookup)
    {
        ThrowIfClientOwnedConnectionSettings();
        _clientDnsLookup = lookup;
        return this;
    }

    /// <summary>
    /// Routes every broker connection through <paramref name="proxy"/>. The proxy resolves broker
    /// hostnames; TLS SNI and certificate validation still use the broker hostname. Use
    /// <see cref="ProxyConfig.FromEnvironment"/> to read <c>ALL_PROXY</c>.
    /// </summary>
    /// <remarks>
    /// Both <c>socks5://</c> and <c>socks5h://</c> send broker hostnames to the proxy unresolved, unlike
    /// curl, where <c>socks5://</c> resolves on the client. Advertised broker hostnames often resolve only
    /// on the proxy's side of the network.
    /// </remarks>
    public ConsumerBuilder<TKey, TValue> WithProxy(ProxyConfig proxy)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(proxy);
        _proxy = proxy;
        return this;
    }

    /// <summary>
    /// Sets the KIP-909 deadline for resolving an initial bootstrap server DNS name.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithBootstrapResolveTimeout(TimeSpan timeout)
    {
        ThrowIfClientOwnedConnectionSettings();
        _bootstrapResolveTimeoutMs = ConnectionOptionValidation.ToNonNegativeMilliseconds(
            timeout,
            nameof(timeout),
            "Bootstrap resolution timeout cannot be negative");
        return this;
    }

    internal ConsumerBuilder<TKey, TValue> WithDnsResolver(ClientDnsEndpointResolver resolver)
    {
        ThrowIfClientOwnedConnectionSettings();
        _dnsResolver = resolver;
        return this;
    }

    /// <summary>
    /// Sets the maximum age of metadata before it is refreshed.
    /// This controls how frequently the client refreshes its view of the cluster topology.
    /// Equivalent to Kafka's <c>metadata.max.age.ms</c> configuration.
    /// Default is 15 minutes.
    /// </summary>
    /// <param name="interval">
    /// The maximum age of metadata. Must be at least one millisecond and at most 4,294,967,294 milliseconds
    /// (about 49.7 days). The .NET Standard 2.0 build allows at most 2,147,483,647 milliseconds (about 24.8 days).
    /// </param>
    /// <returns>The builder instance for method chaining.</returns>
    public ConsumerBuilder<TKey, TValue> WithMetadataMaxAge(TimeSpan interval)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataMaxAge = ConnectionOptionValidation.ValidateMetadataMaxAge(interval, nameof(interval));
        return this;
    }

    /// <summary>
    /// Sets the initial delay before reconnecting to a broker after a connection failure.
    /// Equivalent to Kafka's <c>reconnect.backoff.ms</c>. Set to zero to disable the delay.
    /// When the maximum is not configured, it uses this value and disables exponential growth.
    /// </summary>
    /// <param name="backoff">The reconnect backoff. Cannot be negative.</param>
    public ConsumerBuilder<TKey, TValue> WithReconnectBackoff(TimeSpan backoff)
    {
        ThrowIfClientOwnedConnectionSettings();
        _reconnectBackoffMs = ReconnectBackoffValidation.ToMilliseconds(
            backoff,
            nameof(backoff),
            "Reconnect backoff cannot be negative");
        _reconnectBackoffConfigured = true;
        return this;
    }

    /// <summary>
    /// Sets the initial delay for retrying failed broker requests.
    /// Equivalent to Kafka's <c>retry.backoff.ms</c>.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithRetryBackoff(TimeSpan backoff)
    {
        ThrowIfClientOwnedConnectionSettings();
        if (backoff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(backoff), "Retry backoff cannot be negative");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(backoff.TotalMilliseconds, int.MaxValue, nameof(backoff));
        _retryBackoffMs = (int)backoff.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the maximum delay for retrying repeatedly failed broker requests.
    /// Equivalent to Kafka's <c>retry.backoff.max.ms</c>.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithRetryBackoffMax(TimeSpan backoff)
    {
        ThrowIfClientOwnedConnectionSettings();
        if (backoff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(backoff), "Maximum retry backoff cannot be negative");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(backoff.TotalMilliseconds, int.MaxValue, nameof(backoff));
        _retryBackoffMaxMs = (int)backoff.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the maximum delay before reconnecting to a broker after repeated connection failures.
    /// Equivalent to Kafka's <c>reconnect.backoff.max.ms</c>.
    /// </summary>
    /// <param name="backoff">The maximum reconnect backoff. Cannot be negative.</param>
    public ConsumerBuilder<TKey, TValue> WithReconnectBackoffMax(TimeSpan backoff)
    {
        ThrowIfClientOwnedConnectionSettings();
        _reconnectBackoffMaxMs = ReconnectBackoffValidation.ToMilliseconds(
            backoff,
            nameof(backoff),
            "Maximum reconnect backoff cannot be negative");
        _reconnectBackoffMaxConfigured = true;
        return this;
    }

    /// <summary>
    /// Sets the maximum idle time before unused broker connections are closed.
    /// Equivalent to Kafka's <c>connections.max.idle.ms</c>. Use <see cref="Timeout.InfiniteTimeSpan"/> to disable.
    /// </summary>
    /// <param name="idle">The maximum idle time. Must be non-negative, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    public ConsumerBuilder<TKey, TValue> WithConnectionsMaxIdle(TimeSpan idle)
    {
        ThrowIfClientOwnedConnectionSettings();
        _connectionsMaxIdleMs = ConnectionOptions.ToConnectionsMaxIdleMs(idle, nameof(idle));
        return this;
    }

    /// <summary>
    /// Sets the maximum time allowed for socket connection setup, including TLS/SASL handshakes.
    /// Equivalent to Kafka's <c>socket.connection.setup.timeout.ms</c>.
    /// </summary>
    /// <param name="timeout">The connection setup timeout. Must be positive.</param>
    public ConsumerBuilder<TKey, TValue> WithConnectionTimeout(TimeSpan timeout)
    {
        ThrowIfClientOwnedConnectionSettings();
        _connectionTimeout = ConnectionOptionValidation.ValidatePositiveTimeout(
            timeout,
            nameof(timeout),
            "Connection timeout must be positive");
        return this;
    }

    /// <summary>
    /// Sets the maximum connection setup timeout after consecutive failures.
    /// Equivalent to Kafka's <c>socket.connection.setup.timeout.max.ms</c>.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithConnectionTimeoutMax(TimeSpan timeout)
    {
        ThrowIfClientOwnedConnectionSettings();
        _connectionTimeoutMax = ConnectionOptionValidation.ValidatePositiveTimeout(
            timeout,
            nameof(timeout),
            "Maximum connection timeout must be positive");
        return this;
    }

    /// <summary>
    /// Enables or disables TCP keepalive on broker sockets.
    /// Equivalent to Kafka's <c>socket.keepalive.enable</c>.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithTcpKeepAlive(bool enabled = true)
    {
        ThrowIfClientOwnedConnectionSettings();
        _enableTcpKeepAlive = enabled;
        return this;
    }

    /// <summary>
    /// Configures TCP keepalive probe timing on broker sockets and enables TCP keepalive.
    /// Unsupported platforms ignore individual probe options.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithTcpKeepAlive(
        TimeSpan time,
        TimeSpan interval,
        int retryCount = ConnectionOptions.DefaultTcpKeepAliveRetryCount)
    {
        ThrowIfClientOwnedConnectionSettings();
        ConnectionOptionValidation.ValidateTcpKeepAlive(time, interval, retryCount);
        _enableTcpKeepAlive = true;
        _tcpKeepAliveTime = time;
        _tcpKeepAliveInterval = interval;
        _tcpKeepAliveRetryCount = retryCount;
        return this;
    }

    /// <summary>
    /// Sets a custom TLS certificate validation callback and enables TLS.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithRemoteCertificateValidationCallback(
        RemoteCertificateValidationCallback callback)
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        _remoteCertificateValidationCallback = callback ?? throw new ArgumentNullException(nameof(callback));
        return this;
    }

    /// <summary>
    /// Configures the consumer for high throughput scenarios.
    /// </summary>
    /// <remarks>
    /// <para>Settings applied:</para>
    /// <list type="bullet">
    /// <item><description>MaxPollRecords: 1000 (larger batches)</description></item>
    /// <item><description>FetchMinBytes: 1KB (wait for more data)</description></item>
    /// <item><description>FetchMaxWaitMs: 200ms (below the 500ms default; with the larger FetchMinBytes, higher values cause stalls when the prefetch pipeline restarts after hitting memory limits)</description></item>
    /// <item><description>MaxPartitionFetchBytes: 4MB (larger fetch responses reduce round-trip overhead per byte)</description></item>
    /// <item><description>FetchMaxBytes: 100MB initially, adapting up to 200MB</description></item>
    /// <item><description>FetchBufferMemory: 1000MB unless explicitly configured (bounds aggregate raw Fetch responses)</description></item>
    /// <item><description>PrefetchPipelineDepth: 5 (aggressive prefetching to hide network latency)</description></item>
    /// <item><description>ConnectionsPerBroker: 3 for standalone consumers (two fetch connections plus one coordination connection)</description></item>
    /// <item><description>AdaptiveFetchSizing: enabled (auto-grows fetch sizes when consumer keeps up, shrinks under prefetch memory pressure)</description></item>
    /// <item><description>CheckCrcs: disabled (skips client-side CRC32C re-validation of fetched batches; TCP checksums and
    /// broker-side validation already cover corruption in transit — matches librdkafka's default. Re-enable with
    /// <see cref="WithCheckCrcs"/> after this preset if end-to-end validation is required)</description></item>
    /// </list>
    /// <para><b>Memory note:</b> Raw queued and in-flight Fetch responses are bounded by
    /// <c>FetchBufferMemory</c>. The preset derives 5 × 200 MB = 1000 MB from its pipeline
    /// depth and adaptive fetch maximum unless <see cref="WithFetchBufferMemory"/> was called.</para>
    /// <para>These settings can be overridden by calling other builder methods after this one.</para>
    /// </remarks>
    /// <returns>The builder instance for method chaining.</returns>
    public ConsumerBuilder<TKey, TValue> ForHighThroughput()
    {
        _maxPollRecords = 1000;
        _fetchMinBytes = 1024;
        _fetchMaxWaitMs = 200;
        _maxPartitionFetchBytes = 4 * 1024 * 1024;
        _fetchMaxBytes = 100 * 1024 * 1024;
        _prefetchPipelineDepth = 5;
        _checkCrcs = false;
        if (_clientInfrastructure is null)
        {
            // Start with two usable fetch connections. Waiting for adaptive scale-up left
            // high-throughput consumers under-provisioned after routing transitions were
            // made partition-affine; the third connection remains isolated for coordination.
            _connectionsPerBroker = 3;
            _maxConnectionsPerBroker = Math.Max(_maxConnectionsPerBroker, 3);
        }

        _enableAdaptiveFetchSizing = true; // Intentional: ForHighThroughput always enables adaptive sizing
        if (_adaptiveFetchSizingOptions is null || _usesHighThroughputAdaptiveDefaults)
        {
            _usesHighThroughputAdaptiveDefaults = true;
            ApplyHighThroughputAdaptiveDefaults();
        }

        return this;
    }

    private void ApplyHighThroughputAdaptiveDefaults()
    {
        int maxPartitionFetchBytes =
            (int)Math.Min((long)_maxPartitionFetchBytes * 4, int.MaxValue);
        int initialFetchMaxBytes = Math.Max(_fetchMaxBytes, _maxPartitionFetchBytes);
        int maxFetchMaxBytes = Math.Max(
            (int)Math.Min((long)_fetchMaxBytes * 2, int.MaxValue),
            maxPartitionFetchBytes);

        _adaptiveFetchSizingOptions = new AdaptiveFetchSizingOptions
        {
            MinPartitionFetchBytes = _maxPartitionFetchBytes,
            InitialPartitionFetchBytes = _maxPartitionFetchBytes,
            MaxPartitionFetchBytes = maxPartitionFetchBytes,
            MinFetchMaxBytes = initialFetchMaxBytes,
            InitialFetchMaxBytes = initialFetchMaxBytes,
            MaxFetchMaxBytes = maxFetchMaxBytes
        };

        if (!_isFetchBufferMemoryConfigured)
        {
            _fetchBufferMemoryBytes = (long)maxFetchMaxBytes * _prefetchPipelineDepth;
        }
    }

    /// <summary>
    /// Configures the consumer for low latency scenarios.
    /// </summary>
    /// <remarks>
    /// <para>Settings applied:</para>
    /// <list type="bullet">
    /// <item><description>MaxPollRecords: 100 (smaller batches for faster processing)</description></item>
    /// <item><description>FetchMinBytes: 1 byte (return immediately when data available)</description></item>
    /// <item><description>FetchMaxWaitMs: 100ms (reduce waiting time)</description></item>
    /// </list>
    /// <para>These settings can be overridden by calling other builder methods after this one.</para>
    /// </remarks>
    /// <returns>The builder instance for method chaining.</returns>
    public ConsumerBuilder<TKey, TValue> ForLowLatency()
    {
        _maxPollRecords = 100;
        _fetchMinBytes = 1;
        _fetchMaxWaitMs = 100;
        return this;
    }

    /// <summary>
    /// Adds a consumer interceptor to the pipeline.
    /// Interceptors are called in the order they are added.
    /// </summary>
    /// <param name="interceptor">The interceptor to add.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public ConsumerBuilder<TKey, TValue> AddInterceptor(IConsumerInterceptor<TKey, TValue> interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        _interceptors ??= [];
        _interceptors.Add(interceptor);
        return this;
    }

    internal string? BootstrapServersString => _bootstrapServers.Count == 0
        ? null
        : string.Join(",", _bootstrapServers);

    /// <summary>
    /// Returns the settings an in-memory replacement keeps. Does not validate connection settings,
    /// which the replacement does not use.
    /// </summary>
    internal ConsumerRegistrationConfiguration GetRegistrationConfiguration()
    {
        List<IRebalanceListener> listeners = [];
        if (_rebalanceListener is not null)
        {
            listeners.Add(_rebalanceListener);
        }

        if (_additionalRebalanceListeners is not null)
        {
            listeners.AddRange(_additionalRebalanceListeners);
        }

        return new ConsumerRegistrationConfiguration
        {
            GroupId = _groupId,
            GroupInstanceId = _groupInstanceId,
            AutoOffsetReset = _autoOffsetReset,
            AutoOffsetResetDuration = _autoOffsetResetDuration,
            OffsetCommitMode = _offsetCommitMode,
            EnableAutoOffsetStore = _enableAutoOffsetStore,
            OffsetStoreTiming = _offsetStoreTiming,
            IsolationLevel = _isolationLevel,
            RetryPolicy = _retryPolicy,
            RebalanceListeners = listeners,
            Topics = [.. _topicsToSubscribe],
            TopicPattern = _topicPatternToSubscribe
        };
    }

    internal IKafkaConsumer<TKey, TValue> BuildForServiceProvider(
        ILoggerFactory? loggerFactory,
        IReadOnlyList<IConsumerInterceptor<TKey, TValue>>? globalInterceptors)
    {
        // Keep registration-time configuration reusable across providers. Build can also
        // normalize scalar options, so run it on a copy even without global interceptors.
        var builder = (ConsumerBuilder<TKey, TValue>)MemberwiseClone();
        builder._loggerFactory = loggerFactory ?? _loggerFactory;
        if (globalInterceptors is { Count: > 0 })
        {
            builder._interceptors = new List<IConsumerInterceptor<TKey, TValue>>(
                globalInterceptors.Count + (_interceptors?.Count ?? 0));
            builder._interceptors.AddRange(globalInterceptors);
            if (_interceptors is not null)
            {
                builder._interceptors.AddRange(_interceptors);
            }
        }

        return builder.Build();
    }

    /// <summary>
    /// Sets the policy that a hosted consumer service uses to retry a message in place when processing fails.
    /// A policy passed to the service's constructor takes precedence. The consumer itself does not use
    /// the policy, so it has no effect on fetching or on messages that you consume without a hosted service.
    /// </summary>
    /// <param name="retryPolicy">The retry policy to use.</param>
    public ConsumerBuilder<TKey, TValue> WithRetryPolicy(IRetryPolicy retryPolicy)
    {
        _retryPolicy = retryPolicy ?? throw new ArgumentNullException(nameof(retryPolicy));
        return this;
    }

    /// <summary>
    /// Registers an application metric for broker telemetry subscriptions on built consumers.
    /// Duplicate names replace the previous metric.
    /// </summary>
    /// <param name="metric">The application metric to register.</param>
    public ConsumerBuilder<TKey, TValue> RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);
        _applicationMetrics[metric.Name] = metric;
        return this;
    }

    /// <summary>
    /// Removes an application metric registration from this builder.
    /// Missing names are ignored.
    /// </summary>
    /// <param name="name">The application metric name.</param>
    public ConsumerBuilder<TKey, TValue> UnregisterMetricFromSubscription(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _applicationMetrics.Remove(name);
        return this;
    }

    /// <summary>
    /// Controls whether built clients push their metrics to the cluster through KIP-714 client
    /// telemetry (Java's <c>enable.metrics.push</c>). Default is true. When false, the client sends
    /// no <c>GetTelemetrySubscriptions</c> or <c>PushTelemetry</c> requests and its client instance
    /// ID stays null.
    /// </summary>
    /// <param name="enabled">Whether to push client metrics when the broker requests them.</param>
    public ConsumerBuilder<TKey, TValue> WithMetricsPush(bool enabled = true)
    {
        _enableMetricsPush = enabled;
        return this;
    }

    /// <summary>
    /// Sets the maximum time between polls, Kafka's <c>max.poll.interval.ms</c>. Default is 5 minutes.
    /// A member that does not poll within this interval leaves the group and gives up its
    /// partitions, and another member then takes them over.
    /// </summary>
    /// <remarks>
    /// The client enforces this limit, and does not send it to the broker. With the KIP-848
    /// consumer protocol, the broker-visible window is the rebalance timeout
    /// (<see cref="WithRebalanceTimeout"/>). The Java consumer sends its <c>max.poll.interval.ms</c>
    /// as that timeout; Dekaf sends the rebalance timeout, which is set separately.
    /// </remarks>
    /// <param name="interval">The maximum time between polls. Must be at least one millisecond.</param>
    public ConsumerBuilder<TKey, TValue> WithMaxPollInterval(TimeSpan interval)
    {
        if (interval < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(interval), "Max poll interval must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(interval.TotalMilliseconds, int.MaxValue, nameof(interval));

        _maxPollIntervalMs = (int)interval.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the rebalance timeout. Default is 60 seconds.
    /// </summary>
    /// <remarks>
    /// Dekaf uses the KIP-848 consumer protocol and sends this value as the rebalance timeout of
    /// its <c>ConsumerGroupHeartbeat</c> requests, the join among them: the time the member has to
    /// give up the partitions a rebalance moves away from it. It also bounds how long a join is retried and the
    /// automatic commit of revoked partitions' offsets. The Java consumer sends its
    /// <c>max.poll.interval.ms</c> (5 minutes by default) in this field; see
    /// <see cref="WithMaxPollInterval"/>.
    /// </remarks>
    /// <param name="timeout">The rebalance timeout. Must be at least one millisecond.</param>
    public ConsumerBuilder<TKey, TValue> WithRebalanceTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Rebalance timeout must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        _rebalanceTimeoutMs = (int)timeout.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets how long the consumer waits for a broker to answer a request, Kafka's
    /// <c>request.timeout.ms</c>. Default is 30 seconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This value also bounds fetching committed offsets, including retries, and the request that
    /// leaves the group on unsubscribe. When the consumer resolves start positions from the offset
    /// reset policy, it limits how long failed lookups are retried, but does not cancel a lookup
    /// that is already in progress.
    /// </para>
    /// <para>
    /// Keep this value longer than the fetch wait (<see cref="WithFetchMaxWait"/>), because a broker with no
    /// new records holds a fetch request open for that long.
    /// </para>
    /// <para>
    /// On a consumer created from a shared <see cref="KafkaClient"/>, the client's request timeout
    /// (<see cref="KafkaClientBuilder.WithRequestTimeout"/>) applies to each request, and this value
    /// only applies to the offset and leave operations above. A start position lookup in progress can
    /// therefore outlast this value, up to the client's request timeout for each request.
    /// </para>
    /// </remarks>
    /// <param name="timeout">The request timeout. Must be at least one millisecond.</param>
    public ConsumerBuilder<TKey, TValue> WithRequestTimeout(TimeSpan timeout)
    {
        if (timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Request timeout must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        _requestTimeoutMs = (int)timeout.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Enables or disables CRC-32C verification for consumed record batches.
    /// Enabled by default; disable only when throughput is preferred over corruption detection.
    /// </summary>
    public ConsumerBuilder<TKey, TValue> WithCheckCrcs(bool checkCrcs)
    {
        _checkCrcs = checkCrcs;
        return this;
    }

    /// <summary>
    /// Sets the socket send buffer size in bytes, Kafka's <c>send.buffer.bytes</c>.
    /// Default is 0, which uses the operating system's default.
    /// </summary>
    /// <param name="bytes">The send buffer size in bytes. Cannot be negative. Set to 0 to use the system default.</param>
    /// <exception cref="InvalidOperationException">
    /// The consumer is created from a shared <see cref="KafkaClient"/>. Use
    /// <see cref="KafkaClientBuilder.WithSocketSendBufferBytes"/> instead.
    /// </exception>
    public ConsumerBuilder<TKey, TValue> WithSocketSendBufferBytes(int bytes)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        _socketSendBufferBytes = bytes;
        return this;
    }

    /// <summary>
    /// Sets the socket receive buffer size in bytes, Kafka's <c>receive.buffer.bytes</c>.
    /// Default is 0, which uses the operating system's default.
    /// A larger buffer can improve fetch throughput, for example on a link with high latency.
    /// </summary>
    /// <param name="bytes">The receive buffer size in bytes. Cannot be negative. Set to 0 to use the system default.</param>
    /// <exception cref="InvalidOperationException">
    /// The consumer is created from a shared <see cref="KafkaClient"/>. Use
    /// <see cref="KafkaClientBuilder.WithSocketReceiveBufferBytes"/> instead.
    /// </exception>
    public ConsumerBuilder<TKey, TValue> WithSocketReceiveBufferBytes(int bytes)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        _socketReceiveBufferBytes = bytes;
        return this;
    }

    internal ConsumerBuilder<TKey, TValue> WithSaslOptions(
        SaslMechanism mechanism,
        string? username,
        string? password,
        GssapiConfig? gssapiConfig,
        OAuthBearerConfig? oauthConfig,
        AwsMskIamConfig? awsMskIamConfig = null,
        bool saslScramTokenAuth = false,
        Func<CancellationToken, ValueTask<SaslCredentials>>? credentialProvider = null)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = mechanism;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = credentialProvider;
        _gssapiConfig = gssapiConfig;
        _oauthConfig = oauthConfig;
        _saslScramTokenAuth = saslScramTokenAuth;
        _awsMskIamConfig = awsMskIamConfig ?? (mechanism == SaslMechanism.AwsMskIam ? new AwsMskIamConfig() : null);
        _oauthTokenProvider = null;
        return this;
    }

    /// <summary>
    /// Builds and initializes the consumer, ready for immediate use.
    /// This is equivalent to calling <see cref="Build"/> followed by <see cref="IInitializableKafkaClient.InitializeAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the initialization.</param>
    /// <returns>An initialized consumer ready to consume messages.</returns>
    public async ValueTask<IKafkaConsumer<TKey, TValue>> BuildAsync(
        CancellationToken cancellationToken = default)
    {
        IKafkaConsumer<TKey, TValue> consumer = Build();
        try
        {
            await consumer.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return consumer;
        }
        catch
        {
            await consumer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public IKafkaConsumer<TKey, TValue> Build()
    {
        if (_bootstrapServers.Count == 0)
        {
            throw new InvalidOperationException("Bootstrap servers must be specified. Call WithBootstrapServers() before Build().");
        }

        if (_topicPatternToSubscribe is not null && string.IsNullOrWhiteSpace(_groupId))
        {
            throw new InvalidOperationException("SubscribeToPattern requires WithGroupId(...) to be called before Build().");
        }

        if (_topicsToSubscribe.Count > 0)
        {
            SubscriptionGroupValidator.ThrowIfNoGroup(_groupId);
        }

        if (_keyDeserializer is not null && _asyncKeyDeserializer is not null)
        {
            throw new InvalidOperationException(
                "Both a synchronous and an asynchronous key deserializer are configured. Configure only one of " +
                "WithKeyDeserializer(IDeserializer<TKey>) or WithKeyDeserializer(IAsyncDeserializer<TKey>).");
        }

        if (_valueDeserializer is not null && _asyncValueDeserializer is not null)
        {
            throw new InvalidOperationException(
                "Both a synchronous and an asynchronous value deserializer are configured. Configure only one of " +
                "WithValueDeserializer(IDeserializer<TValue>) or WithValueDeserializer(IAsyncDeserializer<TValue>).");
        }

        // A component with an async deserializer never reaches the synchronous deserialize path;
        // its sync slot holds a throwing placeholder as defense in depth.
        IDeserializer<TKey> keyDeserializer = _asyncKeyDeserializer is not null
            ? AsyncOnlyDeserializerPlaceholder<TKey>.Instance
            : _keyDeserializer ?? GetDefaultDeserializer<TKey>("key", "WithKeyDeserializer");
        IDeserializer<TValue> valueDeserializer = _asyncValueDeserializer is not null
            ? AsyncOnlyDeserializerPlaceholder<TValue>.Instance
            : _valueDeserializer ?? GetDefaultDeserializer<TValue>("value", "WithValueDeserializer");

        // Wrap the built-in string key deserializer with caching to avoid per-message string
        // allocation for repeated keys (~42 bytes per message for 8-byte keys at 1M+ msg/s).
        // The wrapper is evidence-first: it plain-decodes until sampled reuse proves a
        // bounded key set, so cold starts and high-cardinality (e.g. UUID) key streams stay
        // at plain-decode cost. Only wrap the built-in StringSerde — user-supplied string
        // deserializers may intentionally return different strings for the same bytes.
        if (keyDeserializer is StringSerde stringSerde)
        {
            keyDeserializer = (IDeserializer<TKey>)(object)new CachingStringDeserializer(
                stringSerde,
                CachingStringDeserializer.DefaultKeyCacheMaxBytes,
                CachingStringDeserializer.DefaultKeyCacheMaxEntries);
        }

        if (_cacheStringValues && valueDeserializer is StringSerde valueStringSerde)
        {
            valueDeserializer = (IDeserializer<TValue>)(object)new CachingStringDeserializer(
                valueStringSerde,
                _maxCachedStringValueBytes,
                _maxCachedStringValueEntries);
        }

        if (_enableAdaptiveConnections && _maxConnectionsPerBroker < _connectionsPerBroker)
        {
            throw new InvalidOperationException(
                $"MaxConnectionsPerBroker ({_maxConnectionsPerBroker}) must be >= ConnectionsPerBroker ({_connectionsPerBroker}). " +
                $"Adaptive scaling would be permanently disabled since the initial connection count already exceeds the maximum.");
        }

        int reconnectBackoffMaxMs = ReconnectBackoffValidation.ResolveMaximumMilliseconds(
            _reconnectBackoffMs,
            _reconnectBackoffMaxMs,
            _reconnectBackoffConfigured,
            _reconnectBackoffMaxConfigured);
        ExponentialRetryBackoff.Validate(_retryBackoffMs, _retryBackoffMaxMs);

        GssapiConfig.ValidateForBuild(_saslMechanism, _gssapiConfig);

        if (_queuedMinMessagesFromConfluent
            && _queuedMinMessages is not (1 or ConsumerOptions.DefaultQueuedMinMessages)
            && _loggerFactory is not null)
        {
            ConsumerBuilderLog.ConfluentQueuedMinMessagesIgnored(
                _loggerFactory.CreateLogger<KafkaConsumer<TKey, TValue>>(), _queuedMinMessages);
        }

        IDekafMemoryBudget memoryBudget = _clientInfrastructure?.MemoryBudget ?? DekafMemoryBudget.Global;

        var options = new ConsumerOptions
        {
            BootstrapServers = _bootstrapServers,
            ClientId = _clientId ?? ConsumerOptions.DefaultClientId,
            GroupId = _groupId,
            GroupInstanceId = _groupInstanceId,
            GroupRemoteAssignor = _groupRemoteAssignor,
            ClientRack = _clientRack,
            OffsetCommitMode = _offsetCommitMode,
            AutoCommitIntervalMs = _autoCommitIntervalMs,
            EnableAutoOffsetStore = _enableAutoOffsetStore,
            OffsetStoreTiming = _offsetStoreTiming,
            AutoOffsetReset = _autoOffsetReset,
            AutoOffsetResetDuration = _autoOffsetResetDuration,
            AutoOffsetResetNewPartitions = _autoOffsetResetNewPartitions,
            AutoOffsetResetNewPartitionsDuration = _autoOffsetResetNewPartitionsDuration,
            FetchMinBytes = _fetchMinBytes,
            FetchMaxBytes = _fetchMaxBytes,
            FetchBufferMemoryBytes = _fetchBufferMemoryBytes,
            MaxPartitionFetchBytes = _maxPartitionFetchBytes,
            MaxDecompressedBatchBytes = _maxDecompressedBatchBytes,
            FetchMaxWaitMs = _fetchMaxWaitMs,
            EnableFetchSessions = _enableFetchSessions,
            MaxPollRecords = _maxPollRecords,
            MaxPollIntervalMs = _maxPollIntervalMs,
            SessionTimeoutMs = _sessionTimeoutMs,
            HeartbeatIntervalMs = _heartbeatIntervalMs ?? 3000,
            RebalanceTimeoutMs = _rebalanceTimeoutMs,
            RequestTimeoutMs = _requestTimeoutMs,
            DefaultApiTimeoutMs = _defaultApiTimeoutMs,
            RetryBackoffMs = _retryBackoffMs,
            RetryBackoffMaxMs = _retryBackoffMaxMs,
            ReconnectBackoffMs = _reconnectBackoffMs,
            ReconnectBackoffMaxMs = reconnectBackoffMaxMs,
            ConnectionsMaxIdleMs = _connectionsMaxIdleMs,
            ConnectionTimeout = _connectionTimeout,
            ConnectionTimeoutMax = _connectionTimeoutMax ?? _connectionTimeout,
            EnableTcpKeepAlive = _enableTcpKeepAlive,
            TcpKeepAliveTime = _tcpKeepAliveTime,
            TcpKeepAliveInterval = _tcpKeepAliveInterval,
            TcpKeepAliveRetryCount = _tcpKeepAliveRetryCount,
            CheckCrcs = _checkCrcs,
            UseTls = _useTls,
            TlsConfig = _tlsConfig,
            RemoteCertificateValidationCallback = _remoteCertificateValidationCallback,
            SaslMechanism = _saslMechanism,
            SaslUsername = _saslUsername,
            SaslPassword = _saslPassword,
            SaslCredentialProvider = _saslCredentialProvider,
            SaslScramTokenAuth = _saslScramTokenAuth,
            SaslScramMaxIterations = _saslScramMaxIterations,
            GssapiConfig = _gssapiConfig,
            OAuthBearerConfig = _oauthConfig,
            OAuthBearerTokenProvider = _oauthTokenProvider,
            AwsMskIamConfig = _awsMskIamConfig,
            RebalanceListener = _rebalanceListener,
            ConsumerAwareRebalanceListener = _consumerAwareRebalanceListener,
            AdditionalRebalanceListeners = _additionalRebalanceListeners?.ToArray(),
            PartitionStopTimeout = _partitionStopTimeout,
            CommitObserver = _commitObserver,
            EnablePartitionEof = _enablePartitionEof,
            RecordFilter = _recordFilter,
            SocketSendBufferBytes = _socketSendBufferBytes,
            SocketReceiveBufferBytes = _socketReceiveBufferBytes,
            QueuedMinMessages = _queuedMinMessages,
            QueuedMaxMessagesKbytes = _queuedMaxMessagesKbytes
                ?? (int)Math.Min(memoryBudget.PreviewConsumerLimit() / 1024, int.MaxValue),
            IsAutoTuned = _queuedMaxMessagesKbytes is null,
            IsolationLevel = _isolationLevel,
            MetadataMaxAgeMs = (long)_metadataMaxAge.TotalMilliseconds,
            MetadataRecoveryStrategy = _metadataRecoveryStrategy,
            MetadataClusterCheckEnabled = _metadataClusterCheckEnabled,
            AllowAutoCreateTopics = _allowAutoCreateTopics,
            MetadataRecoveryRebootstrapTriggerMs = _metadataRecoveryRebootstrapTriggerMs,
            ClientDnsLookup = _clientDnsLookup,
            Proxy = _proxy,
            BootstrapResolveTimeoutMs = _bootstrapResolveTimeoutMs,
            DnsResolver = _dnsResolver,
            Interceptors = _interceptors?.Count > 0 ? _interceptors.ToArray() : null,
            RetryPolicy = _retryPolicy,
            PrefetchPipelineDepth = _prefetchPipelineDepth,
            ConnectionsPerBroker = _connectionsPerBroker,
            EnableAdaptiveConnections = _enableAdaptiveConnections,
            MaxConnectionsPerBroker = _maxConnectionsPerBroker,
            EnableAdaptiveFetchSizing = _enableAdaptiveFetchSizing,
            AdaptiveFetchSizingOptions = _adaptiveFetchSizingOptions,
            EnableMetricsPush = _enableMetricsPush,
            ApplicationMetrics = _applicationMetrics.Count > 0 ? _applicationMetrics.Values.ToArray() : [],
            ClientStateListener = _clientStateListener
        };

        var metadataOptions = new MetadataOptions
        {
            MetadataRefreshInterval = _metadataMaxAge,
            MetadataRecoveryStrategy = _metadataRecoveryStrategy,
            MetadataClusterCheckEnabled = _metadataClusterCheckEnabled,
            AllowAutoTopicCreation = _allowAutoCreateTopics,
            MetadataRecoveryRebootstrapTriggerMs = _metadataRecoveryRebootstrapTriggerMs,
            ClientDnsLookup = _clientDnsLookup,
            ResolveDnsThroughProxy = options.Proxy is not null,
            BootstrapResolveTimeoutMs = _bootstrapResolveTimeoutMs,
            DnsResolver = _dnsResolver,
            RetryBackoffMs = _retryBackoffMs,
            RetryBackoffMaxMs = _retryBackoffMaxMs
        };

        KafkaConsumer<TKey, TValue> consumer = _clientInfrastructure is null
            ? new KafkaConsumer<TKey, TValue>(
                options,
                keyDeserializer,
                valueDeserializer,
                _loggerFactory,
                metadataOptions,
                asyncKeyDeserializer: _asyncKeyDeserializer,
                asyncValueDeserializer: _asyncValueDeserializer)
            : new KafkaConsumer<TKey, TValue>(
                options,
                keyDeserializer,
                valueDeserializer,
                _clientInfrastructure.ConsumerConnectionPool,
                _clientInfrastructure.MetadataManager,
                memoryBudget,
                _loggerFactory,
                asyncKeyDeserializer: _asyncKeyDeserializer,
                asyncValueDeserializer: _asyncValueDeserializer);

        // QueuedMaxMessagesKbytes is seeded from PreviewConsumerLimit(), including this consumer's
        // share. RegisterConsumer publishes the updated snapshot, but concurrent changes can make
        // the preview stale. If a dispatcher is active, it applies the latest limit after its
        // current callbacks finish, potentially after Build() returns. See the producer note.
        if (options.IsAutoTuned)
        {
            memoryBudget.RegisterConsumer(consumer);
        }
        else
        {
            memoryBudget.ReserveExplicit((ulong)_queuedMaxMessagesKbytes!.Value * 1024);
        }

        if (_topicPatternToSubscribe is not null)
        {
            consumer.SubscribePattern(_topicPatternToSubscribe);
        }
        else if (_topicsToSubscribe.Count > 0)
        {
            consumer.Subscribe(_topicsToSubscribe.ToArray());
        }

        return consumer;
    }

    private static IDeserializer<T> GetDefaultDeserializer<T>(string componentName, string configureMethod)
    {
        if (typeof(T) == typeof(string))
        {
            return (IDeserializer<T>)(object)Serializers.String;
        }

        if (typeof(T) == typeof(byte[]))
        {
            return (IDeserializer<T>)(object)Serializers.ByteArray;
        }

        if (typeof(T) == typeof(ReadOnlyMemory<byte>))
        {
            return (IDeserializer<T>)(object)Serializers.RawBytes;
        }

        if (typeof(T) == typeof(int))
        {
            return (IDeserializer<T>)(object)Serializers.Int32;
        }

        if (typeof(T) == typeof(long))
        {
            return (IDeserializer<T>)(object)Serializers.Int64;
        }

        if (typeof(T) == typeof(Guid))
        {
            return (IDeserializer<T>)(object)Serializers.Guid;
        }

        if (typeof(T) == typeof(Ignore))
        {
            return (IDeserializer<T>)(object)Serializers.Ignore;
        }

        throw new InvalidOperationException(
            $"No built-in {componentName} deserializer exists for type '{typeof(T).FullName}'. " +
            $"Configure .{configureMethod}(...) on the consumer builder, or use a supported built-in type: " +
            "string, byte[], ReadOnlyMemory<byte>, int, long, Guid, or Ignore.");
    }

    private void ThrowIfClientOwnedBootstrap()
    {
        if (_clientInfrastructure is not null)
        {
            throw new InvalidOperationException("Bootstrap servers are owned by KafkaClient. Configure them on Kafka.Connect(...).");
        }
    }

    private void ThrowIfClientOwnedConnectionSettings()
    {
        if (_clientInfrastructure is not null)
        {
            throw new InvalidOperationException("Connection settings are owned by KafkaClient. Configure them on Kafka.Connect(...).");
        }
    }
}

/// <summary>
/// Builder for configuring and creating Kafka share consumers (KIP-932).
/// Share consumers provide queue-semantics with record-level acknowledgement.
/// </summary>
public sealed class ShareConsumerBuilder<TKey, TValue>
{
    private readonly KafkaClientInfrastructure? _clientInfrastructure;
    private IReadOnlyList<string> _bootstrapServers = [];
    private string? _clientId;
    private string? _groupId;
    private string? _rackId;
    private AutoOffsetReset? _autoOffsetReset;
    private TimeSpan? _autoOffsetResetDuration;
    private string? _deadLetterQueueTopic;
    private bool? _deadLetterQueueCopyRecord;
    private int _fetchMinBytes = 1;
    private int _fetchMaxBytes = 52428800;
    private int _maxPartitionFetchBytes = 1048576;
    private int _maxDecompressedBatchBytes = RecordBatch.DefaultMaxDecompressedBatchBytes;
    private int _fetchMaxWaitMs = 200;
    private int _maxPollRecords = 500;
    private ShareAcknowledgementMode _acknowledgementMode = ShareAcknowledgementMode.Implicit;
    private ShareAcknowledgementCommitCallback? _acknowledgementCommitCallback;
    private ShareAcquireMode _shareAcquireMode = ShareAcquireMode.BatchOptimized;
    private int _sessionTimeoutMs = 45000;
    private int _heartbeatIntervalMs = 3000;
    private int _requestTimeoutMs = 30000;
    private int _retryBackoffMs = 100;
    private int _retryBackoffMaxMs = 1000;
    private bool _useTls;
    private TlsConfig? _tlsConfig;
    private SaslMechanism _saslMechanism = SaslMechanism.None;
    private string? _saslUsername;
    private string? _saslPassword;
    private Func<CancellationToken, ValueTask<SaslCredentials>>? _saslCredentialProvider;
    private bool _saslScramTokenAuth;
    private int _saslScramMaxIterations = ScramAuthenticator.DefaultMaxIterations;
    private GssapiConfig? _gssapiConfig;
    private OAuthBearerConfig? _oauthConfig;
    private Func<CancellationToken, ValueTask<OAuthBearerToken>>? _oauthTokenProvider;
    private AwsMskIamConfig? _awsMskIamConfig;
    private IDeserializer<TKey>? _keyDeserializer;
    private IDeserializer<TValue>? _valueDeserializer;
    private ILoggerFactory? _loggerFactory;
    private Dekaf.Diagnostics.IClientStateListener? _clientStateListener;
    private int _socketSendBufferBytes;
    private int _socketReceiveBufferBytes;
    private int _connectionsPerBroker = 2;
    private int _reconnectBackoffMs = 50;
    private int _reconnectBackoffMaxMs = 1000;
    private bool _reconnectBackoffConfigured;
    private bool _reconnectBackoffMaxConfigured;
    private int _connectionsMaxIdleMs = ConnectionOptions.DefaultConnectionsMaxIdleMs;
    private TimeSpan _connectionTimeout = ConnectionOptions.DefaultConnectionTimeout;
    private TimeSpan? _connectionTimeoutMax;
    private bool _enableTcpKeepAlive = ConnectionOptions.DefaultEnableTcpKeepAlive;
    private TimeSpan _tcpKeepAliveTime = ConnectionOptions.DefaultTcpKeepAliveTime;
    private TimeSpan _tcpKeepAliveInterval = ConnectionOptions.DefaultTcpKeepAliveInterval;
    private int _tcpKeepAliveRetryCount = ConnectionOptions.DefaultTcpKeepAliveRetryCount;
    private RemoteCertificateValidationCallback? _remoteCertificateValidationCallback;
    private ClientDnsLookup _clientDnsLookup = ClientDnsLookup.UseAllDnsIps;
    private TimeSpan _metadataMaxAge = TimeSpan.FromMilliseconds(ConnectionOptionValidation.DefaultMetadataMaxAgeMs);
    private MetadataRecoveryStrategy _metadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap;
    private int _metadataRecoveryRebootstrapTriggerMs = 300000;
    private bool _metadataClusterCheckEnabled = true;
    private int _bootstrapResolveTimeoutMs = 120000;
    private ProxyConfig? _proxy;
    private IRetryPolicy? _retryPolicy;
    private readonly List<string> _topicsToSubscribe = [];
    private readonly Dictionary<string, ApplicationTelemetryMetric> _applicationMetrics = new(StringComparer.Ordinal);
    private bool _enableMetricsPush = true;

    internal string? BootstrapServersString => _bootstrapServers.Count == 0 ? null : string.Join(",", _bootstrapServers);

    public ShareConsumerBuilder()
    {
    }

    internal ShareConsumerBuilder(KafkaClientInfrastructure clientInfrastructure)
    {
        _clientInfrastructure = clientInfrastructure;
        _enableMetricsPush = clientInfrastructure.EnableMetricsPush;
        _bootstrapServers = clientInfrastructure.BootstrapServers;
        _loggerFactory = clientInfrastructure.LoggerFactory;
        _connectionsPerBroker = clientInfrastructure.ConnectionsPerBroker;
        _retryBackoffMs = clientInfrastructure.RetryBackoffMs;
        _retryBackoffMaxMs = clientInfrastructure.RetryBackoffMaxMs;
        _bootstrapResolveTimeoutMs = clientInfrastructure.BootstrapResolveTimeoutMs;
    }

    public ShareConsumerBuilder<TKey, TValue> WithBootstrapServers(string servers)
    {
        ThrowIfClientOwnedBootstrap();
        _bootstrapServers = BootstrapServerList.FromCommaSeparated(servers);
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithBootstrapServers(params string[] servers)
    {
        ThrowIfClientOwnedBootstrap();
        _bootstrapServers = BootstrapServerList.FromValues(servers);
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithClientId(string clientId)
    {
        _clientId = clientId;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithGroupId(string groupId)
    {
        _groupId = groupId;
        return this;
    }

    /// <summary>
    /// Sets the group-level share.auto.offset.reset policy before joining. Supports Earliest and Latest.
    /// Requires group ALTER_CONFIGS permission and affects all members. Does not rewind existing offsets.
    /// Omit this call to preserve the broker setting (latest by default).
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithAutoOffsetReset(AutoOffsetReset autoOffsetReset)
    {
        if (autoOffsetReset == AutoOffsetReset.ByDuration)
        {
            throw new ArgumentException("Use WithAutoOffsetResetByDuration(TimeSpan) to configure duration-based offset reset.", nameof(autoOffsetReset));
        }

        if (autoOffsetReset is not (AutoOffsetReset.Earliest or AutoOffsetReset.Latest))
        {
            throw new ArgumentOutOfRangeException(nameof(autoOffsetReset), autoOffsetReset, "Share groups support Earliest, Latest, or ByDuration.");
        }

        _autoOffsetReset = autoOffsetReset;
        _autoOffsetResetDuration = null;
        return this;
    }

    /// <summary>
    /// Sets the group-level share.auto.offset.reset lookback before joining. The duration must be non-negative.
    /// Requires group ALTER_CONFIGS permission and affects all members. Does not rewind existing offsets.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithAutoOffsetResetByDuration(TimeSpan duration)
    {
        AutoOffsetResetStrategy.ValidateDuration(duration);
        _autoOffsetReset = AutoOffsetReset.ByDuration;
        _autoOffsetResetDuration = duration;
        return this;
    }

    /// <summary>
    /// Sets the group-level broker dead-letter queue (KIP-1191) before joining. The broker writes records
    /// that a consumer rejects, or that reach the group's delivery limit, to <paramref name="topicName"/>.
    /// Requires Kafka 4.4+ with share.version=2 and group ALTER_CONFIGS, and affects all members.
    /// The topic must have errors.deadletterqueue.group.enable=true.
    /// </summary>
    /// <param name="topicName">The dead-letter topic. Must be a valid topic name that does not start with "__".</param>
    /// <param name="copyRecord">True copies the original key and value; false writes a null key and value.</param>
    public ShareConsumerBuilder<TKey, TValue> WithDeadLetterQueue(string topicName, bool copyRecord = false)
    {
        ShareDeadLetterQueueConfiguration.ValidateTopicName(topicName, nameof(topicName));
        _deadLetterQueueTopic = topicName;
        _deadLetterQueueCopyRecord = copyRecord;
        return this;
    }

    // Options binding keeps each null setting, so the broker value is preserved independently.
    internal ShareConsumerBuilder<TKey, TValue> WithDeadLetterQueueOptions(string? topicName, bool? copyRecord)
    {
        if (topicName is not null)
        {
            ShareDeadLetterQueueConfiguration.ValidateTopicName(topicName, nameof(topicName));
        }

        _deadLetterQueueTopic = topicName;
        _deadLetterQueueCopyRecord = copyRecord;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithRackId(string rackId)
    {
        _rackId = rackId;
        return this;
    }

    /// <summary>
    /// Sets the minimum amount of data the broker accumulates before it answers a fetch request.
    /// Equivalent to Kafka's <c>fetch.min.bytes</c>. Default is 1.
    /// </summary>
    /// <param name="fetchMinBytes">The minimum number of bytes. Must be at least 1.</param>
    public ShareConsumerBuilder<TKey, TValue> WithFetchMinBytes(int fetchMinBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(fetchMinBytes, 1);
        _fetchMinBytes = fetchMinBytes;
        return this;
    }

    /// <summary>
    /// Sets the maximum amount of data the broker returns for a fetch request.
    /// Equivalent to Kafka's <c>fetch.max.bytes</c>. Default is 52428800 (50 MiB).
    /// </summary>
    /// <param name="fetchMaxBytes">The maximum number of bytes. Must be at least 1.</param>
    public ShareConsumerBuilder<TKey, TValue> WithFetchMaxBytes(int fetchMaxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(fetchMaxBytes, 1);
        _fetchMaxBytes = fetchMaxBytes;
        return this;
    }

    /// <summary>
    /// Sets the maximum amount of data per partition in a fetch response.
    /// Equivalent to Kafka's <c>max.partition.fetch.bytes</c>. Default is 1048576 (1 MiB).
    /// </summary>
    /// <remarks>
    /// This limit applies only to ShareFetch version 0 (Kafka 4.0 early access). It has no effect on
    /// Kafka 4.1 and later, where the request no longer has a per-partition limit.
    /// Use <see cref="WithFetchMaxBytes"/> to limit the size of the whole fetch response.
    /// </remarks>
    /// <param name="maxPartitionFetchBytes">The maximum number of bytes per partition. Must be at least 1.</param>
    public ShareConsumerBuilder<TKey, TValue> WithMaxPartitionFetchBytes(int maxPartitionFetchBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPartitionFetchBytes, 1);
        _maxPartitionFetchBytes = maxPartitionFetchBytes;
        return this;
    }

    /// <summary>
    /// Sets the most bytes one fetched record batch may decompress to. Default is 100 MiB.
    /// </summary>
    /// <remarks>
    /// A compressed batch is decompressed whole before its records are read. This limit stops a small,
    /// highly compressed batch from making the consumer allocate gigabytes.
    /// </remarks>
    /// <param name="maxDecompressedBatchBytes">The limit in bytes. Must be at least 1.</param>
    /// <returns>The builder instance for method chaining.</returns>
    public ShareConsumerBuilder<TKey, TValue> WithMaxDecompressedBatchBytes(int maxDecompressedBatchBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDecompressedBatchBytes, 1);
        _maxDecompressedBatchBytes = maxDecompressedBatchBytes;
        return this;
    }

    /// <summary>
    /// Sets the maximum time the broker waits for <see cref="WithFetchMinBytes"/> to be satisfied.
    /// Equivalent to Kafka's <c>fetch.max.wait.ms</c>. Default is 200 ms.
    /// Zero makes the broker answer immediately, even when no records are available.
    /// </summary>
    /// <param name="fetchMaxWaitMs">The maximum wait in milliseconds. Cannot be negative.</param>
    public ShareConsumerBuilder<TKey, TValue> WithFetchMaxWaitMs(int fetchMaxWaitMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fetchMaxWaitMs);
        _fetchMaxWaitMs = fetchMaxWaitMs;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithMaxPollRecords(int maxPollRecords)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPollRecords, 1);
        _maxPollRecords = maxPollRecords;
        return this;
    }

    /// <summary>
    /// Sets whether records are acknowledged implicitly or only through Acknowledge.
    /// Equivalent to Kafka's share.acknowledgement.mode.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithAcknowledgementMode(ShareAcknowledgementMode mode)
    {
        _acknowledgementMode = mode;
        return this;
    }

    /// <summary>
    /// Registers a callback for completed inline and standalone acknowledgement commits.
    /// The callback runs synchronously after retries and internal acknowledgement bookkeeping,
    /// on the thread continuing <see cref="IKafkaShareConsumer{TKey,TValue}.PollAsync"/>,
    /// <see cref="IKafkaShareConsumer{TKey,TValue}.CommitAsync"/>, or close. Results are ordered
    /// by topic using ordinal comparison, then by partition. Callback exceptions are logged and
    /// ignored. The result span is valid only for the callback invocation. Keep the callback
    /// non-blocking and do not re-enter the consumer.
    /// </summary>
    /// <param name="callback">Callback that receives one result per acknowledged topic-partition.</param>
    public ShareConsumerBuilder<TKey, TValue> WithAcknowledgementCommitCallback(
        ShareAcknowledgementCommitCallback callback)
    {
        _acknowledgementCommitCallback = callback ?? throw new ArgumentNullException(nameof(callback));
        return this;
    }

    /// <summary>
    /// Sets the ShareFetch acquire mode.
    /// Equivalent to Kafka's share.acquire.mode.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithShareAcquireMode(ShareAcquireMode mode)
    {
        _shareAcquireMode = mode;
        return this;
    }

    /// <summary>
    /// Sets how long the consumer can go without a successful heartbeat before its membership is lost.
    /// Also the deadline for joining the share group. Default is 45000 ms.
    /// </summary>
    /// <param name="sessionTimeoutMs">The session timeout in milliseconds. Must be at least 1.</param>
    public ShareConsumerBuilder<TKey, TValue> WithSessionTimeoutMs(int sessionTimeoutMs)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sessionTimeoutMs, 1);
        _sessionTimeoutMs = sessionTimeoutMs;
        return this;
    }

    /// <summary>
    /// Sets the initial heartbeat interval. The broker can change it in heartbeat responses.
    /// Default is 3000 ms.
    /// </summary>
    /// <param name="heartbeatIntervalMs">The heartbeat interval in milliseconds. Must be at least 1.</param>
    public ShareConsumerBuilder<TKey, TValue> WithHeartbeatIntervalMs(int heartbeatIntervalMs)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(heartbeatIntervalMs, 1);
        _heartbeatIntervalMs = heartbeatIntervalMs;
        return this;
    }

    /// <summary>
    /// Sets the timeout for broker requests. Equivalent to Kafka's <c>request.timeout.ms</c>.
    /// Default is 30000 ms.
    /// </summary>
    /// <param name="requestTimeoutMs">The request timeout in milliseconds. Must be at least 1.</param>
    public ShareConsumerBuilder<TKey, TValue> WithRequestTimeoutMs(int requestTimeoutMs)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(requestTimeoutMs, 1);
        _requestTimeoutMs = requestTimeoutMs;
        return this;
    }

    /// <summary>
    /// Sets the initial delay before reconnecting to a broker after a connection failure.
    /// Equivalent to Kafka's <c>reconnect.backoff.ms</c>. Set to zero to disable the delay.
    /// When the maximum is not configured, it uses this value and disables exponential growth.
    /// </summary>
    /// <param name="backoff">The reconnect backoff. Cannot be negative.</param>
    public ShareConsumerBuilder<TKey, TValue> WithReconnectBackoff(TimeSpan backoff)
    {
        ThrowIfClientOwnedConnectionSettings();
        _reconnectBackoffMs = ReconnectBackoffValidation.ToMilliseconds(
            backoff,
            nameof(backoff),
            "Reconnect backoff cannot be negative");
        _reconnectBackoffConfigured = true;
        return this;
    }

    /// <summary>
    /// Sets the initial delay for retrying failed broker requests.
    /// Equivalent to Kafka's <c>retry.backoff.ms</c>.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithRetryBackoff(TimeSpan backoff)
    {
        ThrowIfClientOwnedConnectionSettings();
        if (backoff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(backoff), "Retry backoff cannot be negative");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(backoff.TotalMilliseconds, int.MaxValue, nameof(backoff));
        _retryBackoffMs = (int)backoff.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the maximum delay for retrying repeatedly failed broker requests.
    /// Equivalent to Kafka's <c>retry.backoff.max.ms</c>.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithRetryBackoffMax(TimeSpan backoff)
    {
        ThrowIfClientOwnedConnectionSettings();
        if (backoff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(backoff), "Maximum retry backoff cannot be negative");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(backoff.TotalMilliseconds, int.MaxValue, nameof(backoff));
        _retryBackoffMaxMs = (int)backoff.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the maximum delay before reconnecting to a broker after repeated connection failures.
    /// Equivalent to Kafka's <c>reconnect.backoff.max.ms</c>.
    /// </summary>
    /// <param name="backoff">The maximum reconnect backoff. Cannot be negative.</param>
    public ShareConsumerBuilder<TKey, TValue> WithReconnectBackoffMax(TimeSpan backoff)
    {
        ThrowIfClientOwnedConnectionSettings();
        _reconnectBackoffMaxMs = ReconnectBackoffValidation.ToMilliseconds(
            backoff,
            nameof(backoff),
            "Maximum reconnect backoff cannot be negative");
        _reconnectBackoffMaxConfigured = true;
        return this;
    }

    /// <summary>
    /// Sets the maximum idle time before unused broker connections are closed.
    /// Equivalent to Kafka's <c>connections.max.idle.ms</c>. Use <see cref="Timeout.InfiniteTimeSpan"/> to disable.
    /// </summary>
    /// <param name="idle">The maximum idle time. Must be non-negative, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    public ShareConsumerBuilder<TKey, TValue> WithConnectionsMaxIdle(TimeSpan idle)
    {
        ThrowIfClientOwnedConnectionSettings();
        _connectionsMaxIdleMs = ConnectionOptions.ToConnectionsMaxIdleMs(idle, nameof(idle));
        return this;
    }

    /// <summary>
    /// Sets the maximum time allowed for socket connection setup, including TLS/SASL handshakes.
    /// Equivalent to Kafka's <c>socket.connection.setup.timeout.ms</c>.
    /// </summary>
    /// <param name="timeout">The connection setup timeout. Must be positive.</param>
    public ShareConsumerBuilder<TKey, TValue> WithConnectionTimeout(TimeSpan timeout)
    {
        ThrowIfClientOwnedConnectionSettings();
        _connectionTimeout = ConnectionOptionValidation.ValidatePositiveTimeout(
            timeout,
            nameof(timeout),
            "Connection timeout must be positive");
        return this;
    }

    /// <summary>
    /// Sets the maximum connection setup timeout after consecutive failures.
    /// Equivalent to Kafka's <c>socket.connection.setup.timeout.max.ms</c>.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithConnectionTimeoutMax(TimeSpan timeout)
    {
        ThrowIfClientOwnedConnectionSettings();
        _connectionTimeoutMax = ConnectionOptionValidation.ValidatePositiveTimeout(
            timeout,
            nameof(timeout),
            "Maximum connection timeout must be positive");
        return this;
    }

    /// <summary>
    /// Enables or disables TCP keepalive on broker sockets.
    /// Equivalent to Kafka's <c>socket.keepalive.enable</c>.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithTcpKeepAlive(bool enabled = true)
    {
        ThrowIfClientOwnedConnectionSettings();
        _enableTcpKeepAlive = enabled;
        return this;
    }

    /// <summary>
    /// Configures TCP keepalive probe timing on broker sockets and enables TCP keepalive.
    /// Unsupported platforms ignore individual probe options.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithTcpKeepAlive(
        TimeSpan time,
        TimeSpan interval,
        int retryCount = ConnectionOptions.DefaultTcpKeepAliveRetryCount)
    {
        ThrowIfClientOwnedConnectionSettings();
        ConnectionOptionValidation.ValidateTcpKeepAlive(time, interval, retryCount);
        _enableTcpKeepAlive = true;
        _tcpKeepAliveTime = time;
        _tcpKeepAliveInterval = interval;
        _tcpKeepAliveRetryCount = retryCount;
        return this;
    }

    /// <summary>
    /// Sets a custom TLS certificate validation callback and enables TLS.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithRemoteCertificateValidationCallback(
        RemoteCertificateValidationCallback callback)
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        _remoteCertificateValidationCallback = callback ?? throw new ArgumentNullException(nameof(callback));
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithTls(bool useTls = true)
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = useTls;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithTlsConfig(TlsConfig tlsConfig)
    {
        ThrowIfClientOwnedConnectionSettings();
        _tlsConfig = tlsConfig;
        _useTls = true;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithSaslPlain(string username, string password)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.Plain;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithSaslPlain(
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.Plain;
        _saslCredentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _saslUsername = null;
        _saslPassword = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithSaslScram256(string username, string password)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>Sets the maximum server-requested SCRAM PBKDF2 iteration count.</summary>
    /// <param name="maxIterations">Positive limit; the default is 1,000,000.</param>
    public ShareConsumerBuilder<TKey, TValue> WithSaslScramMaxIterations(int maxIterations)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIterations, 1);
        _saslScramMaxIterations = maxIterations;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithSaslScram256(
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslCredentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _saslUsername = null;
        _saslPassword = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithSaslScram512(string username, string password)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithSaslScram512(
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslCredentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _saslUsername = null;
        _saslPassword = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithSaslScramSha256DelegationToken(string tokenId, string tokenHmac)
    {
        return WithSaslScram256DelegationToken(tokenId, tokenHmac);
    }

    public ShareConsumerBuilder<TKey, TValue> WithSaslScram256DelegationToken(string tokenId, string tokenHmac)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslUsername = tokenId;
        _saslPassword = tokenHmac;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = true;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithSaslScramSha512DelegationToken(string tokenId, string tokenHmac)
    {
        return WithSaslScram512DelegationToken(tokenId, tokenHmac);
    }

    public ShareConsumerBuilder<TKey, TValue> WithSaslScram512DelegationToken(string tokenId, string tokenHmac)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslUsername = tokenId;
        _saslPassword = tokenHmac;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = true;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithGssapiConfig(GssapiConfig config)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.Gssapi;
        _gssapiConfig = config ?? throw new ArgumentNullException(nameof(config));
        _saslScramTokenAuth = false;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithOAuthBearer(OAuthBearerConfig config)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(config);
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = config;
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithOAuthBearerJwtBearer(OAuthBearerJwtBearerOptions options)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(options);
        var oauthConfig = options.ToOAuthBearerConfig();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = oauthConfig;
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithOAuthBearerJwtBearer(Action<OAuthBearerJwtBearerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerJwtBearerOptions();
        configure(options);
        return WithOAuthBearerJwtBearer(options);
    }

    public ShareConsumerBuilder<TKey, TValue> WithOAuthBearerClientAssertion(OAuthBearerClientAssertionOptions options)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(options);
        var oauthConfig = options.ToOAuthBearerConfig();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = oauthConfig;
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithOAuthBearerClientAssertion(Action<OAuthBearerClientAssertionOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerClientAssertionOptions();
        configure(options);
        return WithOAuthBearerClientAssertion(options);
    }

    public ShareConsumerBuilder<TKey, TValue> WithOAuthBearerAzureImds(OAuthBearerAzureImdsOptions options)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(options);
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = options.ToOAuthBearerConfig();
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithOAuthBearerAzureImds(Action<OAuthBearerAzureImdsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerAzureImdsOptions { Resource = string.Empty };
        configure(options);
        return WithOAuthBearerAzureImds(options);
    }

    public ShareConsumerBuilder<TKey, TValue> WithOAuthBearerTokenProvider(Func<CancellationToken, ValueTask<OAuthBearerToken>> provider)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(provider);
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthTokenProvider = provider;
        _oauthConfig = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures Amazon MSK IAM authentication using the AWS_MSK_IAM SASL mechanism.
    /// </summary>
    /// <param name="config">Optional AWS_MSK_IAM configuration. Defaults to the AWS credential chain and broker-derived region.</param>
    public ShareConsumerBuilder<TKey, TValue> WithAwsMskIam(AwsMskIamConfig? config = null)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.AwsMskIam;
        _awsMskIamConfig = config ?? new AwsMskIamConfig();
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Sets the socket send buffer size in bytes. Equivalent to Kafka's <c>send.buffer.bytes</c>.
    /// Default is 0, which uses the operating system's default.
    /// </summary>
    /// <param name="bytes">The send buffer size in bytes. Cannot be negative. Set to 0 to use the system default.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="bytes"/> is negative.
    /// </exception>
    public ShareConsumerBuilder<TKey, TValue> WithSocketSendBufferBytes(int bytes)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        _socketSendBufferBytes = bytes;
        return this;
    }

    /// <summary>
    /// Sets the socket receive buffer size in bytes. Equivalent to Kafka's <c>receive.buffer.bytes</c>.
    /// Default is 0, which uses the operating system's default.
    /// </summary>
    /// <param name="bytes">The receive buffer size in bytes. Cannot be negative. Set to 0 to use the system default.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="bytes"/> is negative.
    /// </exception>
    public ShareConsumerBuilder<TKey, TValue> WithSocketReceiveBufferBytes(int bytes)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        _socketReceiveBufferBytes = bytes;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithKeyDeserializer(IDeserializer<TKey> deserializer)
    {
        _keyDeserializer = deserializer;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithValueDeserializer(IDeserializer<TValue> deserializer)
    {
        _valueDeserializer = deserializer;
        return this;
    }

    public ShareConsumerBuilder<TKey, TValue> WithLoggerFactory(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
        return this;
    }

    /// <summary>
    /// Registers a listener notified when the client loses or regains broker connections, loses
    /// every broker, or hits a fatal error, so the application can react without polling
    /// <see cref="Dekaf.Diagnostics.IKafkaClientStatusProvider.GetStatus"/>. Callbacks run on a
    /// background task, never inline on the client's network loops; exceptions they throw are
    /// logged and ignored. See <see cref="Dekaf.Diagnostics.IClientStateListener"/>.
    /// </summary>
    /// <param name="listener">The listener. A later call replaces it.</param>
    /// <exception cref="InvalidOperationException">The builder creates a client that shares a <c>KafkaClient</c>'s connections.</exception>
    public ShareConsumerBuilder<TKey, TValue> WithClientStateListener(Dekaf.Diagnostics.IClientStateListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        ThrowIfClientOwnedConnectionSettings();
        _clientStateListener = listener;
        return this;
    }

    /// <summary>
    /// Sets the number of TCP connections per broker. Default is 2.
    /// </summary>
    /// <param name="connectionsPerBroker">The number of connections per broker. Must be at least 1.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="connectionsPerBroker"/> is less than 1.
    /// </exception>
    public ShareConsumerBuilder<TKey, TValue> WithConnectionsPerBroker(int connectionsPerBroker)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfLessThan(connectionsPerBroker, 1);
        _connectionsPerBroker = connectionsPerBroker;
        return this;
    }

    /// <summary>
    /// Sets how broker DNS names are resolved before connecting.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithClientDnsLookup(ClientDnsLookup lookup)
    {
        ThrowIfClientOwnedConnectionSettings();
        _clientDnsLookup = lookup;
        return this;
    }

    /// <summary>
    /// Routes every broker connection through <paramref name="proxy"/>. The proxy resolves broker
    /// hostnames; TLS SNI and certificate validation still use the broker hostname. Use
    /// <see cref="ProxyConfig.FromEnvironment"/> to read <c>ALL_PROXY</c>.
    /// </summary>
    /// <remarks>
    /// Both <c>socks5://</c> and <c>socks5h://</c> send broker hostnames to the proxy unresolved, unlike
    /// curl, where <c>socks5://</c> resolves on the client. Advertised broker hostnames often resolve only
    /// on the proxy's side of the network.
    /// </remarks>
    public ShareConsumerBuilder<TKey, TValue> WithProxy(ProxyConfig proxy)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(proxy);
        _proxy = proxy;
        return this;
    }

    /// <summary>
    /// Sets the maximum age of metadata before it is refreshed.
    /// This controls how frequently the client refreshes its view of the cluster topology.
    /// Equivalent to Kafka's <c>metadata.max.age.ms</c> configuration.
    /// Default is 15 minutes.
    /// </summary>
    /// <param name="interval">
    /// The maximum age of metadata. Must be at least one millisecond and at most 4,294,967,294 milliseconds
    /// (about 49.7 days). The .NET Standard 2.0 build allows at most 2,147,483,647 milliseconds (about 24.8 days).
    /// </param>
    /// <returns>The builder instance for method chaining.</returns>
    public ShareConsumerBuilder<TKey, TValue> WithMetadataMaxAge(TimeSpan interval)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataMaxAge = ConnectionOptionValidation.ValidateMetadataMaxAge(interval, nameof(interval));
        return this;
    }

    /// <summary>
    /// Sets the metadata recovery strategy for when all known brokers become unavailable.
    /// </summary>
    /// <param name="strategy">The recovery strategy to use.</param>
    public ShareConsumerBuilder<TKey, TValue> WithMetadataRecoveryStrategy(MetadataRecoveryStrategy strategy)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataRecoveryStrategy = strategy;
        return this;
    }

    /// <summary>
    /// Sets how long to wait before triggering a rebootstrap when all known
    /// brokers are unavailable.
    /// </summary>
    /// <param name="trigger">The trigger delay. Default is 5 minutes.</param>
    public ShareConsumerBuilder<TKey, TValue> WithMetadataRecoveryRebootstrapTrigger(TimeSpan trigger)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataRecoveryRebootstrapTriggerMs = ConnectionOptionValidation.ToNonNegativeMilliseconds(
            trigger,
            nameof(trigger),
            "Metadata recovery rebootstrap trigger cannot be negative");
        return this;
    }

    /// <summary>
    /// Controls KIP-1242 cluster and broker identity checks on new connections.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithMetadataClusterCheck(bool enabled = true)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataClusterCheckEnabled = enabled;
        return this;
    }

    /// <summary>
    /// Sets the KIP-909 deadline for resolving an initial bootstrap server DNS name.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> WithBootstrapResolveTimeout(TimeSpan timeout)
    {
        ThrowIfClientOwnedConnectionSettings();
        _bootstrapResolveTimeoutMs = ConnectionOptionValidation.ToNonNegativeMilliseconds(
            timeout,
            nameof(timeout),
            "Bootstrap resolution timeout cannot be negative");
        return this;
    }

    /// <summary>Registers an application metric on built consumers. The same name replaces its previous registration.</summary>
    public ShareConsumerBuilder<TKey, TValue> RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);
        _applicationMetrics[metric.Name] = metric;
        return this;
    }

    /// <summary>Removes an application metric from this builder. Missing names are ignored.</summary>
    public ShareConsumerBuilder<TKey, TValue> UnregisterMetricFromSubscription(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _applicationMetrics.Remove(name);
        return this;
    }

    /// <summary>
    /// Controls whether built clients push their metrics to the cluster through KIP-714 client
    /// telemetry (Java's <c>enable.metrics.push</c>). Default is true. When false, the client sends
    /// no <c>GetTelemetrySubscriptions</c> or <c>PushTelemetry</c> requests and its client instance
    /// ID stays null.
    /// </summary>
    /// <param name="enabled">Whether to push client metrics when the broker requests them.</param>
    public ShareConsumerBuilder<TKey, TValue> WithMetricsPush(bool enabled = true)
    {
        _enableMetricsPush = enabled;
        return this;
    }

    /// <summary>
    /// Sets the policy that a hosted share consumer service uses to retry a message in place when processing fails.
    /// A policy passed to the service's constructor takes precedence. The consumer itself does not use
    /// the policy, so it has no effect on fetching or on messages that you consume without a hosted service.
    /// </summary>
    /// <param name="retryPolicy">The retry policy to use.</param>
    public ShareConsumerBuilder<TKey, TValue> WithRetryPolicy(IRetryPolicy retryPolicy)
    {
        _retryPolicy = retryPolicy;
        return this;
    }

    /// <summary>
    /// Subscribes the share consumer to the specified topic when built.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> SubscribeTo(string topic)
    {
        _topicsToSubscribe.Add(topic);
        return this;
    }

    /// <summary>
    /// Subscribes the share consumer to the specified topics when built.
    /// </summary>
    public ShareConsumerBuilder<TKey, TValue> SubscribeTo(params string[] topics)
    {
        _topicsToSubscribe.AddRange(topics);
        return this;
    }

    public async ValueTask<IKafkaShareConsumer<TKey, TValue>> BuildAsync(
        CancellationToken cancellationToken = default)
    {
        IKafkaShareConsumer<TKey, TValue> consumer = Build();
        try
        {
            await consumer.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return consumer;
        }
        catch
        {
            await consumer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public IKafkaShareConsumer<TKey, TValue> Build()
    {
        ShareConsumerOptions options = BuildOptions();
        IDeserializer<TKey> keyDeserializer = _keyDeserializer ?? GetDefaultDeserializer<TKey>("key", "WithKeyDeserializer");
        IDeserializer<TValue> valueDeserializer = _valueDeserializer ?? GetDefaultDeserializer<TValue>("value", "WithValueDeserializer");

        KafkaShareConsumer<TKey, TValue> consumer = _clientInfrastructure is null
            ? new KafkaShareConsumer<TKey, TValue>(options, keyDeserializer, valueDeserializer, _loggerFactory)
            : new KafkaShareConsumer<TKey, TValue>(
                options,
                keyDeserializer,
                valueDeserializer,
                _clientInfrastructure.ConnectionPool,
                _clientInfrastructure.MetadataManager,
                _loggerFactory);

        if (_topicsToSubscribe.Count > 0)
        {
            consumer.Subscribe([.. _topicsToSubscribe]);
        }

        return consumer;
    }

    internal string[] GetTopicsToSubscribe()
    {
        return [.. _topicsToSubscribe];
    }

    internal ShareConsumerOptions BuildOptions()
    {
        if (_bootstrapServers.Count == 0)
        {
            throw new InvalidOperationException("Bootstrap servers must be specified. Call WithBootstrapServers() before Build().");
        }

        ArgumentNullException.ThrowIfNullOrEmpty(_groupId, nameof(_groupId));
        int reconnectBackoffMaxMs = ReconnectBackoffValidation.ResolveMaximumMilliseconds(
            _reconnectBackoffMs,
            _reconnectBackoffMaxMs,
            _reconnectBackoffConfigured,
            _reconnectBackoffMaxConfigured);
        ExponentialRetryBackoff.Validate(_retryBackoffMs, _retryBackoffMaxMs);

        GssapiConfig.ValidateForBuild(_saslMechanism, _gssapiConfig);

        return new ShareConsumerOptions
        {
            BootstrapServers = _bootstrapServers,
            ClientId = _clientId ?? ShareConsumerOptions.DefaultClientId,
            GroupId = _groupId,
            AutoOffsetReset = _autoOffsetReset,
            AutoOffsetResetDuration = _autoOffsetResetDuration,
            DeadLetterQueueTopic = _deadLetterQueueTopic,
            DeadLetterQueueCopyRecord = _deadLetterQueueCopyRecord,
            RackId = _rackId,
            FetchMinBytes = _fetchMinBytes,
            FetchMaxBytes = _fetchMaxBytes,
            MaxPartitionFetchBytes = _maxPartitionFetchBytes,
            MaxDecompressedBatchBytes = _maxDecompressedBatchBytes,
            FetchMaxWaitMs = _fetchMaxWaitMs,
            MaxPollRecords = _maxPollRecords,
            AcknowledgementMode = _acknowledgementMode,
            AcknowledgementCommitCallback = _acknowledgementCommitCallback,
            ShareAcquireMode = _shareAcquireMode,
            SessionTimeoutMs = _sessionTimeoutMs,
            HeartbeatIntervalMs = _heartbeatIntervalMs,
            RequestTimeoutMs = _requestTimeoutMs,
            RetryBackoffMs = _retryBackoffMs,
            RetryBackoffMaxMs = _retryBackoffMaxMs,
            ReconnectBackoffMs = _reconnectBackoffMs,
            ReconnectBackoffMaxMs = reconnectBackoffMaxMs,
            ConnectionsMaxIdleMs = _connectionsMaxIdleMs,
            ConnectionTimeout = _connectionTimeout,
            ConnectionTimeoutMax = _connectionTimeoutMax ?? _connectionTimeout,
            EnableTcpKeepAlive = _enableTcpKeepAlive,
            TcpKeepAliveTime = _tcpKeepAliveTime,
            TcpKeepAliveInterval = _tcpKeepAliveInterval,
            TcpKeepAliveRetryCount = _tcpKeepAliveRetryCount,
            UseTls = _useTls,
            TlsConfig = _tlsConfig,
            RemoteCertificateValidationCallback = _remoteCertificateValidationCallback,
            SaslMechanism = _saslMechanism,
            SaslUsername = _saslUsername,
            SaslPassword = _saslPassword,
            SaslCredentialProvider = _saslCredentialProvider,
            SaslScramTokenAuth = _saslScramTokenAuth,
            SaslScramMaxIterations = _saslScramMaxIterations,
            GssapiConfig = _gssapiConfig,
            OAuthBearerConfig = _oauthConfig,
            OAuthBearerTokenProvider = _oauthTokenProvider,
            AwsMskIamConfig = _awsMskIamConfig,
            SocketSendBufferBytes = _socketSendBufferBytes,
            SocketReceiveBufferBytes = _socketReceiveBufferBytes,
            ConnectionsPerBroker = _connectionsPerBroker,
            ClientDnsLookup = _clientDnsLookup,
            Proxy = _proxy,
            MetadataMaxAgeMs = (long)_metadataMaxAge.TotalMilliseconds,
            MetadataRecoveryStrategy = _metadataRecoveryStrategy,
            MetadataRecoveryRebootstrapTriggerMs = _metadataRecoveryRebootstrapTriggerMs,
            MetadataClusterCheckEnabled = _metadataClusterCheckEnabled,
            BootstrapResolveTimeoutMs = _bootstrapResolveTimeoutMs,
            RetryPolicy = _retryPolicy,
            EnableMetricsPush = _enableMetricsPush,
            ApplicationMetrics = _applicationMetrics.Count > 0 ? _applicationMetrics.Values.ToArray() : [],
            ClientStateListener = _clientStateListener
        };
    }

    internal ShareConsumerBuilder<TKey, TValue> WithSaslOptions(
        SaslMechanism mechanism,
        string? username,
        string? password,
        GssapiConfig? gssapiConfig,
        OAuthBearerConfig? oauthConfig,
        AwsMskIamConfig? awsMskIamConfig = null,
        bool saslScramTokenAuth = false,
        Func<CancellationToken, ValueTask<SaslCredentials>>? credentialProvider = null)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = mechanism;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = credentialProvider;
        _gssapiConfig = gssapiConfig;
        _oauthConfig = oauthConfig;
        _saslScramTokenAuth = saslScramTokenAuth;
        _awsMskIamConfig = awsMskIamConfig ?? (mechanism == SaslMechanism.AwsMskIam ? new AwsMskIamConfig() : null);
        _oauthTokenProvider = null;
        return this;
    }

    private static IDeserializer<T> GetDefaultDeserializer<T>(string componentName, string configureMethod)
    {
        if (typeof(T) == typeof(string))
        {
            return (IDeserializer<T>)(object)Serializers.String;
        }

        if (typeof(T) == typeof(byte[]))
        {
            return (IDeserializer<T>)(object)Serializers.ByteArray;
        }

        if (typeof(T) == typeof(ReadOnlyMemory<byte>))
        {
            return (IDeserializer<T>)(object)Serializers.RawBytes;
        }

        if (typeof(T) == typeof(int))
        {
            return (IDeserializer<T>)(object)Serializers.Int32;
        }

        if (typeof(T) == typeof(long))
        {
            return (IDeserializer<T>)(object)Serializers.Int64;
        }

        if (typeof(T) == typeof(Guid))
        {
            return (IDeserializer<T>)(object)Serializers.Guid;
        }

        if (typeof(T) == typeof(Ignore))
        {
            return (IDeserializer<T>)(object)Serializers.Ignore;
        }

        throw new InvalidOperationException(
            $"No built-in {componentName} deserializer exists for type '{typeof(T).FullName}'. " +
            $"Configure .{configureMethod}(...) on the share consumer builder, or use a supported built-in type: " +
            "string, byte[], ReadOnlyMemory<byte>, int, long, Guid, or Ignore.");
    }

    private void ThrowIfClientOwnedBootstrap()
    {
        if (_clientInfrastructure is not null)
        {
            throw new InvalidOperationException("Bootstrap servers are owned by KafkaClient. Configure them on Kafka.Connect(...).");
        }
    }

    private void ThrowIfClientOwnedConnectionSettings()
    {
        if (_clientInfrastructure is not null)
        {
            throw new InvalidOperationException("Connection settings are owned by KafkaClient. Configure them on Kafka.Connect(...).");
        }
    }
}
