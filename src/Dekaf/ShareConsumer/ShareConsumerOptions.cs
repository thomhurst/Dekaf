using System.Net.Security;
using Dekaf.Consumer;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol.Records;
using Dekaf.Retry;
using Dekaf.Security;
using Dekaf.Security.Sasl;
using Dekaf.Telemetry;

namespace Dekaf.ShareConsumer;

/// <summary>
/// Configuration options for the Kafka share consumer (KIP-932).
/// Share consumers use queue-semantics with record-level acknowledgement.
/// </summary>
public sealed class ShareConsumerOptions
{
    private TimeSpan? _connectionTimeoutMax;

    /// <summary>Application metrics registered when the consumer is constructed.</summary>
    /// <remarks>Registrations are snapshotted by the consumer. Only broker-requested prefixes are collected.</remarks>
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
    /// Bootstrap servers (host:port,host:port).
    /// </summary>
    public required IReadOnlyList<string> BootstrapServers
    {
        get; init;
    }

    internal const string DefaultClientId = "dekaf-share-consumer";

    /// <summary>
    /// Client ID.
    /// </summary>
    public string? ClientId
    {
        get; init;
    } = DefaultClientId;

    /// <summary>
    /// Share group ID. Required for share consumers.
    /// </summary>
    public required string GroupId
    {
        get; init;
    }

    /// <summary>
    /// Optional group-level share.auto.offset.reset policy, applied during initialization before joining.
    /// Null preserves the broker configuration, whose default is latest. Supports Earliest, Latest,
    /// and ByDuration. This changes the policy for every member, requires group ALTER_CONFIGS,
    /// and does not rewind an existing delivery window.
    /// </summary>
    public AutoOffsetReset? AutoOffsetReset
    {
        get; init;
    }

    /// <summary>Non-negative lookback used with ByDuration. Otherwise must be null.</summary>
    public TimeSpan? AutoOffsetResetDuration
    {
        get; init;
    }

    /// <summary>
    /// Optional group-level errors.deadletterqueue.topic.name (KIP-1191), applied during initialization
    /// before joining. The broker writes rejected records and records that reach the delivery limit to
    /// this topic. Null preserves the broker configuration, whose default disables the dead-letter queue.
    /// Requires Kafka 4.4+ with share.version=2 and group ALTER_CONFIGS, and affects every member.
    /// The name must be a valid topic name that does not start with "__"; the topic must have
    /// errors.deadletterqueue.group.enable=true.
    /// </summary>
    public string? DeadLetterQueueTopic
    {
        get; init;
    }

    /// <summary>
    /// Optional group-level errors.deadletterqueue.copy.record.enable (KIP-1191), applied during
    /// initialization before joining. True copies the original key and value into the dead-letter
    /// record; false writes a null key and value. Kafka 4.4.0 writes only the context headers either way.
    /// Null preserves the broker configuration, whose default is false.
    /// </summary>
    public bool? DeadLetterQueueCopyRecord
    {
        get; init;
    }

    /// <summary>
    /// The rack ID of the consumer, used for rack-aware assignment.
    /// </summary>
    public string? RackId
    {
        get; init;
    }

    /// <summary>
    /// Minimum number of bytes the broker should accumulate before returning a fetch response.
    /// </summary>
    public int FetchMinBytes
    {
        get; init;
    } = 1;

    /// <summary>
    /// Maximum number of bytes the broker will return in a fetch response.
    /// </summary>
    public int FetchMaxBytes
    {
        get; init;
    } = 52428800; // 50 MiB

    /// <summary>
    /// Maximum number of bytes per partition in a fetch response.
    /// </summary>
    /// <remarks>
    /// This limit applies only to ShareFetch version 0 (Kafka 4.0 early access). It has no effect on
    /// Kafka 4.1 and later, where the request no longer has a per-partition limit.
    /// Use <see cref="FetchMaxBytes"/> to limit the size of the whole fetch response.
    /// </remarks>
    public int MaxPartitionFetchBytes
    {
        get; init;
    } = 1048576; // 1 MiB

    /// <summary>
    /// The most bytes one fetched record batch may decompress to. Default is 100 MiB, as librdkafka.
    /// </summary>
    /// <remarks>
    /// A compressed batch is decompressed whole before its records are read, so a small batch of very
    /// compressible data can need far more memory than it takes on the wire. A poll also stops reading further
    /// batches once it holds this much decompressed data, and the next poll reads on. The records before a batch over
    /// this limit are delivered first; then the poll fails with a <see cref="Dekaf.Errors.ConsumeException"/>
    /// naming the partition and the batch's offsets, and the next polls deliver the records after it. Share
    /// consumers cannot seek: the batch goes back to the broker (released at once, or for
    /// <c>PollBatchesAsync</c> when its acquisition lock expires), which delivers it again and archives it at
    /// the group's delivery count limit. Raise the limit only for producers that legitimately write larger
    /// batches.
    /// </remarks>
    public int MaxDecompressedBatchBytes
    {
        get; init;
    } = RecordBatch.DefaultMaxDecompressedBatchBytes;

    /// <summary>
    /// Maximum time in milliseconds the broker will wait for FetchMinBytes to be satisfied.
    /// </summary>
    public int FetchMaxWaitMs
    {
        get; init;
    } = 200;

