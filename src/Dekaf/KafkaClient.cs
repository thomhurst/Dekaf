using System.Net.Security;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Retry;
using Dekaf.Security;
using Dekaf.Security.Sasl;
using Dekaf.Streams;
using Microsoft.Extensions.Logging;

namespace Dekaf;

/// <summary>
/// Root client that owns shared Kafka infrastructure for related producers, consumers, and admin clients.
/// </summary>
public sealed class KafkaClient : IAsyncDisposable
{
    private readonly KafkaClientInfrastructure _infrastructure;
    private int _disposed;

    internal KafkaClient(KafkaClientInfrastructure infrastructure)
    {
        _infrastructure = infrastructure;
    }

    public ProducerBuilder<TKey, TValue> CreateProducer<TKey, TValue>()
    {
        ThrowIfDisposed();
        return new ProducerBuilder<TKey, TValue>(_infrastructure);
    }

    public ConsumerBuilder<TKey, TValue> CreateConsumer<TKey, TValue>()
    {
        ThrowIfDisposed();
        return new ConsumerBuilder<TKey, TValue>(_infrastructure);
    }

    public ConsumerBuilder<TKey, TValue> CreateConsumer<TKey, TValue>(string groupId)
    {
        return CreateConsumer<TKey, TValue>().WithGroupId(groupId);
    }

    public ShareConsumerBuilder<TKey, TValue> CreateShareConsumer<TKey, TValue>()
    {
        ThrowIfDisposed();
        return new ShareConsumerBuilder<TKey, TValue>(_infrastructure);
    }

    public ShareConsumerBuilder<TKey, TValue> CreateShareConsumer<TKey, TValue>(string groupId)
    {
        return CreateShareConsumer<TKey, TValue>().WithGroupId(groupId);
    }

    public AdminClientBuilder CreateAdminClient()
    {
        ThrowIfDisposed();
        return new AdminClientBuilder(_infrastructure);
    }

    /// <summary>
    /// Creates a Kafka Streams group member that uses this client's shared connections and metadata.
    /// </summary>
    public IStreamsGroupMember CreateStreamsGroupMember(StreamsGroupMemberOptions options)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(options);
        return new StreamsGroupMember(
            options,
            _infrastructure.ConnectionPool,
            _infrastructure.MetadataManager,
            _infrastructure.RetryBackoffMs,
            _infrastructure.RetryBackoffMaxMs,
            _infrastructure.LoggerFactory?.CreateLogger<StreamsGroupMember>());
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _infrastructure.DisposeAsync().ConfigureAwait(false);
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KafkaClient));
        }
    }
}

/// <summary>
/// Builder for <see cref="KafkaClient"/>.
/// </summary>
public sealed class KafkaClientBuilder
{
    private IReadOnlyList<string> _bootstrapServers = [];
    private string? _clientId;
    private int _requestTimeoutMs = 30000;
    private int _retryBackoffMs = 100;
    private int _retryBackoffMaxMs = 1000;
    private int _reconnectBackoffMs = 50;
    private int _reconnectBackoffMaxMs = 1000;
    private bool _reconnectBackoffConfigured;
    private bool _reconnectBackoffMaxConfigured;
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
    private int _socketSendBufferBytes;
    private int _socketReceiveBufferBytes;
    private int _connectionsPerBroker = 1;
    private int? _maxInFlightRequestsPerConnection;
    private int _maxConnectionsPerBroker = ConsumerOptions.DefaultMaxConnectionsPerBroker;
    private int _producerMaxConnectionsPerBroker = ProducerOptions.DefaultMaxConnectionsPerBroker;
    private bool _isMaxConnectionsPerBrokerConfigured;
    private int _connectionsMaxIdleMs = ConnectionOptions.DefaultConnectionsMaxIdleMs;
    private TimeSpan _connectionTimeout = ConnectionOptions.DefaultConnectionTimeout;
    private TimeSpan? _connectionTimeoutMax;
    private bool _enableTcpKeepAlive = ConnectionOptions.DefaultEnableTcpKeepAlive;
    private TimeSpan _tcpKeepAliveTime = ConnectionOptions.DefaultTcpKeepAliveTime;
    private TimeSpan _tcpKeepAliveInterval = ConnectionOptions.DefaultTcpKeepAliveInterval;
    private int _tcpKeepAliveRetryCount = ConnectionOptions.DefaultTcpKeepAliveRetryCount;
    private RemoteCertificateValidationCallback? _remoteCertificateValidationCallback;
    private TimeSpan? _metadataMaxAge;
    private MetadataRecoveryStrategy _metadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap;
    private bool _metadataClusterCheckEnabled = true;
    private bool? _allowAutoCreateTopics;
    private bool _enableMetricsPush = true;
    private int _metadataRecoveryRebootstrapTriggerMs = 300000;
    private ClientDnsLookup _clientDnsLookup = ClientDnsLookup.UseAllDnsIps;
    private int _bootstrapResolveTimeoutMs = 120000;
    private ProxyConfig? _proxy;
    private ulong? _memoryBudgetBytes;
    private ILoggerFactory? _loggerFactory;

