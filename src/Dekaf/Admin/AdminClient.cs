using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.CompilerServices;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Internal;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Retry;
using Dekaf.Protocol.Messages;
using Dekaf.Security;
using Dekaf.Security.Sasl;
using Dekaf.Telemetry;
using Microsoft.Extensions.Logging;

namespace Dekaf.Admin;

/// <summary>
/// Kafka administrative client implementation.
/// </summary>
public sealed partial class AdminClient :
    IAdminClient,
    IReplicaLogDirAdminClient,
    INodeFeatureAdminClient,
    ITopicIdAdminClient,
    ITopicDescriptionAdminClient,
    IAdminClientConfigurationInfo,
    ITopicReadinessAdminClient,
    IStreamsGroupManagementAdminClient,
    IStreamsGroupDescriptionAdminClient,
    ITransactionRemediationAdminClient,
    IShareGroupDeletionAdminClient,
    IPartitionExpansionAdminClient,
    IControllerRegistrationAdminClient,
    IKafkaClientInstanceIdentity,
    IKafkaClientStatusProvider
{
    private const string MetadataQuorumTopic = "__cluster_metadata";
    private const int MetadataQuorumPartition = 0;

    private readonly AdminClientOptions _options;
    private readonly IConnectionPool _connectionPool;
    private readonly MetadataManager _metadataManager;
    private readonly ControllerMetadataManager? _controllerMetadataManager;
    private readonly ClientTelemetryMetricCollector _telemetryMetricCollector;
    private readonly ClientTelemetryManager _telemetryManager;
    private readonly ILogger<AdminClient>? _logger;
    private readonly bool _ownsResources;
    private int _telemetryStartAttempted;
    private int _disposed;
    private Func<bool>? _isDisposed;

    public AdminClient(AdminClientOptions options, ILoggerFactory? loggerFactory = null, MetadataOptions? metadataOptions = null)
    {
        ValidateBootstrapOptions(options);
        ExponentialRetryBackoff.Validate(options.RetryBackoffMs, options.RetryBackoffMaxMs);
        TimeSpan metadataMaxAge = ConnectionOptionValidation.MetadataMaxAgeFromMilliseconds(
            options.MetadataMaxAgeMs,
            nameof(options.MetadataMaxAgeMs));
        metadataOptions?.ValidateRefreshInterval();
        int reconnectBackoffMaxMs = ReconnectBackoffValidation.ResolveMaximumMilliseconds(
            options.ReconnectBackoffMs,
            options.ReconnectBackoffMaxMs,
            options.IsReconnectBackoffMsConfigured,
            options.IsReconnectBackoffMaxMsConfigured);
        _options = options;
        _logger = loggerFactory?.CreateLogger<AdminClient>();
        _ownsResources = true;
        _telemetryMetricCollector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Admin);
        _telemetryMetricCollector.RegisterMetricsForSubscription(options.ApplicationMetrics);

        _connectionPool = new ConnectionPool(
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
                OAuthBearerToken = options.OAuthBearerToken,
                ClientDnsLookup = options.ClientDnsLookup,
                Proxy = options.Proxy,
                AwsMskIamConfig = options.AwsMskIamConfig
            },
            loggerFactory);
        AttachClientStateListener(options, _connectionPool);

        metadataOptions ??= new MetadataOptions
        {
            MetadataRefreshInterval = metadataMaxAge,
            MetadataRecoveryStrategy = options.MetadataRecoveryStrategy,
            MetadataClusterCheckEnabled = options.MetadataClusterCheckEnabled,
            RetryBackoffMs = options.RetryBackoffMs,
            RetryBackoffMaxMs = options.RetryBackoffMaxMs,
            MetadataRecoveryRebootstrapTriggerMs = options.MetadataRecoveryRebootstrapTriggerMs,
            ClientDnsLookup = options.ClientDnsLookup,
            ResolveDnsThroughProxy = options.Proxy is not null,
            BootstrapResolveTimeoutMs = options.BootstrapResolveTimeoutMs
        };
        metadataOptions = metadataOptions.WithProxyDnsResolution(options.Proxy is not null);
        _metadataManager = new MetadataManager(
            _connectionPool,
            options.BootstrapServers,
            options: metadataOptions,
            logger: loggerFactory?.CreateLogger<MetadataManager>())
        {
            RefreshBrokersOnly = true
        };
        if (options.BootstrapControllers.Count > 0)
        {
            _controllerMetadataManager = new ControllerMetadataManager(
                _connectionPool,
                _metadataManager,
                options.BootstrapControllers,
                metadataOptions);
        }

        _telemetryManager = new ClientTelemetryManager(
            _connectionPool,
            _metadataManager,
            loggerFactory?.CreateLogger<ClientTelemetryManager>(),
            _telemetryMetricCollector,
            enabled: options.EnableMetricsPush);
        _ownsResources = true;
    }

    internal AdminClient(
        AdminClientOptions options,
        IConnectionPool connectionPool,
        MetadataManager metadataManager,
        ILoggerFactory? loggerFactory = null,
        bool ownsResources = false,
        MetadataOptions? metadataOptions = null)
    {
        ValidateBootstrapOptions(options);
        ExponentialRetryBackoff.Validate(options.RetryBackoffMs, options.RetryBackoffMaxMs);
        _options = options;
        _logger = loggerFactory?.CreateLogger<AdminClient>();
        _connectionPool = connectionPool;
        _metadataManager = metadataManager;
        if (options.BootstrapControllers.Count > 0)
        {
            if (!ownsResources)
            {
                throw new InvalidOperationException(
                    "Controller bootstrap endpoints require an independently owned AdminClient connection pool.");
            }

            metadataOptions ??= new MetadataOptions
            {
                RetryBackoffMs = options.RetryBackoffMs,
                RetryBackoffMaxMs = options.RetryBackoffMaxMs
            };
            _controllerMetadataManager = new ControllerMetadataManager(
                _connectionPool,
                _metadataManager,
                options.BootstrapControllers,
                metadataOptions);
        }

        _telemetryMetricCollector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Admin);
        _telemetryMetricCollector.RegisterMetricsForSubscription(options.ApplicationMetrics);
        _telemetryManager = new ClientTelemetryManager(
            _connectionPool,
            _metadataManager,
            loggerFactory?.CreateLogger<ClientTelemetryManager>(),
            _telemetryMetricCollector,
            enabled: options.EnableMetricsPush);
        _ownsResources = ownsResources;
        if (ownsResources)
        {
            AttachClientStateListener(options, connectionPool);
        }
    }

    // Admin clients report connectivity only: none of their errors is fatal.
    private static void AttachClientStateListener(AdminClientOptions options, IConnectionPool connectionPool)
    {
        if (options.ClientStateListener is { } listener && connectionPool is ConnectionPool ownedPool)
        {
            ownedPool.AttachClientStateListener(listener);
        }
    }

    IReadOnlyList<string> IAdminClientConfigurationInfo.BootstrapServers => _options.BootstrapServers;

    IReadOnlyList<string> IAdminClientConfigurationInfo.BootstrapControllers => _options.BootstrapControllers;

    // An admin client from a shared KafkaClient sends the root client's id on the shared connections.
    string? IAdminClientConfigurationInfo.ClientId => _connectionPool is ConnectionPool pool ? pool.ClientId : _options.ClientId;

    private bool AllowAutoTopicCreation => _metadataManager.Options.ConfiguredAllowAutoTopicCreation ?? false;

    bool IAdminClientConfigurationInfo.AllowAutoTopicCreation => AllowAutoTopicCreation;

    public ClusterMetadata Metadata => _metadataManager.Metadata;

    /// <inheritdoc />
    public string? ClusterId => _controllerMetadataManager is { } controllerMetadataManager
        ? controllerMetadataManager.Snapshot.ClusterId
        : _metadataManager.ClusterId;

    /// <inheritdoc />
    public Guid? ClientInstanceId => _telemetryManager.ClientInstanceId;

    /// <inheritdoc />
    public KafkaClientStatus GetStatus()
    {
        bool stopped = Volatile.Read(ref _disposed) != 0;
        if (_controllerMetadataManager is not { } controllerMetadataManager)
        {
            return KafkaClientStatusFactory.Capture(
                KafkaClientRole.Admin,
                _connectionPool,
                _metadataManager,
                stopped,
                clientInstanceId: ClientInstanceId);
        }

        ControllerMetadataSnapshot snapshot = controllerMetadataManager.Snapshot;
        IReadOnlyList<BrokerConnectionStatus> brokers = Array.Empty<BrokerConnectionStatus>();
        if (_connectionPool is IConnectionPoolStatusSource statusSource)
        {
            var endpoints = new ConnectionStatusEndpoint[snapshot.Controllers.Count];
            int index = 0;
            foreach (ControllerEndpoint endpoint in snapshot.Controllers.Values)
            {
                snapshot.DiscoveryConnections.TryGetValue(endpoint.NodeId, out ConnectionStatusEndpointAlias[]? aliases);
                endpoints[index++] = new ConnectionStatusEndpoint(
                    endpoint.NodeId,
                    endpoint.Host,
                    endpoint.Port,
                    aliases);
            }

            brokers = statusSource.GetEndpointConnectionStatus(endpoints);
        }

        return KafkaClientStatusFactory.Capture(
            KafkaClientRole.Admin,
            _connectionPool,
            snapshot.ClusterId,
            snapshot.LastRefreshed,
            stopped,
            clientInstanceId: ClientInstanceId,
            brokers: brokers);
    }

    private static void ValidateBootstrapOptions(AdminClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.BootstrapServers.Count == 0 && options.BootstrapControllers.Count == 0)
        {
            throw new ArgumentException(
                "Bootstrap servers or controllers must be specified.",
                nameof(options));
        }

        if (options.BootstrapServers.Count > 0 && options.BootstrapControllers.Count > 0)
        {
            throw new ArgumentException(
                "Bootstrap servers and bootstrap controllers are mutually exclusive.",
                nameof(options));
        }
    }

    /// <inheritdoc />
    public void RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(AdminClient));
        }

        _telemetryMetricCollector.RegisterMetricForSubscription(metric);
    }

    /// <inheritdoc />
    public void UnregisterMetricFromSubscription(string name)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(AdminClient));
        }

        _telemetryMetricCollector.UnregisterMetricFromSubscription(name);
    }

    public async ValueTask<IReadOnlyList<ClientMetricsResourceListing>> ListClientMetricsResourcesAsync(
        ListClientMetricsResourcesOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return await WithRetryAsync<IReadOnlyList<ClientMetricsResourceListing>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease connectionLease = await LeaseAnyBrokerConnectionAsync(attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;
            if (!_metadataManager.HasApiKey(connection, Protocol.ApiKey.ListClientMetricsResources))
            {
                throw new Errors.BrokerVersionException($"Broker {connection.BrokerId} does not support ListClientMetricsResources (API key 74).");
            }

            var request = new ListClientMetricsResourcesRequest();

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.ListClientMetricsResources,
                ListClientMetricsResourcesRequest.LowestSupportedVersion,
                ListClientMetricsResourcesRequest.HighestSupportedVersion);

            ListClientMetricsResourcesResponse response = await connection.SendAsync<ListClientMetricsResourcesRequest, ListClientMetricsResourcesResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw KafkaException.FromErrorCode(response.ErrorCode,
                    $"ListClientMetricsResources failed: {response.ErrorCode}");
            }

            return response.ClientMetricsResources
                .Select(static resource => new ClientMetricsResourceListing { Name = resource.Name })
                .ToList();
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<ConfigResourceListing>> ListConfigResourcesAsync(
        ListConfigResourcesOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        sbyte[] resourceTypes = options?.ResourceTypes is { Count: > 0 } types
            ? types.Select(static type => (sbyte)type).ToArray()
            : [];

        return await WithRetryAsync<IReadOnlyList<ConfigResourceListing>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease connectionLease = await LeaseAnyBrokerConnectionAsync(attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;
            if (!_metadataManager.HasApiKey(connection, Protocol.ApiKey.ListClientMetricsResources))
            {
                throw new Errors.BrokerVersionException($"Broker {connection.BrokerId} does not support ListConfigResources (API key 74).");
            }

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.ListClientMetricsResources,
                ListConfigResourcesRequest.LowestSupportedVersion,
                ListConfigResourcesRequest.HighestSupportedVersion);

            var request = new ListConfigResourcesRequest
            {
                ResourceTypes = resourceTypes
            };

            ListConfigResourcesResponse response = await connection.SendAsync<ListConfigResourcesRequest, ListConfigResourcesResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw KafkaException.FromErrorCode(response.ErrorCode,
                    $"ListConfigResources failed: {response.ErrorCode}");
            }

            return response.ConfigResources
                .Select(static resource => new ConfigResourceListing
                {
                    Name = resource.Name,
                    Type = (ConfigResourceType)resource.ResourceType
                })
                .ToList();
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask CreateTopicsAsync(
        IEnumerable<NewTopic> topics,
        CreateTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        CreateTopicsOptions opts = options ?? new CreateTopicsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);

        // Materialize before retry to avoid re-enumeration of potentially lazy sequences
        var topicData = topics.Select(t => new CreateTopicData
        {
            // Kafka cannot read a null topic name: it drops the connection and the call times out.
            Name = t.Name ?? throw new ArgumentNullException(nameof(topics), "A topic name must not be null."),
            NumPartitions = t.ReplicaAssignments is { Count: > 0 } ? -1 : t.NumPartitions,
            ReplicationFactor = t.ReplicaAssignments is { Count: > 0 } ? (short)-1 : t.ReplicationFactor,
            Assignments = t.ReplicaAssignments?.Select(a => new CreateTopicAssignment
            {
                PartitionIndex = a.Key,
                BrokerIds = a.Value.ToList()
            }).ToList(),
            Configs = t.Configs?.Select(c => new CreateTopicConfig
            {
                Name = c.Key,
                Value = c.Value
            }).ToList()
        }).ToList();

        // Tracked per topic. A topic whose create may have reached the controller (its request's
        // write started, or the controller answered REQUEST_TIMED_OUT for it) turns a later
        // TopicAlreadyExists for that topic into success; a sibling's answer is never
        // reinterpreted. This is a heuristic: a topic created concurrently by another client
        // between attempts is also reported as success. Validate-only requests never mutate
        // cluster state, so they never arm the tolerance.
        List<CreateTopicData> pending = topicData;
        var ambiguousTopics = new HashSet<string>(StringComparer.Ordinal);
        var createdTopicNames = new List<string>(topicData.Count);
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            if (pending.Count > 0)
            {
                using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.CreateTopics, attemptToken).ConfigureAwait(false);
                IKafkaConnection controller = controllerLease.Connection;

                var request = new CreateTopicsRequest
                {
                    Topics = pending,
                    TimeoutMs = opts.TimeoutMs,
                    ValidateOnly = opts.ValidateOnly
                };

                short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                    controller,
                    Protocol.ApiKey.CreateTopics,
                    CreateTopicsRequest.LowestSupportedVersion,
                    CreateTopicsRequest.HighestSupportedVersion);

                CreateTopicsResponse response;
                try
                {
                    response = await SendObservingWriteAsync<CreateTopicsRequest, CreateTopicsResponse>(
                        writeContext,
                        controller,
                        request,
                        apiVersion,
                        attemptToken).ConfigureAwait(false);
                }
                catch
                {
                    if (!opts.ValidateOnly && writeContext.WriteStarted)
                    {
                        foreach (CreateTopicData topic in pending)
                        {
                            ambiguousTopics.Add(topic.Name);
                        }
                    }

                    throw;
                }

                // Settle every topic's answer before retrying: a definitive error fails the call
                // now, and only topics with a retriable answer are sent again.
                KafkaException? definitiveFailure = null;
                KafkaException? retryFailure = null;
                HashSet<string>? retryTopics = null;
                foreach (CreateTopicsResponseTopic topic in response.Topics)
                {
                    if (topic.ErrorCode == Protocol.ErrorCode.None ||
                        (topic.ErrorCode == Protocol.ErrorCode.TopicAlreadyExists && ambiguousTopics.Contains(topic.Name)))
                    {
                        createdTopicNames.Add(topic.Name);
                        continue;
                    }

                    var failure = new KafkaException(topic.ErrorCode,
                        $"Failed to create topic '{topic.Name}': {topic.ErrorMessage ?? topic.ErrorCode.ToString()}");
                    if (!topic.ErrorCode.IsRetriable())
                    {
                        definitiveFailure ??= failure;
                        continue;
                    }

                    if (!opts.ValidateOnly && MayHaveAppliedDespiteError(topic.ErrorCode))
                    {
                        ambiguousTopics.Add(topic.Name);
                    }

                    (retryTopics ??= new HashSet<string>(StringComparer.Ordinal)).Add(topic.Name);
                    retryFailure ??= failure;
                }

                if (definitiveFailure is not null)
                {
                    throw definitiveFailure;
                }

                if (retryFailure is not null)
                {
                    pending = pending.Where(topic => retryTopics!.Contains(topic.Name)).ToList();
                    throw retryFailure;
                }

                pending = [];
            }

            if (!opts.ValidateOnly)
            {
                await WaitForTopicLeadersAsync(createdTopicNames, attemptToken).ConfigureAwait(false);
            }
        }, cancellationToken, OperationTimeoutBudget(opts.TimeoutMs)).ConfigureAwait(false);
    }

    private async ValueTask WaitForTopicLeadersAsync(
        List<string> topicNames,
        CancellationToken cancellationToken)
    {
        // The controller has acknowledged the create. Give metadata propagation the remaining
        // API budget without spending another mutation retry or sending another create.
        using IDisposable? interest = _metadataManager.SharedTopics?.Retain(topicNames);
        KafkaException? notReady = null;
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                await _metadataManager.RefreshTopicMetadataAsync(topicNames, allowAutoTopicCreation: false, cancellationToken).ConfigureAwait(false);
                notReady = FindUnreadyTopic(topicNames);
                if (notReady is null)
                {
                    return;
                }

                int delayMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
                    _options.RetryBackoffMs,
                    _options.RetryBackoffMaxMs,
                    attempt);
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (notReady is not null && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(notReady.Message, notReady, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async ValueTask WaitForTopicsAsync(
        IEnumerable<string> topicNames,
        WaitForTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topicNames);
        int timeoutMs = options?.TimeoutMs ?? WaitForTopicsOptions.DefaultTimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs, nameof(options));
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(AdminClient));
        }

        List<string> names = SnapshotTopicNamesToWaitFor(topicNames);
        if (names.Count == 0)
        {
            return;
        }

        using IDisposable? interest = _metadataManager.SharedTopics?.Retain(names);
        var budget = TimeSpan.FromMilliseconds(timeoutMs);
        if (timeoutMs == 0)
        {
            // Zero is an already-expired deadline, as for every other admin TimeoutMs.
            throw new Errors.KafkaTimeoutException(Errors.TimeoutKind.Api, TimeSpan.Zero, budget,
                $"{nameof(WaitForTopicsAsync)} timed out after 0 ms.");
        }

        // Polls until every topic is ready or the deadline passes. A missing topic or a partition
        // without a leader keeps waiting, as do retriable transport failures; a non-retriable topic
        // error (for example TOPIC_AUTHORIZATION_FAILED) ends the wait at once. Every refresh asks
        // the broker not to auto-create a missing topic, so the wait never creates one.
        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(budget);
        Exception? lastFailure = null;
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await EnsureInitializedAsync(deadline.Token).ConfigureAwait(false);
                    await _metadataManager.RefreshTopicMetadataAsync(names, allowAutoTopicCreation: false, deadline.Token).ConfigureAwait(false);
                    lastFailure = FindUnreadyTopic(names);
                    if (lastFailure is null)
                    {
                        return;
                    }
                }
                catch (Exception ex) when (IsRetriableTopicWaitFailure(ex))
                {
                    lastFailure = ex;
                }

                int delayMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
                    _options.RetryBackoffMs,
                    _options.RetryBackoffMaxMs,
                    attempt);
                await Task.Delay(delayMs, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new Errors.KafkaTimeoutException(
                Errors.TimeoutKind.Api,
                System.Diagnostics.Stopwatch.GetElapsedTime(startedAt),
                budget,
                $"{nameof(WaitForTopicsAsync)} did not complete within {timeoutMs}ms: {lastFailure?.Message ?? "no metadata response was received."}",
                lastFailure ?? ex);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && ex.CancellationToken != cancellationToken)
        {
            throw CallerCancellation(ex, cancellationToken);
        }
    }

    // A refresh that failed against every broker wraps its last transport failure; it keeps the
    // wait polling unless that cause is a non-retriable Kafka error such as an authentication failure.
    private static bool IsRetriableTopicWaitFailure(Exception exception)
    {
        return exception switch
        {
            OperationCanceledException => false,
            MetadataRefreshFailedException refreshFailed =>
                refreshFailed.InnerException is not KafkaException { IsRetriable: false },
            _ => RetryHelper.IsRetriableBrokerFailure(exception),
        };
    }

    private static List<string> SnapshotTopicNamesToWaitFor(IEnumerable<string> topicNames)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in topicNames)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(topicNames));
            if (seen.Add(name))
            {
                names.Add(name);
            }
        }

        return names;
    }

    // Null when cached metadata shows every topic with a leader for every partition. The first
    // topic that is missing, still electing leaders or reporting a retriable error is returned as
    // the reason to keep waiting. Every topic is checked first, so a non-retriable topic error
    // (for example TOPIC_AUTHORIZATION_FAILED) is thrown even when an earlier topic is not ready.
    private KafkaException? FindUnreadyTopic(List<string> topicNames)
    {
        ClusterMetadata metadata = _metadataManager.Metadata;
        KafkaException? firstUnready = null;
        foreach (string topicName in topicNames)
        {
            TopicInfo? topic = metadata.GetTopic(topicName);
            if (topic is not null && topic.ErrorCode != Protocol.ErrorCode.None && !topic.ErrorCode.IsRetriable())
            {
                throw new KafkaException(topic.ErrorCode,
                    $"Metadata for topic '{topicName}' reported {topic.ErrorCode}.");
            }

            firstUnready ??= DescribeUnreadyTopic(topicName, topic);
        }

        return firstUnready;
    }

    private static KafkaException? DescribeUnreadyTopic(string topicName, TopicInfo? topic)
    {
        if (topic is null)
        {
            return new KafkaException(Protocol.ErrorCode.UnknownTopicOrPartition,
                $"Topic '{topicName}' is not in cluster metadata yet.");
        }

        if (topic.ErrorCode != Protocol.ErrorCode.None)
        {
            return new KafkaException(topic.ErrorCode,
                $"Metadata for topic '{topicName}' reported {topic.ErrorCode}.");
        }

        if (topic.PartitionCount == 0)
        {
            return new KafkaException(Protocol.ErrorCode.LeaderNotAvailable,
                $"Topic '{topicName}' has no partitions in cluster metadata yet.");
        }

        foreach (PartitionInfo partition in topic.Partitions)
        {
            // LatestRefreshReportedNoLeader: the cache kept an earlier leader, but the latest
            // response reported this partition leaderless at the same (or an unknown) epoch.
            if (partition.LeaderId < 0 ||
                partition.ErrorCode is Protocol.ErrorCode.LeaderNotAvailable ||
                partition.LatestRefreshReportedNoLeader)
            {
                return new KafkaException(Protocol.ErrorCode.LeaderNotAvailable,
                    $"Partition {partition.PartitionIndex} of topic '{topicName}' has no leader yet.");
            }
        }

        return null;
    }

    private async ValueTask<IDisposable?> RefreshRoutingMetadataAsync(IEnumerable<string> names, CancellationToken cancellationToken)
    {
        if (!_metadataManager.HasScopedAdminRouting)
        {
            return null;
        }

        var topics = names.ToHashSet(StringComparer.Ordinal);
        if (topics.Count == 0)
        {
            return null;
        }

        IDisposable? interest = _metadataManager.SharedTopics?.Retain(topics);
        try
        {
            await _metadataManager.RefreshTopicMetadataAsync(topics, allowAutoTopicCreation: false, cancellationToken).ConfigureAwait(false);
            return interest;
        }
        catch
        {
            interest?.Dispose();
            throw;
        }
    }

    private async ValueTask<bool> TopicMatchesPartitionExpansionAsync(
        CreatePartitionsTopic requested,
        CancellationToken cancellationToken)
    {
        using IDisposable? interest = _metadataManager.SharedTopics?.Retain([requested.Name]);
        await _metadataManager.RefreshTopicMetadataAsync(
            [requested.Name],
            allowAutoTopicCreation: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        TopicInfo? topic = _metadataManager.Metadata.GetTopic(requested.Name);
        if (topic is not { ErrorCode: Protocol.ErrorCode.None } || topic.PartitionCount < requested.Count)
        {
            return false;
        }

        if (requested.Assignments is not { } assignments)
        {
            return true;
        }

        int firstNewPartition = requested.Count - assignments.Count;
        int matched = 0;
        foreach (PartitionInfo partition in topic.Partitions)
        {
            int assignmentIndex = partition.PartitionIndex - firstNewPartition;
            if (assignmentIndex < 0 || assignmentIndex >= assignments.Count)
            {
                continue;
            }

            IReadOnlyList<int> expected = assignments[assignmentIndex].BrokerIds;
            if (partition.ErrorCode != Protocol.ErrorCode.None || partition.ReplicaNodes.Count != expected.Count)
            {
                return false;
            }

            for (int index = 0; index < expected.Count; index++)
            {
                if (partition.ReplicaNodes[index] != expected[index])
                {
                    return false;
                }
            }

            matched++;
        }

        return matched == assignments.Count;
    }

    public async ValueTask DeleteTopicsAsync(
        IEnumerable<string> topicNames,
        DeleteTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        DeleteTopicsOptions opts = options ?? new DeleteTopicsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        var names = topicNames.ToList();
        // Tracked per topic, as for CreateTopics: only a topic whose delete may have reached the
        // controller turns a later UNKNOWN_TOPIC_OR_PARTITION for that topic into success.
        List<string> pending = names;
        var ambiguousTopics = new HashSet<string>(StringComparer.Ordinal);
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        int budgetMs = OperationTimeoutBudget(opts.TimeoutMs) ?? DefaultApiTimeoutBudgetMs;
        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            if (pending.Count == 0)
            {
                return;
            }

            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.DeleteTopics, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.DeleteTopics,
                DeleteTopicsRequest.LowestSupportedVersion,
                DeleteTopicsRequest.HighestSupportedVersion);

            DeleteTopicsRequest request;
            if (apiVersion >= 6)
            {
                // v6+: Use Topics array with name/id
                request = new DeleteTopicsRequest
                {
                    Topics = pending.Select(n => new DeleteTopicState { Name = n }).ToList(),
                    TimeoutMs = opts.TimeoutMs
                };
            }
            else
            {
                // v0-v5: Use TopicNames array
                request = new DeleteTopicsRequest
                {
                    TopicNames = pending,
                    TimeoutMs = opts.TimeoutMs
                };
            }

            DeleteTopicsResponse response;
            try
            {
                response = await SendObservingWriteAsync<DeleteTopicsRequest, DeleteTopicsResponse>(
                    writeContext,
                    controller,
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch
            {
                if (writeContext.WriteStarted)
                {
                    ambiguousTopics.UnionWith(pending);
                }

                throw;
            }

            // Settle every topic's answer before retrying: a definitive error fails the call now,
            // and only topics with a retriable answer are sent again.
            KafkaException? definitiveFailure = null;
            KafkaException? retryFailure = null;
            HashSet<string>? retryTopics = null;
            foreach (DeleteTopicsResponseTopic topic in response.Responses)
            {
                if (topic.ErrorCode == Protocol.ErrorCode.None ||
                    (topic.ErrorCode == Protocol.ErrorCode.UnknownTopicOrPartition && ambiguousTopics.Contains(topic.Name)))
                {
                    continue;
                }

                var failure = new KafkaException(topic.ErrorCode,
                    $"Failed to delete topic '{topic.Name}': {topic.ErrorMessage ?? topic.ErrorCode.ToString()}");
                if (!topic.ErrorCode.IsRetriable())
                {
                    definitiveFailure ??= failure;
                    continue;
                }

                if (MayHaveAppliedDespiteError(topic.ErrorCode))
                {
                    ambiguousTopics.Add(topic.Name);
                }

                (retryTopics ??= new HashSet<string>(StringComparer.Ordinal)).Add(topic.Name);
                retryFailure ??= failure;
            }

            if (definitiveFailure is not null)
            {
                throw definitiveFailure;
            }

            if (retryFailure is not null)
            {
                pending = pending.Where(retryTopics!.Contains).ToList();
                throw retryFailure;
            }

            pending = [];
        }, cancellationToken, budgetMs).ConfigureAwait(false);

        await RefreshMetadataAfterMutationAsync(names, startedAt, budgetMs, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DeleteTopicsAsync(
        IEnumerable<Guid> topicIds,
        DeleteTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topicIds);
        cancellationToken.ThrowIfCancellationRequested();

        List<Guid> ids = DistinctTopicIds(topicIds);
        if (ids.Count == 0)
        {
            return;
        }

        DeleteTopicsOptions opts = options ?? new DeleteTopicsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        var unresolvedIds = new HashSet<Guid>(ids);
        var ambiguousIds = new HashSet<Guid>();
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        int budgetMs = OperationTimeoutBudget(opts.TimeoutMs) ?? DefaultApiTimeoutBudgetMs;
        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            var topics = new DeleteTopicState[unresolvedIds.Count];
            for (int sourceIndex = 0, destinationIndex = 0; sourceIndex < ids.Count; sourceIndex++)
            {
                Guid topicId = ids[sourceIndex];
                if (unresolvedIds.Contains(topicId))
                {
                    topics[destinationIndex++] = new DeleteTopicState { TopicId = topicId };
                }
            }

            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.DeleteTopics, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;
            const short MinimumTopicIdVersion = 6;
            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.DeleteTopics,
                MinimumTopicIdVersion,
                DeleteTopicsRequest.HighestSupportedVersion);

            DeleteTopicsResponse response;
            try
            {
                response = await SendObservingWriteAsync<DeleteTopicsRequest, DeleteTopicsResponse>(
                    writeContext,
                    controller,
                    new DeleteTopicsRequest
                    {
                        Topics = topics,
                        TimeoutMs = opts.TimeoutMs
                    },
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch
            {
                if (writeContext.WriteStarted)
                {
                    ambiguousIds.UnionWith(unresolvedIds);
                }

                throw;
            }

            KafkaException? failure = null;
            for (int i = 0; i < response.Responses.Count; i++)
            {
                DeleteTopicsResponseTopic topic = response.Responses[i];
                Guid identifier = topic.TopicId;
                if (identifier == Guid.Empty && i < topics.Length)
                {
                    identifier = topics[i].TopicId;
                }

                if (topic.ErrorCode == Protocol.ErrorCode.None ||
                    (topic.ErrorCode == Protocol.ErrorCode.UnknownTopicId &&
                     ambiguousIds.Contains(identifier)))
                {
                    unresolvedIds.Remove(identifier);
                    ambiguousIds.Remove(identifier);
                    continue;
                }

                bool isRetriable = topic.ErrorCode.IsRetriable();
                if (MayHaveAppliedDespiteError(topic.ErrorCode)
                    || topic.ErrorCode == Protocol.ErrorCode.NetworkException)
                {
                    ambiguousIds.Add(identifier);
                }

                if (failure is null || (failure.IsRetriable && !isRetriable))
                {
                    failure = KafkaException.FromErrorCode(topic.ErrorCode,
                        $"Failed to delete topic '{topic.Name}' ({identifier}): {topic.ErrorMessage ?? topic.ErrorCode.ToString()}");
                }
            }

            if (failure is not null)
            {
                throw failure;
            }
        }, cancellationToken, budgetMs).ConfigureAwait(false);

        // Only cached IDs have name-based routes to update after a delete.
        string[] cachedNames = ids.Select(id => Metadata.GetTopic(id)?.Name).OfType<string>().ToArray();
        await RefreshMetadataAfterMutationAsync(cachedNames, startedAt, budgetMs, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<TopicListing>> ListTopicsAsync(
        ListTopicsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ListTopicsOptions opts = options ?? new ListTopicsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);

        IReadOnlyList<TopicInfo> topics = await WithRetryAsync<IReadOnlyList<TopicInfo>>(async attemptToken =>
        {
            bool needsListing = _metadataManager.HasScopedAdminRouting || Metadata.LastRefreshed != default;
            await EnsureInitializedAsync(attemptToken, nameof(ListTopicsAsync)).ConfigureAwait(false);
            using IDisposable? interest = _metadataManager.SharedTopics?.Retain(null);
            if (needsListing)
            {
                await _metadataManager.RefreshMetadataAsync(topics: null, forceRefresh: true, cancellationToken: attemptToken)
                    .ConfigureAwait(false);
            }

            return Metadata.GetTopics();
        }, cancellationToken, opts.TimeoutMs).ConfigureAwait(false);

        // The cache also keeps entries for names a describe or readiness wait asked about that do
        // not exist (UNKNOWN_TOPIC_OR_PARTITION); those are not topics to list.
        return topics
            .Where(t => (opts.ListInternal || !t.IsInternal) && t.ErrorCode != Protocol.ErrorCode.UnknownTopicOrPartition)
            .Select(t => new TopicListing
            {
                Name = t.Name,
                TopicId = t.TopicId,
                IsInternal = t.IsInternal
            })
            .ToList();
    }

    public ValueTask<IReadOnlyDictionary<string, TopicDescription>> DescribeTopicsAsync(
        IEnumerable<string> topicNames,
        CancellationToken cancellationToken = default)
    {
        return DescribeTopicsCoreAsync(topicNames, allowAutoTopicCreation: null, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyDictionary<string, TopicDescription>> DescribeTopicsAsync(
        IEnumerable<string> topicNames,
        DescribeTopicsOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return DescribeTopicsCoreAsync(topicNames, options.AllowAutoTopicCreation, cancellationToken);
    }

    private async ValueTask<IReadOnlyDictionary<string, TopicDescription>> DescribeTopicsCoreAsync(
        IEnumerable<string> topicNames,
        bool? allowAutoTopicCreation,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        string[] names = topicNames as string[] ?? topicNames.ToArray();
        using IDisposable? interest = _metadataManager.SharedTopics?.Retain(names);
        await _metadataManager.RefreshTopicMetadataAsync(
            names, allowAutoTopicCreation ?? AllowAutoTopicCreation, cancellationToken).ConfigureAwait(false);

        var result = new Dictionary<string, TopicDescription>();

        foreach (string name in names)
        {
            TopicInfo? topic = _metadataManager.Metadata.GetTopic(name);
            if (topic is null)
            {
                continue;
            }

            // Report per-topic errors (e.g. TopicAuthorizationFailed when DESCRIBE is denied) on the
            // description rather than throwing, so one inaccessible topic does not fail the whole batch.
            result[name] = new TopicDescription
            {
                Name = topic.Name,
                TopicId = topic.TopicId,
                IsInternal = topic.IsInternal,
                Partitions = topic.Partitions,
                ErrorCode = topic.ErrorCode
            };
        }

        return result;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyDictionary<Guid, TopicDescription>> DescribeTopicsAsync(
        IEnumerable<Guid> topicIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(topicIds);
        cancellationToken.ThrowIfCancellationRequested();

        List<Guid> ids = DistinctTopicIds(topicIds);
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, TopicDescription>();
        }

        var request = MetadataRequest.ForTopicIds(ids);

        return await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease connectionLease = await LeaseAnyBrokerConnectionAsync(attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;
            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.Metadata,
                MetadataRequest.MinTopicIdLookupVersion,
                MetadataRequest.HighestSupportedVersion);

            MetadataResponse response = await connection.SendAsync<MetadataRequest, MetadataResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw new KafkaException(response.ErrorCode, $"Failed to describe topics by ID: {response.ErrorCode}.");
            }

            var result = new Dictionary<Guid, TopicDescription>(response.Topics.Count);
            foreach (TopicMetadata topic in response.Topics)
            {
                if (topic.TopicId != Guid.Empty)
                {
                    result[topic.TopicId] = ToTopicDescription(topic);
                }
            }

            return (IReadOnlyDictionary<Guid, TopicDescription>)result;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<string, TopicDescription>> DescribeTopicPartitionsAsync(
        IEnumerable<string> topicNames,
        DescribeTopicPartitionsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        DescribeTopicPartitionsOptions opts = options ?? new DescribeTopicPartitionsOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(opts.ResponsePartitionLimit, 1);

        var topicList = topicNames.ToList();
        if (topicList.Count == 0)
        {
            return new Dictionary<string, TopicDescription>();
        }

        // The default API budget covers every page of the call, not each page separately.
        return await ExecuteWithTimeoutAsync(
            token => DescribeAllTopicPartitionPagesAsync(topicList, opts.ResponsePartitionLimit, token),
            DefaultApiTimeoutBudgetMs,
            nameof(DescribeTopicPartitionsAsync),
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyDictionary<string, TopicDescription>> DescribeAllTopicPartitionPagesAsync(
        List<string> topicList,
        int responsePartitionLimit,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, TopicDescription>(StringComparer.Ordinal);
        var partitionAccumulator = new Dictionary<string, List<PartitionInfo>>(StringComparer.Ordinal);
        var seenCursors = new HashSet<(string TopicName, int PartitionIndex)>();
        DescribeTopicPartitionsCursor? cursor = null;

        do
        {
            DescribeTopicPartitionsPage page = await DescribeTopicPartitionsPageCoreAsync(
                topicList,
                new DescribeTopicPartitionsPageOptions
                {
                    ResponsePartitionLimit = responsePartitionLimit,
                    Cursor = cursor
                },
                Timeout.Infinite,
                cancellationToken).ConfigureAwait(false);

            MergeTopicPartitionPage(result, partitionAccumulator, page.Topics.Values);
            cursor = page.NextCursor;
            if (cursor is not null && !seenCursors.Add((cursor.TopicName, cursor.PartitionIndex)))
            {
                throw new InvalidOperationException("Broker returned a repeated DescribeTopicPartitions cursor.");
            }
        } while (cursor is not null);

        return result;
    }

    public ValueTask<DescribeTopicPartitionsPage> DescribeTopicPartitionsPageAsync(
        IEnumerable<string> topicNames,
        DescribeTopicPartitionsPageOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return DescribeTopicPartitionsPageCoreAsync(topicNames, options, timeoutMs: null, cancellationToken);
    }

    // DescribeTopicPartitionsAsync passes Timeout.Infinite: its token is the deadline of all pages.
    private async ValueTask<DescribeTopicPartitionsPage> DescribeTopicPartitionsPageCoreAsync(
        IEnumerable<string> topicNames,
        DescribeTopicPartitionsPageOptions? options,
        int? timeoutMs,
        CancellationToken cancellationToken)
    {
        DescribeTopicPartitionsPageOptions opts = options ?? new DescribeTopicPartitionsPageOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(opts.ResponsePartitionLimit, 1);

        var topicList = topicNames.ToList();
        if (topicList.Count == 0)
        {
            return new DescribeTopicPartitionsPage
            {
                Topics = new Dictionary<string, TopicDescription>()
            };
        }

        return await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken, nameof(DescribeTopicPartitionsPageAsync)).ConfigureAwait(false);
            IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
            if (brokers.Count == 0)
            {
                throw new InvalidOperationException("No brokers available");
            }

            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(brokers[0].NodeId, attemptToken).ConfigureAwait(false);

            IKafkaConnection connection = connectionLease.Connection;
            if (!_metadataManager.HasApiKey(connection, Protocol.ApiKey.DescribeTopicPartitions))
            {
                throw new Errors.BrokerVersionException($"Broker {connection.BrokerId} does not support DescribeTopicPartitions (API key 75).");
            }

            var request = new DescribeTopicPartitionsRequest
            {
                Topics = topicList.Select(static name => new DescribeTopicPartitionsRequestTopic
                {
                    Name = name
                }).ToList(),
                ResponsePartitionLimit = opts.ResponsePartitionLimit,
                Cursor = opts.Cursor is null
                    ? null
                    : new DescribeTopicPartitionsRequestCursor
                    {
                        TopicName = opts.Cursor.TopicName,
                        PartitionIndex = opts.Cursor.PartitionIndex
                    }
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.DescribeTopicPartitions,
                DescribeTopicPartitionsRequest.LowestSupportedVersion,
                DescribeTopicPartitionsRequest.HighestSupportedVersion);

            DescribeTopicPartitionsResponse response = await connection.SendAsync<DescribeTopicPartitionsRequest, DescribeTopicPartitionsResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            var topics = response.Topics
                .Select(ToTopicDescription)
                .ToDictionary(static t => t.Name, StringComparer.Ordinal);

            return new DescribeTopicPartitionsPage
            {
                ThrottleTimeMs = response.ThrottleTimeMs,
                Topics = topics,
                NextCursor = response.NextCursor is null
                    ? null
                    : new DescribeTopicPartitionsCursor
                    {
                        TopicName = response.NextCursor.TopicName,
                        PartitionIndex = response.NextCursor.PartitionIndex
                    }
            };
        }, cancellationToken, timeoutMs, nameof(DescribeTopicPartitionsPageAsync)).ConfigureAwait(false);
    }

    public async ValueTask<ClusterDescription> DescribeClusterAsync(CancellationToken cancellationToken = default)
    {
        // The answer comes from the discovered metadata, so initialization is the only request.
        // It is retried under the default API budget: controller discovery on a fresh client can
        // be refused transiently, and broker bootstrap retries inside its own initialization.
        await WithRetryAsync(
                attemptToken => EnsureInitializedAsync(attemptToken, nameof(DescribeClusterAsync)),
                cancellationToken)
            .ConfigureAwait(false);

        if (_controllerMetadataManager is { } controllerMetadataManager)
        {
            ControllerMetadataManager.EnsureSupported(Protocol.ApiKey.DescribeCluster);
            ControllerMetadataSnapshot snapshot = controllerMetadataManager.Snapshot;
            return new ClusterDescription
            {
                ClusterId = snapshot.ClusterId,
                ControllerId = snapshot.ActiveControllerId,
                Nodes = snapshot.Controllers.Values
                    .Select(static node => new BrokerNode
                    {
                        NodeId = node.NodeId,
                        Host = node.Host,
                        Port = node.Port,
                        Rack = node.Rack
                    })
                    .ToArray()
            };
        }

        return new ClusterDescription
        {
            ClusterId = _metadataManager.Metadata.ClusterId,
            ControllerId = _metadataManager.Metadata.ControllerId,
            Nodes = _metadataManager.Metadata.GetBrokers()
        };
    }

    public ValueTask<FeatureMetadata> DescribeFeaturesAsync(
        CancellationToken cancellationToken = default)
    {
        return DescribeFeaturesCoreAsync(timeoutMs: null, cancellationToken);
    }

    // An explicitly timed caller (DescribeFeaturesOptions) passes Timeout.Infinite: its token is the deadline.
    private async ValueTask<FeatureMetadata> DescribeFeaturesCoreAsync(
        int? timeoutMs,
        CancellationToken cancellationToken)
    {
        return await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken, nameof(DescribeFeaturesAsync)).ConfigureAwait(false);
            // Use the leased node's metadata ID, not connection.BrokerId: a pooled connection can still
            // carry the bootstrap identity (-1), which ApiVersions v5 cannot pair with the cluster ID.
            int brokerNodeId = _controllerMetadataManager is null ? GetAnyBrokerNodeId() : -1;
            using KafkaConnectionLease connectionLease = _controllerMetadataManager is null
                ? await _connectionPool.LeaseConnectionAsync(brokerNodeId, attemptToken).ConfigureAwait(false)
                : await LeaseControllerAsync(Protocol.ApiKey.ApiVersions, attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;
            ApiVersionsRequest request = CreateFeatureRequest(
                connection,
                _controllerMetadataManager?.Snapshot.ActiveControllerId ?? brokerNodeId,
                out short apiVersion);
            ApiVersionsResponse response = await connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                request, apiVersion, attemptToken).ConfigureAwait(false);
            return MapFeatureResponse(response);
        }, cancellationToken, timeoutMs, nameof(DescribeFeaturesAsync)).ConfigureAwait(false);
    }

    private ApiVersionsRequest CreateFeatureRequest(
        IKafkaConnection connection,
        int nodeId,
        out short apiVersion)
    {
        apiVersion = _metadataManager.GetNegotiatedApiVersion(
            connection,
            Protocol.ApiKey.ApiVersions,
            ApiVersionsRequest.LowestSupportedVersion,
            ApiVersionsRequest.HighestSupportedVersion);
        // v5 sends the expected identity as a pair; with either half unknown, send the bootstrap identity.
        string? clusterId = apiVersion >= 5 && nodeId >= 0
            ? _controllerMetadataManager?.Snapshot.ClusterId ?? _metadataManager.Metadata.ClusterId
            : null;
        return new ApiVersionsRequest
        {
            ClientSoftwareName = "dekaf",
            ClientSoftwareVersion = typeof(AdminClient).Assembly.GetName().Version?.ToString() ?? "0.0.0",
            ClusterId = clusterId,
            NodeId = clusterId is null ? -1 : nodeId
        };
    }

    private FeatureMetadata MapFeatureResponse(ApiVersionsResponse response)
    {
        if (response.ErrorCode != Protocol.ErrorCode.None)
        {
            throw KafkaException.FromErrorCode(
                response.ErrorCode,
                $"DescribeFeatures failed: {response.ErrorCode}");
        }

        var capabilities = KafkaConnectionCapabilities.Create(response);
        _metadataManager.ObserveClusterCapabilities(
            _controllerMetadataManager?.Snapshot.ClusterId ?? _metadataManager.Metadata.ClusterId,
            capabilities);
        _metadataManager.GetClusterFinalizedFeatureMetadata(
            out long finalizedFeaturesEpoch,
            out IReadOnlyDictionary<string, (short MinVersion, short MaxVersion)> finalizedFeatureData);

        return new FeatureMetadata
        {
            FinalizedFeaturesEpoch = finalizedFeaturesEpoch,
            SupportedFeatures = capabilities.SupportedFeatures.ToDictionary(
                static feature => feature.Key,
                static feature => new FeatureVersionRange(
                    feature.Value.MinVersion,
                    feature.Value.MaxVersion),
                StringComparer.Ordinal),
            FinalizedFeatures = finalizedFeatureData.ToDictionary(
                static feature => feature.Key,
                static feature => new FeatureVersionRange(
                    feature.Value.MinVersion,
                    feature.Value.MaxVersion),
                StringComparer.Ordinal)
        };
    }

    public async ValueTask<IReadOnlyDictionary<string, FeatureUpdateResultInfo>> UpdateFeaturesAsync(
        IReadOnlyDictionary<string, FeatureUpdate> updates,
        UpdateFeaturesOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updates);

        var updateData = new List<UpdateFeatureData>(updates.Count);
        foreach (KeyValuePair<string, FeatureUpdate> update in updates)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(update.Key);
            ArgumentNullException.ThrowIfNull(update.Value);
            if (!Enum.IsDefined(update.Value.UpgradeType))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(updates),
                    update.Value.UpgradeType,
                    "Feature upgrade type is not defined.");
            }

            updateData.Add(new UpdateFeatureData
            {
                Feature = update.Key,
                MaxVersionLevel = update.Value.MaxVersionLevel,
                UpgradeType = (Protocol.Messages.FeatureUpdateType)update.Value.UpgradeType
            });
        }

        UpdateFeaturesOptions opts = options ?? new UpdateFeaturesOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);

        return await WithRetryAsync<IReadOnlyDictionary<string, FeatureUpdateResultInfo>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.UpdateFeatures, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;
            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.UpdateFeatures,
                UpdateFeaturesRequest.LowestSupportedVersion,
                UpdateFeaturesRequest.HighestSupportedVersion);
            if (opts.ValidateOnly && apiVersion == 0)
            {
                throw new Errors.BrokerVersionException(
                    "Validate-only feature updates require UpdateFeatures v1 or later.");
            }

            UpdateFeaturesResponse response = await controller.SendAsync<UpdateFeaturesRequest, UpdateFeaturesResponse>(
                new UpdateFeaturesRequest
                {
                    TimeoutMs = opts.TimeoutMs,
                    FeatureUpdates = updateData,
                    ValidateOnly = opts.ValidateOnly
                },
                apiVersion,
                attemptToken).ConfigureAwait(false);

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw KafkaException.FromErrorCode(
                    response.ErrorCode,
                    response.ErrorMessage ?? $"UpdateFeatures failed: {response.ErrorCode}");
            }

            if (apiVersion >= 2)
            {
                return updates.Keys.ToDictionary(
                    static feature => feature,
                    static _ => new FeatureUpdateResultInfo(),
                    StringComparer.Ordinal);
            }

            return response.Results.ToDictionary(
                static result => result.Feature,
                static result => new FeatureUpdateResultInfo
                {
                    ErrorCode = result.ErrorCode,
                    ErrorMessage = result.ErrorMessage
                },
                StringComparer.Ordinal);
        }, cancellationToken, OperationTimeoutBudget(opts.TimeoutMs)).ConfigureAwait(false);
    }

    private static void MergeTopicPartitionPage(
        Dictionary<string, TopicDescription> result,
        Dictionary<string, List<PartitionInfo>> partitionAccumulator,
        IEnumerable<TopicDescription> pageTopics)
    {
        foreach (TopicDescription topic in pageTopics)
        {
            if (!partitionAccumulator.TryGetValue(topic.Name, out List<PartitionInfo>? partitions))
            {
                partitions = new List<PartitionInfo>(topic.Partitions);
                partitionAccumulator[topic.Name] = partitions;
            }
            else
            {
                partitions.AddRange(topic.Partitions);
            }

            result[topic.Name] = new TopicDescription
            {
                Name = topic.Name,
                TopicId = topic.TopicId,
                IsInternal = topic.IsInternal,
                ErrorCode = topic.ErrorCode,
                TopicAuthorizedOperations = topic.TopicAuthorizedOperations,
                Partitions = partitions
            };
        }
    }

    private static TopicDescription ToTopicDescription(DescribeTopicPartitionsResponseTopic topic)
    {
        return new()
        {
            Name = topic.Name ?? string.Empty,
            TopicId = topic.TopicId,
            IsInternal = topic.IsInternal,
            ErrorCode = topic.ErrorCode,
            TopicAuthorizedOperations = topic.TopicAuthorizedOperations,
            Partitions = topic.Partitions.Select(static p => new PartitionInfo
            {
                PartitionIndex = p.PartitionIndex,
                LeaderId = p.LeaderId,
                LeaderEpoch = p.LeaderEpoch,
                ReplicaNodes = p.ReplicaNodes,
                IsrNodes = p.IsrNodes,
                EligibleLeaderReplicas = p.EligibleLeaderReplicas,
                LastKnownElr = p.LastKnownElr,
                OfflineReplicas = p.OfflineReplicas,
                ErrorCode = p.ErrorCode
            }).ToList()
        };
    }

    private static TopicDescription ToTopicDescription(TopicMetadata topic)
    {
        return new()
        {
            Name = topic.Name,
            TopicId = topic.TopicId,
            IsInternal = topic.IsInternal,
            ErrorCode = topic.ErrorCode,
            TopicAuthorizedOperations = topic.TopicAuthorizedOperations,
            Partitions = topic.Partitions.Select(static p => new PartitionInfo
            {
                PartitionIndex = p.PartitionIndex,
                LeaderId = p.LeaderId,
                LeaderEpoch = p.LeaderEpoch,
                ReplicaNodes = p.ReplicaNodes,
                IsrNodes = p.IsrNodes,
                OfflineReplicas = p.OfflineReplicas,
                ErrorCode = p.ErrorCode
            }).ToList()
        };
    }

    private static List<Guid> DistinctTopicIds(IEnumerable<Guid> topicIds)
    {
        var result = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (Guid topicId in topicIds)
        {
            if (topicId == Guid.Empty)
            {
                throw new ArgumentException("Topic IDs cannot contain the empty UUID.", nameof(topicIds));
            }

            if (seen.Add(topicId))
            {
                result.Add(topicId);
            }
        }

        return result;
    }

    public ValueTask<IReadOnlyDictionary<string, GroupDescription>> DescribeConsumerGroupsAsync(
        IEnumerable<string> groupIds,
        CancellationToken cancellationToken = default)
    {
        return DescribeConsumerGroupsCoreAsync(groupIds, timeoutMs: null, cancellationToken);
    }

    // An explicitly timed caller (member removal) passes Timeout.Infinite: its token is the deadline.
    private async ValueTask<IReadOnlyDictionary<string, GroupDescription>> DescribeConsumerGroupsCoreAsync(
        IEnumerable<string> groupIds,
        int? timeoutMs,
        CancellationToken cancellationToken)
    {
        var groupIdList = groupIds.ToList();

        return await WithRetryAsync<IReadOnlyDictionary<string, GroupDescription>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken, nameof(DescribeConsumerGroupsAsync)).ConfigureAwait(false);
            // Find coordinator for each group and batch groups by coordinator.
            var groupsByCoordinator = new Dictionary<int, List<string>>();
            foreach (string groupId in groupIdList)
            {
                int coordinatorId = await FindGroupCoordinatorAsync(groupId, attemptToken).ConfigureAwait(false);
                if (!groupsByCoordinator.TryGetValue(coordinatorId, out List<string>? groups))
                {
                    groups = [];
                    groupsByCoordinator[coordinatorId] = groups;
                }

                groups.Add(groupId);
            }

            return await DescribeConsumerGroupsWithBestAvailableApiAsync(
                groupsByCoordinator,
                attemptToken).ConfigureAwait(false);
        }, cancellationToken, timeoutMs, nameof(DescribeConsumerGroupsAsync)).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyDictionary<string, GroupDescription>> DescribeConsumerGroupsWithBestAvailableApiAsync(
        IReadOnlyDictionary<int, List<string>> groupsByCoordinator,
        CancellationToken cancellationToken)
    {
        (Dictionary<string, GroupDescription> descriptions, Dictionary<int, List<string>> classicFallbackGroups) = await DescribeConsumerGroupsWithKip848Async(
            groupsByCoordinator,
            cancellationToken).ConfigureAwait(false);

        if (classicFallbackGroups.Count > 0)
        {
            IReadOnlyDictionary<string, GroupDescription> classicDescriptions = await DescribeConsumerGroupsWithClassicApiAsync(
                classicFallbackGroups,
                cancellationToken).ConfigureAwait(false);

            foreach ((string? groupId, GroupDescription? description) in classicDescriptions)
            {
                descriptions[groupId] = description;
            }
        }

        return descriptions;
    }

    private async ValueTask<(Dictionary<string, GroupDescription> Descriptions, Dictionary<int, List<string>> ClassicFallbackGroups)> DescribeConsumerGroupsWithKip848Async(
        IReadOnlyDictionary<int, List<string>> groupsByCoordinator,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, GroupDescription>();
        var classicFallbackGroups = new Dictionary<int, List<string>>();

        foreach ((int coordinatorId, List<string>? groups) in groupsByCoordinator)
        {
            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, cancellationToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;
            if (!_metadataManager.HasApiKey(connection, Protocol.ApiKey.ConsumerGroupDescribe))
            {
                classicFallbackGroups[coordinatorId] = groups;
                continue;
            }

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.ConsumerGroupDescribe,
                ConsumerGroupDescribeRequest.LowestSupportedVersion,
                ConsumerGroupDescribeRequest.HighestSupportedVersion);

            var request = new ConsumerGroupDescribeRequest
            {
                GroupIds = groups,
                IncludeAuthorizedOperations = true
            };

            ConsumerGroupDescribeResponse response = await connection.SendAsync<ConsumerGroupDescribeRequest, ConsumerGroupDescribeResponse>(
                request,
                apiVersion,
                cancellationToken).ConfigureAwait(false);

            foreach (ConsumerGroupDescribeGroup group in response.Groups)
            {
                if (ShouldFallbackToClassicConsumerGroupApi(group.ErrorCode))
                {
                    if (!classicFallbackGroups.TryGetValue(coordinatorId, out List<string>? fallbackGroups))
                    {
                        fallbackGroups = [];
                        classicFallbackGroups[coordinatorId] = fallbackGroups;
                    }

                    fallbackGroups.Add(group.GroupId);
                    continue;
                }

                if (group.ErrorCode != Protocol.ErrorCode.None)
                {
                    string errorMessage = string.IsNullOrEmpty(group.ErrorMessage)
                        ? string.Empty
                        : $": {group.ErrorMessage}";
                    throw new Errors.GroupException(group.ErrorCode,
                        $"DescribeConsumerGroups failed for group '{group.GroupId}': {group.ErrorCode}{errorMessage}")
                    {
                        GroupId = group.GroupId
                    };
                }

                result[group.GroupId] = new GroupDescription
                {
                    GroupId = group.GroupId,
                    ProtocolType = "consumer",
                    // Legacy shape: classic DescribeGroups exposes the assignor in ProtocolData.
                    ProtocolData = group.AssignorName,
                    State = group.GroupState,
                    CoordinatorId = coordinatorId,
                    GroupEpoch = group.GroupEpoch,
                    AssignmentEpoch = group.AssignmentEpoch,
                    AssignorName = group.AssignorName,
                    AuthorizedOperations = group.AuthorizedOperations,
                    Members = group.Members.Select(m => new MemberDescription
                    {
                        MemberId = m.MemberId,
                        GroupInstanceId = m.InstanceId,
                        RackId = m.RackId,
                        MemberEpoch = m.MemberEpoch,
                        ClientId = m.ClientId,
                        ClientHost = m.ClientHost,
                        SubscribedTopicNames = m.SubscribedTopicNames,
                        SubscribedTopicRegex = m.SubscribedTopicRegex,
                        Assignment = FlattenAssignment(m.Assignment),
                        TargetAssignment = FlattenAssignment(m.TargetAssignment),
                        MemberType = m.MemberType
                    }).ToList()
                };
            }
        }

        return (result, classicFallbackGroups);
    }

    private static bool ShouldFallbackToClassicConsumerGroupApi(Protocol.ErrorCode errorCode)
    {
        return errorCode is Protocol.ErrorCode.GroupIdNotFound or Protocol.ErrorCode.UnsupportedVersion;
    }

    private async ValueTask<IReadOnlyDictionary<string, GroupDescription>> DescribeConsumerGroupsWithClassicApiAsync(
        IReadOnlyDictionary<int, List<string>> groupsByCoordinator,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, GroupDescription>();

        foreach ((int coordinatorId, List<string>? groups) in groupsByCoordinator)
        {
            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, cancellationToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;
            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.DescribeGroups,
                DescribeGroupsRequest.LowestSupportedVersion,
                DescribeGroupsRequest.HighestSupportedVersion);

            var request = new DescribeGroupsRequest
            {
                Groups = groups,
                IncludeAuthorizedOperations = true
            };

            DescribeGroupsResponse response = await connection.SendAsync<DescribeGroupsRequest, DescribeGroupsResponse>(
                request,
                apiVersion,
                cancellationToken).ConfigureAwait(false);

            foreach (DescribeGroupsResponseGroup group in response.Groups)
            {
                if (group.ErrorCode != Protocol.ErrorCode.None)
                {
                    string errorMessage = string.IsNullOrEmpty(group.ErrorMessage)
                        ? string.Empty
                        : $": {group.ErrorMessage}";
                    throw new Errors.GroupException(group.ErrorCode,
                        $"DescribeConsumerGroups failed for group '{group.GroupId}': {group.ErrorCode}{errorMessage}")
                    {
                        GroupId = group.GroupId
                    };
                }

                result[group.GroupId] = new GroupDescription
                {
                    GroupId = group.GroupId,
                    ProtocolType = group.ProtocolType,
                    ProtocolData = group.ProtocolData,
                    State = group.GroupState,
                    CoordinatorId = coordinatorId,
                    AuthorizedOperations = group.AuthorizedOperations,
                    Members = group.Members.Select(m => new MemberDescription
                    {
                        MemberId = m.MemberId,
                        GroupInstanceId = m.GroupInstanceId,
                        ClientId = m.ClientId,
                        ClientHost = m.ClientHost,
                        Assignment = ParseMemberAssignment(m.MemberAssignment)
                    }).ToList()
                };
            }
        }

        return result;
    }

    public ValueTask<IReadOnlyList<GroupListing>> ListConsumerGroupsAsync(
        ListConsumerGroupsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int timeoutMs = (options ?? new ListConsumerGroupsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        return ListGroupsCoreAsync(
            options?.States,
            s_consumerGroupTypes,
            s_consumerProtocolTypes,
            typesOptional: true,
            cancellationToken,
            timeoutMs,
            nameof(ListConsumerGroupsAsync));
    }

    public async ValueTask<ListTransactionsResult> ListTransactionsAsync(
        ListTransactionsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ListTransactionsOptions opts = options ?? new ListTransactionsOptions();

        return await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
            if (brokers.Count == 0)
            {
                throw new InvalidOperationException("No brokers available");
            }

            (int CoordinatorId, ListTransactionsResponse Response)[] responses = await Task.WhenAll(brokers.Select(async broker =>
            {
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(broker.NodeId, attemptToken).ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;
                short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    Protocol.ApiKey.ListTransactions,
                    ListTransactionsRequest.LowestSupportedVersion,
                    ListTransactionsRequest.HighestSupportedVersion);

                if (opts.DurationFilterMs >= 0 && apiVersion < 1)
                {
                    throw new Errors.BrokerVersionException(
                        $"Broker {broker.NodeId} does not support ListTransactions duration filters (API key 66 v1).");
                }

                if (!string.IsNullOrEmpty(opts.TransactionalIdPattern) && apiVersion < 2)
                {
                    throw new Errors.BrokerVersionException(
                        $"Broker {broker.NodeId} does not support ListTransactions transactional ID pattern filters (API key 66 v2).");
                }

                var request = new ListTransactionsRequest
                {
                    StateFilters = opts.StateFilters,
                    ProducerIdFilters = opts.ProducerIdFilters,
                    DurationFilterMs = opts.DurationFilterMs,
                    TransactionalIdPattern = opts.TransactionalIdPattern
                };
                ListTransactionsResponse response = await connection.SendAsync<ListTransactionsRequest, ListTransactionsResponse>(
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);

                if (response.ErrorCode != Protocol.ErrorCode.None)
                {
                    throw new KafkaException(response.ErrorCode,
                        $"ListTransactions failed on broker {broker.NodeId}: {response.ErrorCode}");
                }

                return (CoordinatorId: broker.NodeId, Response: response);
            })).ConfigureAwait(false);

            var unknownStateFilters = new HashSet<string>(StringComparer.Ordinal);
            var seenTransactionalIds = new HashSet<string>(StringComparer.Ordinal);
            var transactions = new List<TransactionListing>();

            foreach ((int coordinatorId, ListTransactionsResponse? response) in responses)
            {
                foreach (string unknownStateFilter in response.UnknownStateFilters)
                {
                    unknownStateFilters.Add(unknownStateFilter);
                }

                foreach (ListTransactionsResponseState state in response.TransactionStates)
                {
                    if (!seenTransactionalIds.Add(state.TransactionalId))
                    {
                        continue;
                    }

                    transactions.Add(new TransactionListing
                    {
                        TransactionalId = state.TransactionalId,
                        ProducerId = state.ProducerId,
                        TransactionState = state.TransactionState,
                        CoordinatorId = coordinatorId
                    });
                }
            }

            return new ListTransactionsResult
            {
                UnknownStateFilters = unknownStateFilters.ToList(),
                Transactions = transactions
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<string, TransactionDescription>> DescribeTransactionsAsync(
        IEnumerable<string> transactionalIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transactionalIds);

        var transactionalIdList = transactionalIds.ToList();
        if (transactionalIdList.Count == 0)
        {
            return new Dictionary<string, TransactionDescription>();
        }

        return await WithRetryAsync<IReadOnlyDictionary<string, TransactionDescription>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            var idsByCoordinator = new Dictionary<int, List<string>>();
            foreach (string transactionalId in transactionalIdList)
            {
                int coordinatorId = await FindTransactionCoordinatorAsync(transactionalId, attemptToken).ConfigureAwait(false);
                if (!idsByCoordinator.TryGetValue(coordinatorId, out List<string>? ids))
                {
                    ids = [];
                    idsByCoordinator[coordinatorId] = ids;
                }

                ids.Add(transactionalId);
            }

            var result = new Dictionary<string, TransactionDescription>(StringComparer.Ordinal);

            foreach ((int coordinatorId, List<string>? ids) in idsByCoordinator)
            {
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, attemptToken).ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;
                short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    Protocol.ApiKey.DescribeTransactions,
                    DescribeTransactionsRequest.LowestSupportedVersion,
                    DescribeTransactionsRequest.HighestSupportedVersion);
                var request = new DescribeTransactionsRequest
                {
                    TransactionalIds = ids
                };

                DescribeTransactionsResponse response = await connection.SendAsync<DescribeTransactionsRequest, DescribeTransactionsResponse>(
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);

                foreach (DescribeTransactionsResponseState state in response.TransactionStates)
                {
                    if (state.ErrorCode.IsRetriable() || state.ErrorCode.RequiresMetadataRefresh())
                    {
                        throw new KafkaException(state.ErrorCode,
                            $"DescribeTransactions failed for transactional ID '{state.TransactionalId}': {state.ErrorCode}");
                    }

                    result[state.TransactionalId] = new TransactionDescription
                    {
                        TransactionalId = state.TransactionalId,
                        ErrorCode = state.ErrorCode,
                        TransactionState = state.TransactionState,
                        TransactionTimeoutMs = state.TransactionTimeoutMs,
                        TransactionStartTimeMs = state.TransactionStartTimeMs,
                        TransactionLastUpdateTimeMs = state.TransactionLastUpdateTimeMs,
                        ProducerId = state.ProducerId,
                        ProducerEpoch = state.ProducerEpoch,
                        CoordinatorId = coordinatorId,
                        TopicPartitions = state.Topics
                            .SelectMany(static topic => topic.Partitions.Select(partition => new TopicPartition(topic.Topic, partition)))
                            .ToList()
                    };
                }
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, DescribeProducersResultInfo>> DescribeProducersAsync(
        IEnumerable<TopicPartition> partitions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(partitions);

        var partitionList = partitions.ToList();
        if (partitionList.Count == 0)
        {
            return new Dictionary<TopicPartition, DescribeProducersResultInfo>();
        }

        return await WithRetryAsync<IReadOnlyDictionary<TopicPartition, DescribeProducersResultInfo>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using IDisposable? interest = await RefreshRoutingMetadataAsync(partitionList.Select(static tp => tp.Topic), attemptToken).ConfigureAwait(false);
            var partitionsByLeader = new Dictionary<int, List<DescribeProducersRequestTopic>>();

            foreach (TopicPartition topicPartition in partitionList)
            {
                BrokerNode? leaderNode = _metadataManager.Metadata.GetPartitionLeader(topicPartition.Topic, topicPartition.Partition);
                if (leaderNode is null)
                {
                    throw new KafkaException(Protocol.ErrorCode.LeaderNotAvailable,
                        $"No leader available for {topicPartition.Topic}-{topicPartition.Partition}");
                }

                if (!partitionsByLeader.TryGetValue(leaderNode.NodeId, out List<DescribeProducersRequestTopic>? leaderTopics))
                {
                    leaderTopics = [];
                    partitionsByLeader[leaderNode.NodeId] = leaderTopics;
                }

                DescribeProducersRequestTopic? topicEntry = leaderTopics.FirstOrDefault(t => t.Name == topicPartition.Topic);
                if (topicEntry is null)
                {
                    topicEntry = new DescribeProducersRequestTopic
                    {
                        Name = topicPartition.Topic,
                        PartitionIndexes = new List<int>()
                    };
                    leaderTopics.Add(topicEntry);
                }

                ((List<int>)topicEntry.PartitionIndexes).Add(topicPartition.Partition);
            }

            var result = new Dictionary<TopicPartition, DescribeProducersResultInfo>();

            foreach ((int leaderId, List<DescribeProducersRequestTopic>? topics) in partitionsByLeader)
            {
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(leaderId, attemptToken).ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;
                short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    Protocol.ApiKey.DescribeProducers,
                    DescribeProducersRequest.LowestSupportedVersion,
                    DescribeProducersRequest.HighestSupportedVersion);
                var request = new DescribeProducersRequest
                {
                    Topics = topics
                };

                DescribeProducersResponse response = await connection.SendAsync<DescribeProducersRequest, DescribeProducersResponse>(
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);

                foreach (DescribeProducersResponseTopic topic in response.Topics)
                {
                    foreach (DescribeProducersResponsePartition partition in topic.Partitions)
                    {
                        if (partition.ErrorCode.IsRetriable() || partition.ErrorCode.RequiresMetadataRefresh())
                        {
                            throw new KafkaException(partition.ErrorCode,
                                $"DescribeProducers failed for {topic.Name}-{partition.PartitionIndex}: {partition.ErrorCode}");
                        }

                        var topicPartition = new TopicPartition(topic.Name, partition.PartitionIndex);
                        result[topicPartition] = new DescribeProducersResultInfo
                        {
                            TopicPartition = topicPartition,
                            ErrorCode = partition.ErrorCode,
                            ErrorMessage = partition.ErrorMessage,
                            ActiveProducers = partition.ActiveProducers.Select(static producer => new ActiveProducerDescription
                            {
                                ProducerId = producer.ProducerId,
                                ProducerEpoch = producer.ProducerEpoch,
                                LastSequence = producer.LastSequence,
                                LastTimestamp = producer.LastTimestamp,
                                CoordinatorEpoch = producer.CoordinatorEpoch,
                                CurrentTransactionStartOffset = producer.CurrentTxnStartOffset
                            }).ToList()
                        };
                    }
                }
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<string, FenceProducersResultInfo>> FenceProducersAsync(
        IEnumerable<string> transactionalIds,
        FenceProducersOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transactionalIds);

        var transactionalIdList = transactionalIds.ToList();
        if (transactionalIdList.Count == 0)
        {
            return new Dictionary<string, FenceProducersResultInfo>();
        }

        if (options is not null)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(options.TimeoutMs);
        }

        int transactionTimeoutMs = options?.TimeoutMs ?? _options.RequestTimeoutMs;

        // Kept across attempts. Each InitProducerId bumps the producer epoch, so an ID whose fence
        // a coordinator already answered is not looked up or sent again: a second bump could fence
        // a producer that restarted after the first fence.
        var result = new Dictionary<string, FenceProducersResultInfo>(StringComparer.Ordinal);
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        try
        {
            return await FenceOutstandingProducersAsync().ConfigureAwait(false);
        }
        catch (Errors.KafkaTimeoutException) when (!cancellationToken.IsCancellationRequested && result.Count > 0)
        {
            // The deadline ended the call after some fences were answered. Throwing would discard
            // those results, and a caller retrying the whole call would fence them again. The
            // results are returned instead: an ID whose fence was in flight already carries its
            // unknown outcome, and an ID never sent is marked OPERATION_NOT_ATTEMPTED.
            foreach (string transactionalId in transactionalIdList)
            {
                result.TryAdd(transactionalId, new FenceProducersResultInfo
                {
                    TransactionalId = transactionalId,
                    ErrorCode = Protocol.ErrorCode.OperationNotAttempted
                });
            }

            return result;
        }

        // Fences the IDs without a result yet; answered IDs stay in the shared result.
        ValueTask<IReadOnlyDictionary<string, FenceProducersResultInfo>> FenceOutstandingProducersAsync()
        {
            return WithRetryAsync<IReadOnlyDictionary<string, FenceProducersResultInfo>>(async attemptToken =>
                {
                    await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
                    var idsByCoordinator = new Dictionary<int, List<string>>();
                    foreach (string transactionalId in transactionalIdList)
                    {
                        if (result.ContainsKey(transactionalId))
                        {
                            continue;
                        }

                        int coordinatorId = await FindTransactionCoordinatorAsync(transactionalId, attemptToken).ConfigureAwait(false);
                        if (!idsByCoordinator.TryGetValue(coordinatorId, out List<string>? ids))
                        {
                            ids = [];
                            idsByCoordinator[coordinatorId] = ids;
                        }

                        ids.Add(transactionalId);
                    }

                    foreach ((int coordinatorId, List<string>? ids) in idsByCoordinator)
                    {
                        using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, attemptToken).ConfigureAwait(false);
                        IKafkaConnection connection = connectionLease.Connection;
                        if (!_metadataManager.HasApiKey(connection, Protocol.ApiKey.InitProducerId))
                        {
                            throw new Errors.BrokerVersionException($"Broker {coordinatorId} does not support InitProducerId (API key 22).");
                        }

                        short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                            connection,
                            Protocol.ApiKey.InitProducerId,
                            InitProducerIdRequest.LowestSupportedVersion,
                            InitProducerIdRequest.HighestSupportedVersion);

                        foreach (string transactionalId in ids)
                        {
                            var request = new InitProducerIdRequest
                            {
                                TransactionalId = transactionalId,
                                TransactionTimeoutMs = transactionTimeoutMs,
                                ProducerId = -1,
                                ProducerEpoch = -1
                            };

                            InitProducerIdResponse response;
                            try
                            {
                                response = await SendObservingWriteAsync<InitProducerIdRequest, InitProducerIdResponse>(
                                    writeContext,
                                    connection,
                                    request,
                                    apiVersion,
                                    attemptToken).ConfigureAwait(false);
                            }
                            catch (Exception exception) when (writeContext.WriteStarted
                                && !cancellationToken.IsCancellationRequested
                                && (RetryHelper.IsRetriableRequestFailure(exception) || exception is OperationCanceledException))
                            {
                                // The fence may have applied, and every replay bumps the epoch again, which
                                // could fence a producer that restarted after the first fence. This ID's
                                // outcome is reported as unknown and it is not sent again; the other IDs
                                // continue on the retry.
                                result[transactionalId] = UnknownFenceOutcome(
                                    transactionalId,
                                    exception is OperationCanceledException
                                        ? Protocol.ErrorCode.RequestTimedOut
                                        : (exception as KafkaException)?.ErrorCode ?? Protocol.ErrorCode.NetworkException);
                                throw;
                            }

                            if (MayHaveAppliedDespiteError(response.ErrorCode))
                            {
                                result[transactionalId] = UnknownFenceOutcome(transactionalId, response.ErrorCode);
                                continue;
                            }

                            if (response.ErrorCode == Protocol.ErrorCode.ConcurrentTransactions)
                            {
                                throw new KafkaException(response.ErrorCode,
                                    $"FenceProducers is waiting for a concurrent transaction on transactional ID '{transactionalId}'.",
                                    isRetriable: true);
                            }

                            if (response.ErrorCode.IsRetriable() || response.ErrorCode.RequiresMetadataRefresh())
                            {
                                throw new KafkaException(response.ErrorCode,
                                    $"FenceProducers failed for transactional ID '{transactionalId}': {response.ErrorCode}");
                            }

                            result[transactionalId] = new FenceProducersResultInfo
                            {
                                TransactionalId = transactionalId,
                                ErrorCode = response.ErrorCode,
                                ProducerId = response.ProducerId,
                                ProducerEpoch = response.ProducerEpoch
                            };
                        }
                    }

                    return result;
                }, cancellationToken, OperationTimeoutBudget(transactionTimeoutMs), nameof(FenceProducersAsync));
        }
    }

    // A fence whose outcome is unknown: the error code says why, and no producer ID or epoch is
    // known. The call does not send it again.
    private static FenceProducersResultInfo UnknownFenceOutcome(string transactionalId, Protocol.ErrorCode errorCode)
    {
        return new()
        {
            TransactionalId = transactionalId,
            ErrorCode = errorCode,
            ProducerId = -1,
            ProducerEpoch = -1
        };
    }

    public async ValueTask<ForceTerminateTransactionResultInfo> ForceTerminateTransactionAsync(
        string transactionalId,
        ForceTerminateTransactionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionalId);
        if (options?.TimeoutMs is { } timeoutMs)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs);
        }

        // Validate the public operation against controller-only bootstrap before delegating
        // to the single-ID producer fencing path used by Kafka's Admin client, which
        // initializes the client under its own API deadline.
        if (_controllerMetadataManager is not null)
        {
            EnsureControllerOperationSupported(nameof(ForceTerminateTransactionAsync));
        }

        IReadOnlyDictionary<string, FenceProducersResultInfo> results = await FenceProducersAsync(
            [transactionalId],
            options?.TimeoutMs is { } configuredTimeoutMs
                ? new FenceProducersOptions { TimeoutMs = configuredTimeoutMs }
                : null,
            cancellationToken).ConfigureAwait(false);
        FenceProducersResultInfo result = results[transactionalId];
        return new ForceTerminateTransactionResultInfo
        {
            TransactionalId = result.TransactionalId,
            ErrorCode = result.ErrorCode,
            ProducerId = result.ProducerId,
            ProducerEpoch = result.ProducerEpoch
        };
    }

    public async ValueTask<AbortTransactionResultInfo> AbortTransactionAsync(
        AbortTransactionSpec transaction,
        AbortTransactionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        return await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            TopicPartition topicPartition = transaction.TopicPartition;
            using IDisposable? interest = await RefreshRoutingMetadataAsync([topicPartition.Topic], attemptToken).ConfigureAwait(false);
            BrokerNode? leaderNode = _metadataManager.Metadata.GetPartitionLeader(topicPartition.Topic, topicPartition.Partition);
            if (leaderNode is null)
            {
                throw new KafkaException(Protocol.ErrorCode.LeaderNotAvailable,
                    $"No leader available for {topicPartition.Topic}-{topicPartition.Partition}");
            }

            var request = new WriteTxnMarkersRequest
            {
                Markers =
                [
                    new WriteTxnMarkersRequestMarker
                    {
                        ProducerId = transaction.ProducerId,
                        ProducerEpoch = transaction.ProducerEpoch,
                        TransactionResult = false,
                        CoordinatorEpoch = transaction.CoordinatorEpoch,
                        Topics =
                        [
                            new WriteTxnMarkersRequestTopic
                            {
                                Name = topicPartition.Topic,
                                PartitionIndexes = [topicPartition.Partition]
                            }
                        ]
                    }
                ]
            };

            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(leaderNode.NodeId, attemptToken).ConfigureAwait(false);

            IKafkaConnection connection = connectionLease.Connection;
            if (!_metadataManager.HasApiKey(connection, Protocol.ApiKey.WriteTxnMarkers))
            {
                throw new Errors.BrokerVersionException($"Broker {leaderNode.NodeId} does not support WriteTxnMarkers (API key 27).");
            }

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.WriteTxnMarkers,
                WriteTxnMarkersRequest.LowestSupportedVersion,
                WriteTxnMarkersRequest.HighestSupportedVersion);
            WriteTxnMarkersResponse response = await connection.SendAsync<WriteTxnMarkersRequest, WriteTxnMarkersResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            WriteTxnMarkersResponsePartition partitionResult = FindAbortTransactionPartition(response, transaction);
            if (partitionResult.ErrorCode.IsRetriable() || partitionResult.ErrorCode.RequiresMetadataRefresh())
            {
                throw new KafkaException(partitionResult.ErrorCode,
                    $"AbortTransaction failed for {topicPartition.Topic}-{topicPartition.Partition}: {partitionResult.ErrorCode}");
            }

            return new AbortTransactionResultInfo
            {
                TopicPartition = topicPartition,
                ProducerId = transaction.ProducerId,
                ProducerEpoch = transaction.ProducerEpoch,
                CoordinatorEpoch = transaction.CoordinatorEpoch,
                ErrorCode = partitionResult.ErrorCode
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DeleteConsumerGroupsAsync(
        IEnumerable<string> groupIds,
        CancellationToken cancellationToken = default)
    {
        var groupIdList = groupIds.ToList();
        // Tracked per group because the groups span coordinators: a batch confirmed by one
        // coordinator is not resent when a later batch fails, and GROUP_ID_NOT_FOUND counts as
        // deleted only for groups whose batch may have reached its coordinator.
        var deletedGroups = new Dictionary<string, bool>(StringComparer.Ordinal);
        var ambiguousGroups = new HashSet<string>(StringComparer.Ordinal);
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);
        var retries = new BatchRetryTracker<string, bool>(
            deletedGroups,
            CreateRetryDeadline(nameof(DeleteConsumerGroupsAsync), Timeout.Infinite),
            failCallWhenExhausted: true);

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            // Find coordinator for each group and batch by coordinator. Every coordinator is tried
            // before a retry: one that is not ready or not reachable is retried until the deadline
            // and must not hold back the groups of the others.
            var groupsByCoordinator = new Dictionary<int, List<string>>();
            foreach (string groupId in groupIdList)
            {
                if (deletedGroups.ContainsKey(groupId))
                {
                    continue;
                }

                int coordinatorId;
                try
                {
                    coordinatorId = await FindGroupCoordinatorAsync(groupId, attemptToken).ConfigureAwait(false);
                }
                catch (Errors.GroupException exception) when (RetryHelper.IsCoordinatorUnavailable(exception))
                {
                    retries.Fail(groupId, exception, false);
                    continue;
                }

                if (!groupsByCoordinator.TryGetValue(coordinatorId, out List<string>? groups))
                {
                    groups = [];
                    groupsByCoordinator[coordinatorId] = groups;
                }

                groups.Add(groupId);
            }

            foreach ((int coordinatorId, List<string>? groups) in groupsByCoordinator)
            {
                DeleteGroupsResponse response;
                try
                {
                    response = await SendDeleteGroupsAsync(
                        coordinatorId, groups, retries, ambiguousGroups, writeContext, attemptToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (retries.IsRetriable(exception) && !attemptToken.IsCancellationRequested)
                {
                    foreach (string groupId in groups)
                    {
                        retries.Fail(groupId, exception, false);
                    }

                    continue;
                }

                // Record every confirmed deletion in the batch before reporting a failure, so a
                // retry resends only the groups still outstanding. A definitive error fails the
                // call now instead of waiting behind a sibling's retry.
                Errors.GroupException? definitiveFailure = null;
                foreach (DeleteGroupsResponseResult groupResult in response.Results)
                {
                    if (groupResult.ErrorCode == Protocol.ErrorCode.None ||
                        (groupResult.ErrorCode == Protocol.ErrorCode.GroupIdNotFound &&
                         ambiguousGroups.Contains(groupResult.GroupId)))
                    {
                        deletedGroups[groupResult.GroupId] = true;
                        continue;
                    }

                    if (MayHaveAppliedDespiteError(groupResult.ErrorCode))
                    {
                        ambiguousGroups.Add(groupResult.GroupId);
                    }

                    var groupFailure = new Errors.GroupException(groupResult.ErrorCode,
                        FormatDeleteGroupFailure("DeleteConsumerGroups", groupResult))
                    {
                        GroupId = groupResult.GroupId
                    };
                    if (groupResult.ErrorCode.IsRetriable())
                    {
                        retries.Fail(groupResult.GroupId, groupFailure, false);
                    }
                    else
                    {
                        definitiveFailure ??= groupFailure;
                    }
                }

                if (definitiveFailure is not null)
                {
                    throw definitiveFailure;
                }
            }

            retries.ThrowIfRetryNeeded();
        }, cancellationToken, isCounted: retries.IsCounted).ConfigureAwait(false);

        retries.ThrowIfExhausted();
    }

    // Marks the groups as ambiguous when the request fails after its write started: the coordinator
    // may have deleted them.
    private async ValueTask<DeleteGroupsResponse> SendDeleteGroupsAsync<TResult>(
        int coordinatorId,
        List<string> groups,
        BatchRetryTracker<string, TResult> retries,
        HashSet<string> ambiguousGroups,
        KafkaRequestWriteContext writeContext,
        CancellationToken cancellationToken)
    {
        using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, cancellationToken).ConfigureAwait(false);
        IKafkaConnection connection = connectionLease.Connection;
        short apiVersion = _metadataManager.GetNegotiatedApiVersion(
            connection,
            Protocol.ApiKey.DeleteGroups,
            DeleteGroupsRequest.LowestSupportedVersion,
            DeleteGroupsRequest.HighestSupportedVersion);

        retries.Sending(groups);
        try
        {
            return await SendObservingWriteAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                writeContext,
                connection,
                new DeleteGroupsRequest { GroupsNames = groups },
                apiVersion,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (writeContext.WriteStarted)
            {
                ambiguousGroups.UnionWith(groups);
            }

            throw;
        }
    }

    public async ValueTask<RemoveMembersFromConsumerGroupResult> RemoveMembersFromConsumerGroupAsync(
        string groupId,
        IEnumerable<ConsumerGroupMemberToRemove> members,
        RemoveMembersFromConsumerGroupOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentNullException.ThrowIfNull(members);

        ConsumerGroupMemberToRemove[] memberList = members.ToArray();
        if (memberList.Length == 0)
        {
            throw new ArgumentException("At least one static member is required.", nameof(members));
        }

        foreach (ConsumerGroupMemberToRemove member in memberList)
        {
            ArgumentNullException.ThrowIfNull(member);
            ArgumentException.ThrowIfNullOrWhiteSpace(member.GroupInstanceId);
        }

        if (memberList.Length > 1)
        {
#if NETSTANDARD2_0
            var identities = new HashSet<string>(StringComparer.Ordinal);
#else
            var identities = new HashSet<string>(memberList.Length, StringComparer.Ordinal);
#endif
            foreach (ConsumerGroupMemberToRemove member in memberList)
            {
                if (!identities.Add(member.GroupInstanceId))
                {
                    throw new ArgumentException("Static member group.instance.id values must be unique.", nameof(members));
                }
            }
        }

        options ??= new RemoveMembersFromConsumerGroupOptions();

        // A LeaveGroup that may have reached the coordinator is never replayed: a lost response
        // cannot prove which members left, and a replay could evict a replacement that joined
        // with the same group.instance.id meanwhile. Failures before the write are retried.
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);
        return await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            int coordinatorId = await FindGroupCoordinatorAsync(groupId, attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.LeaveGroup,
                LeaveGroupRequest.LowestSupportedVersion,
                LeaveGroupRequest.HighestSupportedVersion);
            var requestMembers = new LeaveGroupRequestMember[memberList.Length];
            for (int index = 0; index < memberList.Length; index++)
            {
                requestMembers[index] = new LeaveGroupRequestMember
                {
                    GroupInstanceId = memberList[index].GroupInstanceId,
                    Reason = apiVersion >= 5 ? options.Reason : null
                };
            }

            var request = new LeaveGroupRequest
            {
                GroupId = groupId,
                Members = requestMembers
            };

            LeaveGroupResponse response;
            try
            {
                response = await SendObservingWriteAsync<LeaveGroupRequest, LeaveGroupResponse>(
                    writeContext,
                    connection,
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (writeContext.WriteStarted
                && !cancellationToken.IsCancellationRequested
                && (RetryHelper.IsRetriableRequestFailure(exception) || exception is OperationCanceledException))
            {
                throw new KafkaException((exception as KafkaException)?.ErrorCode ?? Protocol.ErrorCode.NetworkException,
                    "LeaveGroup outcome is unknown after a request failure. Inspect group membership before retrying removal.",
                    isRetriable: false, exception);
            }

            if (MayHaveAppliedDespiteError(response.ErrorCode))
            {
                throw new KafkaException(response.ErrorCode,
                    "LeaveGroup outcome is unknown after an ambiguous answer. Inspect group membership before retrying removal.",
                    isRetriable: false);
            }

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw new Errors.GroupException(response.ErrorCode,
                    $"RemoveMembersFromConsumerGroup failed for group '{groupId}': {response.ErrorCode}")
                {
                    GroupId = groupId
                };
            }

            var results = new ConsumerGroupMemberRemovalResult[response.Members.Count];
            for (int index = 0; index < results.Length; index++)
            {
                LeaveGroupResponseMember member = response.Members[index];
                results[index] = new ConsumerGroupMemberRemovalResult
                {
                    MemberId = member.MemberId,
                    GroupInstanceId = member.GroupInstanceId
                        ?? (index < memberList.Length ? memberList[index].GroupInstanceId : string.Empty),
                    ErrorCode = member.ErrorCode
                };
            }

            return new RemoveMembersFromConsumerGroupResult
            {
                GroupId = groupId,
                Members = results
            };
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, long>> ListConsumerGroupOffsetsAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        cancellationToken.ThrowIfCancellationRequested();

        return await WithRetryAsync<IReadOnlyDictionary<TopicPartition, long>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            // Find group coordinator
            int coordinatorId = await FindGroupCoordinatorAsync(groupId, attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;

            var request = new OffsetFetchRequest
            {
                GroupId = groupId,
                Topics = null // Fetch all
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.OffsetFetch,
                OffsetFetchRequest.LowestSupportedVersion,
                OffsetFetchRequest.TopicIdVersion - 1); // Fetch-all has no request-local name-to-ID mapping.

            OffsetFetchResponse response = await connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            var result = new Dictionary<TopicPartition, long>();

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw ConsumerGroupOffsetQueryError(groupId, response.ErrorCode);
            }

            // v8+ uses Groups array; v0-v7 uses flat Topics
            IReadOnlyList<OffsetFetchResponseTopic>? topics = response.Topics;
            if (apiVersion >= 8)
            {
                OffsetFetchResponseGroup? matchedGroup = null;
                IReadOnlyList<OffsetFetchResponseGroup>? groups = response.Groups;
                for (int index = 0; index < (groups?.Count ?? 0); index++)
                {
                    OffsetFetchResponseGroup group = groups![index];
                    if (group.GroupId == groupId)
                    {
                        matchedGroup = group;
                        break;
                    }
                }

                if (matchedGroup is null)
                {
                    throw ConsumerGroupOffsetQueryError(groupId, Protocol.ErrorCode.UnknownServerError);
                }

                if (matchedGroup.ErrorCode != Protocol.ErrorCode.None)
                {
                    throw ConsumerGroupOffsetQueryError(groupId, matchedGroup.ErrorCode);
                }

                topics = matchedGroup.Topics;
            }

            if (topics is not null)
            {
                for (int topicIndex = 0; topicIndex < topics.Count; topicIndex++)
                {
                    OffsetFetchResponseTopic topic = topics[topicIndex];
                    IReadOnlyList<OffsetFetchResponsePartition> partitions = topic.Partitions;
                    for (int partitionIndex = 0; partitionIndex < partitions.Count; partitionIndex++)
                    {
                        OffsetFetchResponsePartition partition = partitions[partitionIndex];
                        if (partition.ErrorCode != Protocol.ErrorCode.None)
                        {
                            throw ConsumerGroupOffsetQueryError(groupId, partition.ErrorCode);
                        }

                        if (partition.CommittedOffset >= 0)
                        {
                            result[new TopicPartition(topic.Name, partition.PartitionIndex)] = partition.CommittedOffset;
                        }
                    }
                }
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask AlterConsumerGroupOffsetsAsync(
        string groupId,
        IEnumerable<TopicPartitionOffset> offsets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offsets);

        // A broker accepts a negative offset, and the group then has no committed offset for the partition.
        TopicPartitionOffset[] offsetList = offsets.ToArray();
        TopicPartitionOffsetValidator.Validate(offsetList, nameof(offsets));

        var topicOffsets = offsetList.GroupBy(o => o.Topic).Select(g => new OffsetCommitRequestTopic
        {
            Name = g.Key,
            Partitions = g.Select(o => new OffsetCommitRequestPartition
            {
                PartitionIndex = o.Partition,
                CommittedOffset = o.Offset,
                CommittedLeaderEpoch = o.LeaderEpoch,
                CommittedMetadata = o.Metadata
            }).ToList()
        }).ToList();

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            int coordinatorId = await FindGroupCoordinatorAsync(groupId, attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.OffsetCommit,
                OffsetCommitRequest.LowestSupportedVersion,
                OffsetCommitRequest.HighestSupportedVersion);

            OffsetTopicIdRequestMap? topicIdMap = null;
            using IDisposable? interest = apiVersion >= OffsetCommitRequest.TopicIdVersion
                ? await RefreshRoutingMetadataAsync(topicOffsets.Select(static topic => topic.Name), attemptToken).ConfigureAwait(false)
                : null;
            IReadOnlyList<OffsetCommitRequestTopic> requestTopics = topicOffsets;
            if (apiVersion >= OffsetCommitRequest.TopicIdVersion)
            {
                topicIdMap = new OffsetTopicIdRequestMap(_metadataManager.Metadata, topicOffsets.Count);
                var topicIdOffsets = new List<OffsetCommitRequestTopic>(topicOffsets.Count);
                foreach (OffsetCommitRequestTopic topic in topicOffsets)
                {
                    topicIdOffsets.Add(new OffsetCommitRequestTopic
                    {
                        Name = topic.Name,
                        TopicId = topicIdMap.AddTopic(topic.Name, "AlterConsumerGroupOffsets"),
                        Partitions = topic.Partitions
                    });
                }

                requestTopics = topicIdOffsets;
            }

            var request = new OffsetCommitRequest
            {
                GroupId = groupId,
                GenerationIdOrMemberEpoch = -1,
                MemberId = string.Empty,
                Topics = requestTopics
            };

            OffsetCommitResponse response = await connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            ClusterMetadataSnapshot? responseSnapshot = topicIdMap?.CaptureResponseSnapshot();

            // Check for errors
            foreach (OffsetCommitResponseTopic topic in response.Topics)
            {
                string topicName = topicIdMap is null
                    ? topic.Name
                    : topicIdMap.MatchResponseTopic(
                        topic.TopicId,
                        responseSnapshot!,
                        "AlterConsumerGroupOffsets",
                        responseMismatchIsRetriable: false);
                foreach (OffsetCommitResponsePartition partition in topic.Partitions)
                {
                    if (partition.ErrorCode != Protocol.ErrorCode.None)
                    {
                        throw new Errors.GroupException(partition.ErrorCode,
                            $"AlterConsumerGroupOffsets failed for {topicName}-{partition.PartitionIndex}: {partition.ErrorCode}");
                    }
                }
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, long>> DeleteRecordsAsync(
        IReadOnlyDictionary<TopicPartition, long> offsets,
        CancellationToken cancellationToken = default)
    {
        return await WithRetryAsync<IReadOnlyDictionary<TopicPartition, long>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using IDisposable? interest = await RefreshRoutingMetadataAsync(offsets.Keys.Select(static tp => tp.Topic), attemptToken).ConfigureAwait(false);

            // Group offsets by partition leader
            var partitionsByLeader = new Dictionary<int, List<(TopicPartition Tp, long Offset)>>();

            foreach ((TopicPartition tp, long offset) in offsets)
            {
                BrokerNode? leaderNode = _metadataManager.Metadata.GetPartitionLeader(tp.Topic, tp.Partition);
                if (leaderNode is null)
                {
                    throw new KafkaException(Protocol.ErrorCode.LeaderNotAvailable,
                        $"No leader available for {tp.Topic}-{tp.Partition}");
                }

                int leaderId = leaderNode.NodeId;
                if (!partitionsByLeader.TryGetValue(leaderId, out List<(TopicPartition Tp, long Offset)>? leaderOffsets))
                {
                    leaderOffsets = [];
                    partitionsByLeader[leaderId] = leaderOffsets;
                }

                leaderOffsets.Add((tp, offset));
            }

            var result = new Dictionary<TopicPartition, long>();

            foreach ((int leaderId, List<(TopicPartition Tp, long Offset)>? leaderOffsets) in partitionsByLeader)
            {
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(leaderId, attemptToken).ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;
                short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    Protocol.ApiKey.DeleteRecords,
                    DeleteRecordsRequest.LowestSupportedVersion,
                    DeleteRecordsRequest.HighestSupportedVersion);

                // Build topics array from offsets grouped by topic
                var topics = leaderOffsets
                    .GroupBy(o => o.Tp.Topic)
                    .Select(g => new DeleteRecordsRequestTopic
                    {
                        Name = g.Key,
                        Partitions = g.Select(o => new DeleteRecordsRequestPartition
                        {
                            PartitionIndex = o.Tp.Partition,
                            Offset = o.Offset
                        }).ToList()
                    }).ToList();

                var request = new DeleteRecordsRequest
                {
                    Topics = topics
                };

                DeleteRecordsResponse response = await connection.SendAsync<DeleteRecordsRequest, DeleteRecordsResponse>(
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);

                foreach (DeleteRecordsResponseTopic topic in response.Topics)
                {
                    foreach (DeleteRecordsResponsePartition partition in topic.Partitions)
                    {
                        var tp = new TopicPartition(topic.Name, partition.PartitionIndex);

                        if (partition.ErrorCode != Protocol.ErrorCode.None)
                        {
                            throw new KafkaException(partition.ErrorCode,
                                $"DeleteRecords failed for {tp.Topic}-{tp.Partition}: {partition.ErrorCode}");
                        }

                        result[tp] = partition.LowWatermark;
                    }
                }
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask CreatePartitionsAsync(
        IReadOnlyDictionary<string, int> newPartitionCounts,
        CancellationToken cancellationToken = default)
    {
        var topics = newPartitionCounts.Select(kvp => new CreatePartitionsTopic
        {
            Name = kvp.Key,
            Count = kvp.Value
        }).ToList();
        await CreatePartitionsCoreAsync(topics, 30000, false, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<bool> CreatePartitionsCoreAsync(
        IReadOnlyList<CreatePartitionsTopic> topics,
        int timeoutMs,
        bool validateOnly,
        CancellationToken cancellationToken)
    {
        // Tracked per topic: only a topic whose expansion may have reached the controller has a
        // later INVALID_PARTITIONS checked against metadata as a possible success.
        var ambiguousTopics = new HashSet<string>(StringComparer.Ordinal);
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        return WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken, nameof(CreatePartitionsAsync)).ConfigureAwait(false);
            if (topics.Count == 0)
            {
                return;
            }

            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.CreatePartitions, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;

            var request = new CreatePartitionsRequest
            {
                Topics = topics,
                TimeoutMs = timeoutMs,
                ValidateOnly = validateOnly
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.CreatePartitions,
                CreatePartitionsRequest.LowestSupportedVersion,
                CreatePartitionsRequest.HighestSupportedVersion);

            CreatePartitionsResponse response;
            try
            {
                response = await SendObservingWriteAsync<CreatePartitionsRequest, CreatePartitionsResponse>(
                    writeContext,
                    controller,
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch
            {
                if (!validateOnly && writeContext.WriteStarted)
                {
                    foreach (CreatePartitionsTopic topic in topics)
                    {
                        ambiguousTopics.Add(topic.Name);
                    }
                }

                throw;
            }

            // Settle every topic's answer before retrying: a definitive error fails the call now,
            // and only topics with a retriable answer are sent again. A sibling can already have
            // succeeded even when its result appears after a failure.
            KafkaException? definitiveFailure = null;
            KafkaException? retryFailure = null;
            HashSet<string>? retryTopics = null;
            foreach (CreatePartitionsResponseResult topicResult in response.Results)
            {
                if (topicResult.ErrorCode == Protocol.ErrorCode.None)
                {
                    continue;
                }

                if (topicResult.ErrorCode == Protocol.ErrorCode.InvalidPartitions &&
                    ambiguousTopics.Contains(topicResult.Name) &&
                    await TopicMatchesPartitionExpansionAsync(
                        GetRequestedPartitionExpansion(topics, topicResult.Name),
                        attemptToken).ConfigureAwait(false))
                {
                    continue;
                }

                var failure = new KafkaException(topicResult.ErrorCode,
                    $"CreatePartitions failed for topic '{topicResult.Name}': {topicResult.ErrorMessage ?? topicResult.ErrorCode.ToString()}");
                if (!topicResult.ErrorCode.IsRetriable())
                {
                    definitiveFailure ??= failure;
                    continue;
                }

                if (!validateOnly && MayHaveAppliedDespiteError(topicResult.ErrorCode))
                {
                    ambiguousTopics.Add(topicResult.Name);
                }

                (retryTopics ??= new HashSet<string>(StringComparer.Ordinal)).Add(topicResult.Name);
                retryFailure ??= failure;
            }

            if (definitiveFailure is not null)
            {
                throw definitiveFailure;
            }

            if (retryFailure is not null)
            {
                topics = topics.Where(topic => retryTopics!.Contains(topic.Name)).ToList();
                throw retryFailure;
            }

            topics = [];
        }, cancellationToken, OperationTimeoutBudget(timeoutMs), nameof(CreatePartitionsAsync));
    }

    public async ValueTask AlterPartitionReassignmentsAsync(
        IReadOnlyDictionary<TopicPartition, Optional<NewPartitionReassignment>> reassignments,
        AlterPartitionReassignmentsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reassignments);

        AlterPartitionReassignmentsOptions opts = options ?? new AlterPartitionReassignmentsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        List<AlterPartitionReassignmentsRequestTopic> topics = BuildAlterPartitionReassignmentTopics(reassignments);
        if (topics.Count == 0)
        {
            return;
        }

        // Materialize before retry so an ambiguous retriable failure resends the exact
        // same target/cancel operations. Some already-applied retries surface as
        // ReassignmentInProgress or NoReassignmentInProgress; those are tolerated only for a
        // partition whose change may have reached the controller. Tracked per partition.
        var ambiguousPartitions = new HashSet<TopicPartition>();
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            if (topics.Count == 0)
            {
                return;
            }

            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.AlterPartitionReassignments, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;

            var request = new AlterPartitionReassignmentsRequest
            {
                TimeoutMs = opts.TimeoutMs,
                AllowReplicationFactorChange = opts.AllowReplicationFactorChange,
                Topics = topics
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.AlterPartitionReassignments,
                AlterPartitionReassignmentsRequest.LowestSupportedVersion,
                AlterPartitionReassignmentsRequest.HighestSupportedVersion);

            AlterPartitionReassignmentsResponse response;
            try
            {
                response = await SendObservingWriteAsync<AlterPartitionReassignmentsRequest, AlterPartitionReassignmentsResponse>(
                    writeContext,
                    controller,
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch
            {
                if (writeContext.WriteStarted)
                {
                    AddReassignmentPartitions(ambiguousPartitions, topics);
                }

                throw;
            }

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                // A request-level answer covers every partition sent.
                if (IsToleratedReassignmentRetry(response.ErrorCode) &&
                    ContainsAllReassignmentPartitions(ambiguousPartitions, topics))
                {
                    return;
                }

                if (MayHaveAppliedDespiteError(response.ErrorCode))
                {
                    AddReassignmentPartitions(ambiguousPartitions, topics);
                }

                throw new KafkaException(response.ErrorCode,
                    $"AlterPartitionReassignments failed: {response.ErrorMessage ?? response.ErrorCode.ToString()}");
            }

            // Settle every partition's answer before retrying: a definitive error fails the call
            // now, and only partitions with a retriable answer are sent again.
            KafkaException? definitiveFailure = null;
            KafkaException? retryFailure = null;
            HashSet<TopicPartition>? retryPartitions = null;
            foreach (AlterPartitionReassignmentsResponseTopic topic in response.Responses)
            {
                foreach (AlterPartitionReassignmentsResponsePartition partition in topic.Partitions)
                {
                    var topicPartition = new TopicPartition(topic.Name, partition.PartitionIndex);
                    if (partition.ErrorCode == Protocol.ErrorCode.None ||
                        (IsToleratedReassignmentRetry(partition.ErrorCode) && ambiguousPartitions.Contains(topicPartition)))
                    {
                        continue;
                    }

                    var failure = new KafkaException(partition.ErrorCode,
                        $"AlterPartitionReassignments failed for {topic.Name}-{partition.PartitionIndex}: " +
                        $"{partition.ErrorMessage ?? partition.ErrorCode.ToString()}");
                    if (!partition.ErrorCode.IsRetriable())
                    {
                        definitiveFailure ??= failure;
                        continue;
                    }

                    if (MayHaveAppliedDespiteError(partition.ErrorCode))
                    {
                        ambiguousPartitions.Add(topicPartition);
                    }

                    (retryPartitions ??= []).Add(topicPartition);
                    retryFailure ??= failure;
                }
            }

            if (definitiveFailure is not null)
            {
                throw definitiveFailure;
            }

            if (retryFailure is not null)
            {
                topics = KeepReassignmentPartitions(topics, retryPartitions!);
                throw retryFailure;
            }

            topics = [];
        }, cancellationToken, OperationTimeoutBudget(opts.TimeoutMs)).ConfigureAwait(false);
    }

    private static void AddReassignmentPartitions(
        HashSet<TopicPartition> partitions,
        IReadOnlyList<AlterPartitionReassignmentsRequestTopic> topics)
    {
        foreach (AlterPartitionReassignmentsRequestTopic topic in topics)
        {
            foreach (AlterPartitionReassignmentsRequestPartition partition in topic.Partitions)
            {
                partitions.Add(new TopicPartition(topic.Name, partition.PartitionIndex));
            }
        }
    }

    private static bool ContainsAllReassignmentPartitions(
        HashSet<TopicPartition> partitions,
        IReadOnlyList<AlterPartitionReassignmentsRequestTopic> topics)
    {
        foreach (AlterPartitionReassignmentsRequestTopic topic in topics)
        {
            foreach (AlterPartitionReassignmentsRequestPartition partition in topic.Partitions)
            {
                if (!partitions.Contains(new TopicPartition(topic.Name, partition.PartitionIndex)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    // Only allocates on a partial failure, outside the successful admin request path.
    private static List<AlterPartitionReassignmentsRequestTopic> KeepReassignmentPartitions(
        IReadOnlyList<AlterPartitionReassignmentsRequestTopic> topics,
        HashSet<TopicPartition> keep)
    {
        var remaining = new List<AlterPartitionReassignmentsRequestTopic>(topics.Count);
        foreach (AlterPartitionReassignmentsRequestTopic topic in topics)
        {
            var partitions = new List<AlterPartitionReassignmentsRequestPartition>(topic.Partitions.Count);
            foreach (AlterPartitionReassignmentsRequestPartition partition in topic.Partitions)
            {
                if (keep.Contains(new TopicPartition(topic.Name, partition.PartitionIndex)))
                {
                    partitions.Add(partition);
                }
            }

            if (partitions.Count > 0)
            {
                remaining.Add(new AlterPartitionReassignmentsRequestTopic { Name = topic.Name, Partitions = partitions });
            }
        }

        return remaining;
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, PartitionReassignment>> ListPartitionReassignmentsAsync(
        IEnumerable<TopicPartition>? partitions = null,
        ListPartitionReassignmentsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ListPartitionReassignmentsOptions opts = options ?? new ListPartitionReassignmentsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        List<ListPartitionReassignmentsRequestTopic>? topics = partitions is null ? null : BuildListPartitionReassignmentTopics(partitions);

        return await WithRetryAsync<IReadOnlyDictionary<TopicPartition, PartitionReassignment>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken, nameof(ListPartitionReassignmentsAsync)).ConfigureAwait(false);
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.ListPartitionReassignments, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;

            var request = new ListPartitionReassignmentsRequest
            {
                TimeoutMs = opts.TimeoutMs,
                Topics = topics
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.ListPartitionReassignments,
                ListPartitionReassignmentsRequest.LowestSupportedVersion,
                ListPartitionReassignmentsRequest.HighestSupportedVersion);

            ListPartitionReassignmentsResponse response = await controller.SendAsync<ListPartitionReassignmentsRequest, ListPartitionReassignmentsResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw new KafkaException(response.ErrorCode,
                    $"ListPartitionReassignments failed: {response.ErrorMessage ?? response.ErrorCode.ToString()}");
            }

            var result = new Dictionary<TopicPartition, PartitionReassignment>();
            foreach (ListPartitionReassignmentsResponseTopic topic in response.Topics)
            {
                foreach (OngoingPartitionReassignmentData partition in topic.Partitions)
                {
                    result[new TopicPartition(topic.Name, partition.PartitionIndex)] = new PartitionReassignment
                    {
                        Replicas = partition.Replicas,
                        AddingReplicas = partition.AddingReplicas,
                        RemovingReplicas = partition.RemovingReplicas
                    };
                }
            }

            return result;
        }, cancellationToken, OperationTimeoutBudget(opts.TimeoutMs)).ConfigureAwait(false);
    }

    private static List<AlterPartitionReassignmentsRequestTopic> BuildAlterPartitionReassignmentTopics(
        IReadOnlyDictionary<TopicPartition, Optional<NewPartitionReassignment>> reassignments)
    {
        return reassignments
            .Select(kvp =>
            {
                ValidateTopicPartition(kvp.Key);
                IReadOnlyList<int>? targetReplicas = kvp.Value.HasValue ? kvp.Value.Value.TargetReplicas : null;
                return new
                {
                    TopicPartition = kvp.Key,
                    Replicas = targetReplicas is { Count: > 0 } ? targetReplicas.ToList() : null
                };
            })
            .GroupBy(item => item.TopicPartition.Topic)
            .Select(group => new AlterPartitionReassignmentsRequestTopic
            {
                Name = group.Key,
                Partitions = group
                    .OrderBy(item => item.TopicPartition.Partition)
                    .Select(item => new AlterPartitionReassignmentsRequestPartition
                    {
                        PartitionIndex = item.TopicPartition.Partition,
                        Replicas = item.Replicas
                    })
                    .ToList()
            })
            .ToList();
    }

    private static List<ListPartitionReassignmentsRequestTopic> BuildListPartitionReassignmentTopics(
        IEnumerable<TopicPartition> partitions)
    {
        return partitions
            .Select(partition =>
            {
                ValidateTopicPartition(partition);
                return partition;
            })
            .GroupBy(partition => partition.Topic)
            .Select(group => new ListPartitionReassignmentsRequestTopic
            {
                Name = group.Key,
                PartitionIndexes = group.Select(partition => partition.Partition).Order().ToList()
            })
            .ToList();
    }

    private static void ValidateTopicPartition(TopicPartition topicPartition)
    {
        ArgumentException.ThrowIfNullOrEmpty(topicPartition.Topic);
        if (topicPartition.Partition < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(topicPartition), topicPartition.Partition, "Partition index must not be negative.");
        }
    }

    private static bool IsToleratedReassignmentRetry(Protocol.ErrorCode errorCode)
    {
        return errorCode is Protocol.ErrorCode.ReassignmentInProgress or Protocol.ErrorCode.NoReassignmentInProgress;
    }

    public async ValueTask<IReadOnlyDictionary<string, IReadOnlyList<ScramCredentialInfo>>> DescribeUserScramCredentialsAsync(
        IEnumerable<string>? users = null,
        DescribeUserScramCredentialsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int timeoutMs = (options ?? new DescribeUserScramCredentialsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        var usersList = users?.Select(u => new UserName { Name = u }).ToList();

        return await WithRetryAsync<IReadOnlyDictionary<string, IReadOnlyList<ScramCredentialInfo>>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.DescribeUserScramCredentials, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;

            var request = new DescribeUserScramCredentialsRequest
            {
                Users = usersList
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.DescribeUserScramCredentials,
                DescribeUserScramCredentialsRequest.LowestSupportedVersion,
                DescribeUserScramCredentialsRequest.HighestSupportedVersion);

            DescribeUserScramCredentialsResponse response = await controller.SendAsync<DescribeUserScramCredentialsRequest, DescribeUserScramCredentialsResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            // Check top-level error
            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw new KafkaException(response.ErrorCode,
                    $"DescribeUserScramCredentials failed: {response.ErrorMessage ?? response.ErrorCode.ToString()}");
            }

            var result = new Dictionary<string, IReadOnlyList<ScramCredentialInfo>>();

            foreach (DescribeUserScramCredentialsResult userResult in response.Results)
            {
                // A named user without credentials is absent from the result, not a failed request.
                if (userResult.ErrorCode == Protocol.ErrorCode.ResourceNotFound)
                {
                    continue;
                }

                if (userResult.ErrorCode != Protocol.ErrorCode.None)
                {
                    throw new KafkaException(userResult.ErrorCode,
                        $"DescribeUserScramCredentials failed for user '{userResult.User}': {userResult.ErrorMessage ?? userResult.ErrorCode.ToString()}");
                }

                var credentials = userResult.CredentialInfos
                    .Select(c => new ScramCredentialInfo
                    {
                        Mechanism = (ScramMechanism)c.Mechanism,
                        Iterations = c.Iterations
                    })
                    .ToList();

                result[userResult.User] = credentials;
            }

            return result;
        }, cancellationToken, timeoutMs).ConfigureAwait(false);
    }

    public async ValueTask AlterUserScramCredentialsAsync(
        IEnumerable<UserScramCredentialAlteration> alterations,
        AlterUserScramCredentialsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int timeoutMs = (options ?? new AlterUserScramCredentialsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        // Materialize before retry to avoid re-enumeration of potentially lazy sequences
        var deletions = new List<ScramCredentialDeletion>();
        var upsertions = new List<ScramCredentialUpsertion>();

        foreach (UserScramCredentialAlteration alteration in alterations)
        {
            switch (alteration)
            {
                case UserScramCredentialDeletion deletion:
                    deletions.Add(new ScramCredentialDeletion
                    {
                        Name = deletion.User,
                        Mechanism = (byte)deletion.Mechanism
                    });
                    break;

                case UserScramCredentialUpsertion upsertion:
                    byte[] salt = upsertion.Salt ?? RandomNumberGenerator.GetBytes(32);
                    byte[] saltedPassword = ComputeSaltedPassword(
                        upsertion.Password,
                        salt,
                        upsertion.Iterations,
                        upsertion.Mechanism);

                    upsertions.Add(new ScramCredentialUpsertion
                    {
                        Name = upsertion.User,
                        Mechanism = (byte)upsertion.Mechanism,
                        Iterations = upsertion.Iterations,
                        Salt = salt,
                        SaltedPassword = saltedPassword
                    });
                    break;
            }
        }

        // A deletion replayed after a lost response finds nothing to delete and the broker
        // answers RESOURCE_NOT_FOUND for that user. That answer is tolerated only after a send
        // that may have applied, and only for a user whose alterations are all deletions: the
        // broker rejects a user's alterations together, so for a user that also has an upsertion
        // it cannot tell "the lost request applied everything" from "the lost request was
        // rejected and the upsertion never applied". A credential deleted concurrently by another
        // client is also reported as success.
        HashSet<string>? deletionOnlyUsers = null;
        foreach (ScramCredentialDeletion deletion in deletions)
        {
            (deletionOnlyUsers ??= new HashSet<string>(StringComparer.Ordinal)).Add(deletion.Name);
        }

        if (deletionOnlyUsers is not null)
        {
            foreach (ScramCredentialUpsertion upsertion in upsertions)
            {
                deletionOnlyUsers.Remove(upsertion.Name);
            }
        }
        // Tracked per user: only a user whose alterations may have reached the controller turns a
        // later RESOURCE_NOT_FOUND into success. Users settled by an earlier answer are not sent
        // again.
        var pendingUsers = new HashSet<string>(StringComparer.Ordinal);
        foreach (ScramCredentialDeletion deletion in deletions)
        {
            pendingUsers.Add(deletion.Name);
        }

        foreach (ScramCredentialUpsertion upsertion in upsertions)
        {
            pendingUsers.Add(upsertion.Name);
        }

        var ambiguousUsers = new HashSet<string>(StringComparer.Ordinal);
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            if (pendingUsers.Count == 0)
            {
                return;
            }

            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.AlterUserScramCredentials, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;

            var request = new AlterUserScramCredentialsRequest
            {
                Deletions = deletions.Where(deletion => pendingUsers.Contains(deletion.Name)).ToList(),
                Upsertions = upsertions.Where(upsertion => pendingUsers.Contains(upsertion.Name)).ToList()
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.AlterUserScramCredentials,
                AlterUserScramCredentialsRequest.LowestSupportedVersion,
                AlterUserScramCredentialsRequest.HighestSupportedVersion);

            AlterUserScramCredentialsResponse response;
            try
            {
                response = await SendObservingWriteAsync<AlterUserScramCredentialsRequest, AlterUserScramCredentialsResponse>(
                    writeContext,
                    controller,
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch
            {
                if (writeContext.WriteStarted)
                {
                    ambiguousUsers.UnionWith(pendingUsers);
                }

                throw;
            }

            // Settle every user's answer before retrying: a definitive error fails the call now,
            // and only users with a retriable answer are sent again.
            KafkaException? definitiveFailure = null;
            KafkaException? retryFailure = null;
            foreach (AlterUserScramCredentialsResult result in response.Results)
            {
                if (result.ErrorCode == Protocol.ErrorCode.None ||
                    (result.ErrorCode == Protocol.ErrorCode.ResourceNotFound &&
                     ambiguousUsers.Contains(result.User) &&
                     deletionOnlyUsers?.Contains(result.User) == true))
                {
                    pendingUsers.Remove(result.User);
                    continue;
                }

                var failure = new KafkaException(result.ErrorCode,
                    $"AlterUserScramCredentials failed for user '{result.User}': {result.ErrorMessage ?? result.ErrorCode.ToString()}");
                if (!result.ErrorCode.IsRetriable())
                {
                    definitiveFailure ??= failure;
                    continue;
                }

                if (MayHaveAppliedDespiteError(result.ErrorCode))
                {
                    ambiguousUsers.Add(result.User);
                }

                retryFailure ??= failure;
            }

            if (definitiveFailure is not null)
            {
                throw definitiveFailure;
            }

            if (retryFailure is not null)
            {
                throw retryFailure;
            }

            pendingUsers.Clear();
        }, cancellationToken, timeoutMs).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>>> DescribeClientQuotasAsync(
        ClientQuotaFilter filter,
        DescribeClientQuotasOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        int timeoutMs = (options ?? new DescribeClientQuotasOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        List<DescribeClientQuotasRequestComponent> components = BuildDescribeClientQuotaComponents(filter);

        return await WithRetryAsync<IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease connectionLease = await LeaseBrokerOrControllerConnectionAsync(
                Protocol.ApiKey.DescribeClientQuotas,
                attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;

            var request = new DescribeClientQuotasRequest
            {
                Components = components,
                Strict = filter.Strict
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.DescribeClientQuotas,
                DescribeClientQuotasRequest.LowestSupportedVersion,
                DescribeClientQuotasRequest.HighestSupportedVersion);

            DescribeClientQuotasResponse response = await connection.SendAsync<DescribeClientQuotasRequest, DescribeClientQuotasResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw new KafkaException(response.ErrorCode,
                    $"DescribeClientQuotas failed: {response.ErrorMessage ?? response.ErrorCode.ToString()}");
            }

            var result = new Dictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>>();
            foreach (DescribeClientQuotasResponseEntry entry in response.Entries ?? [])
            {
                ClientQuotaEntity entity = MapClientQuotaEntity(entry.Entity);
                result[entity] = MapClientQuotaValues(entry.Values);
            }

            return result;
        }, cancellationToken, timeoutMs).ConfigureAwait(false);
    }

    public async ValueTask AlterClientQuotasAsync(
        IEnumerable<ClientQuotaAlteration> alterations,
        AlterClientQuotasOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alterations);
        int timeoutMs = (options ?? new AlterClientQuotasOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        AlterClientQuotasOptions opts = options ?? new AlterClientQuotasOptions();

        // Materialize before retry so an ambiguous retriable failure resends the exact
        // same final-value set/remove operations.
        var entries = alterations.Select(BuildAlterClientQuotaEntry).ToList();
        if (entries.Count == 0)
        {
            return;
        }

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease connectionLease = await LeaseBrokerOrControllerConnectionAsync(
                Protocol.ApiKey.AlterClientQuotas,
                attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;

            var request = new AlterClientQuotasRequest
            {
                Entries = entries,
                ValidateOnly = opts.ValidateOnly
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.AlterClientQuotas,
                AlterClientQuotasRequest.LowestSupportedVersion,
                AlterClientQuotasRequest.HighestSupportedVersion);

            AlterClientQuotasResponse response = await connection.SendAsync<AlterClientQuotasRequest, AlterClientQuotasResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            foreach (AlterClientQuotasResponseEntry entry in response.Entries)
            {
                if (entry.ErrorCode != Protocol.ErrorCode.None)
                {
                    throw new KafkaException(entry.ErrorCode,
                        $"AlterClientQuotas failed for entity '{MapClientQuotaEntity(entry.Entity)}': " +
                        $"{entry.ErrorMessage ?? entry.ErrorCode.ToString()}");
                }
            }
        }, cancellationToken, timeoutMs).ConfigureAwait(false);
    }

    private static List<DescribeClientQuotasRequestComponent> BuildDescribeClientQuotaComponents(ClientQuotaFilter filter)
    {
        if (filter.Components is null)
        {
            throw new ArgumentException("Client quota filter components must not be null.", nameof(filter));
        }

        return filter.Components.Select(component =>
        {
            ArgumentNullException.ThrowIfNull(component);
            component.Validate();
            return new DescribeClientQuotasRequestComponent
            {
                EntityType = ClientQuotaEntityTypeNames.ToProtocolName(component.EntityType),
                MatchType = (sbyte)component.MatchType,
                Match = component.Match
            };
        }).ToList();
    }

    private static AlterClientQuotasRequestEntry BuildAlterClientQuotaEntry(ClientQuotaAlteration alteration)
    {
        ArgumentNullException.ThrowIfNull(alteration);
        alteration.Validate();

        return new AlterClientQuotasRequestEntry
        {
            Entity = alteration.Entity.Components.Select(component =>
            {
                ArgumentNullException.ThrowIfNull(component);
                return new AlterClientQuotasEntityData
                {
                    EntityType = ClientQuotaEntityTypeNames.ToProtocolName(component.EntityType),
                    EntityName = component.Name
                };
            }).ToList(),
            Ops = alteration.Operations.Select(operation =>
            {
                ArgumentNullException.ThrowIfNull(operation);
                ArgumentException.ThrowIfNullOrEmpty(operation.Key);

                return new AlterClientQuotasOpData
                {
                    Key = operation.Key,
                    Value = operation.Value,
                    Remove = operation.Remove
                };
            }).ToList()
        };
    }

    private static IReadOnlyDictionary<string, double> MapClientQuotaValues(IReadOnlyList<DescribeClientQuotasValueData> values)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (DescribeClientQuotasValueData value in values)
        {
            result[value.Key] = value.Value;
        }

        return result;
    }

    private static ClientQuotaEntity MapClientQuotaEntity(IReadOnlyList<DescribeClientQuotasEntityData> entity)
    {
        return MapClientQuotaEntity(entity, static e => (e.EntityType, e.EntityName));
    }

    private static ClientQuotaEntity MapClientQuotaEntity(IReadOnlyList<AlterClientQuotasEntityData> entity)
    {
        return MapClientQuotaEntity(entity, static e => (e.EntityType, e.EntityName));
    }

    private static ClientQuotaEntity MapClientQuotaEntity<T>(
        IEnumerable<T> entity,
        Func<T, (string EntityType, string? EntityName)> selector)
    {
        return new()
        {
            Components = entity.Select(component =>
            {
                (string entityType, string? entityName) = selector(component);
                return new ClientQuotaEntityComponent
                {
                    EntityType = ClientQuotaEntityTypeNames.FromProtocolName(entityType),
                    Name = entityName
                };
            }).ToList()
        };
    }

    private async ValueTask<KafkaConnectionLease> LeaseAnyBrokerConnectionAsync(CancellationToken cancellationToken)
    {
        return await _connectionPool.LeaseConnectionAsync(GetAnyBrokerNodeId(), cancellationToken).ConfigureAwait(false);
    }

    private int GetAnyBrokerNodeId()
    {
        if (_controllerMetadataManager is not null)
        {
            throw new KafkaException(
                Protocol.ErrorCode.UnsupportedEndpointType,
                "This Admin API requires broker bootstrap endpoints and cannot use controller bootstrap endpoints.");
        }

        IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
        if (brokers.Count == 0)
        {
            throw new InvalidOperationException("No brokers available");
        }

        return brokers[0].NodeId;
    }

    private ValueTask<KafkaConnectionLease> LeaseBrokerOrControllerConnectionAsync(
        Protocol.ApiKey apiKey,
        CancellationToken cancellationToken)
    {
        return _controllerMetadataManager is null
            ? LeaseAnyBrokerConnectionAsync(cancellationToken)
            : LeaseControllerAsync(apiKey, cancellationToken);
    }

    /// <summary>
    /// Groups config resources by the node that must answer them. On broker bootstrap a broker only answers
    /// <c>Broker(id)</c> and <c>BrokerLogger(id)</c> for its own node ID, so those go to node <c>id</c>; every
    /// other resource goes to any broker (key -1). Controller bootstrap keeps one group routed by
    /// <see cref="LeaseConfigEndpointAsync"/>.
    /// </summary>
    private Dictionary<int, List<ConfigResource>> GroupConfigResourcesByEndpoint(IEnumerable<ConfigResource> resources)
    {
        var groups = new Dictionary<int, List<ConfigResource>>();
        foreach (ConfigResource resource in resources)
        {
            int endpoint = -1;
            if (_controllerMetadataManager is null &&
                (resource.Type == ConfigResourceType.BrokerLogger ||
                 (resource.Type == ConfigResourceType.Broker && resource.Name.Length != 0)) &&
                !int.TryParse(resource.Name, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out endpoint))
            {
                throw new ArgumentException(
                    $"{resource.Type} resource '{resource.Name}' must identify a broker node ID.",
                    nameof(resources));
            }

            if (!groups.TryGetValue(endpoint, out List<ConfigResource>? group))
            {
                groups.Add(endpoint, group = []);
            }

            group.Add(resource);
        }

        return groups;
    }

    private async ValueTask<KafkaConnectionLease> LeaseConfigEndpointAsync(
        int endpoint,
        IEnumerable<ConfigResource> resources,
        Protocol.ApiKey apiKey,
        CancellationToken cancellationToken)
    {
        if (_controllerMetadataManager is null)
        {
            return endpoint < 0
                ? await LeaseAnyBrokerConnectionAsync(cancellationToken).ConfigureAwait(false)
                : await _connectionPool.LeaseConnectionAsync(endpoint, cancellationToken).ConfigureAwait(false);
        }

        ControllerMetadataManager.EnsureSupported(apiKey);
        int? requestedControllerId = null;
        foreach (ConfigResource resource in resources)
        {
            if (resource.Type != ConfigResourceType.BrokerLogger)
            {
                continue;
            }

            if (!int.TryParse(resource.Name, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int controllerId))
            {
                throw new ArgumentException(
                    $"BrokerLogger resource '{resource.Name}' must identify a controller node ID.",
                    nameof(resources));
            }

            if (requestedControllerId is { } existingControllerId && existingControllerId != controllerId)
            {
                throw new ArgumentException(
                    "One controller-bootstrap config request cannot target multiple controller log endpoints.",
                    nameof(resources));
            }

            requestedControllerId = controllerId;
        }

        return requestedControllerId is { } targetControllerId
            ? await _controllerMetadataManager.LeaseControllerAsync(targetControllerId, apiKey, cancellationToken)
                .ConfigureAwait(false)
            : await _controllerMetadataManager.LeaseActiveControllerAsync(apiKey, cancellationToken)
                .ConfigureAwait(false);
    }

    public async ValueTask<DelegationToken> CreateDelegationTokenAsync(
        DelegationTokenPrincipal? owner = null,
        IEnumerable<DelegationTokenPrincipal>? renewers = null,
        TimeSpan? maxLifetime = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var renewerList = renewers?.ToList();
        var protocolRenewers = renewerList?.Select(ToProtocolPrincipal).ToList();
        DelegationTokenPrincipalData? ownerPrincipal = owner is { } value ? ToProtocolPrincipal(value) : null;
        long maxLifetimeMs = ToKafkaMilliseconds(maxLifetime, nameof(maxLifetime));

        // CreateDelegationToken has no client idempotency key; do not auto-retry after the broker may have minted a token.
        using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.CreateDelegationToken, cancellationToken).ConfigureAwait(false);
        IKafkaConnection controller = controllerLease.Connection;
        var request = new CreateDelegationTokenRequest
        {
            Owner = ownerPrincipal,
            Renewers = protocolRenewers,
            MaxLifetimeMs = maxLifetimeMs
        };

        short apiVersion = _metadataManager.GetNegotiatedApiVersion(
            controller,
            Protocol.ApiKey.CreateDelegationToken,
            CreateDelegationTokenRequest.LowestSupportedVersion,
            CreateDelegationTokenRequest.HighestSupportedVersion);

        if (ownerPrincipal is not null && apiVersion < 3)
        {
            throw new NotSupportedException("CreateDelegationToken owner override requires CreateDelegationToken API v3 or later.");
        }

        CreateDelegationTokenResponse response = await controller.SendAsync<CreateDelegationTokenRequest, CreateDelegationTokenResponse>(
            request,
            apiVersion,
            cancellationToken).ConfigureAwait(false);

        if (response.ErrorCode != Protocol.ErrorCode.None)
        {
            throw KafkaException.FromErrorCode(response.ErrorCode, $"CreateDelegationToken failed: {response.ErrorCode}");
        }

        return MapDelegationToken(response, renewerList);
    }

    public async ValueTask<DateTimeOffset> RenewDelegationTokenAsync(
        byte[] hmac,
        TimeSpan? renewPeriod = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hmac);

        long renewPeriodMs = ToKafkaMilliseconds(renewPeriod, nameof(renewPeriod));

        // A replay after a lost response renews again from the broker's later clock, which is the
        // result a successful call made at that moment would have had. The broker caps the expiry
        // at the token's maximum lifetime and the returned expiry is the one in effect.
        return await WithRetryAsync<DateTimeOffset>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.RenewDelegationToken, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;
            var request = new RenewDelegationTokenRequest
            {
                Hmac = hmac,
                RenewPeriodMs = renewPeriodMs
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.RenewDelegationToken,
                RenewDelegationTokenRequest.LowestSupportedVersion,
                RenewDelegationTokenRequest.HighestSupportedVersion);

            RenewDelegationTokenResponse response = await controller.SendAsync<RenewDelegationTokenRequest, RenewDelegationTokenResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw KafkaException.FromErrorCode(response.ErrorCode, $"RenewDelegationToken failed: {response.ErrorCode}");
            }

            return FromUnixTimeMilliseconds(response.ExpiryTimestampMs);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<DateTimeOffset> ExpireDelegationTokenAsync(
        byte[] hmac,
        TimeSpan? expiryTimePeriod = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hmac);

        long expiryTimePeriodMs = ToKafkaMilliseconds(expiryTimePeriod, nameof(expiryTimePeriod));

        // A negative period expires the token immediately and the broker deletes it, so a replay
        // after a lost response answers DELEGATION_TOKEN_NOT_FOUND. After a send that may have
        // applied, that answer means the token is gone as requested; it expired no later than
        // now. A replay with a non-negative period only moves the expiry and needs no handling.
        bool expireMayHaveApplied = false;
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        return await WithRetryAsync<DateTimeOffset>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            bool isRetryAttempt = expireMayHaveApplied;
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.ExpireDelegationToken, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;
            var request = new ExpireDelegationTokenRequest
            {
                Hmac = hmac,
                ExpiryTimePeriodMs = expiryTimePeriodMs
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.ExpireDelegationToken,
                ExpireDelegationTokenRequest.LowestSupportedVersion,
                ExpireDelegationTokenRequest.HighestSupportedVersion);

            ExpireDelegationTokenResponse response;
            try
            {
                response = await SendObservingWriteAsync<ExpireDelegationTokenRequest, ExpireDelegationTokenResponse>(
                    writeContext,
                    controller,
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch
            {
                expireMayHaveApplied |= writeContext.WriteStarted;
                throw;
            }

            if (isRetryAttempt &&
                expiryTimePeriodMs < 0 &&
                response.ErrorCode == Protocol.ErrorCode.DelegationTokenNotFound)
            {
                return DateTimeOffset.UtcNow;
            }

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                if (MayHaveAppliedDespiteError(response.ErrorCode))
                {
                    expireMayHaveApplied = true;
                }

                throw KafkaException.FromErrorCode(response.ErrorCode, $"ExpireDelegationToken failed: {response.ErrorCode}");
            }

            return FromUnixTimeMilliseconds(response.ExpiryTimestampMs);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<DelegationToken>> DescribeDelegationTokensAsync(
        IEnumerable<DelegationTokenPrincipal>? owners = null,
        CancellationToken cancellationToken = default)
    {
        var ownerList = owners?.Select(ToProtocolPrincipal).ToList();

        return await WithRetryAsync<IReadOnlyList<DelegationToken>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.DescribeDelegationToken, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;
            var request = new DescribeDelegationTokenRequest
            {
                Owners = ownerList
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.DescribeDelegationToken,
                DescribeDelegationTokenRequest.LowestSupportedVersion,
                DescribeDelegationTokenRequest.HighestSupportedVersion);

            DescribeDelegationTokenResponse response = await controller.SendAsync<DescribeDelegationTokenRequest, DescribeDelegationTokenResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw KafkaException.FromErrorCode(response.ErrorCode, $"DescribeDelegationTokens failed: {response.ErrorCode}");
            }

            return response.Tokens.Select(MapDelegationToken).ToList();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static long ToKafkaMilliseconds(TimeSpan? value, string parameterName)
    {
        if (value is null)
        {
            return -1;
        }

        if (value.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(parameterName, "Duration cannot be negative.");
        }

        return checked((long)value.Value.TotalMilliseconds);
    }

    private static DelegationTokenPrincipalData ToProtocolPrincipal(DelegationTokenPrincipal principal)
    {
        return new()
        {
            PrincipalType = principal.PrincipalType,
            PrincipalName = principal.PrincipalName
        };
    }

    private static DelegationToken MapDelegationToken(
        CreateDelegationTokenResponse response,
        IReadOnlyList<DelegationTokenPrincipal>? renewers)
    {
        DelegationTokenPrincipal? requester = response.TokenRequesterPrincipalType is not null && response.TokenRequesterPrincipalName is not null
            ? new DelegationTokenPrincipal(response.TokenRequesterPrincipalType, response.TokenRequesterPrincipalName)
            : (DelegationTokenPrincipal?)null;

        return new DelegationToken
        {
            Owner = new DelegationTokenPrincipal(response.PrincipalType, response.PrincipalName),
            TokenRequester = requester,
            IssueTimestamp = FromUnixTimeMilliseconds(response.IssueTimestampMs),
            ExpiryTimestamp = FromUnixTimeMilliseconds(response.ExpiryTimestampMs),
            MaxTimestamp = FromUnixTimeMilliseconds(response.MaxTimestampMs),
            TokenId = response.TokenId,
            Hmac = response.Hmac,
            Renewers = renewers ?? []
        };
    }

    private static DelegationToken MapDelegationToken(DescribedDelegationTokenData token)
    {
        DelegationTokenPrincipal? requester = token.TokenRequesterPrincipalType is not null && token.TokenRequesterPrincipalName is not null
            ? new DelegationTokenPrincipal(token.TokenRequesterPrincipalType, token.TokenRequesterPrincipalName)
            : (DelegationTokenPrincipal?)null;

        return new DelegationToken
        {
            Owner = new DelegationTokenPrincipal(token.PrincipalType, token.PrincipalName),
            TokenRequester = requester,
            IssueTimestamp = FromUnixTimeMilliseconds(token.IssueTimestampMs),
            ExpiryTimestamp = FromUnixTimeMilliseconds(token.ExpiryTimestampMs),
            MaxTimestamp = FromUnixTimeMilliseconds(token.MaxTimestampMs),
            TokenId = token.TokenId,
            Hmac = token.Hmac,
            Renewers = token.Renewers
                .Select(r => new DelegationTokenPrincipal(r.PrincipalType, r.PrincipalName))
                .ToList()
        };
    }

    private static DateTimeOffset FromUnixTimeMilliseconds(long milliseconds)
    {
        return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
    }

    private static byte[] ComputeSaltedPassword(string password, byte[] salt, int iterations, ScramMechanism mechanism)
    {
        HashAlgorithmName hashAlgorithm = mechanism == ScramMechanism.ScramSha256
            ? HashAlgorithmName.SHA256
            : HashAlgorithmName.SHA512;

        int hashSize = mechanism == ScramMechanism.ScramSha256 ? 32 : 64;

        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            iterations,
            hashAlgorithm,
            hashSize);
    }

    public async ValueTask<IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>>> DescribeConfigsAsync(
        IEnumerable<ConfigResource> resources,
        DescribeConfigsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        DescribeConfigsOptions opts = options ?? new DescribeConfigsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        Dictionary<int, List<ConfigResource>> groups = GroupConfigResourcesByEndpoint(resources);

        return await WithRetryAsync<IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken, nameof(DescribeConfigsAsync)).ConfigureAwait(false);
            var result = new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>>();
            foreach (KeyValuePair<int, List<ConfigResource>> group in groups)
            {
                await DescribeConfigsOnEndpointAsync(group.Key, group.Value, opts, result, attemptToken).ConfigureAwait(false);
            }

            return result;
        }, cancellationToken, opts.TimeoutMs).ConfigureAwait(false);
    }

    private async ValueTask DescribeConfigsOnEndpointAsync(
        int endpoint,
        List<ConfigResource> resourceList,
        DescribeConfigsOptions opts,
        Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>> result,
        CancellationToken attemptToken)
    {
        using KafkaConnectionLease connectionLease = await LeaseConfigEndpointAsync(
            endpoint,
            resourceList,
            Protocol.ApiKey.DescribeConfigs,
            attemptToken).ConfigureAwait(false);

        IKafkaConnection connection = connectionLease.Connection;

        var request = new DescribeConfigsRequest
        {
            Resources = resourceList.Select(r => new DescribeConfigsResource
            {
                ResourceType = (sbyte)r.Type,
                ResourceName = r.Name,
                ConfigurationKeys = null // Fetch all configs
            }).ToList(),
            IncludeSynonyms = opts.IncludeSynonyms,
            IncludeDocumentation = opts.IncludeDocumentation
        };

        short apiVersion = _metadataManager.GetNegotiatedApiVersion(
            connection,
            Protocol.ApiKey.DescribeConfigs,
            DescribeConfigsRequest.LowestSupportedVersion,
            DescribeConfigsRequest.HighestSupportedVersion);

        DescribeConfigsResponse response = await connection.SendAsync<DescribeConfigsRequest, DescribeConfigsResponse>(
            request,
            apiVersion,
            attemptToken).ConfigureAwait(false);

        foreach (DescribeConfigsResult resourceResult in response.Results)
        {
            if (resourceResult.ErrorCode != Protocol.ErrorCode.None)
            {
                throw new KafkaException(resourceResult.ErrorCode,
                    $"Failed to describe configs for {(ConfigResourceType)resourceResult.ResourceType}:{resourceResult.ResourceName}: " +
                    $"{resourceResult.ErrorMessage ?? resourceResult.ErrorCode.ToString()}");
            }

            var configResource = new ConfigResource
            {
                Type = (ConfigResourceType)resourceResult.ResourceType,
                Name = resourceResult.ResourceName
            };

            var entries = resourceResult.Configs.Select(c => new ConfigEntry
            {
                Name = c.Name,
                Value = c.Value,
                IsReadOnly = c.ReadOnly,
                IsDefault = c.ConfigSource == (sbyte)ConfigSource.DefaultConfig || c.IsDefault,
                IsSensitive = c.IsSensitive,
                Source = (ConfigSource)c.ConfigSource,
                Synonyms = c.Synonyms?.Select(s => new ConfigSynonym
                {
                    Name = s.Name,
                    Value = s.Value,
                    Source = (ConfigSource)s.Source
                }).ToList(),
                Documentation = c.Documentation
            }).ToList();

            result[configResource] = entries;
        }
    }

    public async ValueTask AlterConfigsAsync(
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs,
        AlterConfigsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int timeoutMs = (options ?? new AlterConfigsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        AlterConfigsOptions opts = options ?? new AlterConfigsOptions();
        Dictionary<int, List<ConfigResource>> groups = GroupConfigResourcesByEndpoint(configs.Keys);

        // Replaying every endpoint after a failure is safe: a replacement is idempotent.
        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            foreach (KeyValuePair<int, List<ConfigResource>> group in groups)
            {
                await AlterConfigsOnEndpointAsync(group.Key, group.Value, configs, opts, attemptToken).ConfigureAwait(false);
            }
        }, cancellationToken, timeoutMs).ConfigureAwait(false);
    }

    private async ValueTask AlterConfigsOnEndpointAsync(
        int endpoint,
        List<ConfigResource> resources,
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs,
        AlterConfigsOptions opts,
        CancellationToken attemptToken)
    {
        using KafkaConnectionLease connectionLease = await LeaseConfigEndpointAsync(
            endpoint,
            resources,
            Protocol.ApiKey.AlterConfigs,
            attemptToken).ConfigureAwait(false);

        IKafkaConnection connection = connectionLease.Connection;

        var request = new AlterConfigsRequest
        {
            Resources = resources.Select(resource => new AlterConfigsResource
            {
                ResourceType = (sbyte)resource.Type,
                ResourceName = resource.Name,
                Configs = configs[resource].Select(e => new AlterableConfig
                {
                    Name = e.Name,
                    Value = e.Value
                }).ToList()
            }).ToList(),
            ValidateOnly = opts.ValidateOnly
        };

        short apiVersion = _metadataManager.GetNegotiatedApiVersion(
            connection,
            Protocol.ApiKey.AlterConfigs,
            AlterConfigsRequest.LowestSupportedVersion,
            AlterConfigsRequest.HighestSupportedVersion);

        AlterConfigsResponse response = await connection.SendAsync<AlterConfigsRequest, AlterConfigsResponse>(
            request,
            apiVersion,
            attemptToken).ConfigureAwait(false);

        // Check for errors
        foreach (AlterConfigsResourceResponse resourceResponse in response.Responses)
        {
            if (resourceResponse.ErrorCode != Protocol.ErrorCode.None)
            {
                throw KafkaException.FromErrorCode(resourceResponse.ErrorCode,
                    $"Failed to alter configs for {(ConfigResourceType)resourceResponse.ResourceType}:{resourceResponse.ResourceName}: " +
                    $"{resourceResponse.ErrorMessage ?? resourceResponse.ErrorCode.ToString()}");
            }
        }
    }

    public async ValueTask IncrementalAlterConfigsAsync(
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigAlter>> configs,
        IncrementalAlterConfigsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int timeoutMs = (options ?? new IncrementalAlterConfigsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        IncrementalAlterConfigsOptions opts = options ?? new IncrementalAlterConfigsOptions();
        Dictionary<int, List<ConfigResource>> groups = GroupConfigResourcesByEndpoint(configs.Keys);

        // Replaying after a lost response, including endpoints that already succeeded, is safe:
        // SET and DELETE are idempotent, and the controller treats list values as a set, so a
        // replayed APPEND skips values already present and a replayed SUBTRACT finds nothing more to remove.
        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            foreach (KeyValuePair<int, List<ConfigResource>> group in groups)
            {
                await IncrementalAlterConfigsOnEndpointAsync(group.Key, group.Value, configs, opts, attemptToken).ConfigureAwait(false);
            }
        }, cancellationToken, timeoutMs).ConfigureAwait(false);
    }

    private async ValueTask IncrementalAlterConfigsOnEndpointAsync(
        int endpoint,
        List<ConfigResource> resources,
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigAlter>> configs,
        IncrementalAlterConfigsOptions opts,
        CancellationToken attemptToken)
    {
        using KafkaConnectionLease connectionLease = await LeaseConfigEndpointAsync(
            endpoint,
            resources,
            Protocol.ApiKey.IncrementalAlterConfigs,
            attemptToken).ConfigureAwait(false);

        IKafkaConnection connection = connectionLease.Connection;

        var request = new IncrementalAlterConfigsRequest
        {
            Resources = resources.Select(resource => new IncrementalAlterConfigsResource
            {
                ResourceType = (sbyte)resource.Type,
                ResourceName = resource.Name,
                Configs = configs[resource].Select(a => new IncrementalAlterableConfig
                {
                    Name = a.Name,
                    ConfigOperation = (sbyte)a.Operation,
                    Value = a.Value
                }).ToList()
            }).ToList(),
            ValidateOnly = opts.ValidateOnly
        };

        short apiVersion = _metadataManager.GetNegotiatedApiVersion(
            connection,
            Protocol.ApiKey.IncrementalAlterConfigs,
            IncrementalAlterConfigsRequest.LowestSupportedVersion,
            IncrementalAlterConfigsRequest.HighestSupportedVersion);

        IncrementalAlterConfigsResponse response = await connection.SendAsync<IncrementalAlterConfigsRequest, IncrementalAlterConfigsResponse>(
            request,
            apiVersion,
            attemptToken).ConfigureAwait(false);

        // Check for errors
        foreach (IncrementalAlterConfigsResourceResponse resourceResponse in response.Responses)
        {
            if (resourceResponse.ErrorCode != Protocol.ErrorCode.None)
            {
                throw KafkaException.FromErrorCode(resourceResponse.ErrorCode,
                    $"Failed to incrementally alter configs for {(ConfigResourceType)resourceResponse.ResourceType}:{resourceResponse.ResourceName}: " +
                    $"{resourceResponse.ErrorMessage ?? resourceResponse.ErrorCode.ToString()}");
            }
        }
    }

    public async ValueTask CreateAclsAsync(
        IEnumerable<AclBinding> aclBindings,
        CreateAclsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int timeoutMs = (options ?? new CreateAclsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        var bindings = aclBindings.ToList();
        if (bindings.Count == 0)
        {
            return;
        }

        var creations = bindings.Select(b => new AclCreation
        {
            ResourceType = (sbyte)b.Pattern.Type,
            ResourceName = b.Pattern.Name,
            ResourcePatternType = (sbyte)b.Pattern.PatternType,
            Principal = b.Entry.Principal,
            Host = b.Entry.Host,
            Operation = (sbyte)b.Entry.Operation,
            PermissionType = (sbyte)b.Entry.Permission
        }).ToList();

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.CreateAcls, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;

            var request = new CreateAclsRequest
            {
                Creations = creations
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.CreateAcls,
                CreateAclsRequest.LowestSupportedVersion,
                CreateAclsRequest.HighestSupportedVersion);

            CreateAclsResponse response = await controller.SendAsync<CreateAclsRequest, CreateAclsResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            // Check for errors
            for (int i = 0; i < response.Results.Count; i++)
            {
                AclCreationResult result = response.Results[i];
                if (result.ErrorCode != Protocol.ErrorCode.None)
                {
                    AclBinding binding = bindings[i];
                    throw new KafkaException(result.ErrorCode,
                        $"Failed to create ACL for {binding.Pattern.Type}:{binding.Pattern.Name}: {result.ErrorMessage ?? result.ErrorCode.ToString()}");
                }
            }
        }, cancellationToken, timeoutMs).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<AclBinding>> DeleteAclsAsync(
        IEnumerable<AclBindingFilter> filters,
        DeleteAclsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int timeoutMs = (options ?? new DeleteAclsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        var filterList = filters.ToList();
        if (filterList.Count == 0)
        {
            return [];
        }

        var deleteFilters = filterList.Select(f => new DeleteAclsFilter
        {
            ResourceTypeFilter = (sbyte)f.ResourceType,
            ResourceNameFilter = f.ResourceName,
            PatternTypeFilter = (sbyte)f.PatternType,
            PrincipalFilter = f.Principal,
            HostFilter = f.Host,
            Operation = (sbyte)f.Operation,
            PermissionType = (sbyte)f.Permission
        }).ToList();

        // Marks when an attempt starts writing its frame. A failure before that point sent
        // nothing, so it is retried; one after it may have deleted bindings.
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        return await WithRetryAsync<IReadOnlyList<AclBinding>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken, nameof(DeleteAclsAsync)).ConfigureAwait(false);
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.DeleteAcls, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;

            var request = new DeleteAclsRequest
            {
                Filters = deleteFilters
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.DeleteAcls,
                DeleteAclsRequest.LowestSupportedVersion,
                DeleteAclsRequest.HighestSupportedVersion);

            DeleteAclsResponse response;
            try
            {
                response = await SendObservingWriteAsync<DeleteAclsRequest, DeleteAclsResponse>(
                    writeContext,
                    controller,
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                && writeContext.WriteStarted
                && (RetryHelper.IsRetriableRequestFailure(exception)
                    || exception is OperationCanceledException && attemptToken.IsCancellationRequested))
            {
                // The result is the list of deleted bindings, and only the response that did the
                // deleting carries it: a replay matches nothing and would return an empty list
                // while the lost request may have deleted bindings. The API timeout ending a send
                // still in flight is the same unknown outcome; only the caller's cancellation
                // surfaces as cancellation. Failures before the frame write starts (no controller,
                // a refused or retired connection, waiting for the write lock) sent nothing and
                // are retried above. A connection that cannot report the write start is treated
                // as having started it.
                throw new KafkaException((exception as KafkaException)?.ErrorCode ?? Protocol.ErrorCode.NetworkException,
                    "DeleteAcls outcome is unknown after a request failure; the matching ACLs may have been deleted. " +
                    "Describe the ACLs before retrying.",
                    isRetriable: false, exception);
            }

            var deletedBindings = new List<AclBinding>();

            // Check for errors and collect deleted ACLs. Every filter is read before a failure is
            // reported, because the answer decides whether the request may be sent again.
            KafkaException? failure = null;
            bool outcomeUnknown = false;
            foreach (DeleteAclsFilterResult filterResult in response.FilterResults)
            {
                if (filterResult.ErrorCode != Protocol.ErrorCode.None)
                {
                    outcomeUnknown |= MayHaveAppliedDespiteError(filterResult.ErrorCode);
                    failure ??= new KafkaException(filterResult.ErrorCode,
                        $"Failed to delete ACLs: {filterResult.ErrorMessage ?? filterResult.ErrorCode.ToString()}");
                    continue;
                }

                foreach (DeleteAclsMatchingAcl matchingAcl in filterResult.MatchingAcls)
                {
                    if (matchingAcl.ErrorCode != Protocol.ErrorCode.None)
                    {
                        outcomeUnknown |= MayHaveAppliedDespiteError(matchingAcl.ErrorCode);
                        failure ??= new KafkaException(matchingAcl.ErrorCode,
                            $"Failed to delete ACL for {matchingAcl.ResourceName}: {matchingAcl.ErrorMessage ?? matchingAcl.ErrorCode.ToString()}");
                        continue;
                    }

                    deletedBindings.Add(new AclBinding
                    {
                        Pattern = new ResourcePattern
                        {
                            Type = (ResourceType)matchingAcl.ResourceType,
                            Name = matchingAcl.ResourceName,
                            PatternType = (PatternType)matchingAcl.PatternType
                        },
                        Entry = new AccessControlEntry
                        {
                            Principal = matchingAcl.Principal,
                            Host = matchingAcl.Host,
                            Operation = (AclOperation)matchingAcl.Operation,
                            Permission = (AclPermissionType)matchingAcl.PermissionType
                        }
                    });
                }
            }

            if (failure is not null)
            {
                // REQUEST_TIMED_OUT means the controller stopped waiting, not that it dropped the
                // deletion, which is the same unknown outcome as a response lost after the write.
                // A retriable failure next to deletions this response confirmed is just as unsafe
                // to replay: the replay would match nothing and hide them.
                if (outcomeUnknown || (failure.IsRetriable && deletedBindings.Count > 0))
                {
                    throw new KafkaException(failure.ErrorCode ?? Protocol.ErrorCode.UnknownServerError,
                        "DeleteAcls outcome is unknown after an ambiguous or partial answer; the matching ACLs may have been deleted. " +
                        "Describe the ACLs before retrying.",
                        isRetriable: false, failure);
                }

                throw failure;
            }

            return deletedBindings;
        }, cancellationToken, timeoutMs).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<AclBinding>> DescribeAclsAsync(
        AclBindingFilter filter,
        DescribeAclsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        int timeoutMs = (options ?? new DescribeAclsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        return await WithRetryAsync<IReadOnlyList<AclBinding>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken, nameof(DescribeAclsAsync)).ConfigureAwait(false);
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.DescribeAcls, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;

            var request = new DescribeAclsRequest
            {
                ResourceTypeFilter = (sbyte)filter.ResourceType,
                ResourceNameFilter = filter.ResourceName,
                PatternTypeFilter = (sbyte)filter.PatternType,
                PrincipalFilter = filter.Principal,
                HostFilter = filter.Host,
                Operation = (sbyte)filter.Operation,
                PermissionType = (sbyte)filter.Permission
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.DescribeAcls,
                DescribeAclsRequest.LowestSupportedVersion,
                DescribeAclsRequest.HighestSupportedVersion);

            DescribeAclsResponse response = await controller.SendAsync<DescribeAclsRequest, DescribeAclsResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw new KafkaException(response.ErrorCode,
                    $"Failed to describe ACLs: {response.ErrorMessage ?? response.ErrorCode.ToString()}");
            }

            var bindings = new List<AclBinding>();

            foreach (DescribeAclsResource resource in response.Resources)
            {
                foreach (AclDescription acl in resource.Acls)
                {
                    bindings.Add(new AclBinding
                    {
                        Pattern = new ResourcePattern
                        {
                            Type = (ResourceType)resource.ResourceType,
                            Name = resource.ResourceName,
                            PatternType = (PatternType)resource.PatternType
                        },
                        Entry = new AccessControlEntry
                        {
                            Principal = acl.Principal,
                            Host = acl.Host,
                            Operation = (AclOperation)acl.Operation,
                            Permission = (AclPermissionType)acl.PermissionType
                        }
                    });
                }
            }

            return bindings;
        }, cancellationToken, timeoutMs).ConfigureAwait(false);
    }

    public async ValueTask DeleteConsumerGroupOffsetsAsync(
        string groupId,
        IEnumerable<TopicPartition> partitions,
        DeleteConsumerGroupOffsetsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupId);
        ArgumentNullException.ThrowIfNull(partitions);
        int timeoutMs = (options ?? new DeleteConsumerGroupOffsetsOptions()).TimeoutMs;
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);

        // Group partitions by topic — materialize before retry to avoid re-enumeration
        var topicPartitions = partitions
            .GroupBy(p => p.Topic)
            .Select(g => new OffsetDeleteRequestTopic
            {
                Name = g.Key,
                Partitions = g.Select(p => new OffsetDeleteRequestPartition
                {
                    PartitionIndex = p.Partition
                }).ToList()
            })
            .ToList();
        bool deleteMayHaveApplied = false;
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            bool isRetryAttempt = deleteMayHaveApplied;
            int coordinatorId = await FindGroupCoordinatorAsync(groupId, attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;

            var request = new OffsetDeleteRequest
            {
                GroupId = groupId,
                Topics = topicPartitions
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.OffsetDelete,
                OffsetDeleteRequest.LowestSupportedVersion,
                OffsetDeleteRequest.HighestSupportedVersion);

            OffsetDeleteResponse response;
            try
            {
                response = await SendObservingWriteAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                    writeContext,
                    connection,
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch
            {
                deleteMayHaveApplied |= writeContext.WriteStarted;
                throw;
            }

            // Check for top-level error
            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                if (isRetryAttempt && response.ErrorCode == Protocol.ErrorCode.GroupIdNotFound)
                {
                    return;
                }

                if (MayHaveAppliedDespiteError(response.ErrorCode))
                {
                    deleteMayHaveApplied = true;
                }

                throw new Errors.GroupException(response.ErrorCode,
                    $"DeleteConsumerGroupOffsets failed for group '{groupId}': {response.ErrorCode}")
                {
                    GroupId = groupId
                };
            }

            // Check for per-partition errors
            foreach (OffsetDeleteResponseTopic topic in response.Topics)
            {
                foreach (OffsetDeleteResponsePartition partition in topic.Partitions)
                {
                    if (partition.ErrorCode != Protocol.ErrorCode.None)
                    {
                        if (MayHaveAppliedDespiteError(partition.ErrorCode))
                        {
                            deleteMayHaveApplied = true;
                        }

                        throw new Errors.GroupException(partition.ErrorCode,
                            $"DeleteConsumerGroupOffsets failed for {topic.Name}-{partition.PartitionIndex}: {partition.ErrorCode}")
                        {
                            GroupId = groupId
                        };
                    }
                }
            }
        }, cancellationToken, timeoutMs).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo>> ListOffsetsAsync(
        IEnumerable<TopicPartitionOffsetSpec> specs,
        ListOffsetsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ListOffsetsOptions opts = options ?? new ListOffsetsOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);
        var specList = specs.ToList();

        (IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets, _) = await ListOffsetsCoreAsync(
            specList, opts, reportPartitionErrors: false, cancellationToken).ConfigureAwait(false);
        return offsets;
    }

    /// <summary>
    /// Looks up offsets for <paramref name="specList"/>. With <paramref name="reportPartitionErrors"/>, a
    /// non-retriable partition error, or a topic or partition that refreshed metadata no longer has, is
    /// returned for that partition instead of failing the whole lookup.
    /// </summary>
    private async ValueTask<(IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> Offsets, Dictionary<TopicPartition, ErrorCode>? Errors)> ListOffsetsCoreAsync(
        List<TopicPartitionOffsetSpec> specList,
        ListOffsetsOptions opts,
        bool reportPartitionErrors,
        CancellationToken cancellationToken)
    {
        return await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken, nameof(ListOffsetsAsync)).ConfigureAwait(false);
            using IDisposable? interest = await RefreshRoutingMetadataAsync(specList.Select(static spec => spec.TopicPartition.Topic), attemptToken).ConfigureAwait(false);

            // Get partition leaders from metadata and group specs by leader
            var requestsByLeader = new Dictionary<int, ListOffsetsLeaderRequest>();
            Dictionary<TopicPartition, ErrorCode>? errors = null;

            foreach (TopicPartitionOffsetSpec spec in specList)
            {
                BrokerNode? leaderNode = _metadataManager.Metadata.GetPartitionLeader(spec.TopicPartition.Topic, spec.TopicPartition.Partition);
                if (leaderNode is null)
                {
                    // A topic or partition deleted after the caller's check answers UnknownTopicOrPartition,
                    // which is retriable. Once the retry refreshes metadata, report it on that partition.
                    ErrorCode missing = reportPartitionErrors
                        ? GetLagPartitionError(_metadataManager.Metadata, spec.TopicPartition)
                        : Protocol.ErrorCode.None;
                    if (missing != Protocol.ErrorCode.None)
                    {
                        errors ??= [];
                        errors[spec.TopicPartition] = missing;
                        continue;
                    }

                    throw new KafkaException(Protocol.ErrorCode.LeaderNotAvailable,
                        $"No leader available for {spec.TopicPartition.Topic}-{spec.TopicPartition.Partition}");
                }

                int leaderId = leaderNode.NodeId;
                ListOffsetsQuery query = GetListOffsetsQuery(spec);

                if (!requestsByLeader.TryGetValue(leaderId, out ListOffsetsLeaderRequest? leaderRequest))
                {
                    leaderRequest = new ListOffsetsLeaderRequest();
                    requestsByLeader[leaderId] = leaderRequest;
                }

                if (query.MinimumVersion > leaderRequest.MinimumVersion)
                {
                    leaderRequest.MinimumVersion = query.MinimumVersion;
                    leaderRequest.RequiredSpec = spec.Spec;
                }

                ListOffsetsRequestTopic? topicEntry = leaderRequest.Topics.FirstOrDefault(t => t.Name == spec.TopicPartition.Topic);
                if (topicEntry is null)
                {
                    topicEntry = new ListOffsetsRequestTopic
                    {
                        Name = spec.TopicPartition.Topic,
                        Partitions = new List<ListOffsetsRequestPartition>()
                    };
                    leaderRequest.Topics.Add(topicEntry);
                }

                ((List<ListOffsetsRequestPartition>)topicEntry.Partitions).Add(new ListOffsetsRequestPartition
                {
                    PartitionIndex = spec.TopicPartition.Partition,
                    CurrentLeaderEpoch = _metadataManager.Metadata
                        .GetPartitionInfo(spec.TopicPartition.Topic, spec.TopicPartition.Partition)
                        ?.LeaderEpoch ?? -1,
                    Timestamp = query.Timestamp
                });
            }

            var result = new Dictionary<TopicPartition, ListOffsetsResultInfo>();

            // Send requests to each leader
            foreach ((int leaderId, ListOffsetsLeaderRequest? leaderRequest) in requestsByLeader)
            {
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(leaderId, attemptToken).ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;

                short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    Protocol.ApiKey.ListOffsets,
                    ListOffsetsRequest.LowestSupportedVersion,
                    ListOffsetsRequest.HighestSupportedVersion);
                if (apiVersion < leaderRequest.MinimumVersion)
                {
                    throw new Errors.BrokerVersionException(
                        $"Broker {leaderId} supports ListOffsets through v{apiVersion}, but " +
                        $"OffsetSpec.{leaderRequest.RequiredSpec} requires v{leaderRequest.MinimumVersion} or later.");
                }

                var request = new ListOffsetsRequest
                {
                    ReplicaId = -1, // Consumer request
                    IsolationLevel = opts.IsolationLevel,
                    Topics = leaderRequest.Topics,
                    TimeoutMs = opts.TimeoutMs
                };

                ListOffsetsResponse response = await connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);

                foreach (ListOffsetsResponseTopic topic in response.Topics)
                {
                    foreach (ListOffsetsResponsePartition partition in topic.Partitions)
                    {
                        var tp = new TopicPartition(topic.Name, partition.PartitionIndex);

                        if (partition.ErrorCode != Protocol.ErrorCode.None)
                        {
                            if (reportPartitionErrors && !partition.ErrorCode.IsRetriable())
                            {
                                errors ??= [];
                                errors[tp] = partition.ErrorCode;
                                continue;
                            }

                            throw new KafkaException(partition.ErrorCode,
                                $"ListOffsets failed for {tp.Topic}-{tp.Partition}: {partition.ErrorCode}");
                        }

                        result[tp] = new ListOffsetsResultInfo
                        {
                            Offset = partition.Offset,
                            Timestamp = partition.Timestamp,
                            LeaderEpoch = partition.LeaderEpoch >= 0 ? partition.LeaderEpoch : null
                        };
                    }
                }
            }

            return ((IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo>)result, errors);
        }, cancellationToken, OperationTimeoutBudget(opts.TimeoutMs)).ConfigureAwait(false);
    }

    private static ListOffsetsQuery GetListOffsetsQuery(TopicPartitionOffsetSpec spec)
    {
        return spec.Spec switch
        {
            OffsetSpec.Earliest => new(ListOffsetsTimestamp.Earliest, ListOffsetsSpecVersion.EarliestOrLatest),
            OffsetSpec.Latest => new(ListOffsetsTimestamp.Latest, ListOffsetsSpecVersion.EarliestOrLatest),
            OffsetSpec.MaxTimestamp => new(ListOffsetsTimestamp.MaxTimestamp, ListOffsetsSpecVersion.MaxTimestamp),
            OffsetSpec.Timestamp => new(
                spec.Timestamp ?? throw new ArgumentException(
                    "Timestamp must be specified when using OffsetSpec.Timestamp"),
                ListOffsetsSpecVersion.EarliestOrLatest),
            OffsetSpec.EarliestLocal => new(ListOffsetsTimestamp.EarliestLocal, ListOffsetsSpecVersion.EarliestLocal),
            OffsetSpec.LatestTiered => new(ListOffsetsTimestamp.LatestTiered, ListOffsetsSpecVersion.LatestTiered),
            OffsetSpec.EarliestPendingUpload => new(
                ListOffsetsTimestamp.EarliestPendingUpload,
                ListOffsetsSpecVersion.EarliestPendingUpload),
            _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.Spec, "Unknown OffsetSpec")
        };
    }

    private sealed class ListOffsetsLeaderRequest
    {
        internal List<ListOffsetsRequestTopic> Topics
        {
            get;
        } = [];
        internal short MinimumVersion
        {
            get; set;
        } = ListOffsetsRequest.LowestSupportedVersion;
        internal OffsetSpec RequiredSpec
        {
            get; set;
        }
    }

    private readonly record struct ListOffsetsQuery(long Timestamp, short MinimumVersion);

    public async ValueTask<IReadOnlyDictionary<TopicPartition, ElectLeadersResultInfo>> ElectLeadersAsync(
        ElectionType electionType,
        IEnumerable<TopicPartition>? partitions = null,
        ElectLeadersOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ElectLeadersOptions opts = options ?? new ElectLeadersOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);

        // Materialize before retry to avoid re-enumeration of potentially lazy sequences
        IReadOnlyList<ElectLeadersRequestTopic>? topicPartitions = null;
        if (partitions is not null)
        {
            var partitionList = partitions.ToList();
            if (partitionList.Count > 0)
            {
                topicPartitions = partitionList
                    .GroupBy(p => p.Topic)
                    .Select(g => new ElectLeadersRequestTopic
                    {
                        Topic = g.Key,
                        Partitions = g.Select(p => p.Partition).ToList()
                    })
                    .ToList();
            }
        }

        return await WithRetryAsync<IReadOnlyDictionary<TopicPartition, ElectLeadersResultInfo>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.ElectLeaders, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;

            var request = new ElectLeadersRequest
            {
                ElectionType = (byte)electionType,
                TopicPartitions = topicPartitions,
                TimeoutMs = opts.TimeoutMs
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.ElectLeaders,
                ElectLeadersRequest.LowestSupportedVersion,
                ElectLeadersRequest.HighestSupportedVersion);

            ElectLeadersResponse response = await controller.SendAsync<ElectLeadersRequest, ElectLeadersResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            // Check top-level error
            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw new KafkaException(response.ErrorCode, $"ElectLeaders failed: {response.ErrorCode}");
            }

            // Build results
            var results = new Dictionary<TopicPartition, ElectLeadersResultInfo>();
            foreach (ElectLeadersResponseTopic topic in response.ReplicaElectionResults)
            {
                foreach (ElectLeadersResponsePartition partition in topic.PartitionResult)
                {
                    var tp = new TopicPartition(topic.Topic, partition.PartitionId);
                    ErrorCode errorCode = partition.ErrorCode == Protocol.ErrorCode.ElectionNotNeeded
                        ? Protocol.ErrorCode.None
                        : partition.ErrorCode;

                    results[tp] = new ElectLeadersResultInfo
                    {
                        TopicPartition = tp,
                        ErrorCode = errorCode,
                        ErrorMessage = errorCode == Protocol.ErrorCode.None ? null : partition.ErrorMessage
                    };
                }
            }

            return results;
        }, cancellationToken, OperationTimeoutBudget(opts.TimeoutMs)).ConfigureAwait(false);
    }

    public ValueTask<MetadataQuorumDescription> DescribeMetadataQuorumAsync(
        CancellationToken cancellationToken = default)
    {
        return DescribeMetadataQuorumCoreAsync(timeoutMs: null, cancellationToken);
    }

    // An explicitly timed caller (AddRaftVoter's replay check) passes Timeout.Infinite: its token
    // is the deadline.
    private async ValueTask<MetadataQuorumDescription> DescribeMetadataQuorumCoreAsync(
        int? timeoutMs,
        CancellationToken cancellationToken)
    {
        return await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken, nameof(DescribeMetadataQuorumAsync)).ConfigureAwait(false);
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.DescribeQuorum, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;
            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.DescribeQuorum,
                DescribeQuorumRequest.LowestSupportedVersion,
                DescribeQuorumRequest.HighestSupportedVersion);

            DescribeQuorumResponse response = await controller.SendAsync<DescribeQuorumRequest, DescribeQuorumResponse>(
                new DescribeQuorumRequest
                {
                    Topics =
                    [
                        new DescribeQuorumRequestTopic
                        {
                            TopicName = MetadataQuorumTopic,
                            Partitions =
                            [
                                new DescribeQuorumRequestPartition
                                {
                                    PartitionIndex = MetadataQuorumPartition
                                }
                            ]
                        }
                    ]
                },
                apiVersion,
                attemptToken).ConfigureAwait(false);

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw KafkaException.FromErrorCode(
                    response.ErrorCode,
                    response.ErrorMessage ?? $"DescribeQuorum failed: {response.ErrorCode}");
            }

            DescribeQuorumResponseTopic? topic = response.Topics.FirstOrDefault(static t => string.Equals(t.TopicName, MetadataQuorumTopic, StringComparison.Ordinal));
            DescribeQuorumResponsePartition? partition = topic?.Partitions.FirstOrDefault(static p => p.PartitionIndex == MetadataQuorumPartition);
            if (partition is null)
            {
                throw new KafkaException(
                    Protocol.ErrorCode.UnknownServerError,
                    "DescribeQuorum response did not include the metadata quorum partition.");
            }

            if (partition.ErrorCode != Protocol.ErrorCode.None)
            {
                throw KafkaException.FromErrorCode(
                    partition.ErrorCode,
                    partition.ErrorMessage ?? $"DescribeQuorum partition failed: {partition.ErrorCode}");
            }

            return new MetadataQuorumDescription
            {
                LeaderId = partition.LeaderId,
                LeaderEpoch = partition.LeaderEpoch,
                HighWatermark = partition.HighWatermark,
                CurrentVoters = partition.CurrentVoters.Select(MapQuorumReplicaState).ToArray(),
                Observers = partition.Observers.Select(MapQuorumReplicaState).ToArray(),
                Nodes = response.Nodes.Select(MapQuorumNode).ToArray()
            };
        }, cancellationToken, timeoutMs, nameof(DescribeMetadataQuorumAsync)).ConfigureAwait(false);
    }

    public async ValueTask AddRaftVoterAsync(
        int voterId,
        Guid voterDirectoryId,
        IEnumerable<RaftVoterEndpoint> endpoints,
        AddRaftVoterOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(voterId);
        if (voterDirectoryId == Guid.Empty)
        {
            throw new ArgumentException("Voter directory ID must not be empty.", nameof(voterDirectoryId));
        }

        IReadOnlyList<RaftVoterEndpointData> listenerData = BuildRaftVoterEndpoints(endpoints);
        AddRaftVoterOptions opts = options ?? new AddRaftVoterOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(opts.TimeoutMs);

        // A replay after a lost response answers DUPLICATE_VOTER. The leader checks only the
        // voter ID, so after a send that may have applied the voter set is read back and the
        // replay counts as success only when it holds this exact voter (ID and directory).
        bool addMayHaveApplied = false;
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            bool isRetryAttempt = addMayHaveApplied;
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.AddRaftVoter, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;
            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.AddRaftVoter,
                AddRaftVoterRequest.LowestSupportedVersion,
                AddRaftVoterRequest.HighestSupportedVersion);

            if (!opts.AckWhenCommitted && apiVersion < 1)
            {
                throw new Errors.BrokerVersionException(
                    "Broker does not support AddRaftVoter AckWhenCommitted=false (API key 80 v1).");
            }

            AddRaftVoterResponse response;
            try
            {
                response = await SendObservingWriteAsync<AddRaftVoterRequest, AddRaftVoterResponse>(
                    writeContext,
                    controller,
                    new AddRaftVoterRequest
                    {
                        ClusterId = opts.ClusterId,
                        TimeoutMs = opts.TimeoutMs,
                        VoterId = voterId,
                        VoterDirectoryId = voterDirectoryId,
                        Listeners = listenerData,
                        AckWhenCommitted = opts.AckWhenCommitted
                    },
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch
            {
                addMayHaveApplied |= writeContext.WriteStarted;
                throw;
            }

            if (isRetryAttempt &&
                response.ErrorCode == Protocol.ErrorCode.DuplicateVoter &&
                await QuorumHasVoterAsync(voterId, voterDirectoryId, attemptToken, listenerData).ConfigureAwait(false))
            {
                return;
            }

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                if (MayHaveAppliedDespiteError(response.ErrorCode))
                {
                    addMayHaveApplied = true;
                }

                throw KafkaException.FromErrorCode(
                    response.ErrorCode,
                    response.ErrorMessage ?? $"AddRaftVoter failed: {response.ErrorCode}");
            }
        }, cancellationToken, OperationTimeoutBudget(opts.TimeoutMs)).ConfigureAwait(false);
    }

    public async ValueTask RemoveRaftVoterAsync(
        int voterId,
        Guid voterDirectoryId,
        RemoveRaftVoterOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(voterId);
        if (voterDirectoryId == Guid.Empty)
        {
            throw new ArgumentException("Voter directory ID must not be empty.", nameof(voterDirectoryId));
        }

        RemoveRaftVoterOptions opts = options ?? new RemoveRaftVoterOptions();

        // A replay after a lost response answers VOTER_NOT_FOUND. The lost response may itself have
        // been that rejection (a stale directory ID), so after a send that may have applied, the
        // answer counts as success only when the quorum no longer holds this voter ID.
        bool removeMayHaveApplied = false;
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            bool isRetryAttempt = removeMayHaveApplied;
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.RemoveRaftVoter, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;
            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.RemoveRaftVoter,
                RemoveRaftVoterRequest.LowestSupportedVersion,
                RemoveRaftVoterRequest.HighestSupportedVersion);

            RemoveRaftVoterResponse response;
            try
            {
                response = await SendObservingWriteAsync<RemoveRaftVoterRequest, RemoveRaftVoterResponse>(
                    writeContext,
                    controller,
                    new RemoveRaftVoterRequest
                    {
                        ClusterId = opts.ClusterId,
                        VoterId = voterId,
                        VoterDirectoryId = voterDirectoryId
                    },
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch
            {
                removeMayHaveApplied |= writeContext.WriteStarted;
                throw;
            }

            if (isRetryAttempt &&
                response.ErrorCode == Protocol.ErrorCode.VoterNotFound &&
                !await QuorumHasVoterAsync(voterId, voterDirectoryId: null, attemptToken).ConfigureAwait(false))
            {
                return;
            }

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                if (MayHaveAppliedDespiteError(response.ErrorCode))
                {
                    removeMayHaveApplied = true;
                }

                throw KafkaException.FromErrorCode(
                    response.ErrorCode,
                    response.ErrorMessage ?? $"RemoveRaftVoter failed: {response.ErrorCode}");
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask UnregisterBrokerAsync(
        int brokerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(brokerId);

        // A replay after a lost response answers BROKER_ID_NOT_REGISTERED. After a send that
        // may have applied, that is the requested outcome. A registration removed concurrently
        // by another client is also reported as success.
        bool unregisterMayHaveApplied = false;
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            bool isRetryAttempt = unregisterMayHaveApplied;
            using KafkaConnectionLease controllerLease = await LeaseControllerAsync(Protocol.ApiKey.UnregisterBroker, attemptToken).ConfigureAwait(false);
            IKafkaConnection controller = controllerLease.Connection;
            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                controller,
                Protocol.ApiKey.UnregisterBroker,
                UnregisterBrokerRequest.LowestSupportedVersion,
                UnregisterBrokerRequest.HighestSupportedVersion);

            UnregisterBrokerResponse response;
            try
            {
                response = await SendObservingWriteAsync<UnregisterBrokerRequest, UnregisterBrokerResponse>(
                    writeContext,
                    controller,
                    new UnregisterBrokerRequest { BrokerId = brokerId },
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch
            {
                unregisterMayHaveApplied |= writeContext.WriteStarted;
                throw;
            }

            if (isRetryAttempt && response.ErrorCode == Protocol.ErrorCode.BrokerIdNotRegistered)
            {
                return;
            }

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                if (MayHaveAppliedDespiteError(response.ErrorCode))
                {
                    unregisterMayHaveApplied = true;
                }

                throw KafkaException.FromErrorCode(
                    response.ErrorCode,
                    response.ErrorMessage ?? $"UnregisterBroker failed: {response.ErrorCode}");
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<int, IReadOnlyDictionary<string, LogDirDescription>>> DescribeLogDirsAsync(
        IEnumerable<int> brokerIds,
        IEnumerable<TopicPartition>? partitions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(brokerIds);

        int[] brokerIdList = brokerIds.Distinct().ToArray();
        foreach (int brokerId in brokerIdList)
        {
            if (brokerId < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(brokerIds), brokerId, "Broker ID must be non-negative.");
            }
        }

        IReadOnlyList<DescribeLogDirsRequestTopic>? topicFilters = BuildDescribeLogDirsTopics(partitions);
        if (brokerIdList.Length == 0)
        {
            return new Dictionary<int, IReadOnlyDictionary<string, LogDirDescription>>();
        }

        return await WithRetryAsync<IReadOnlyDictionary<int, IReadOnlyDictionary<string, LogDirDescription>>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            // Fan out to all requested brokers in parallel.
            (int BrokerId, Dictionary<string, LogDirDescription> Result)[] brokerResults = await Task.WhenAll(brokerIdList.Select(async brokerId =>
            {
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(brokerId, attemptToken).ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;
                short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    Protocol.ApiKey.DescribeLogDirs,
                    DescribeLogDirsRequest.LowestSupportedVersion,
                    DescribeLogDirsRequest.HighestSupportedVersion);
                DescribeLogDirsResponse response = await connection.SendAsync<DescribeLogDirsRequest, DescribeLogDirsResponse>(
                    new DescribeLogDirsRequest { Topics = topicFilters },
                    apiVersion,
                    attemptToken).ConfigureAwait(false);

                if (response.ErrorCode != Protocol.ErrorCode.None)
                {
                    throw new KafkaException(response.ErrorCode,
                        $"DescribeLogDirs failed for broker {brokerId}: {response.ErrorCode}");
                }

                var brokerResult = new Dictionary<string, LogDirDescription>();
                foreach (DescribeLogDirsResponseDir dir in response.Results)
                {
                    var replicas = new Dictionary<TopicPartition, ReplicaLogDirInfo>();
                    foreach (DescribeLogDirsResponseTopic topic in dir.Topics)
                    {
                        foreach (DescribeLogDirsResponsePartition partition in topic.Partitions)
                        {
                            var topicPartition = new TopicPartition(topic.Name, partition.PartitionIndex);
                            replicas[topicPartition] = new ReplicaLogDirInfo
                            {
                                Size = partition.PartitionSize,
                                OffsetLag = partition.OffsetLag,
                                IsFuture = partition.IsFutureKey
                            };
                        }
                    }

                    brokerResult[dir.LogDir] = new LogDirDescription
                    {
                        ErrorCode = dir.ErrorCode,
                        ReplicaInfos = replicas,
                        TotalBytes = dir.TotalBytes,
                        UsableBytes = dir.UsableBytes,
                        IsCordoned = dir.IsCordoned
                    };
                }

                return (BrokerId: brokerId, Result: brokerResult);
            })).ConfigureAwait(false);

            var results = new Dictionary<int, IReadOnlyDictionary<string, LogDirDescription>>(brokerResults.Length);
            foreach ((int BrokerId, Dictionary<string, LogDirDescription> Result) brokerResult in brokerResults)
            {
                results[brokerResult.BrokerId] = brokerResult.Result;
            }

            return results;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartitionReplica, AlterReplicaLogDirResultInfo>> AlterReplicaLogDirsAsync(
        IReadOnlyDictionary<TopicPartitionReplica, string> replicaAssignments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replicaAssignments);

        var assignments = new List<ReplicaLogDirAssignment>(replicaAssignments.Count);
        foreach ((TopicPartitionReplica replica, string? logDir) in replicaAssignments)
        {
            ValidateTopicPartitionReplica(replica, nameof(replicaAssignments));
            if (string.IsNullOrWhiteSpace(logDir))
            {
                throw new ArgumentException("Log directory path must be specified.", nameof(replicaAssignments));
            }

            assignments.Add(new ReplicaLogDirAssignment(replica, logDir));
        }

        if (assignments.Count == 0)
        {
            return new Dictionary<TopicPartitionReplica, AlterReplicaLogDirResultInfo>();
        }

        IGrouping<int, ReplicaLogDirAssignment>[] assignmentsByBroker = assignments.GroupBy(static a => a.Replica.BrokerId).ToArray();

        return await WithRetryAsync<IReadOnlyDictionary<TopicPartitionReplica, AlterReplicaLogDirResultInfo>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            // Fan out to all target brokers in parallel.
            Dictionary<TopicPartitionReplica, AlterReplicaLogDirResultInfo>[] brokerResults = await Task.WhenAll(assignmentsByBroker.Select(async brokerAssignments =>
            {
                int brokerId = brokerAssignments.Key;
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(brokerId, attemptToken).ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;
                short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    Protocol.ApiKey.AlterReplicaLogDirs,
                    AlterReplicaLogDirsRequest.LowestSupportedVersion,
                    AlterReplicaLogDirsRequest.HighestSupportedVersion);
                var request = new AlterReplicaLogDirsRequest
                {
                    Dirs = BuildAlterReplicaLogDirsRequestDirs(brokerAssignments)
                };

                AlterReplicaLogDirsResponse response = await connection.SendAsync<AlterReplicaLogDirsRequest, AlterReplicaLogDirsResponse>(
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);

                var brokerResult = new Dictionary<TopicPartitionReplica, AlterReplicaLogDirResultInfo>();
                foreach (AlterReplicaLogDirsResponseTopic topic in response.Results)
                {
                    foreach (AlterReplicaLogDirsResponsePartition partition in topic.Partitions)
                    {
                        var replica = new TopicPartitionReplica(topic.TopicName, partition.PartitionIndex, brokerId);
                        brokerResult[replica] = new AlterReplicaLogDirResultInfo
                        {
                            TopicPartitionReplica = replica,
                            ErrorCode = partition.ErrorCode
                        };
                    }
                }

                return brokerResult;
            })).ConfigureAwait(false);

            var results = new Dictionary<TopicPartitionReplica, AlterReplicaLogDirResultInfo>(replicaAssignments.Count);
            foreach (Dictionary<TopicPartitionReplica, AlterReplicaLogDirResultInfo> brokerResult in brokerResults)
            {
                foreach ((TopicPartitionReplica replica, AlterReplicaLogDirResultInfo? result) in brokerResult)
                {
                    results[replica] = result;
                }
            }

            return results;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyDictionary<TopicPartitionReplica, DescribeReplicaLogDirResultInfo>> DescribeReplicaLogDirsAsync(
        IEnumerable<TopicPartitionReplica> replicas,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replicas);

        var distinctReplicas = new HashSet<TopicPartitionReplica>();
        foreach (TopicPartitionReplica replica in replicas)
        {
            ValidateTopicPartitionReplica(replica, nameof(replicas));
            distinctReplicas.Add(replica);
        }

        if (distinctReplicas.Count == 0)
        {
            return new Dictionary<TopicPartitionReplica, DescribeReplicaLogDirResultInfo>();
        }

        IGrouping<int, TopicPartitionReplica>[] replicasByBroker = distinctReplicas.GroupBy(static replica => replica.BrokerId).ToArray();
        return await WithRetryAsync<IReadOnlyDictionary<TopicPartitionReplica, DescribeReplicaLogDirResultInfo>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            Dictionary<TopicPartitionReplica, DescribeReplicaLogDirResultInfo>[] brokerResults = await Task.WhenAll(replicasByBroker.Select(async brokerReplicas =>
            {
                int brokerId = brokerReplicas.Key;
                TopicPartitionReplica[] brokerReplicaList = brokerReplicas.ToArray();
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(brokerId, attemptToken).ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;
                short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    Protocol.ApiKey.DescribeLogDirs,
                    DescribeLogDirsRequest.LowestSupportedVersion,
                    DescribeLogDirsRequest.HighestSupportedVersion);
                DescribeLogDirsResponse response = await connection.SendAsync<DescribeLogDirsRequest, DescribeLogDirsResponse>(
                    new DescribeLogDirsRequest
                    {
                        Topics = BuildDescribeReplicaLogDirsTopics(brokerReplicaList)
                    },
                    apiVersion,
                    attemptToken).ConfigureAwait(false);

                var replicaInfos = new Dictionary<TopicPartition, ReplicaLogDirAccumulator>(brokerReplicaList.Length);
                foreach (TopicPartitionReplica replica in brokerReplicaList)
                {
                    replicaInfos[replica.TopicPartition] = new ReplicaLogDirAccumulator();
                }

                if (response.ErrorCode == Protocol.ErrorCode.None)
                {
                    foreach (DescribeLogDirsResponseDir directory in response.Results)
                    {
                        foreach (DescribeLogDirsResponseTopic topic in directory.Topics)
                        {
                            foreach (DescribeLogDirsResponsePartition partition in topic.Partitions)
                            {
                                var topicPartition = new TopicPartition(topic.Name, partition.PartitionIndex);
                                if (!replicaInfos.TryGetValue(topicPartition, out ReplicaLogDirAccumulator? accumulator))
                                {
                                    continue;
                                }

                                if (directory.ErrorCode != Protocol.ErrorCode.None)
                                {
                                    accumulator.ErrorCode = directory.ErrorCode;
                                }
                                else if (partition.IsFutureKey)
                                {
                                    accumulator.FutureReplicaLogDir = directory.LogDir;
                                    accumulator.FutureReplicaOffsetLag = partition.OffsetLag;
                                }
                                else
                                {
                                    accumulator.CurrentReplicaLogDir = directory.LogDir;
                                    accumulator.CurrentReplicaOffsetLag = partition.OffsetLag;
                                }
                            }
                        }
                    }
                }

                var brokerResult = new Dictionary<TopicPartitionReplica, DescribeReplicaLogDirResultInfo>(brokerReplicaList.Length);
                foreach (TopicPartitionReplica replica in brokerReplicaList)
                {
                    ReplicaLogDirAccumulator accumulator = replicaInfos[replica.TopicPartition];
                    brokerResult[replica] = new DescribeReplicaLogDirResultInfo
                    {
                        TopicPartitionReplica = replica,
                        CurrentReplicaLogDir = accumulator.CurrentReplicaLogDir,
                        CurrentReplicaOffsetLag = accumulator.CurrentReplicaOffsetLag,
                        FutureReplicaLogDir = accumulator.FutureReplicaLogDir,
                        FutureReplicaOffsetLag = accumulator.FutureReplicaOffsetLag,
                        ErrorCode = response.ErrorCode == Protocol.ErrorCode.None
                            ? accumulator.ErrorCode
                            : response.ErrorCode
                    };
                }

                return brokerResult;
            })).ConfigureAwait(false);

            var results = new Dictionary<TopicPartitionReplica, DescribeReplicaLogDirResultInfo>(distinctReplicas.Count);
            foreach (Dictionary<TopicPartitionReplica, DescribeReplicaLogDirResultInfo> brokerResult in brokerResults)
            {
                foreach ((TopicPartitionReplica replica, DescribeReplicaLogDirResultInfo? result) in brokerResult)
                {
                    results[replica] = result;
                }
            }

            return results;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<DescribeLogDirsRequestTopic> BuildDescribeReplicaLogDirsTopics(
        IReadOnlyList<TopicPartitionReplica> replicas)
    {
        var topics = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int index = 0; index < replicas.Count; index++)
        {
            TopicPartitionReplica replica = replicas[index];
            if (!topics.TryGetValue(replica.Topic, out List<int>? partitions))
            {
                partitions = [];
                topics[replica.Topic] = partitions;
            }

            partitions.Add(replica.Partition);
        }

        return topics
            .Select(static topic => new DescribeLogDirsRequestTopic
            {
                Topic = topic.Key,
                Partitions = topic.Value
            })
            .ToList();
    }

    private static IReadOnlyList<DescribeLogDirsRequestTopic>? BuildDescribeLogDirsTopics(IEnumerable<TopicPartition>? partitions)
    {
        if (partitions is null)
        {
            return null;
        }

        var topics = new Dictionary<string, List<int>>();
        foreach (TopicPartition topicPartition in partitions)
        {
            ValidateTopicPartition(topicPartition, nameof(partitions));
            if (!topics.TryGetValue(topicPartition.Topic, out List<int>? topicPartitions))
            {
                topicPartitions = [];
                topics[topicPartition.Topic] = topicPartitions;
            }

            if (!topicPartitions.Contains(topicPartition.Partition))
            {
                topicPartitions.Add(topicPartition.Partition);
            }
        }

        return topics
            .Select(static kvp => new DescribeLogDirsRequestTopic
            {
                Topic = kvp.Key,
                Partitions = kvp.Value
            })
            .ToList();
    }

    private static IReadOnlyList<AlterReplicaLogDirsRequestDir> BuildAlterReplicaLogDirsRequestDirs(
        IEnumerable<ReplicaLogDirAssignment> assignments)
    {
        var dirs = new Dictionary<string, Dictionary<string, List<int>>>();
        foreach (ReplicaLogDirAssignment assignment in assignments)
        {
            if (!dirs.TryGetValue(assignment.LogDir, out Dictionary<string, List<int>>? topics))
            {
                topics = [];
                dirs[assignment.LogDir] = topics;
            }

            if (!topics.TryGetValue(assignment.Replica.Topic, out List<int>? partitions))
            {
                partitions = [];
                topics[assignment.Replica.Topic] = partitions;
            }

            partitions.Add(assignment.Replica.Partition);
        }

        return dirs
            .Select(static dir => new AlterReplicaLogDirsRequestDir
            {
                Path = dir.Key,
                Topics = dir.Value
                    .Select(static topic => new AlterReplicaLogDirsRequestTopic
                    {
                        Name = topic.Key,
                        Partitions = topic.Value
                    })
                    .ToList()
            })
            .ToList();
    }

    private static void ValidateTopicPartition(TopicPartition topicPartition, string paramName)
    {
        if (string.IsNullOrWhiteSpace(topicPartition.Topic))
        {
            throw new ArgumentException("Topic name must be specified.", paramName);
        }

        if (topicPartition.Partition < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, topicPartition.Partition, "Partition must be non-negative.");
        }
    }

    private static void ValidateTopicPartitionReplica(TopicPartitionReplica replica, string paramName)
    {
        ValidateTopicPartition(replica.TopicPartition, paramName);
        if (replica.BrokerId < 0)
        {
            throw new ArgumentOutOfRangeException(paramName, replica.BrokerId, "Broker ID must be non-negative.");
        }
    }

    private readonly record struct ReplicaLogDirAssignment(TopicPartitionReplica Replica, string LogDir);

    private sealed class ReplicaLogDirAccumulator
    {
        public string? CurrentReplicaLogDir
        {
            get; set;
        }

        public long CurrentReplicaOffsetLag
        {
            get; set;
        } = -1;

        public string? FutureReplicaLogDir
        {
            get; set;
        }

        public long FutureReplicaOffsetLag
        {
            get; set;
        } = -1;

        public Protocol.ErrorCode ErrorCode
        {
            get; set;
        }
    }

    public ValueTask<IReadOnlyDictionary<string, StreamsGroupDescription>> DescribeStreamsGroupsAsync(
        IEnumerable<string> groupIds,
        CancellationToken cancellationToken = default)
    {
        return DescribeStreamsGroupsAsync(groupIds, options: null, cancellationToken);
    }

    public async ValueTask<IReadOnlyDictionary<string, StreamsGroupDescription>> DescribeStreamsGroupsAsync(
        IEnumerable<string> groupIds,
        DescribeStreamsGroupsOptions? options,
        CancellationToken cancellationToken = default)
    {
        var groupIdList = groupIds.ToList();
        bool includeTopologyDescription = options?.IncludeTopologyDescription ?? false;

        return await WithRetryAsync<IReadOnlyDictionary<string, StreamsGroupDescription>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            IEnumerable<Task<(string GroupId, int CoordinatorId)>> coordinatorTasks = groupIdList
                .Select(async g => (GroupId: g, CoordinatorId: await FindGroupCoordinatorAsync(g, attemptToken).ConfigureAwait(false)));
            (string GroupId, int CoordinatorId)[] coordinatorResults = await Task.WhenAll(coordinatorTasks).ConfigureAwait(false);

            var groupsByCoordinator = new Dictionary<int, List<string>>();
            foreach ((string? groupId, int coordinatorId) in coordinatorResults)
            {
                if (!groupsByCoordinator.TryGetValue(coordinatorId, out List<string>? groups))
                {
                    groups = [];
                    groupsByCoordinator[coordinatorId] = groups;
                }

                groups.Add(groupId);
            }

            StreamsGroupDescribeResponse[] describeResponses = await Task.WhenAll(groupsByCoordinator.Select(async kvp =>
            {
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(kvp.Key, attemptToken).ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;
                short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    Protocol.ApiKey.StreamsGroupDescribe,
                    StreamsGroupDescribeRequest.LowestSupportedVersion,
                    StreamsGroupDescribeRequest.HighestSupportedVersion);
                if (includeTopologyDescription && apiVersion < 1)
                {
                    throw new KafkaException(Protocol.ErrorCode.UnsupportedVersion,
                        $"Streams topology descriptions require StreamsGroupDescribe v1; broker {kvp.Key} negotiated v{apiVersion}.");
                }

                var request = new StreamsGroupDescribeRequest
                {
                    GroupIds = kvp.Value,
                    IncludeAuthorizedOperations = true,
                    IncludeTopologyDescription = includeTopologyDescription
                };

                return await connection.SendAsync<StreamsGroupDescribeRequest, StreamsGroupDescribeResponse>(
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            })).ConfigureAwait(false);

            var result = new Dictionary<string, StreamsGroupDescription>();

            foreach (StreamsGroupDescribeResponse response in describeResponses)
            {
                foreach (StreamsGroupDescribeGroup group in response.Groups)
                {
                    if (group.ErrorCode != Protocol.ErrorCode.None)
                    {
                        throw new Errors.GroupException(group.ErrorCode,
                            $"DescribeStreamsGroups failed for group '{group.GroupId}': {group.ErrorCode}")
                        {
                            GroupId = group.GroupId
                        };
                    }

                    result[group.GroupId] = MapStreamsGroupDescription(group);
                }
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<IReadOnlyList<GroupListing>> ListStreamsGroupsAsync(
        ListStreamsGroupsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return ListGroupsCoreAsync(options?.States, s_streamsGroupTypes, null, typesOptional: false, cancellationToken);
    }

    private static StreamsGroupDescription MapStreamsGroupDescription(StreamsGroupDescribeGroup group)
    {
        return new StreamsGroupDescription
        {
            GroupId = group.GroupId,
            GroupState = group.GroupState,
            GroupEpoch = group.GroupEpoch,
            AssignmentEpoch = group.AssignmentEpoch,
            Topology = MapStreamsGroupTopology(group.Topology),
            Members = group.Members.Select(MapStreamsGroupMember).ToList(),
            AuthorizedOperations = group.AuthorizedOperations,
            TopologyDescription = MapStreamsGroupTopologyDescription(group.TopologyDescription),
            TopologyDescriptionStatus = (StreamsGroupTopologyDescriptionStatus)group.TopologyDescriptionStatus,
            AssignorName = group.AssignorName
        };
    }

    private static StreamsGroupTopologyDescription? MapStreamsGroupTopologyDescription(
        StreamsTopologyDescriptionData? description)
    {
        if (description is null)
        {
            return null;
        }

        return new StreamsGroupTopologyDescription
        {
            Subtopologies = description.Subtopologies.Select(static subtopology =>
                new StreamsGroupTopologyDescriptionSubtopology
                {
                    SubtopologyId = subtopology.SubtopologyId,
                    Nodes = subtopology.Nodes.Select(MapStreamsGroupTopologyNode).ToList()
                }).ToList(),
            GlobalStores = description.GlobalStores.Select(static store => new StreamsGroupGlobalStore
            {
                Source = MapStreamsGroupTopologyNode(store.Source),
                Processor = MapStreamsGroupTopologyNode(store.Processor)
            }).ToList()
        };
    }

    private static StreamsGroupTopologyNode MapStreamsGroupTopologyNode(StreamsTopologyDescriptionNodeData node)
    {
        return new StreamsGroupTopologyNode
        {
            Name = node.Name,
            NodeType = (StreamsGroupTopologyNodeType)node.NodeType,
            SourceTopics = node.SourceTopics,
            SinkTopic = node.SinkTopic,
            Stores = node.Stores,
            Successors = node.Successors
        };
    }

    private static StreamsGroupTopology? MapStreamsGroupTopology(StreamsGroupDescribeTopology? topology)
    {
        if (topology is null)
        {
            return null;
        }

        return new StreamsGroupTopology
        {
            Epoch = topology.Epoch,
            Subtopologies = topology.Subtopologies?.Select(MapStreamsGroupSubtopology).ToList()
        };
    }

    private static StreamsGroupSubtopology MapStreamsGroupSubtopology(StreamsGroupDescribeSubtopology subtopology)
    {
        return new StreamsGroupSubtopology
        {
            SubtopologyId = subtopology.SubtopologyId,
            SourceTopics = subtopology.SourceTopics,
            RepartitionSinkTopics = subtopology.RepartitionSinkTopics,
            StateChangelogTopics = subtopology.StateChangelogTopics.Select(MapStreamsGroupTopicInfo).ToList(),
            RepartitionSourceTopics = subtopology.RepartitionSourceTopics.Select(MapStreamsGroupTopicInfo).ToList()
        };
    }

    private static StreamsGroupTopicInfo MapStreamsGroupTopicInfo(StreamsGroupDescribeTopicInfo topic)
    {
        return new StreamsGroupTopicInfo
        {
            Name = topic.Name,
            Partitions = topic.Partitions,
            ReplicationFactor = topic.ReplicationFactor,
            TopicConfigs = topic.TopicConfigs.Select(MapStreamsGroupKeyValue).ToList()
        };
    }

    private static StreamsGroupMemberDescription MapStreamsGroupMember(StreamsGroupDescribeMember member)
    {
        return new StreamsGroupMemberDescription
        {
            MemberId = member.MemberId,
            MemberEpoch = member.MemberEpoch,
            InstanceId = member.InstanceId,
            RackId = member.RackId,
            ClientId = member.ClientId,
            ClientHost = member.ClientHost,
            TopologyEpoch = member.TopologyEpoch,
            ProcessId = member.ProcessId,
            UserEndpoint = member.UserEndpoint is null
                ? null
                : new StreamsGroupEndpoint
                {
                    Host = member.UserEndpoint.Host,
                    Port = member.UserEndpoint.Port
                },
            ClientTags = member.ClientTags.Select(MapStreamsGroupKeyValue).ToList(),
            TaskOffsets = member.TaskOffsets.Select(MapStreamsGroupTaskOffset).ToList(),
            TaskEndOffsets = member.TaskEndOffsets.Select(MapStreamsGroupTaskOffset).ToList(),
            Assignment = MapStreamsGroupAssignment(member.Assignment),
            TargetAssignment = MapStreamsGroupAssignment(member.TargetAssignment),
            IsClassic = member.IsClassic
        };
    }

    private static StreamsGroupKeyValue MapStreamsGroupKeyValue(StreamsGroupDescribeKeyValue keyValue)
    {
        return new StreamsGroupKeyValue
        {
            Key = keyValue.Key,
            Value = keyValue.Value
        };
    }

    private static StreamsGroupTaskOffset MapStreamsGroupTaskOffset(StreamsGroupDescribeTaskOffset taskOffset)
    {
        return new StreamsGroupTaskOffset
        {
            SubtopologyId = taskOffset.SubtopologyId,
            Partition = taskOffset.Partition,
            Offset = taskOffset.Offset
        };
    }

    private static StreamsGroupMemberAssignment MapStreamsGroupAssignment(StreamsGroupDescribeAssignment assignment)
    {
        return new StreamsGroupMemberAssignment
        {
            ActiveTasks = assignment.ActiveTasks.Select(MapStreamsGroupTaskIds).ToList(),
            StandbyTasks = assignment.StandbyTasks.Select(MapStreamsGroupTaskIds).ToList(),
            WarmupTasks = assignment.WarmupTasks.Select(MapStreamsGroupTaskIds).ToList()
        };
    }

    private static StreamsGroupTaskIds MapStreamsGroupTaskIds(StreamsGroupDescribeTaskIds taskIds)
    {
        return new StreamsGroupTaskIds
        {
            SubtopologyId = taskIds.SubtopologyId,
            Partitions = taskIds.Partitions
        };
    }

    public async ValueTask<IReadOnlyDictionary<string, ShareGroupDescription>> DescribeShareGroupsAsync(
        IEnumerable<string> groupIds,
        CancellationToken cancellationToken = default)
    {
        var groupIdList = groupIds.ToList();

        return await WithRetryAsync<IReadOnlyDictionary<string, ShareGroupDescription>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            // Find coordinators for all groups in parallel
            IEnumerable<Task<(string GroupId, int CoordinatorId)>> coordinatorTasks = groupIdList
                .Select(async g => (GroupId: g, CoordinatorId: await FindGroupCoordinatorAsync(g, attemptToken).ConfigureAwait(false)));
            (string GroupId, int CoordinatorId)[] coordinatorResults = await Task.WhenAll(coordinatorTasks).ConfigureAwait(false);

            var groupsByCoordinator = new Dictionary<int, List<string>>();
            foreach ((string? groupId, int coordinatorId) in coordinatorResults)
            {
                if (!groupsByCoordinator.TryGetValue(coordinatorId, out List<string>? groups))
                {
                    groups = [];
                    groupsByCoordinator[coordinatorId] = groups;
                }

                groups.Add(groupId);
            }

            // Fan out ShareGroupDescribe requests to all coordinators in parallel
            ShareGroupDescribeResponse[] describeResponses = await Task.WhenAll(groupsByCoordinator.Select(async kvp =>
            {
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(kvp.Key, attemptToken).ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;
                short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    Protocol.ApiKey.ShareGroupDescribe,
                    ShareGroupDescribeRequest.LowestSupportedVersion,
                    ShareGroupDescribeRequest.HighestSupportedVersion);

                var request = new ShareGroupDescribeRequest
                {
                    GroupIds = kvp.Value,
                    IncludeAuthorizedOperations = true
                };

                return await connection.SendAsync<ShareGroupDescribeRequest, ShareGroupDescribeResponse>(
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            })).ConfigureAwait(false);

            var result = new Dictionary<string, ShareGroupDescription>();

            foreach (ShareGroupDescribeResponse response in describeResponses)
            {
                foreach (ShareGroupDescribeGroup group in response.Groups)
                {
                    if (group.ErrorCode != Protocol.ErrorCode.None)
                    {
                        throw new Errors.GroupException(group.ErrorCode,
                            $"DescribeShareGroups failed for group '{group.GroupId}': {group.ErrorCode}")
                        {
                            GroupId = group.GroupId
                        };
                    }

                    result[group.GroupId] = new ShareGroupDescription
                    {
                        GroupId = group.GroupId,
                        GroupState = group.GroupState,
                        GroupEpoch = group.GroupEpoch,
                        AssignmentEpoch = group.AssignmentEpoch,
                        AssignorName = group.AssignorName,
                        AuthorizedOperations = group.AuthorizedOperations,
                        Members = group.Members.Select(m => new ShareGroupMemberDescription
                        {
                            MemberId = m.MemberId,
                            RackId = m.RackId,
                            MemberEpoch = m.MemberEpoch,
                            ClientId = m.ClientId,
                            ClientHost = m.ClientHost,
                            SubscribedTopicNames = m.SubscribedTopicNames,
                            Assignment = m.Assignment?.TopicPartitions
                                ?.SelectMany(tp => tp.Partitions.Select(p =>
                                    new TopicPartition(tp.TopicName ?? string.Empty, p)))
                                .ToList()
                        }).ToList()
                    };
                }
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<IReadOnlyList<GroupListing>> ListShareGroupsAsync(
        ListShareGroupsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return ListGroupsCoreAsync(options?.States, s_shareGroupTypes, null, typesOptional: false, cancellationToken);
    }

    public async ValueTask<IReadOnlyDictionary<string, DeleteShareGroupResult>> DeleteShareGroupsAsync(
        IEnumerable<string> groupIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        cancellationToken.ThrowIfCancellationRequested();

        string[] groupIdList = groupIds.ToArray();
        var uniqueGroupIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string groupId in groupIdList)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
            if (!uniqueGroupIds.Add(groupId))
            {
                throw new ArgumentException($"Share group ID '{groupId}' is duplicated.", nameof(groupIds));
            }
        }

        if (groupIdList.Length == 0)
        {
            return new Dictionary<string, DeleteShareGroupResult>(StringComparer.Ordinal);
        }

        // Both collections intentionally survive retry attempts: terminal results prevent
        // resending completed groups, while ambiguity turns a later not-found response into success.
        var results = new Dictionary<string, DeleteShareGroupResult>(groupIdList.Length, StringComparer.Ordinal);
        var ambiguousGroups = new HashSet<string>(StringComparer.Ordinal);
        var shareWriteContext = new KafkaRequestWriteContext(CancellationToken.None);

        var retries = new BatchRetryTracker<string, DeleteShareGroupResult>(
            results,
            CreateRetryDeadline(nameof(DeleteShareGroupsAsync), Timeout.Infinite),
            failCallWhenExhausted: true);

        try
        {
            await WithRetryAsync(DeletePendingGroupsAsync, cancellationToken, isCounted: retries.IsCounted).ConfigureAwait(false);
        }
        catch (KafkaException exception) when (!cancellationToken.IsCancellationRequested
            && (exception is Errors.KafkaTimeoutException || RetryHelper.IsCoordinatorUnavailable(exception))
            && retries.HasOnlyCoordinatorFailures(groupIdList))
        {
            // The API timeout ended the wait for a coordinator. The other groups keep their results.
            retries.CompleteWithLastFailures();
        }

        retries.ThrowIfExhausted();

        var orderedResults = new Dictionary<string, DeleteShareGroupResult>(groupIdList.Length, StringComparer.Ordinal);
        foreach (string groupId in groupIdList)
        {
            orderedResults[groupId] = results[groupId];
        }

        return orderedResults;

        void Fail(string groupId, Exception failure, string? errorMessage = null)
        {
            retries.Fail(groupId, failure, new DeleteShareGroupResult
            {
                GroupId = groupId,
                ErrorCode = GetRetryErrorCode(failure),
                ErrorMessage = errorMessage
            });
        }

        async ValueTask DeletePendingGroupsAsync(CancellationToken attemptToken)
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            var groupsByCoordinator = new Dictionary<int, List<string>>();
            foreach (string groupId in groupIdList)
            {
                if (results.ContainsKey(groupId))
                {
                    continue;
                }

                int coordinatorId;
                try
                {
                    coordinatorId = await FindGroupCoordinatorAsync(
                        groupId,
                        attemptToken).ConfigureAwait(false);
                }
                catch (Errors.GroupException exception) when (exception.ErrorCode is { } errorCode &&
                    !errorCode.IsRetriable() &&
                    !errorCode.RequiresMetadataRefresh())
                {
                    results[groupId] = new DeleteShareGroupResult
                    {
                        GroupId = groupId,
                        ErrorCode = errorCode
                    };
                    continue;
                }
                catch (Errors.GroupException exception) when (RetryHelper.IsCoordinatorUnavailable(exception))
                {
                    Fail(groupId, exception);
                    continue;
                }

                if (!groupsByCoordinator.TryGetValue(coordinatorId, out List<string>? coordinatorGroups))
                {
                    coordinatorGroups = [];
                    groupsByCoordinator[coordinatorId] = coordinatorGroups;
                }

                coordinatorGroups.Add(groupId);
            }

            foreach ((int coordinatorId, List<string>? coordinatorGroups) in groupsByCoordinator)
            {
                DeleteGroupsResponse response;
                try
                {
                    response = await SendDeleteGroupsAsync(
                        coordinatorId, coordinatorGroups, retries, ambiguousGroups, shareWriteContext, attemptToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (retries.IsRetriable(exception) && !attemptToken.IsCancellationRequested)
                {
                    foreach (string groupId in coordinatorGroups)
                    {
                        Fail(groupId, exception);
                    }

                    continue;
                }

                var coordinatorGroupIds = new HashSet<string>(coordinatorGroups, StringComparer.Ordinal);
                var responseGroupIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (DeleteGroupsResponseResult groupResult in response.Results)
                {
                    if (!coordinatorGroupIds.Contains(groupResult.GroupId))
                    {
                        continue;
                    }

                    responseGroupIds.Add(groupResult.GroupId);
                    ErrorCode errorCode = groupResult.ErrorCode;
                    if (errorCode.IsRetriable() || errorCode.RequiresMetadataRefresh())
                    {
                        if (MayHaveAppliedDespiteError(errorCode))
                        {
                            ambiguousGroups.Add(groupResult.GroupId);
                        }

                        Fail(
                            groupResult.GroupId,
                            new Errors.GroupException(
                                errorCode,
                                FormatDeleteGroupFailure("DeleteShareGroups", groupResult))
                            {
                                GroupId = groupResult.GroupId
                            },
                            groupResult.ErrorMessage);
                        continue;
                    }

                    if (errorCode == Protocol.ErrorCode.GroupIdNotFound &&
                        ambiguousGroups.Contains(groupResult.GroupId))
                    {
                        errorCode = Protocol.ErrorCode.None;
                    }

                    results[groupResult.GroupId] = new DeleteShareGroupResult
                    {
                        GroupId = groupResult.GroupId,
                        ErrorCode = errorCode,
                        ErrorMessage = errorCode == Protocol.ErrorCode.None ? null : groupResult.ErrorMessage
                    };
                }

                foreach (string groupId in coordinatorGroups)
                {
                    if (!responseGroupIds.Contains(groupId))
                    {
                        results[groupId] = new DeleteShareGroupResult
                        {
                            GroupId = groupId,
                            ErrorCode = Protocol.ErrorCode.UnknownServerError
                        };
                    }
                }
            }

            retries.ThrowIfRetryNeeded();
        }
    }

    public async ValueTask<IReadOnlyList<ShareGroupOffsetDescription>> DescribeShareGroupOffsetsAsync(
        string groupId,
        IEnumerable<TopicPartition>? partitions = null,
        CancellationToken cancellationToken = default)
    {
        var partitionList = partitions?.ToList();

        return await WithRetryAsync<IReadOnlyList<ShareGroupOffsetDescription>>(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            int coordinatorId = await FindGroupCoordinatorAsync(groupId, attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;

            // Build topics filter from partitions list, or null for all
            IReadOnlyList<DescribeShareGroupOffsetsRequestTopic>? requestTopics = null;
            if (partitionList is { Count: > 0 })
            {
                requestTopics = partitionList
                    .GroupBy(tp => tp.Topic)
                    .Select(g => new DescribeShareGroupOffsetsRequestTopic
                    {
                        TopicName = g.Key,
                        Partitions = g.Select(tp => tp.Partition).ToList()
                    })
                    .ToList();
            }

            var request = new DescribeShareGroupOffsetsRequest
            {
                Groups =
                [
                    new DescribeShareGroupOffsetsRequestGroup
                    {
                        GroupId = groupId,
                        Topics = requestTopics
                    }
                ]
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.DescribeShareGroupOffsets,
                DescribeShareGroupOffsetsRequest.LowestSupportedVersion,
                DescribeShareGroupOffsetsRequest.HighestSupportedVersion);

            DescribeShareGroupOffsetsResponse response = await connection.SendAsync<DescribeShareGroupOffsetsRequest, DescribeShareGroupOffsetsResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            var result = new List<ShareGroupOffsetDescription>();

            foreach (DescribeShareGroupOffsetsResponseGroup group in response.Groups)
            {
                if (group.ErrorCode != Protocol.ErrorCode.None)
                {
                    throw new Errors.GroupException(group.ErrorCode,
                        $"DescribeShareGroupOffsets failed for group '{group.GroupId}': {group.ErrorCode}")
                    {
                        GroupId = group.GroupId
                    };
                }

                foreach (DescribeShareGroupOffsetsResponseTopic topic in group.Topics)
                {
                    foreach (DescribeShareGroupOffsetsResponsePartition partition in topic.Partitions)
                    {
                        result.Add(new ShareGroupOffsetDescription
                        {
                            TopicPartition = new TopicPartition(topic.TopicName, partition.PartitionIndex),
                            StartOffset = partition.StartOffset,
                            LeaderEpoch = partition.LeaderEpoch,
                            Lag = partition.Lag,
                            ErrorCode = partition.ErrorCode,
                            ErrorMessage = partition.ErrorMessage
                        });
                    }
                }
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask AlterShareGroupOffsetsAsync(
        string groupId,
        IEnumerable<ShareGroupOffsetAlteration> offsets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offsets);

        // A broker accepts a negative offset, and the share group then loses its position in the partition.
        ShareGroupOffsetAlteration[] offsetList = offsets.ToArray();
        foreach (ShareGroupOffsetAlteration offset in offsetList)
        {
            ArgumentNullException.ThrowIfNull(offset, nameof(offsets));
            ValidateTopicPartition(offset.TopicPartition, nameof(offsets));
            ArgumentOutOfRangeException.ThrowIfNegative(offset.StartOffset, nameof(offsets));
        }

        // Hoisted outside WithRetryAsync intentionally: derived purely from the caller's
        // immutable input, safe to reuse across retries.
        var topicData = offsetList
            .GroupBy(o => o.TopicPartition.Topic)
            .Select(g => new AlterShareGroupOffsetsRequestTopic
            {
                TopicName = g.Key,
                Partitions = g.Select(o => new AlterShareGroupOffsetsRequestPartition
                {
                    PartitionIndex = o.TopicPartition.Partition,
                    StartOffset = o.StartOffset
                }).ToList()
            })
            .ToList();

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            int coordinatorId = await FindGroupCoordinatorAsync(groupId, attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;

            var request = new AlterShareGroupOffsetsRequest
            {
                GroupId = groupId,
                Topics = topicData
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.AlterShareGroupOffsets,
                AlterShareGroupOffsetsRequest.LowestSupportedVersion,
                AlterShareGroupOffsetsRequest.HighestSupportedVersion);

            AlterShareGroupOffsetsResponse response = await connection.SendAsync<AlterShareGroupOffsetsRequest, AlterShareGroupOffsetsResponse>(
                request,
                apiVersion,
                attemptToken).ConfigureAwait(false);

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                throw new Errors.GroupException(response.ErrorCode,
                    $"AlterShareGroupOffsets failed for group '{groupId}': {response.ErrorCode}")
                {
                    GroupId = groupId
                };
            }

            foreach (AlterShareGroupOffsetsResponseTopic topic in response.Responses)
            {
                foreach (AlterShareGroupOffsetsResponsePartition partition in topic.Partitions)
                {
                    if (partition.ErrorCode != Protocol.ErrorCode.None)
                    {
                        throw new Errors.GroupException(partition.ErrorCode,
                            $"AlterShareGroupOffsets failed for group '{groupId}', " +
                            $"topic '{topic.TopicName}', partition {partition.PartitionIndex}: {partition.ErrorCode}")
                        {
                            GroupId = groupId
                        };
                    }
                }
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DeleteShareGroupOffsetsAsync(
        string groupId,
        IEnumerable<string> topics,
        CancellationToken cancellationToken = default)
    {
        var topicData = topics
            .Select(t => new DeleteShareGroupOffsetsRequestTopic { TopicName = t })
            .ToList();
        bool deleteMayHaveApplied = false;
        var writeContext = new KafkaRequestWriteContext(CancellationToken.None);

        await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            bool isRetryAttempt = deleteMayHaveApplied;
            int coordinatorId = await FindGroupCoordinatorAsync(groupId, attemptToken).ConfigureAwait(false);
            using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(coordinatorId, attemptToken).ConfigureAwait(false);
            IKafkaConnection connection = connectionLease.Connection;

            var request = new DeleteShareGroupOffsetsRequest
            {
                GroupId = groupId,
                Topics = topicData
            };

            short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                connection,
                Protocol.ApiKey.DeleteShareGroupOffsets,
                DeleteShareGroupOffsetsRequest.LowestSupportedVersion,
                DeleteShareGroupOffsetsRequest.HighestSupportedVersion);

            DeleteShareGroupOffsetsResponse response;
            try
            {
                response = await SendObservingWriteAsync<DeleteShareGroupOffsetsRequest, DeleteShareGroupOffsetsResponse>(
                    writeContext,
                    connection,
                    request,
                    apiVersion,
                    attemptToken).ConfigureAwait(false);
            }
            catch
            {
                deleteMayHaveApplied |= writeContext.WriteStarted;
                throw;
            }

            if (response.ErrorCode != Protocol.ErrorCode.None)
            {
                if (isRetryAttempt && response.ErrorCode == Protocol.ErrorCode.GroupIdNotFound)
                {
                    return;
                }

                if (MayHaveAppliedDespiteError(response.ErrorCode))
                {
                    deleteMayHaveApplied = true;
                }

                throw new Errors.GroupException(response.ErrorCode,
                    $"DeleteShareGroupOffsets failed for group '{groupId}': {response.ErrorCode}")
                {
                    GroupId = groupId
                };
            }

            foreach (DeleteShareGroupOffsetsResponseTopic topic in response.Responses)
            {
                if (topic.ErrorCode != Protocol.ErrorCode.None)
                {
                    if (MayHaveAppliedDespiteError(topic.ErrorCode))
                    {
                        deleteMayHaveApplied = true;
                    }

                    throw new Errors.GroupException(topic.ErrorCode,
                        $"DeleteShareGroupOffsets failed for group '{groupId}', topic '{topic.TopicName}': {topic.ErrorCode}")
                    {
                        GroupId = groupId
                    };
                }
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask EnsureInitializedAsync(
        CancellationToken cancellationToken,
        [CallerMemberName] string operation = "")
    {
        if (_controllerMetadataManager is { } controllerMetadataManager)
        {
            EnsureControllerOperationSupported(operation);
            await controllerMetadataManager.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_metadataManager.Metadata.LastRefreshed == default)
        {
            await _metadataManager.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }

        if (Volatile.Read(ref _telemetryStartAttempted) == 0)
        {
            await StartTelemetryOnceAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // For operations that run under their own deadline token and turn failures around their retry
    // loop into per-group results. Their initialization runs before that loop, so a transport-level
    // failure (for example a bootstrap broker refusing the connection) is retried here until the
    // deadline token ends the call, like a coordinator-lookup failure inside the loop. Any other
    // initialization failure surfaces as it is. It is not RetryHelper's loop because that loop
    // also retries client routing failures, which here can wrap a non-transport fault that must
    // surface. When the deadline ends the wait, the cancellation carries the last transport
    // failure as its inner exception, as RetryHelper's does.
    private async ValueTask InitializeUntilDeadlineAsync(string operation, CancellationToken deadlineToken)
    {
        Exception? lastFailure = null;
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await EnsureInitializedAsync(deadlineToken, operation).ConfigureAwait(false);
                    return;
                }
                catch (Exception exception) when (!deadlineToken.IsCancellationRequested && HasSocketLevelCause(exception))
                {
                    lastFailure = exception;
                    int delayMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
                        _options.RetryBackoffMs,
                        _options.RetryBackoffMaxMs,
                        attempt);
                    await Task.Delay(delayMs, deadlineToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException ex) when (lastFailure is not null
            && ex.InnerException is null
            && deadlineToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(
                $"{operation} initialization was still failing when the wait was cancelled: {lastFailure.Message}",
                lastFailure,
                deadlineToken);
        }

        static bool HasSocketLevelCause(Exception exception)
        {
            for (Exception? current = exception; current is not null; current = current.InnerException)
            {
                if (TransportFailureClassifier.IsSocketLevelFailure(current))
                {
                    return true;
                }
            }

            return false;
        }
    }

    // Reports a failure that arrived with, or because of, the deadline token as cancellation while
    // keeping its cause. A retry loop's cancellation already carries its last failure, which is
    // kept, so the timeout the deadline owner raises names the failure rather than the wait.
    private static OperationCanceledException CancellationWithCause(Exception failure, CancellationToken token)
    {
        Exception? cause = failure is OperationCanceledException canceled ? canceled.InnerException : failure;
        return cause is null
            ? new OperationCanceledException(token)
            : new OperationCanceledException(cause.Message, cause, token);
    }

    private async ValueTask StartTelemetryOnceAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _telemetryStartAttempted, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await _telemetryManager.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Volatile.Write(ref _telemetryStartAttempted, 0);
            throw;
        }
    }

    /// <summary>
    /// Retry budget for an admin call without a per-call timeout. Matches Java's
    /// <c>default.api.timeout.ms</c>.
    /// </summary>
    internal const int DefaultApiTimeoutMs = 60_000;

    // The budget WithRetryAsync applies when the API has no per-call timeout. Tests shorten it;
    // it is not a public option.
    internal int DefaultApiTimeoutBudgetMs
    {
        get; init;
    } = DefaultApiTimeoutMs;

    // Sends a mutation whose replay handling depends on whether a failed attempt could have reached
    // the broker. writeContext.WriteStarted is set once the frame write starts. A failure before
    // that point (a retired or disconnected connection, the wait for the write lock) sent nothing.
    // A connection that cannot report the write start is treated as having started it. The context
    // is reset on every send, so one context per call serves all its batches and attempts; read
    // WriteStarted only in the catch around this send.
    private static ValueTask<TResponse> SendObservingWriteAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        KafkaRequestWriteContext writeContext,
        IKafkaConnection connection,
        TRequest request,
        short apiVersion,
        CancellationToken cancellationToken)
        where TRequest : Protocol.IKafkaRequest<TResponse>
        where TResponse : Protocol.IKafkaResponse
    {
        writeContext.Reset();
        if (connection is IKafkaRequestWriteObserverConnection observer)
        {
            return observer.SendWithWriteObservationAsync<TRequest, TResponse>(
                request, apiVersion, writeContext.WriteStartedCallback, cancellationToken);
        }

        writeContext.MarkWriteStarted();
        return connection.SendAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
    }

    // An error response after which the broker may still apply the request: REQUEST_TIMED_OUT means
    // it stopped waiting for the change to commit, not that it dropped the change. A replay after
    // that answer is as ambiguous as one after a lost response, so the same replay tolerance
    // applies. NOT_CONTROLLER and NOT_COORDINATOR reject the request before it is processed and
    // stay unambiguous, as the existing replay contract (#1411) and its tests define.
    private static bool MayHaveAppliedDespiteError(Protocol.ErrorCode errorCode)
    {
        return errorCode == Protocol.ErrorCode.RequestTimedOut;
    }

    // DeleteGroups v3 (KIP-1331) carries the broker's reason, for example why GROUP_DELETION_FAILED
    // left the group in place; older versions report the error code alone.
    private static string FormatDeleteGroupFailure(string operation, DeleteGroupsResponseResult groupResult)
    {
        return groupResult.ErrorMessage is { Length: > 0 } message
            ? $"{operation} failed for group '{groupResult.GroupId}': {groupResult.ErrorCode}: {message}"
            : $"{operation} failed for group '{groupResult.GroupId}': {groupResult.ErrorCode}";
    }

    // For options whose TimeoutMs is also sent to the broker as the operation timeout. A positive
    // value bounds the whole call, retries included, as Java's AdminClient does: once the broker
    // would have given up, retrying longer cannot help. Zero keeps its broker meaning (start the
    // operation, do not wait for it to complete), so the call keeps the default budget.
    private static int? OperationTimeoutBudget(int operationTimeoutMs)
    {
        return operationTimeoutMs > 0 ? operationTimeoutMs : null;
    }

    // After a mutation that already succeeded, a metadata refresh only updates the cached view
    // for the named topics. The mutation's result does not depend on it. It runs
    // best-effort within what is left of the call's budget, so an unreachable broker can neither
    // push the call past its timeout nor turn a completed mutation into a failure. The caller's
    // own cancellation still surfaces.
    private async ValueTask RefreshMetadataAfterMutationAsync(
        IReadOnlyList<string> topicNames,
        long startedAt,
        int budgetMs,
        CancellationToken cancellationToken)
    {
        TimeSpan remaining = TimeSpan.FromMilliseconds(budgetMs) - System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
        if (remaining <= TimeSpan.Zero || topicNames.Count == 0)
        {
            return;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(remaining);
        try
        {
            await _metadataManager.RefreshTopicMetadataAsync(topicNames, allowAutoTopicCreation: false, budget.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The next metadata refresh catches up; the mutation itself has completed.
        }
    }

    // Transport failures (a broker that refuses connections or drops them) are retried until
    // the call's API timeout, not for a fixed number of attempts: a broker killed without a
    // clean shutdown stays in cluster metadata until its session expires, and a count-bounded
    // retry spends every attempt inside that window and surfaces a raw socket exception. A
    // coordinator that answers that it moved or is still loading is retried as long. Other errors
    // a broker answered with keep the RetryHelper.MaxRetries bound. Mutations that cannot be
    // replayed safely detect a lost response inside their operation.
    //
    // The operation receives a token that also ends at the API timeout, so an attempt the broker
    // accepted but never answers cannot overrun the budget by up to RequestTimeoutMs. The linked
    // source and its timer are per call, and only for a call that owns its deadline.
    //
    // timeoutMs is the call's own TimeoutMs option, or null for an API without one (the budget is
    // then DefaultApiTimeoutBudgetMs); zero is an already-expired deadline. Timeout.Infinite is for an
    // explicitly timed operation retrying inside its own deadline: the caller's token already ends
    // the call, so no second timer is started that could end it early or first. Every caller initializes the
    // client inside its operation with the attempt token, so initialization counts against the
    // same budget, including the default one.
    // Returns the retry loop's own ValueTask<bool> (callers discard the value) so that no wrapper
    // frame is added above the loop, whether the call completes synchronously or after a retry.
    private ValueTask<bool> WithRetryAsync(
        Func<CancellationToken, ValueTask> operation,
        CancellationToken cancellationToken,
        int? timeoutMs = null,
        [CallerMemberName] string operationName = "",
        Func<Exception, bool>? isCounted = null)
    {
        return WithRetryCoreAsync(s_invokeVoidOperation, operation, timeoutMs, operationName, cancellationToken, isCounted);
    }

    private static readonly Func<Func<CancellationToken, ValueTask>, CancellationToken, ValueTask<bool>> s_invokeVoidOperation =
        static (voidOperation, attemptToken) =>
        {
            // A completed operation, successful or faulted, is observed here: a fault throws
            // straight into the retry loop without another async frame or exception rethrow.
            ValueTask pending = voidOperation(attemptToken);
            if (!pending.IsCompleted)
            {
                return AwaitOperationAsync(pending);
            }

            pending.GetAwaiter().GetResult();
            return new ValueTask<bool>(true);

            static async ValueTask<bool> AwaitOperationAsync(ValueTask operation)
            {
                await operation.ConfigureAwait(false);
                return true;
            }
        };

    private ValueTask<T> WithRetryAsync<T>(
        Func<CancellationToken, ValueTask<T>> operation,
        CancellationToken cancellationToken,
        int? timeoutMs = null,
        [CallerMemberName] string operationName = "")
    {
        return WithRetryCoreAsync<T, Func<CancellationToken, ValueTask<T>>>(
            static (resultOperation, attemptToken) => resultOperation(attemptToken),
            operation,
            timeoutMs,
            operationName,
            cancellationToken);
    }

    // The operation reaches the retry loop through a struct and static callbacks, so a call adds
    // no closure of its own. With Timeout.Infinite the caller's token is the deadline: the retry
    // loop runs directly on it, with no linked source, timer, clock read or extra async frame.
    private ValueTask<T> WithRetryCoreAsync<T, TOperation>(
        Func<TOperation, CancellationToken, ValueTask<T>> invoke,
        TOperation operation,
        int? timeoutMs,
        string operationName,
        CancellationToken cancellationToken,
        Func<Exception, bool>? isCounted = null)
    {
        if (timeoutMs == 0)
        {
            return cancellationToken.IsCancellationRequested
                ? new ValueTask<T>(Task.FromCanceled<T>(cancellationToken))
                : new ValueTask<T>(Task.FromException<T>(new Errors.KafkaTimeoutException(
                    Errors.TimeoutKind.Api,
                    TimeSpan.Zero,
                    TimeSpan.Zero,
                    $"{operationName} timed out after 0 ms.")));
        }

        int budgetMs = timeoutMs ?? DefaultApiTimeoutBudgetMs;
        RetryDeadline deadline = CreateRetryDeadline(operationName, budgetMs) with
        {
            IsCountedByOperation = isCounted
        };
        if (budgetMs == Timeout.Infinite)
        {
            return RetryHelper.WithRetryUntilDeadlineAsync(
                static state => state.Invoke(state.Operation, state.AttemptToken),
                static (_, state, token) => state.Admin.RecoverForRetryAsync(token),
                new RetryAttemptState<T, TOperation>(this, invoke, operation, cancellationToken),
                _options.RetryBackoffMs,
                _options.RetryBackoffMaxMs,
                RetryHelper.MaxRetries,
                deadline,
                cancellationToken);
        }

        return WithOwnedBudgetAsync(invoke, operation, budgetMs, deadline, operationName, cancellationToken);
    }

    // A call that owns its deadline: the attempt token ends at the API timeout, so an attempt the
    // broker accepted but never answers cannot overrun the budget.
    private async ValueTask<T> WithOwnedBudgetAsync<T, TOperation>(
        Func<TOperation, CancellationToken, ValueTask<T>> invoke,
        TOperation operation,
        int budgetMs,
        RetryDeadline deadline,
        string operationName,
        CancellationToken cancellationToken)
    {
        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var apiTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        apiTimeout.CancelAfter(budgetMs);
        CancellationToken attemptToken = apiTimeout.Token;

        try
        {
            return await RetryHelper.WithRetryUntilDeadlineAsync(
                static state => state.Invoke(state.Operation, state.AttemptToken),
                static (_, state, token) => state.Admin.RecoverForRetryAsync(token),
                new RetryAttemptState<T, TOperation>(this, invoke, operation, attemptToken),
                _options.RetryBackoffMs,
                _options.RetryBackoffMaxMs,
                RetryHelper.MaxRetries,
                deadline,
                attemptToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (apiTimeout.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            // The API timeout ended an attempt still in flight, a recovery or a backoff. The
            // retry loop attaches the last failure it saw as the inner exception; with none, the
            // broker accepted the request and never answered.
            TimeSpan elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
            throw ex.InnerException is { } lastFailure
                ? new Errors.KafkaTimeoutException(
                    Errors.TimeoutKind.Api,
                    elapsed,
                    deadline.Budget,
                    $"{operationName} did not complete within {budgetMs}ms: {lastFailure.Message}",
                    lastFailure)
                : new Errors.KafkaTimeoutException(
                    Errors.TimeoutKind.Api,
                    elapsed,
                    deadline.Budget,
                    $"{operationName} did not complete within {budgetMs}ms: no response was received.",
                    ex);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested && ex.CancellationToken != cancellationToken)
        {
            throw CallerCancellation(ex, cancellationToken);
        }
        finally
        {
            apiTimeout.Dispose();
        }
    }

    // The caller's own cancellation reports the caller's token, whichever linked deadline token
    // the wait observed, so filters such as `when (ex.CancellationToken == token)` keep working.
    // The failure the cancellation carries (a retry loop's last failure) is kept. Used only on the
    // cancellation path of every admin wrapper that links a deadline to the caller's token.
    internal static OperationCanceledException CallerCancellation(
        OperationCanceledException canceled,
        CancellationToken callerToken)
    {
        return canceled.CancellationToken == callerToken
            ? canceled
            : new OperationCanceledException(canceled.Message, canceled.InnerException, callerToken);
    }

    // Recovery between attempts: rediscover the controller on controller bootstrap, otherwise
    // refresh cluster metadata so the next attempt routes to the current broker.
    private ValueTask RecoverForRetryAsync(CancellationToken cancellationToken)
    {
        return _controllerMetadataManager is null
            ? RetryHelper.RefreshMetadataForRetryAsync(_metadataManager, cancellationToken)
            : RefreshControllerForRetryAsync(cancellationToken);
    }

    private readonly struct RetryAttemptState<T, TOperation>(
        AdminClient admin,
        Func<TOperation, CancellationToken, ValueTask<T>> invoke,
        TOperation operation,
        CancellationToken attemptToken)
    {
        public AdminClient Admin
        {
            get;
        } = admin;

        public Func<TOperation, CancellationToken, ValueTask<T>> Invoke
        {
            get;
        } = invoke;

        public TOperation Operation
        {
            get;
        } = operation;

        public CancellationToken AttemptToken
        {
            get;
        } = attemptToken;
    }

    // For per-group result APIs (Streams group offsets and deletion) that report a group whose
    // coordinator stays unreachable as that group's error after RetryHelper.MaxRetries, so the
    // rest of the batch still returns promptly. A coordinator that answers that it is not ready is
    // retried until cancellationToken, which carries the call's deadline. They are rejected on
    // controller bootstrap.
    private ValueTask<T> WithCountedRetryAsync<T>(
        Func<ValueTask<T>> operation,
        Func<Exception, bool> isCounted,
        CancellationToken cancellationToken)
    {
        return RetryHelper.WithRetryAsync(
            operation,
            _metadataManager,
            cancellationToken,
            _options.RetryBackoffMs,
            _options.RetryBackoffMaxMs,
            deadline: s_countedRetryDeadline with
            {
                IsCountedByOperation = isCounted
            });
    }

    // A disposed connection is not retried here: these mutations cannot tell whether it was used.
    private static readonly RetryDeadline s_countedRetryDeadline = new(
        "Group operation",
        Timeout.InfiniteTimeSpan,
        IsOwnerDisposed: static () => true,
        RetryCoordinatorErrors: true,
        BoundTransportFailures: true);

    // Only a coordinator answers with the coordinator errors, so every admin call can retry them
    // until its deadline. They reject a request before it is processed, so a mutation is safe too.
    private RetryDeadline CreateRetryDeadline(string operationName, int timeoutMs)
    {
        return new(
            operationName,
            TimeSpan.FromMilliseconds(timeoutMs),
            _isDisposed ??= () => Volatile.Read(ref _disposed) != 0,
            RetryCoordinatorErrors: true);
    }

    private static void EnsureControllerOperationSupported(string operation)
    {
        if (operation is nameof(DescribeClusterAsync)
            or nameof(DescribeFeaturesAsync)
            or nameof(UpdateFeaturesAsync)
            or nameof(AlterPartitionReassignmentsAsync)
            or nameof(ListPartitionReassignmentsAsync)
            or nameof(DescribeUserScramCredentialsAsync)
            or nameof(DescribeClientQuotasAsync)
            or nameof(AlterClientQuotasAsync)
            or nameof(DescribeDelegationTokensAsync)
            or nameof(DescribeConfigsAsync)
            or nameof(AlterConfigsAsync)
            or nameof(IncrementalAlterConfigsAsync)
            or nameof(CreateAclsAsync)
            or nameof(DeleteAclsAsync)
            or nameof(DescribeAclsAsync)
            or nameof(ElectLeadersAsync)
            or nameof(DescribeMetadataQuorumAsync)
            or nameof(AddRaftVoterAsync)
            or nameof(RemoveRaftVoterAsync)
            or nameof(UnregisterBrokerAsync)
            or nameof(UnregisterControllerAsync))
        {
            return;
        }

        throw new KafkaException(
            Protocol.ErrorCode.UnsupportedEndpointType,
            $"Admin operation {operation} is not supported when using controller bootstrap endpoints.");
    }

    private async ValueTask RefreshControllerForRetryAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _controllerMetadataManager!.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (RetryHelper.IsRetriableRequestFailure(ex)
                                   || ex is InvalidOperationException and not ObjectDisposedException)
        {
            // Best effort: retain the operation's typed failure if discovery remains unavailable.
        }
    }

    private static WriteTxnMarkersResponsePartition FindAbortTransactionPartition(
        WriteTxnMarkersResponse response,
        AbortTransactionSpec transaction)
    {
        TopicPartition topicPartition = transaction.TopicPartition;
        foreach (WriteTxnMarkersResponseMarker marker in response.Markers)
        {
            if (marker.ProducerId != transaction.ProducerId)
            {
                continue;
            }

            foreach (WriteTxnMarkersResponseTopic topic in marker.Topics)
            {
                if (!string.Equals(topic.Name, topicPartition.Topic, StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (WriteTxnMarkersResponsePartition partition in topic.Partitions)
                {
                    if (partition.PartitionIndex == topicPartition.Partition)
                    {
                        return partition;
                    }
                }
            }
        }

        throw new KafkaException(Protocol.ErrorCode.UnknownServerError,
            $"WriteTxnMarkers response did not include {topicPartition.Topic}-{topicPartition.Partition} for producer {transaction.ProducerId}.");
    }

    private async ValueTask<KafkaConnectionLease> LeaseControllerAsync(
        Protocol.ApiKey apiKey,
        CancellationToken cancellationToken)
    {
        if (_controllerMetadataManager is { } controllerMetadataManager)
        {
            return await controllerMetadataManager.LeaseActiveControllerAsync(apiKey, cancellationToken)
                .ConfigureAwait(false);
        }

        int controllerId = _metadataManager.Metadata.ControllerId;
        if (controllerId < 0)
        {
            throw new Errors.ControllerUnavailableException();
        }

        return await _connectionPool.LeaseConnectionAsync(controllerId, cancellationToken).ConfigureAwait(false);
    }

    // Only used while resolving an ambiguous AddRaftVoter or RemoveRaftVoter, never on a message
    // path. A null directory ID matches any voter with this ID. With expected listeners (an
    // AddRaftVoter replay), the voter must also advertise exactly those endpoints, in any order:
    // a voter with the same ID and directory but other endpoints means the requested endpoints
    // were never installed. DescribeQuorum before v2 reports neither directories nor endpoints,
    // so such a replay cannot be confirmed and the broker's error surfaces instead.
    private async ValueTask<bool> QuorumHasVoterAsync(
        int voterId,
        Guid? voterDirectoryId,
        CancellationToken cancellationToken,
        IReadOnlyList<RaftVoterEndpointData>? expectedListeners = null)
    {
        // Runs inside the mutation's attempt, whose token already carries the call's deadline.
        MetadataQuorumDescription quorum = await DescribeMetadataQuorumCoreAsync(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        foreach (QuorumReplicaState voter in quorum.CurrentVoters)
        {
            if (voter.ReplicaId != voterId)
            {
                continue;
            }

            if (expectedListeners is null)
            {
                // DescribeQuorum before v2 carries no directory IDs; the voter ID is all there is.
                if (voterDirectoryId is not { } expected ||
                    voter.ReplicaDirectoryId is not { } directoryId ||
                    directoryId == expected)
                {
                    return true;
                }

                continue;
            }

            if (voter.ReplicaDirectoryId == voterDirectoryId &&
                QuorumNodeHasListeners(quorum.Nodes, voterId, expectedListeners))
            {
                return true;
            }
        }

        return false;
    }

    private static bool QuorumNodeHasListeners(
        IReadOnlyList<QuorumNode> nodes,
        int nodeId,
        IReadOnlyList<RaftVoterEndpointData> expected)
    {
        foreach (QuorumNode node in nodes)
        {
            if (node.NodeId != nodeId)
            {
                continue;
            }

            if (node.Listeners.Count != expected.Count)
            {
                return false;
            }

            foreach (RaftVoterEndpointData listener in expected)
            {
                bool found = false;
                foreach (RaftVoterEndpoint advertised in node.Listeners)
                {
                    if (string.Equals(advertised.Name, listener.Name, StringComparison.Ordinal) &&
                        string.Equals(advertised.Host, listener.Host, StringComparison.OrdinalIgnoreCase) &&
                        advertised.Port == listener.Port)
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

        return false;
    }

    private static QuorumReplicaState MapQuorumReplicaState(DescribeQuorumReplicaState state)
    {
        return new()
        {
            ReplicaId = state.ReplicaId,
            ReplicaDirectoryId = state.ReplicaDirectoryId,
            LogEndOffset = state.LogEndOffset,
            LastFetchTimestamp = state.LastFetchTimestamp,
            LastCaughtUpTimestamp = state.LastCaughtUpTimestamp
        };
    }

    private static QuorumNode MapQuorumNode(DescribeQuorumResponseNode node)
    {
        return new()
        {
            NodeId = node.NodeId,
            Listeners = node.Listeners.Select(MapRaftVoterEndpoint).ToArray()
        };
    }

    private static RaftVoterEndpoint MapRaftVoterEndpoint(RaftVoterEndpointData endpoint)
    {
        return new()
        {
            Name = endpoint.Name,
            Host = endpoint.Host,
            Port = endpoint.Port
        };
    }

    private static IReadOnlyList<RaftVoterEndpointData> BuildRaftVoterEndpoints(IEnumerable<RaftVoterEndpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RaftVoterEndpointData[] result = endpoints.Select(endpoint =>
        {
            ArgumentNullException.ThrowIfNull(endpoint);
            ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.Host);
            if (endpoint.Port is < 0 or > ushort.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(endpoints), endpoint.Port, "Port must be between 0 and 65535.");
            }

            return new RaftVoterEndpointData
            {
                Name = endpoint.Name,
                Host = endpoint.Host,
                Port = (ushort)endpoint.Port
            };
        }).ToArray();

        if (result.Length == 0)
        {
            throw new ArgumentException("At least one listener endpoint is required.", nameof(endpoints));
        }

        return result;
    }

    private async ValueTask<int> FindGroupCoordinatorAsync(string groupId, CancellationToken cancellationToken)
    {
        IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
        if (brokers.Count == 0)
        {
            throw new InvalidOperationException("No brokers available");
        }

        var request = new FindCoordinatorRequest
        {
            Key = groupId,
            KeyType = CoordinatorType.Group
        };
        Exception? lastFailure = null;

        foreach (BrokerNode broker in brokers)
        {
            try
            {
                using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(
                    broker.NodeId,
                    cancellationToken).ConfigureAwait(false);
                IKafkaConnection connection = connectionLease.Connection;
                short apiVersion = _metadataManager.GetNegotiatedApiVersion(
                    connection,
                    Protocol.ApiKey.FindCoordinator,
                    FindCoordinatorRequest.LowestSupportedVersion,
                    FindCoordinatorRequest.HighestSupportedVersion);
                FindCoordinatorResponse response = await connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                    request,
                    apiVersion,
                    cancellationToken).ConfigureAwait(false);

                if (response.Coordinators.Count == 0)
                {
                    lastFailure = new Errors.GroupException(
                        Protocol.ErrorCode.CoordinatorNotAvailable,
                        "FindCoordinator returned an empty Coordinators array");
                    continue;
                }

                Coordinator coordinator = response.Coordinators[0];
                if (coordinator.ErrorCode is Protocol.ErrorCode.CoordinatorNotAvailable
                    or Protocol.ErrorCode.CoordinatorLoadInProgress)
                {
                    lastFailure = new Errors.GroupException(
                        coordinator.ErrorCode,
                        $"FindCoordinator failed: {coordinator.ErrorCode}");
                    continue;
                }

                if (coordinator.ErrorCode != Protocol.ErrorCode.None)
                {
                    throw new Errors.GroupException(
                        coordinator.ErrorCode,
                        $"FindCoordinator failed: {coordinator.ErrorCode}");
                }

                _connectionPool.RegisterBroker(coordinator.NodeId, coordinator.Host, coordinator.Port);
                return coordinator.NodeId;
            }
            catch (Exception exception) when (RetryHelper.IsRetriableRequestFailure(exception)
                && !cancellationToken.IsCancellationRequested)
            {
                lastFailure = exception;
            }
        }

        throw lastFailure ?? new Errors.GroupException(
            Protocol.ErrorCode.CoordinatorNotAvailable,
            $"FindCoordinator failed for group '{groupId}'");
    }

    private async ValueTask<int> FindTransactionCoordinatorAsync(string transactionalId, CancellationToken cancellationToken)
    {
        IReadOnlyList<BrokerNode> brokers = _metadataManager.Metadata.GetBrokers();
        if (brokers.Count == 0)
        {
            throw new InvalidOperationException("No brokers available");
        }

        using KafkaConnectionLease connectionLease = await _connectionPool.LeaseConnectionAsync(brokers[0].NodeId, cancellationToken).ConfigureAwait(false);

        IKafkaConnection connection = connectionLease.Connection;

        var request = new FindCoordinatorRequest
        {
            Key = transactionalId,
            KeyType = CoordinatorType.Transaction
        };

        short apiVersion = _metadataManager.GetNegotiatedApiVersion(
            connection,
            Protocol.ApiKey.FindCoordinator,
            FindCoordinatorRequest.LowestSupportedVersion,
            FindCoordinatorRequest.HighestSupportedVersion);

        FindCoordinatorResponse response = await connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
            request,
            apiVersion,
            cancellationToken).ConfigureAwait(false);

        if (response.Coordinators.Count == 0)
        {
            throw new KafkaException(Protocol.ErrorCode.CoordinatorNotAvailable,
                "FindCoordinator returned an empty Coordinators array");
        }

        Coordinator coordinator = response.Coordinators[0];
        if (coordinator.ErrorCode != Protocol.ErrorCode.None)
        {
            throw new KafkaException(coordinator.ErrorCode,
                $"FindCoordinator failed for transactional ID '{transactionalId}': {coordinator.ErrorCode}");
        }

        _connectionPool.RegisterBroker(coordinator.NodeId, coordinator.Host, coordinator.Port);
        return coordinator.NodeId;
    }

    private static IReadOnlyList<TopicPartition>? ParseMemberAssignment(byte[]? assignmentBytes)
    {
        if (assignmentBytes is null || assignmentBytes.Length == 0)
        {
            return null;
        }

        try
        {
            // Consumer protocol assignment format:
            // Version: int16
            // TopicPartitions: [TopicName: string, Partitions: [int32]]
            // UserData: nullable bytes (the length field is required)
            var reader = new Protocol.KafkaProtocolReader(assignmentBytes);

            short version = reader.ReadInt16();
            if (version < 0)
            {
                return null;
            }

            int topicCount = reader.ReadInt32();
            // Each topic needs a non-empty string and a partition-count field.
            // Bound the topic count by the encoded frame before reading entries.
            if (topicCount < 0 || topicCount > reader.Remaining / 7)
            {
                return null;
            }

            List<TopicPartition>? assignments = null;

            for (int i = 0; i < topicCount; i++)
            {
                short topicLength = reader.ReadInt16();
                if (topicLength <= 0)
                {
                    return null;
                }

                int topicOffset = (int)reader.Consumed;
                reader.Skip(topicLength);
                int partitionCount = reader.ReadInt32();
                if (partitionCount < 0 || partitionCount > reader.Remaining / sizeof(int))
                {
                    return null;
                }

                if (partitionCount == 0)
                {
                    continue;
                }
                // Empty assignments do not expose the topic name. Decode only names
                // that are retained in the result, after validating the wire bounds.
                string topic = Encoding.UTF8.GetString(assignmentBytes.AsSpan(topicOffset, topicLength));
                assignments ??= new List<TopicPartition>(partitionCount);
                for (int j = 0; j < partitionCount; j++)
                {
                    int partition = reader.ReadInt32();
                    if (partition < 0)
                    {
                        return null;
                    }

                    assignments.Add(new TopicPartition(topic, partition));
                }
            }

            if (reader.Remaining < sizeof(int))
            {
                return null;
            }

            int userDataLength = reader.ReadInt32();
            if (userDataLength < -1 || userDataLength > reader.Remaining)
            {
                return null;
            }

            if (userDataLength > 0)
            {
                reader.Skip(userDataLength);
            }

            return assignments is null ? Array.Empty<TopicPartition>() : assignments;
        }
        catch
        {
            // If we can't parse the assignment bytes, return null rather than failing
            return null;
        }
    }

    private static IReadOnlyList<TopicPartition>? FlattenAssignment(ConsumerGroupDescribeAssignment assignment)
    {
        if (assignment.TopicPartitions.Count == 0)
        {
            return null;
        }

        return assignment.TopicPartitions
            .SelectMany(topic => topic.Partitions.Select(partition => new TopicPartition(topic.TopicName, partition)))
            .ToList();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        int telemetryStopMs = Math.Max(1, Math.Min(_options.RequestTimeoutMs, 5000));
        await _telemetryManager.StopAsync(TimeSpan.FromMilliseconds(telemetryStopMs)).ConfigureAwait(false);
        await _telemetryManager.DisposeAsync().ConfigureAwait(false);

        if (_ownsResources)
        {
            _controllerMetadataManager?.Dispose();
            await _metadataManager.DisposeAsync().ConfigureAwait(false);
            await _connectionPool.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Options for the admin client.
/// </summary>
public sealed class AdminClientOptions
{
    private TimeSpan? _connectionTimeoutMax;
    private int _reconnectBackoffMs = 50;
    private int _reconnectBackoffMaxMs = 1000;
    private bool _isReconnectBackoffMsConfigured;
    private bool _isReconnectBackoffMaxMsConfigured;

    internal const string DefaultClientId = "dekaf-admin";

    public IReadOnlyList<string> BootstrapServers
    {
        get; init;
    } = [];
    public IReadOnlyList<string> BootstrapControllers
    {
        get; init;
    } = [];
    public string? ClientId
    {
        get; init;
    } = DefaultClientId;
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

    public bool UseTls
    {
        get; init;
    }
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

    public SaslMechanism SaslMechanism
    {
        get; init;
    } = SaslMechanism.None;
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

    /// <summary>
    /// GSSAPI (Kerberos) configuration. Required when <see cref="SaslMechanism"/> is
    /// <see cref="SaslMechanism.Gssapi"/>.
    /// </summary>
    public GssapiConfig? GssapiConfig
    {
        get; init;
    }

    /// <summary>
    /// OAuth 2.0 / OIDC configuration used to fetch bearer tokens from a token endpoint.
    /// Used when <see cref="SaslMechanism"/> is <see cref="SaslMechanism.OAuthBearer"/>.
    /// </summary>
    public OAuthBearerConfig? OAuthBearerConfig
    {
        get; init;
    }

    /// <summary>
    /// A callback that supplies OAuth bearer tokens on demand.
    /// Takes precedence over <see cref="OAuthBearerConfig"/> if both are specified.
    /// </summary>
    public Func<CancellationToken, ValueTask<OAuthBearerToken>>? OAuthBearerTokenProvider
    {
        get; init;
    }

    /// <summary>
    /// A pre-obtained OAuth bearer token. Use this for static tokens; for dynamic
    /// retrieval use <see cref="OAuthBearerTokenProvider"/> instead.
    /// </summary>
    public OAuthBearerToken? OAuthBearerToken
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
    /// Proxy used to reach brokers, or null to connect directly. See <see cref="ProxyConfig"/>.
    /// </summary>
    public ProxyConfig? Proxy
    {
        get; init;
    }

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
}

/// <summary>
/// Builder for creating admin clients.
/// </summary>
public sealed class AdminClientBuilder
{
    private readonly KafkaClientInfrastructure? _clientInfrastructure;
    private IReadOnlyList<string> _bootstrapServers = [];
    private IReadOnlyList<string> _bootstrapControllers = [];
    private string? _clientId;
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
    private AwsMskIamConfig? _awsMskIamConfig;
    private ILoggerFactory? _loggerFactory;
    private Dekaf.Diagnostics.IClientStateListener? _clientStateListener;
    private MetadataRecoveryStrategy _metadataRecoveryStrategy = MetadataRecoveryStrategy.Rebootstrap;
    private bool _metadataClusterCheckEnabled = true;
    private int _metadataRecoveryRebootstrapTriggerMs = 300000;
    private ClientDnsLookup _clientDnsLookup = ClientDnsLookup.UseAllDnsIps;
    private int _bootstrapResolveTimeoutMs = 120000;
    private ProxyConfig? _proxy;
    private TimeSpan _metadataMaxAge = TimeSpan.FromMilliseconds(ConnectionOptionValidation.DefaultMetadataMaxAgeMs);
    private bool _allowAutoTopicCreation;
    private readonly Dictionary<string, ApplicationTelemetryMetric> _applicationMetrics = new(StringComparer.Ordinal);
    private bool _enableMetricsPush = true;

    public AdminClientBuilder()
    {
    }

    internal AdminClientBuilder(KafkaClientInfrastructure clientInfrastructure)
    {
        _clientInfrastructure = clientInfrastructure;
        _enableMetricsPush = clientInfrastructure.EnableMetricsPush;
        _bootstrapServers = clientInfrastructure.BootstrapServers;
        _loggerFactory = clientInfrastructure.LoggerFactory;
        _retryBackoffMs = clientInfrastructure.RetryBackoffMs;
        _retryBackoffMaxMs = clientInfrastructure.RetryBackoffMaxMs;
        _bootstrapResolveTimeoutMs = clientInfrastructure.BootstrapResolveTimeoutMs;
    }

    public AdminClientBuilder WithBootstrapServers(string servers)
    {
        ThrowIfClientOwnedBootstrap();
        _bootstrapServers = BootstrapServerList.FromCommaSeparated(servers);
        return this;
    }

    public AdminClientBuilder WithBootstrapServers(params string[] servers)
    {
        ThrowIfClientOwnedBootstrap();
        _bootstrapServers = BootstrapServerList.FromValues(servers);
        return this;
    }

    /// <summary>
    /// Configures KRaft controller bootstrap endpoints for direct controller administration (KIP-919).
    /// This setting is mutually exclusive with <see cref="WithBootstrapServers(string)"/>.
    /// </summary>
    public AdminClientBuilder WithBootstrapControllers(string controllers)
    {
        ThrowIfClientOwnedBootstrap();
        _bootstrapControllers = BootstrapServerList.FromCommaSeparated(controllers);
        return this;
    }

    /// <summary>
    /// Configures KRaft controller bootstrap endpoints for direct controller administration (KIP-919).
    /// </summary>
    public AdminClientBuilder WithBootstrapControllers(params string[] controllers)
    {
        ThrowIfClientOwnedBootstrap();
        _bootstrapControllers = BootstrapServerList.FromValues(controllers);
        return this;
    }

    public AdminClientBuilder WithClientId(string clientId)
    {
        _clientId = clientId;
        return this;
    }

    public AdminClientBuilder UseTls()
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        return this;
    }

    /// <summary>
    /// Configures TLS with custom settings.
    /// </summary>
    /// <param name="config">The TLS configuration.</param>
    public AdminClientBuilder UseTls(TlsConfig config)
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
    public AdminClientBuilder UseMutualTls(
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
    public AdminClientBuilder UseMutualTls(
        X509Certificate2 clientCertificate,
        X509Certificate2? caCertificate = null)
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        _tlsConfig = TlsConfig.CreateMutualTls(clientCertificate, caCertificate);
        return this;
    }

    public AdminClientBuilder WithSaslPlain(string username, string password)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.Plain;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public AdminClientBuilder WithSaslPlain(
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

    public AdminClientBuilder WithSaslScramSha256(string username, string password)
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
    public AdminClientBuilder WithSaslScramMaxIterations(int maxIterations)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxIterations, 1);
        _saslScramMaxIterations = maxIterations;
        return this;
    }

    public AdminClientBuilder WithSaslScramSha256(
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

    public AdminClientBuilder WithSaslScramSha512(string username, string password)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha512;
        _saslUsername = username;
        _saslPassword = password;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    public AdminClientBuilder WithSaslScramSha512(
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

    public AdminClientBuilder WithSaslScramSha256DelegationToken(string tokenId, string tokenHmac)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.ScramSha256;
        _saslUsername = tokenId;
        _saslPassword = tokenHmac;
        _saslCredentialProvider = null;
        _saslScramTokenAuth = true;
        return this;
    }

    public AdminClientBuilder WithSaslScramSha512DelegationToken(string tokenId, string tokenHmac)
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
    /// Configures SASL/GSSAPI (Kerberos) authentication.
    /// </summary>
    /// <param name="config">The GSSAPI configuration.</param>
    public AdminClientBuilder WithGssapi(GssapiConfig config)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.Gssapi;
        _gssapiConfig = config ?? throw new ArgumentNullException(nameof(config));
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures SASL/OAUTHBEARER authentication using OAuth 2.0 client credentials.
    /// </summary>
    /// <param name="config">The OAuth configuration describing the token endpoint and client.</param>
    public AdminClientBuilder WithOAuthBearer(OAuthBearerConfig config)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.OAuthBearer;
        _oauthConfig = config ?? throw new ArgumentNullException(nameof(config));
        _oauthTokenProvider = null;
        _saslScramTokenAuth = false;
        return this;
    }

    /// <summary>
    /// Configures SASL/OAUTHBEARER authentication using OAuth 2.0 JWT-bearer assertion flow.
    /// </summary>
    /// <param name="options">The JWT-bearer OAuth options.</param>
    public AdminClientBuilder WithOAuthBearerJwtBearer(OAuthBearerJwtBearerOptions options)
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
    /// Configures SASL/OAUTHBEARER authentication using OAuth 2.0 JWT-bearer assertion flow.
    /// </summary>
    /// <param name="configure">Callback that configures the JWT-bearer OAuth options.</param>
    public AdminClientBuilder WithOAuthBearerJwtBearer(Action<OAuthBearerJwtBearerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerJwtBearerOptions();
        configure(options);
        return WithOAuthBearerJwtBearer(options);
    }

    /// <summary>Configures private-key JWT client authentication for <c>client_credentials</c>.</summary>
    public AdminClientBuilder WithOAuthBearerClientAssertion(OAuthBearerClientAssertionOptions options)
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
    public AdminClientBuilder WithOAuthBearerClientAssertion(Action<OAuthBearerClientAssertionOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerClientAssertionOptions();
        configure(options);
        return WithOAuthBearerClientAssertion(options);
    }

    /// <summary>
    /// Configures SASL/OAUTHBEARER authentication using Azure IMDS managed identity.
    /// </summary>
    /// <param name="options">The Azure IMDS OAuth options.</param>
    public AdminClientBuilder WithOAuthBearerAzureImds(OAuthBearerAzureImdsOptions options)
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
    /// Configures SASL/OAUTHBEARER authentication using Azure IMDS managed identity.
    /// </summary>
    /// <param name="configure">Callback that configures the Azure IMDS OAuth options.</param>
    public AdminClientBuilder WithOAuthBearerAzureImds(Action<OAuthBearerAzureImdsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OAuthBearerAzureImdsOptions { Resource = string.Empty };
        configure(options);
        return WithOAuthBearerAzureImds(options);
    }

    /// <summary>
    /// Configures SASL/OAUTHBEARER authentication using a custom token provider.
    /// </summary>
    /// <param name="tokenProvider">A callback that returns an OAuth bearer token on demand.</param>
    public AdminClientBuilder WithOAuthBearer(Func<CancellationToken, ValueTask<OAuthBearerToken>> tokenProvider)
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
    public AdminClientBuilder WithAwsMskIam(AwsMskIamConfig? config = null)
    {
        ThrowIfClientOwnedConnectionSettings();
        _saslMechanism = SaslMechanism.AwsMskIam;
        _awsMskIamConfig = config ?? new AwsMskIamConfig();
        _saslScramTokenAuth = false;
        return this;
    }

    public AdminClientBuilder WithLoggerFactory(ILoggerFactory loggerFactory)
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
    public AdminClientBuilder WithClientStateListener(Dekaf.Diagnostics.IClientStateListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        ThrowIfClientOwnedConnectionSettings();
        _clientStateListener = listener;
        return this;
    }

    /// <summary>
    /// Registers an application metric for broker telemetry subscriptions on built admin clients.
    /// Duplicate names replace the previous metric.
    /// </summary>
    /// <param name="metric">The application metric to register.</param>
    public AdminClientBuilder RegisterMetricForSubscription(ApplicationTelemetryMetric metric)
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
    public AdminClientBuilder UnregisterMetricFromSubscription(string name)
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
    public AdminClientBuilder WithMetricsPush(bool enabled = true)
    {
        _enableMetricsPush = enabled;
        return this;
    }

    /// <summary>
    /// Sets the metadata recovery strategy for when all known brokers become unavailable.
    /// </summary>
    /// <param name="strategy">The recovery strategy to use.</param>
    public AdminClientBuilder WithMetadataRecoveryStrategy(MetadataRecoveryStrategy strategy)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataRecoveryStrategy = strategy;
        return this;
    }

    /// <summary>
    /// Controls KIP-1242 cluster and broker identity checks on new connections.
    /// </summary>
    public AdminClientBuilder WithMetadataClusterCheck(bool enabled = true)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataClusterCheckEnabled = enabled;
        return this;
    }

    /// <summary>
    /// Sets how long to wait before triggering a rebootstrap when all known
    /// brokers are unavailable.
    /// </summary>
    /// <param name="trigger">The trigger delay. Default is 5 minutes.</param>
    public AdminClientBuilder WithMetadataRecoveryRebootstrapTrigger(TimeSpan trigger)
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
    public AdminClientBuilder WithClientDnsLookup(ClientDnsLookup lookup)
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
    public AdminClientBuilder WithProxy(ProxyConfig proxy)
    {
        ThrowIfClientOwnedConnectionSettings();
        ArgumentNullException.ThrowIfNull(proxy);
        _proxy = proxy;
        return this;
    }

    /// <summary>
    /// Sets the KIP-909 deadline for resolving an initial bootstrap server DNS name.
    /// </summary>
    public AdminClientBuilder WithBootstrapResolveTimeout(TimeSpan timeout)
    {
        ThrowIfClientOwnedConnectionSettings();
        _bootstrapResolveTimeoutMs = ConnectionOptionValidation.ToNonNegativeMilliseconds(
            timeout,
            nameof(timeout),
            "Bootstrap resolution timeout cannot be negative");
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
    public AdminClientBuilder WithMetadataMaxAge(TimeSpan interval)
    {
        ThrowIfClientOwnedConnectionSettings();
        _metadataMaxAge = ConnectionOptionValidation.ValidateMetadataMaxAge(interval, nameof(interval));
        return this;
    }

    /// <summary>
    /// Sets how long the client waits for a broker to answer one request before failing it.
    /// Equivalent to Kafka's <c>request.timeout.ms</c>. Default is 30 seconds.
    /// </summary>
    /// <param name="timeout">The request timeout. Must be at least one millisecond and at most <see cref="int.MaxValue"/> milliseconds.</param>
    /// <returns>The builder instance for method chaining.</returns>
    /// <exception cref="InvalidOperationException">The builder was created from a <see cref="KafkaClient"/>, which owns connection settings.</exception>
    public AdminClientBuilder WithRequestTimeout(TimeSpan timeout)
    {
        ThrowIfClientOwnedConnectionSettings();
        if (timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Request timeout must be at least one millisecond");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout.TotalMilliseconds, int.MaxValue, nameof(timeout));

        _requestTimeoutMs = (int)timeout.TotalMilliseconds;
        return this;
    }

    /// <summary>
    /// Sets whether topic metadata lookups that do not state their own preference may ask the broker
    /// to auto-create missing topics, such as <see cref="IAdminClient.DescribeTopicsAsync(IEnumerable{string}, CancellationToken)"/>.
    /// The broker creates a topic only when its <c>auto.create.topics.enable</c> is also true.
    /// Default is <see langword="false"/>.
    /// </summary>
    /// <param name="allow">Whether metadata lookups may auto-create missing topics.</param>
    /// <returns>The builder instance for method chaining.</returns>
    /// <exception cref="InvalidOperationException">The builder was created from a <see cref="KafkaClient"/>, which owns metadata settings.</exception>
    public AdminClientBuilder WithAllowAutoTopicCreation(bool allow = true)
    {
        ThrowIfClientOwnedConnectionSettings();
        _allowAutoTopicCreation = allow;
        return this;
    }

    /// <summary>
    /// Sets the initial delay for retrying failed broker requests.
    /// Equivalent to Kafka's <c>retry.backoff.ms</c>.
    /// </summary>
    public AdminClientBuilder WithRetryBackoff(TimeSpan backoff)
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
    public AdminClientBuilder WithRetryBackoffMax(TimeSpan backoff)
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
    /// Sets the initial delay before reconnecting to a broker after a connection failure.
    /// Equivalent to Kafka's <c>reconnect.backoff.ms</c>. Set to zero to disable the delay.
    /// When the maximum is not configured, it uses this value and disables exponential growth.
    /// </summary>
    /// <param name="backoff">The reconnect backoff. Cannot be negative.</param>
    public AdminClientBuilder WithReconnectBackoff(TimeSpan backoff)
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
    public AdminClientBuilder WithReconnectBackoffMax(TimeSpan backoff)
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
    public AdminClientBuilder WithConnectionsMaxIdle(TimeSpan idle)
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
    public AdminClientBuilder WithConnectionTimeout(TimeSpan timeout)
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
    public AdminClientBuilder WithConnectionTimeoutMax(TimeSpan timeout)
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
    public AdminClientBuilder WithTcpKeepAlive(bool enabled = true)
    {
        ThrowIfClientOwnedConnectionSettings();
        _enableTcpKeepAlive = enabled;
        return this;
    }

    /// <summary>
    /// Configures TCP keepalive probe timing on broker sockets and enables TCP keepalive.
    /// Unsupported platforms ignore individual probe options.
    /// </summary>
    public AdminClientBuilder WithTcpKeepAlive(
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
    public AdminClientBuilder WithRemoteCertificateValidationCallback(
        RemoteCertificateValidationCallback callback)
    {
        ThrowIfClientOwnedConnectionSettings();
        _useTls = true;
        _remoteCertificateValidationCallback = callback ?? throw new ArgumentNullException(nameof(callback));
        return this;
    }

    internal AdminClientBuilder WithSaslOptions(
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

    public IAdminClient Build()
    {
        if (_bootstrapServers.Count == 0 && _bootstrapControllers.Count == 0)
        {
            throw new InvalidOperationException("Bootstrap servers or controllers must be specified");
        }

        if (_bootstrapServers.Count > 0 && _bootstrapControllers.Count > 0)
        {
            throw new InvalidOperationException(
                "Bootstrap servers and bootstrap controllers are mutually exclusive.");
        }

        int reconnectBackoffMaxMs = ReconnectBackoffValidation.ResolveMaximumMilliseconds(
            _reconnectBackoffMs,
            _reconnectBackoffMaxMs,
            _reconnectBackoffConfigured,
            _reconnectBackoffMaxConfigured);
        ExponentialRetryBackoff.Validate(_retryBackoffMs, _retryBackoffMaxMs);

        GssapiConfig.ValidateForBuild(_saslMechanism, _gssapiConfig);

        var options = new AdminClientOptions
        {
            BootstrapServers = _bootstrapServers,
            BootstrapControllers = _bootstrapControllers,
            ClientId = _clientId ?? AdminClientOptions.DefaultClientId,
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
            MetadataMaxAgeMs = (long)_metadataMaxAge.TotalMilliseconds,
            MetadataRecoveryStrategy = _metadataRecoveryStrategy,
            MetadataClusterCheckEnabled = _metadataClusterCheckEnabled,
            MetadataRecoveryRebootstrapTriggerMs = _metadataRecoveryRebootstrapTriggerMs,
            ClientDnsLookup = _clientDnsLookup,
            Proxy = _proxy,
            BootstrapResolveTimeoutMs = _bootstrapResolveTimeoutMs,
            EnableMetricsPush = _enableMetricsPush,
            ApplicationMetrics = _applicationMetrics.Count > 0 ? _applicationMetrics.Values.ToArray() : [],
            ClientStateListener = _clientStateListener
        };

        var metadataOptions = new MetadataOptions
        {
            MetadataRefreshInterval = _metadataMaxAge,
            AllowAutoTopicCreation = _allowAutoTopicCreation,
            MetadataRecoveryStrategy = _metadataRecoveryStrategy,
            MetadataClusterCheckEnabled = _metadataClusterCheckEnabled,
            MetadataRecoveryRebootstrapTriggerMs = _metadataRecoveryRebootstrapTriggerMs,
            ClientDnsLookup = _clientDnsLookup,
            ResolveDnsThroughProxy = options.Proxy is not null,
            BootstrapResolveTimeoutMs = _bootstrapResolveTimeoutMs,
            RetryBackoffMs = _retryBackoffMs,
            RetryBackoffMaxMs = _retryBackoffMaxMs
        };

        return _clientInfrastructure is null
            ? new AdminClient(options, _loggerFactory, metadataOptions)
            : new AdminClient(
                options,
                _clientInfrastructure.ConnectionPool,
                _clientInfrastructure.MetadataManager,
                _loggerFactory);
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