    /// <summary>
    /// Maximum number of records returned per poll.
    /// </summary>
    public int MaxPollRecords
    {
        get; init;
    } = 500;

    /// <summary>
    /// Controls whether records are acknowledged implicitly or only through Acknowledge.
    /// Equivalent to Kafka's share.acknowledgement.mode.
    /// </summary>
    public ShareAcknowledgementMode AcknowledgementMode
    {
        get; init;
    } = ShareAcknowledgementMode.Implicit;

    /// <summary>
    /// Callback invoked synchronously after an inline or standalone acknowledgement commit
    /// completes and internal retry/requeue bookkeeping is finished. Results are ordered by
    /// topic using ordinal comparison, then by partition. Callback exceptions are logged and
    /// ignored. The result span is valid only for the callback invocation. The callback must
    /// remain non-blocking and must not re-enter the consumer.
    /// </summary>
    public ShareAcknowledgementCommitCallback? AcknowledgementCommitCallback
    {
        get; init;
    }

    /// <summary>
    /// Controls ShareFetch record acquisition behavior.
    /// Equivalent to Kafka's share.acquire.mode.
    /// </summary>
    public ShareAcquireMode ShareAcquireMode
    {
        get; init;
    } = ShareAcquireMode.BatchOptimized;

    /// <summary>
    /// Session timeout in milliseconds. The coordinator will remove the member if no heartbeat
    /// is received within this interval.
    /// </summary>
    public int SessionTimeoutMs
    {
        get; init;
    } = 45000;

    /// <summary>
    /// Initial heartbeat interval in milliseconds. The broker may adjust this via heartbeat responses.
    /// </summary>
    public int HeartbeatIntervalMs
    {
        get; init;
    } = 3000;

    /// <summary>
    /// Request timeout in milliseconds for protocol requests.
    /// </summary>
    public int RequestTimeoutMs
    {
        get; init;
    } = 30000;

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
    /// </summary>
    public int ReconnectBackoffMs
    {
        get; init;
    } = 50;

    /// <summary>
    /// Maximum delay in milliseconds before reconnecting to a broker after repeated failures.
    /// Equivalent to Kafka's <c>reconnect.backoff.max.ms</c>.
    /// </summary>
    public int ReconnectBackoffMaxMs
    {
        get; init;
    } = 1000;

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
    /// Whether to use TLS for broker connections.
    /// </summary>
    public bool UseTls
    {
        get; init;
    }

    /// <summary>
    /// Custom TLS configuration.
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
    /// SASL username for PLAIN/SCRAM authentication.
    /// </summary>
    public string? SaslUsername
    {
        get; init;
    }

    /// <summary>
    /// SASL password for PLAIN/SCRAM authentication.
    /// </summary>
    public string? SaslPassword
    {
        get; init;
    }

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
    /// GSSAPI (Kerberos) configuration.
    /// </summary>
    public GssapiConfig? GssapiConfig
    {
        get; init;
    }

    /// <summary>
    /// OAuth Bearer configuration.
    /// </summary>
    public OAuthBearerConfig? OAuthBearerConfig
    {
        get; init;
    }

    /// <summary>
    /// Custom OAuth Bearer token provider.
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
    /// TCP socket send buffer size in bytes. 0 uses the system default.
    /// </summary>
    public int SocketSendBufferBytes
    {
        get; init;
    }

    /// <summary>
    /// TCP socket receive buffer size in bytes. 0 uses the system default.
    /// </summary>
    public int SocketReceiveBufferBytes
    {
        get; init;
    }

    /// <summary>
    /// Number of TCP connections per broker. Must be at least 1.
    /// </summary>
    public int ConnectionsPerBroker
    {
        get; init;
    } = 2;

    /// <summary>
    /// Controls how broker hostnames are resolved before connecting.
    /// </summary>
    public ClientDnsLookup ClientDnsLookup
    {
        get; init;
    } = ClientDnsLookup.UseAllDnsIps;

    /// <summary>
    /// Proxy used to reach brokers, or null to connect directly. See <see cref="ProxyConfig"/>.
    /// </summary>
    public ProxyConfig? Proxy
    {
        get; init;
    }

    /// <summary>
    /// Maximum age of cluster metadata in milliseconds before the client refreshes it in the background.
    /// Equivalent to Kafka's <c>metadata.max.age.ms</c>. Must be between 1 and 4294967294 (about 49.7 days);
    /// the .NET Standard 2.0 build allows at most 2147483647 (about 24.8 days).
    /// Default is 900000 (15 minutes).
    /// </summary>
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
    /// Whether new broker connections verify the expected cluster and node identity (KIP-1242).
    /// Default is true; ignored when <see cref="MetadataRecoveryStrategy"/> is
    /// <see cref="MetadataRecoveryStrategy.None"/>.
    /// </summary>
    public bool MetadataClusterCheckEnabled
    {
        get; init;
    } = true;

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
    /// Application-level retry policy for message processing in hosted share consumer services.
    /// The service uses it to decide the delays between retries, unless its constructor received a policy.
    /// The consumer itself does not use it.
    /// </summary>
    public IRetryPolicy? RetryPolicy
    {
        get; init;
    }
}