    public KafkaClientBuilder WithBootstrapServers(string servers)
    {
        _bootstrapServers = servers.Split(',').Select(s => s.Trim()).ToArray();
        return this;
    }

    public KafkaClientBuilder WithBootstrapServers(params string[] servers)
    {
        _bootstrapServers = [.. servers];
        return this;
    }

    public KafkaClientBuilder WithClientId(string clientId)
    {
        _clientId = clientId;
        return this;
    }

    /// <summary>
    /// Sets how long clients sharing this connection wait for a broker to answer one request before failing it.
    /// Equivalent to Kafka's <c>request.timeout.ms</c>. Default is 30 seconds.
    /// </summary>
    /// <param name="timeout">The request timeout. Must be at least one millisecond.</param>
    public KafkaClientBuilder WithRequestTimeout(TimeSpan timeout)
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
    /// Sets the initial delay for retrying failed broker requests for clients sharing this connection.
    /// Equivalent to Kafka's <c>retry.backoff.ms</c>.
    /// </summary>
    public KafkaClientBuilder WithRetryBackoff(TimeSpan backoff)
    {
        if (backoff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(backoff), "Retry backoff cannot be negative");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(backoff.TotalMilliseconds, int.MaxValue, nameof(backoff));
        _retryBackoffMs = (int)backoff.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the maximum delay for retrying repeatedly failed broker requests for shared clients.
    /// Equivalent to Kafka's <c>retry.backoff.max.ms</c>.
    /// </summary>
    public KafkaClientBuilder WithRetryBackoffMax(TimeSpan backoff)
    {
        if (backoff < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(backoff), "Maximum retry backoff cannot be negative");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(backoff.TotalMilliseconds, int.MaxValue, nameof(backoff));
        _retryBackoffMaxMs = (int)backoff.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets the initial delay before reconnecting to a broker after a connection failure.
    /// Equivalent to Kafka's <c>reconnect.backoff.ms</c>. Set to zero to disable the delay.
    /// When the maximum is not configured, it uses this value and disables exponential growth.
    /// </summary>
    /// <param name="backoff">The reconnect backoff. Cannot be negative.</param>
    public KafkaClientBuilder WithReconnectBackoff(TimeSpan backoff)
    {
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
    public KafkaClientBuilder WithReconnectBackoffMax(TimeSpan backoff)
    {
        _reconnectBackoffMaxMs = ReconnectBackoffValidation.ToMilliseconds(
            backoff,
            nameof(backoff),
            "Maximum reconnect backoff cannot be negative");
        _reconnectBackoffMaxConfigured = true;
        return this;
    }

    public KafkaClientBuilder UseTls()
    {
        _useTls = true;
        return this;
    }

    public KafkaClientBuilder UseTls(TlsConfig config)
    {
        _useTls = true;
        _tlsConfig = config;
        return this;
    }

    /// <summary>
    /// Sets the maximum time allowed for socket connection setup, including TLS/SASL handshakes.
    /// Equivalent to Kafka's <c>socket.connection.setup.timeout.ms</c>.
    /// </summary>
    /// <param name="timeout">The connection setup timeout. Must be positive.</param>
    public KafkaClientBuilder WithConnectionTimeout(TimeSpan timeout)
    {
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
    public KafkaClientBuilder WithConnectionTimeoutMax(TimeSpan timeout)
    {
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
    public KafkaClientBuilder WithTcpKeepAlive(bool enabled = true)
    {
        _enableTcpKeepAlive = enabled;
        return this;
    }

    /// <summary>
    /// Configures TCP keepalive probe timing on broker sockets and enables TCP keepalive.
    /// Unsupported platforms ignore individual probe options.
    /// </summary>
    public KafkaClientBuilder WithTcpKeepAlive(
        TimeSpan time,
        TimeSpan interval,
        int retryCount = ConnectionOptions.DefaultTcpKeepAliveRetryCount)
    {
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
    public KafkaClientBuilder WithRemoteCertificateValidationCallback(RemoteCertificateValidationCallback callback)
    {
        _useTls = true;
        _remoteCertificateValidationCallback = callback ?? throw new ArgumentNullException(nameof(callback));
        return this;
    }

    public KafkaClientBuilder WithSaslPlain(string username, string password)
    {
        _saslMechanism = SaslMechanism.Plain;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public KafkaClientBuilder WithSaslPlain(
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider)
    {
        _saslMechanism = SaslMechanism.Plain;
        _saslCredentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _saslUsername = null;
        _saslPassword = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public KafkaClientBuilder WithSaslScramSha256(string username, string password)
    {
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>Sets the maximum server-requested SCRAM PBKDF2 iteration count.</summary>
    /// <param name="maxIterations">Positive limit; the default is 1,000,000.</param>
    public KafkaClientBuilder WithSaslScramMaxIterations(int maxIterations)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIterations, 1);
        _saslScramMaxIterations = maxIterations;
        return this;
    }

    public KafkaClientBuilder WithSaslScramSha256(
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider)
    {
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslCredentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _saslUsername = null;
        _saslPassword = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public KafkaClientBuilder WithSaslScramSha512(string username, string password)
    {
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public KafkaClientBuilder WithSaslScramSha512(
        Func<CancellationToken, ValueTask<SaslCredentials>> credentialProvider)
    {
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslCredentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
        _saslUsername = null;
        _saslPassword = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public KafkaClientBuilder WithSaslScramSha256DelegationToken(string tokenId, string tokenHmac)
    {
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslUsername = tokenId;
        _saslPassword = tokenHmac;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = true;
        return this;
    }

    public KafkaClientBuilder WithSaslScramSha512DelegationToken(string tokenId, string tokenHmac)
    {
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslUsername = tokenId;
        _saslPassword = tokenHmac;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = true;
        return this;
    }

    public KafkaClientBuilder WithGssapi(GssapiConfig config)
    {
        _saslMechanism = SaslMechanism.Gssapi;
        _gssapiConfig = config ?? throw new ArgumentNullException(nameof(config));
        _saslScramTokenAuth = false;
        return this;
    }

    public KafkaClientBuilder WithOAuthBearer(OAuthBearerConfig config)
    {
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = config ?? throw new ArgumentNullException(nameof(config));
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public KafkaClientBuilder WithOAuthBearerJwtBearer(OAuthBearerJwtBearerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var oauthConfig = options.ToOAuthBearerConfig();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = oauthConfig;
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public KafkaClientBuilder WithOAuthBearerJwtBearer(Action<OAuthBearerJwtBearerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerJwtBearerOptions();
        configure(options);
        return WithOAuthBearerJwtBearer(options);
    }

    public KafkaClientBuilder WithOAuthBearerClientAssertion(OAuthBearerClientAssertionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var oauthConfig = options.ToOAuthBearerConfig();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = oauthConfig;
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public KafkaClientBuilder WithOAuthBearerClientAssertion(Action<OAuthBearerClientAssertionOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerClientAssertionOptions();
        configure(options);
        return WithOAuthBearerClientAssertion(options);
    }

    public KafkaClientBuilder WithOAuthBearerAzureImds(OAuthBearerAzureImdsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = options.ToOAuthBearerConfig();
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public KafkaClientBuilder WithOAuthBearerAzureImds(Action<OAuthBearerAzureImdsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerAzureImdsOptions { Resource = string.Empty };
        configure(options);
        return WithOAuthBearerAzureImds(options);
    }

    public KafkaClientBuilder WithOAuthBearer(Func<CancellationToken, ValueTask<OAuthBearerToken>> tokenProvider)
    {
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
    public KafkaClientBuilder WithAwsMskIam(AwsMskIamConfig? config = null)
    {
        _saslMechanism = SaslMechanism.AwsMskIam;
        _awsMskIamConfig = config ?? new AwsMskIamConfig();
        _saslScramTokenAuth = false;
        return this;
    }

    public KafkaClientBuilder WithSocketSendBufferBytes(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        _socketSendBufferBytes = bytes;
        return this;
    }

    public KafkaClientBuilder WithSocketReceiveBufferBytes(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        _socketReceiveBufferBytes = bytes;
        return this;
    }

    public KafkaClientBuilder WithConnectionsPerBroker(int connectionsPerBroker)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(connectionsPerBroker, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(connectionsPerBroker, 32);
        _connectionsPerBroker = connectionsPerBroker;
        if (!_isMaxConnectionsPerBrokerConfigured)
        {
            _maxConnectionsPerBroker = Math.Max(_maxConnectionsPerBroker, connectionsPerBroker);
            _producerMaxConnectionsPerBroker = Math.Max(_producerMaxConnectionsPerBroker, connectionsPerBroker);
        }

        return this;
    }

    /// <summary>
    /// Sets the maximum number of in-flight requests per connection for each producer created by this client.
    /// Also sizes the shared connection pools. Idempotent producers cap this value at 5.
    /// </summary>
    /// <param name="maxInFlightRequestsPerConnection">The limit, from 1 to 1,000,000.</param>
    /// <remarks>
    /// When unset, producers default to 5 with idempotence enabled and 100 with idempotence disabled;
    /// shared connection pools are sized for 5. With idempotence disabled, use 1 to preserve
    /// per-partition ordering across retries. This is a per-producer limit, not an aggregate
    /// limit across producers sharing a connection.
    /// </remarks>
    public KafkaClientBuilder WithMaxInFlightRequestsPerConnection(int maxInFlightRequestsPerConnection)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInFlightRequestsPerConnection, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxInFlightRequestsPerConnection, 1000000);
        _maxInFlightRequestsPerConnection = maxInFlightRequestsPerConnection;
        return this;
    }

    public KafkaClientBuilder WithMaxConnectionsPerBroker(int maxConnectionsPerBroker)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConnectionsPerBroker, 1);
        _maxConnectionsPerBroker = maxConnectionsPerBroker;
        _producerMaxConnectionsPerBroker = maxConnectionsPerBroker;
        _isMaxConnectionsPerBrokerConfigured = true;
        return this;
    }

    /// <summary>
    /// Sets the maximum idle time before unused broker connections are closed.
    /// Equivalent to Kafka's <c>connections.max.idle.ms</c>. Use <see cref="Timeout.InfiniteTimeSpan"/> to disable.
    /// </summary>
    /// <param name="idle">The maximum idle time. Must be non-negative, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    public KafkaClientBuilder WithConnectionsMaxIdle(TimeSpan idle)
    {
        _connectionsMaxIdleMs = ConnectionOptions.ToConnectionsMaxIdleMs(idle, nameof(idle));
        return this;
    }

    /// <summary>
    /// Sets the maximum age of metadata before it is refreshed, for all clients sharing this connection.
    /// This controls how frequently the client refreshes its view of the cluster topology.
    /// Equivalent to Kafka's <c>metadata.max.age.ms</c> configuration.
    /// Default is 15 minutes.
    /// </summary>
    /// <param name="interval">
    /// The maximum age of metadata. Must be at least one millisecond and at most 4,294,967,294 milliseconds
    /// (about 49.7 days). The .NET Standard 2.0 build allows at most 2,147,483,647 milliseconds (about 24.8 days).
    /// </param>
    /// <returns>The builder instance for method chaining.</returns>
    public KafkaClientBuilder WithMetadataMaxAge(TimeSpan interval)
    {
        _metadataMaxAge = ConnectionOptionValidation.ValidateMetadataMaxAge(interval, nameof(interval));
        return this;
    }

    public KafkaClientBuilder WithMetadataRecoveryStrategy(MetadataRecoveryStrategy strategy)
    {
        _metadataRecoveryStrategy = strategy;
        return this;
    }

    /// <summary>
    /// Controls KIP-1242 cluster and broker identity checks on new connections.
    /// </summary>
    public KafkaClientBuilder WithMetadataClusterCheck(bool enabled = true)
    {
        _metadataClusterCheckEnabled = enabled;
        return this;
    }

    /// <summary>
    /// Controls whether topic metadata lookups ask the broker to auto-create missing topics.
    /// Producers default to true. Consumers and admin topic descriptions default to false.
    /// The broker creates a topic only when its <c>auto.create.topics.enable</c> is also true.
    /// </summary>
    public KafkaClientBuilder WithAllowAutoCreateTopics(bool allow = true)
    {
        _allowAutoCreateTopics = allow;
        return this;
    }

    /// <summary>
    /// Sets the default for whether this client's producers, consumers and admin clients push their
    /// metrics to the cluster through KIP-714 client telemetry (Java's <c>enable.metrics.push</c>).
    /// Default is true. Each child builder can override it with its own <c>WithMetricsPush</c>.
    /// </summary>
    public KafkaClientBuilder WithMetricsPush(bool enabled = true)
    {
        _enableMetricsPush = enabled;
        return this;
    }

    public KafkaClientBuilder WithMetadataRecoveryRebootstrapTrigger(TimeSpan trigger)
    {
        _metadataRecoveryRebootstrapTriggerMs = ConnectionOptionValidation.ToNonNegativeMilliseconds(
            trigger,
            nameof(trigger),
            "Metadata recovery rebootstrap trigger cannot be negative");
        return this;
    }

    /// <summary>
    /// Sets how broker DNS names are resolved before connecting.
    /// </summary>
    public KafkaClientBuilder WithClientDnsLookup(ClientDnsLookup lookup)
    {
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
    public KafkaClientBuilder WithProxy(ProxyConfig proxy)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        _proxy = proxy;
        return this;
    }

    /// <summary>
    /// Sets the KIP-909 deadline for resolving an initial bootstrap server DNS name.
    /// </summary>
    public KafkaClientBuilder WithBootstrapResolveTimeout(TimeSpan timeout)
    {
        _bootstrapResolveTimeoutMs = ConnectionOptionValidation.ToNonNegativeMilliseconds(
            timeout,
            nameof(timeout),
            "Bootstrap resolution timeout cannot be negative");
        return this;
    }

    /// <summary>
    /// Sets the memory budget shared by the producers and consumers created from this root client.
    /// </summary>
    /// <param name="bytes">The budget in bytes. Must be greater than zero.</param>
    /// <remarks>
    /// Each root client has its own budget, which defaults to 40% of available system memory
    /// (respecting container cgroup limits). <c>DekafMemoryBudget.SetBudget</c> does not change it. If
    /// an application has several root clients, call this method on each one. See
    /// <see cref="ProducerOptions.BufferMemory"/> and <see cref="ConsumerOptions.QueuedMaxMessagesKbytes"/>
    /// for how producers and consumers share the budget.
    /// </remarks>
    public KafkaClientBuilder WithMemoryBudget(ulong bytes)
    {
        ArgumentOutOfRangeException.ThrowIfZero(bytes);
        _memoryBudgetBytes = bytes;
        return this;
    }

    public KafkaClientBuilder WithLoggerFactory(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
        return this;
    }

    public KafkaClient Build()
    {
        if (_bootstrapServers.Count == 0)
        {
            throw new InvalidOperationException("Bootstrap servers must be specified. Call WithBootstrapServers() before Build().");
        }

        if (_maxConnectionsPerBroker < _connectionsPerBroker)
        {
            throw new InvalidOperationException(
                $"MaxConnectionsPerBroker ({_maxConnectionsPerBroker}) must be >= ConnectionsPerBroker ({_connectionsPerBroker}).");
        }

        int reconnectBackoffMaxMs = ReconnectBackoffValidation.ResolveMaximumMilliseconds(
            _reconnectBackoffMs,
            _reconnectBackoffMaxMs,
            _reconnectBackoffConfigured,
            _reconnectBackoffMaxConfigured);
        ExponentialRetryBackoff.Validate(_retryBackoffMs, _retryBackoffMaxMs);

        GssapiConfig.ValidateForBuild(_saslMechanism, _gssapiConfig);

        var options = new KafkaClientOptions
        {
            BootstrapServers = _bootstrapServers,
            ClientId = _clientId,
            RequestTimeoutMs = _requestTimeoutMs,
            RetryBackoffMs = _retryBackoffMs,
            RetryBackoffMaxMs = _retryBackoffMaxMs,
            ReconnectBackoffMs = _reconnectBackoffMs,
            ReconnectBackoffMaxMs = reconnectBackoffMaxMs,
            UseTls = _useTls,
            TlsConfig = _tlsConfig,
            RemoteCertificateValidationCallback = _remoteCertificateValidationCallback,
            ConnectionTimeout = _connectionTimeout,
            ConnectionTimeoutMax = _connectionTimeoutMax ?? _connectionTimeout,
            EnableTcpKeepAlive = _enableTcpKeepAlive,
            TcpKeepAliveTime = _tcpKeepAliveTime,
            TcpKeepAliveInterval = _tcpKeepAliveInterval,
            TcpKeepAliveRetryCount = _tcpKeepAliveRetryCount,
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
            MaxInFlightRequestsPerConnection = _maxInFlightRequestsPerConnection,
            MaxConnectionsPerBroker = _maxConnectionsPerBroker,
            ProducerMaxConnectionsPerBroker = _producerMaxConnectionsPerBroker,
            ConnectionsMaxIdleMs = _connectionsMaxIdleMs,
            MetadataMaxAge = _metadataMaxAge,
            MetadataRecoveryStrategy = _metadataRecoveryStrategy,
            MetadataClusterCheckEnabled = _metadataClusterCheckEnabled,
            AllowAutoCreateTopics = _allowAutoCreateTopics,
            EnableMetricsPush = _enableMetricsPush,
            MetadataRecoveryRebootstrapTriggerMs = _metadataRecoveryRebootstrapTriggerMs,
            ClientDnsLookup = _clientDnsLookup,
            Proxy = _proxy,
            BootstrapResolveTimeoutMs = _bootstrapResolveTimeoutMs,
            MemoryBudgetBytes = _memoryBudgetBytes,
            LoggerFactory = _loggerFactory
        };

        return new KafkaClient(KafkaClientInfrastructure.Create(options));
    }
}

internal sealed class KafkaClientOptions
{
    private TimeSpan? _connectionTimeoutMax;
    public required IReadOnlyList<string> BootstrapServers
    {
        get; init;
    }
    public string? ClientId
    {
        get; init;
    }
    public int RequestTimeoutMs
    {
        get; init;
    }
    public int RetryBackoffMs
    {
        get; init;
    }
    public int RetryBackoffMaxMs
    {
        get; init;
    }
    public int ReconnectBackoffMs
    {
        get; init;
    }
    public int ReconnectBackoffMaxMs
    {
        get; init;
    }
    public bool UseTls
    {
        get; init;
    }
    public TlsConfig? TlsConfig
    {
        get; init;
    }
    public RemoteCertificateValidationCallback? RemoteCertificateValidationCallback
    {
        get; init;
    }
    public TimeSpan ConnectionTimeout
    {
        get; init;
    } = ConnectionOptions.DefaultConnectionTimeout;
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

    public bool EnableTcpKeepAlive
    {
        get; init;
    } = ConnectionOptions.DefaultEnableTcpKeepAlive;
    public TimeSpan TcpKeepAliveTime
    {
        get; init;
    } = ConnectionOptions.DefaultTcpKeepAliveTime;
    public TimeSpan TcpKeepAliveInterval
    {
        get; init;
    } = ConnectionOptions.DefaultTcpKeepAliveInterval;
    public int TcpKeepAliveRetryCount
    {
        get; init;
    } = ConnectionOptions.DefaultTcpKeepAliveRetryCount;
    public SaslMechanism SaslMechanism
    {
        get; init;
    }
    public string? SaslUsername
    {
        get; init;
    }
    public string? SaslPassword
    {
        get; init;
    }
    public Func<CancellationToken, ValueTask<SaslCredentials>>? SaslCredentialProvider
    {
        get; init;
    }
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
    public GssapiConfig? GssapiConfig
    {
        get; init;
    }
    public OAuthBearerConfig? OAuthBearerConfig
    {
        get; init;
    }
    public Func<CancellationToken, ValueTask<OAuthBearerToken>>? OAuthBearerTokenProvider
    {
        get; init;
    }
    public AwsMskIamConfig? AwsMskIamConfig
    {
        get; init;
    }
    public int SocketSendBufferBytes
    {
        get; init;
    }
    public int SocketReceiveBufferBytes
    {
        get; init;
    }
    public int ConnectionsPerBroker
    {
        get; init;
    }
    public int? MaxInFlightRequestsPerConnection
    {
        get; init;
    }
    public int MaxConnectionsPerBroker
    {
        get; init;
    }
    public int ProducerMaxConnectionsPerBroker
    {
        get; init;
    }
    public int ConnectionsMaxIdleMs
    {
        get; init;
    }
    public TimeSpan? MetadataMaxAge
    {
        get; init;
    }
    public MetadataRecoveryStrategy MetadataRecoveryStrategy
    {
        get; init;
    }
    public bool MetadataClusterCheckEnabled
    {
        get; init;
    } = true;
    public bool? AllowAutoCreateTopics
    {
        get; init;
    }
    public bool EnableMetricsPush
    {
        get; init;
    } = true;
    public int MetadataRecoveryRebootstrapTriggerMs
    {
        get; init;
    }
    public ClientDnsLookup ClientDnsLookup
    {
        get; init;
    }
    public ProxyConfig? Proxy
    {
        get; init;
    }
    public int BootstrapResolveTimeoutMs
    {
        get; init;
    } = 120000;
    public ulong? MemoryBudgetBytes
    {
        get; init;
    }
    public ILoggerFactory? LoggerFactory
    {
        get; init;
    }
}

internal sealed class KafkaClientInfrastructure : IAsyncDisposable
{
    private const int SharedResponseBufferFetchMaxBytes = 200 * 1024 * 1024;

    private int _disposed;

    private KafkaClientInfrastructure(
        IReadOnlyList<string> bootstrapServers,
        ConnectionPool connectionPool,
        ConnectionPool consumerConnectionPool,
        MetadataManager metadataManager,
        IDekafMemoryBudget memoryBudget,
        ILoggerFactory? loggerFactory,
        int connectionsPerBroker,
        int? maxInFlightRequestsPerConnection,
        int maxConnectionsPerBroker,
        int producerMaxConnectionsPerBroker,
        int requestTimeoutMs,
        int retryBackoffMs,
        int retryBackoffMaxMs,
        int bootstrapResolveTimeoutMs,
        SaslMechanism saslMechanism,
        bool usesDynamicSaslCredentials,
        bool enableMetricsPush)
    {
        BootstrapServers = bootstrapServers;
        ConnectionPool = connectionPool;
        ConsumerConnectionPool = consumerConnectionPool;
        MetadataManager = metadataManager;
        MemoryBudget = memoryBudget;
        LoggerFactory = loggerFactory;
        ConnectionsPerBroker = connectionsPerBroker;
        MaxInFlightRequestsPerConnection = maxInFlightRequestsPerConnection;
        MaxConnectionsPerBroker = maxConnectionsPerBroker;
        ProducerMaxConnectionsPerBroker = producerMaxConnectionsPerBroker;
        RequestTimeoutMs = requestTimeoutMs;
        RetryBackoffMs = retryBackoffMs;
        RetryBackoffMaxMs = retryBackoffMaxMs;
        BootstrapResolveTimeoutMs = bootstrapResolveTimeoutMs;
        SaslMechanism = saslMechanism;
        UsesDynamicSaslCredentials = usesDynamicSaslCredentials;
        EnableMetricsPush = enableMetricsPush;
    }

    public IReadOnlyList<string> BootstrapServers
    {
        get;
    }
    public ConnectionPool ConnectionPool
    {
        get;
    }
    public ConnectionPool ConsumerConnectionPool
    {
        get;
    }
    public MetadataManager MetadataManager
    {
        get;
    }
    public IDekafMemoryBudget MemoryBudget
    {
        get;
    }
    public ILoggerFactory? LoggerFactory
    {
        get;
    }
    public int ConnectionsPerBroker
    {
        get;
    }
    public int? MaxInFlightRequestsPerConnection
    {
        get;
    }
    public int MaxConnectionsPerBroker
    {
        get;
    }
    public int ProducerMaxConnectionsPerBroker
    {
        get;
    }
    public int RequestTimeoutMs
    {
        get;
    }
    public int RetryBackoffMs
    {
        get;
    }
    public int RetryBackoffMaxMs
    {
        get;
    }
    public int BootstrapResolveTimeoutMs
    {
        get;
    }
    public SaslMechanism SaslMechanism
    {
        get;
    }
    public bool UsesDynamicSaslCredentials
    {
        get;
    }
    public bool EnableMetricsPush
    {
        get;
    }

    public static KafkaClientInfrastructure Create(KafkaClientOptions options)
    {
        PoolSizing.SharedPoolSizes poolSizes = PoolSizing.ForSharedPools(
            brokerCount: options.BootstrapServers.Count,
            connectionsPerBroker: options.ConnectionsPerBroker,
            maxInFlightRequestsPerConnection: options.MaxInFlightRequestsPerConnection ?? 5,
            batchSize: 1048576,
            maxConnectionsPerBroker: options.MaxConnectionsPerBroker);

        ConnectionOptions connectionOptions = CreateConnectionOptions(options);
        var connectionPool = new ConnectionPool(
            options.ClientId,
            connectionOptions,
            options.LoggerFactory,
            options.ConnectionsPerBroker,
            ResponseBufferPool.Create(SharedResponseBufferFetchMaxBytes),
            pipeMemoryBucketCapacity: poolSizes.PipeMemoryArraysPerBucket);
        var consumerConnectionPool = new ConnectionPool(
            options.ClientId,
            connectionOptions,
            options.LoggerFactory,
            options.ConnectionsPerBroker,
            ResponseBufferPool.Create(SharedResponseBufferFetchMaxBytes),
            pipeMemoryBucketCapacity: poolSizes.PipeMemoryArraysPerBucket,
            responseMemoryAdmissionsEnabled: true);

        var metadataOptions = new MetadataOptions
        {
            MetadataRefreshInterval = options.MetadataMaxAge ?? TimeSpan.FromMinutes(15),
            MetadataRecoveryStrategy = options.MetadataRecoveryStrategy,
            MetadataClusterCheckEnabled = options.MetadataClusterCheckEnabled,
            ConfiguredAllowAutoTopicCreation = options.AllowAutoCreateTopics,
            MetadataRecoveryRebootstrapTriggerMs = options.MetadataRecoveryRebootstrapTriggerMs,
            ClientDnsLookup = options.ClientDnsLookup,
            ResolveDnsThroughProxy = options.Proxy is not null,
            BootstrapResolveTimeoutMs = options.BootstrapResolveTimeoutMs,
            RetryBackoffMs = options.RetryBackoffMs,
            RetryBackoffMaxMs = options.RetryBackoffMaxMs
        };

        var metadataManager = new MetadataManager(
            connectionPool,
            options.BootstrapServers,
            options: metadataOptions,
            logger: options.LoggerFactory?.CreateLogger<MetadataManager>())
        {
            SharedTopics = new SharedTopicInterests()
        };
        metadataManager.SetAdditionalBrokerRegistrationTarget(consumerConnectionPool);

        return new KafkaClientInfrastructure(
            options.BootstrapServers,
            connectionPool,
            consumerConnectionPool,
            metadataManager,
            new ClientMemoryBudget(options.MemoryBudgetBytes),
            options.LoggerFactory,
            options.ConnectionsPerBroker,
            options.MaxInFlightRequestsPerConnection,
            options.MaxConnectionsPerBroker,
            options.ProducerMaxConnectionsPerBroker,
            options.RequestTimeoutMs,
            options.RetryBackoffMs,
            options.RetryBackoffMaxMs,
            options.BootstrapResolveTimeoutMs,
            options.SaslMechanism,
            options.SaslCredentialProvider is not null,
            options.EnableMetricsPush);
    }

    private static ConnectionOptions CreateConnectionOptions(KafkaClientOptions options)
    {
        return new()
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
            ReconnectBackoffMax = TimeSpan.FromMilliseconds(options.ReconnectBackoffMaxMs),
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
            MaxInFlightRequestsPerConnection = options.MaxInFlightRequestsPerConnection ?? 5,
            ClientDnsLookup = options.ClientDnsLookup,
            Proxy = options.Proxy
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await MetadataManager.DisposeAsync().ConfigureAwait(false);
        await ConsumerConnectionPool.DisposeAsync().ConfigureAwait(false);
        await ConnectionPool.DisposeAsync().ConfigureAwait(false);
    }
}
