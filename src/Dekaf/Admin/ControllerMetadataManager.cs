using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Retry;

namespace Dekaf.Admin;

/// <summary>
/// Discovers KRaft controller endpoints without registering them as brokers.
/// </summary>
internal sealed class ControllerMetadataManager : IDisposable
{
    private readonly IConnectionPool _connectionPool;
    private readonly MetadataManager _versionManager;
    private readonly IReadOnlyList<ControllerEndpoint> _bootstrapEndpoints;
    private readonly MetadataOptions _options;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private ControllerMetadataSnapshot _snapshot = ControllerMetadataSnapshot.Empty;
    private int _disposed;

    internal ControllerMetadataManager(
        IConnectionPool connectionPool,
        MetadataManager versionManager,
        IReadOnlyList<string> bootstrapControllers,
        MetadataOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MetadataRefreshInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Controller metadata refresh interval must not be negative.");
        }

        _connectionPool = connectionPool;
        _versionManager = versionManager;
        _bootstrapEndpoints = ParseEndpoints(bootstrapControllers);
        _options = options;
    }

    internal ControllerMetadataSnapshot Snapshot => Volatile.Read(ref _snapshot);

    internal ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        return IsRefreshDue(Snapshot)
            ? RefreshAsync(force: false, cancellationToken)
            : ValueTask.CompletedTask;
    }

    internal ValueTask RefreshAsync(CancellationToken cancellationToken)
    {
        return RefreshAsync(force: true, cancellationToken);
    }

    private async ValueTask RefreshAsync(bool force, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        long initializationStartedAt = Stopwatch.GetTimestamp();
        using var initializationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_options.InitTimeoutMs <= 0)
        {
            initializationCts.Cancel();
        }
        else
        {
            initializationCts.CancelAfter(_options.InitTimeoutMs);
        }

        CancellationToken initializationToken = initializationCts.Token;
        try
        {
            await _refreshLock.WaitAsync(initializationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (initializationCts.IsCancellationRequested)
        {
            throw CreateInitializationTimeout(initializationStartedAt, ex);
        }

        try
        {
            ControllerMetadataSnapshot snapshot = Snapshot;
            if (!force && !IsRefreshDue(snapshot))
            {
                return;
            }

            IReadOnlyList<ControllerEndpoint> endpoints = BuildRefreshEndpoints(snapshot, _bootstrapEndpoints);
            int electionFailureCount = 0;
            bool electionPending = false;
            Exception? lastException = null;
            try
            {
                while (true)
                {
                    lastException = null;
                    foreach (ControllerEndpoint endpoint in endpoints)
                    {
                        try
                        {
                            initializationToken.ThrowIfCancellationRequested();
                            using KafkaConnectionLease lease = await _connectionPool.LeaseConnectionAsync(
                                endpoint.Host,
                                endpoint.Port,
                                initializationToken).ConfigureAwait(false);
                            initializationToken.ThrowIfCancellationRequested();
                            IKafkaConnection connection = lease.Connection;
                            short version = _versionManager.GetNegotiatedApiVersion(
                                connection,
                                ApiKey.DescribeCluster,
                                1,
                                DescribeClusterRequest.HighestSupportedVersion);
                            DescribeClusterResponse response = await connection.SendAsync<DescribeClusterRequest, DescribeClusterResponse>(
                                new DescribeClusterRequest { EndpointType = DescribeClusterEndpointType.Controller },
                                version,
                                initializationToken).ConfigureAwait(false);
                            initializationToken.ThrowIfCancellationRequested();

                            if (response.ErrorCode != ErrorCode.None)
                            {
                                throw KafkaException.FromErrorCode(
                                    response.ErrorCode,
                                    response.ErrorMessage ?? $"Controller discovery failed: {response.ErrorCode}");
                            }

                            if (response.EndpointType != DescribeClusterEndpointType.Controller)
                            {
                                throw new KafkaException(
                                    ErrorCode.MismatchedEndpointType,
                                    $"Controller bootstrap endpoint {endpoint.Host}:{endpoint.Port} returned endpoint type {response.EndpointType}.");
                            }

                            if (response.ControllerId < 0)
                            {
                                electionPending = true;
                                lastException = new KafkaException(
                                    ErrorCode.UnknownControllerId,
                                    "Controller discovery did not return an active controller ID.");
                                continue;
                            }

                            var controllers = new Dictionary<int, ControllerEndpoint>(response.Nodes.Count);
                            foreach (DescribeClusterNode node in response.Nodes)
                            {
                                controllers[node.NodeId] = new ControllerEndpoint(node.NodeId, node.Host, node.Port, node.Rack);
                            }

                            if (!controllers.ContainsKey(response.ControllerId))
                            {
                                throw new KafkaException(
                                    ErrorCode.UnknownControllerId,
                                    $"Controller discovery omitted active controller {response.ControllerId}.");
                            }

                            Volatile.Write(
                                ref _snapshot,
                                new ControllerMetadataSnapshot(
                                    response.ClusterId,
                                    response.ControllerId,
                                    controllers,
                                    BuildDiscoveryConnections(snapshot, endpoint, controllers),
                                    DateTimeOffset.UtcNow));
                            return;
                        }
                        catch (OperationCanceledException) when (initializationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (KafkaException ex) when (!ex.IsRetriable)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            lastException = ex;
                        }
                    }

                    initializationToken.ThrowIfCancellationRequested();

                    if (!electionPending)
                    {
                        if (lastException is not null)
                        {
                            ExceptionDispatchInfo.Capture(lastException).Throw();
                        }

                        throw new InvalidOperationException("Unable to discover an active KRaft controller.");
                    }

                    if (electionFailureCount >= _options.MaxInitRetries)
                    {
                        ExceptionDispatchInfo.Capture(lastException!).Throw();
                    }

                    TimeSpan elapsed = Stopwatch.GetElapsedTime(initializationStartedAt);
                    double remainingMs = _options.InitTimeoutMs - elapsed.TotalMilliseconds;
                    if (remainingMs <= 0)
                    {
                        throw CreateInitializationTimeout(initializationStartedAt, lastException!);
                    }

                    int backoffMs = ExponentialRetryBackoff.CalculateDelayMilliseconds(
                        _options.RetryBackoffMs,
                        _options.RetryBackoffMaxMs,
                        ++electionFailureCount);
                    await Task.Delay(
                            (int)Math.Min(backoffMs, remainingMs),
                            initializationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex) when (initializationCts.IsCancellationRequested)
            {
                throw CreateInitializationTimeout(initializationStartedAt, lastException ?? ex);
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    internal async ValueTask<KafkaConnectionLease> LeaseActiveControllerAsync(
        ApiKey apiKey,
        CancellationToken cancellationToken)
    {
        EnsureSupported(apiKey);
        ControllerMetadataSnapshot snapshot = Snapshot;
        if (!snapshot.Controllers.TryGetValue(snapshot.ActiveControllerId, out ControllerEndpoint? endpoint))
        {
            throw new KafkaException(ErrorCode.UnknownControllerId, "No active controller endpoint is available.");
        }

        return await _connectionPool.LeaseConnectionAsync(endpoint.Host, endpoint.Port, cancellationToken)
            .ConfigureAwait(false);
    }

    internal async ValueTask<KafkaConnectionLease> LeaseControllerAsync(
        int controllerId,
        ApiKey apiKey,
        CancellationToken cancellationToken)
    {
        EnsureSupported(apiKey);
        if (!Snapshot.Controllers.TryGetValue(controllerId, out ControllerEndpoint? endpoint))
        {
            throw new KafkaException(ErrorCode.UnknownControllerId, $"Unknown controller ID: {controllerId}.");
        }

        return await _connectionPool.LeaseConnectionAsync(endpoint.Host, endpoint.Port, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static void EnsureSupported(ApiKey apiKey)
    {
        if (apiKey is ApiKey.AlterConfigs
            or ApiKey.CreateAcls
            or ApiKey.DeleteAcls
            or ApiKey.DescribeCluster
            or ApiKey.DescribeAcls
            or ApiKey.DescribeConfigs
            or ApiKey.DescribeClientQuotas
            or ApiKey.AlterClientQuotas
            or ApiKey.IncrementalAlterConfigs
            or ApiKey.DescribeDelegationToken
            or ApiKey.ElectLeaders
            or ApiKey.AlterPartitionReassignments
            or ApiKey.ListPartitionReassignments
            or ApiKey.DescribeUserScramCredentials
            or ApiKey.ApiVersions
            or ApiKey.UpdateFeatures
            or ApiKey.DescribeQuorum
            or ApiKey.AddRaftVoter
            or ApiKey.RemoveRaftVoter
            or ApiKey.UnregisterBroker
            or ApiKey.UnregisterController)
        {
            return;
        }

        throw new KafkaException(
            ErrorCode.UnsupportedEndpointType,
            $"API {apiKey} is not supported when using controller bootstrap endpoints.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _refreshLock.Dispose();
        }
    }

    private static IReadOnlyList<ControllerEndpoint> ParseEndpoints(IReadOnlyList<string> values)
    {
        var endpoints = new List<ControllerEndpoint>(values.Count);
        foreach (string value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw InvalidEndpoint(value);
            }

            int colon = value.LastIndexOf(':');
            if (colon <= 0 || colon == value.Length - 1)
            {
                throw InvalidEndpoint(value);
            }

#if NETSTANDARD2_0
            if (!int.TryParse(value.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int port))
#else
            if (!int.TryParse(value.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int port))
#endif
            {
                throw InvalidEndpoint(value);
            }

            if (port is < 1 or > ushort.MaxValue)
            {
                throw InvalidEndpoint(value);
            }

            string host = value[..colon];
            if (host.Length > 1 && host[0] == '[' && host[^1] == ']')
            {
                host = host[1..^1];
            }

            if (string.IsNullOrWhiteSpace(host))
            {
                throw InvalidEndpoint(value);
            }

            endpoints.Add(new ControllerEndpoint(-1, host, port, null));
        }

        return endpoints;
    }

    private bool IsRefreshDue(ControllerMetadataSnapshot snapshot)
    {
        return snapshot.LastRefreshed == default
        || DateTimeOffset.UtcNow - snapshot.LastRefreshed >= _options.MetadataRefreshInterval;
    }

    private KafkaTimeoutException CreateInitializationTimeout(long startedAt, Exception innerException)
    {
        TimeSpan elapsed = Stopwatch.GetElapsedTime(startedAt);
        return new KafkaTimeoutException(
            TimeoutKind.Metadata,
            elapsed,
            TimeSpan.FromMilliseconds(Math.Max(0, _options.InitTimeoutMs)),
            $"Controller discovery did not return an active controller within {_options.InitTimeoutMs}ms.",
            innerException);
    }

    private static ArgumentException InvalidEndpoint(string? value)
    {
        return new($"Invalid controller bootstrap endpoint '{value}'. Expected host:port.");
    }

    private static IReadOnlyList<ControllerEndpoint> BuildRefreshEndpoints(
        ControllerMetadataSnapshot snapshot,
        IReadOnlyList<ControllerEndpoint> bootstrapEndpoints)
    {
        var result = new List<ControllerEndpoint>(snapshot.Controllers.Count + bootstrapEndpoints.Count);
        var seen = new HashSet<(string Host, int Port)>();
        if (snapshot.Controllers.TryGetValue(snapshot.ActiveControllerId, out ControllerEndpoint? active))
        {
            result.Add(active);
            seen.Add((active.Host, active.Port));
        }

        foreach (ControllerEndpoint endpoint in snapshot.Controllers.Values)
        {
            if (seen.Add((endpoint.Host, endpoint.Port)))
            {
                result.Add(endpoint);
            }
        }

        foreach (ControllerEndpoint endpoint in bootstrapEndpoints)
        {
            if (seen.Add((endpoint.Host, endpoint.Port)))
            {
                result.Add(endpoint);
            }
        }

        return result;
    }

    private static ControllerEndpoint IdentifyDiscoveryConnection(
        ControllerEndpoint endpoint,
        IReadOnlyDictionary<int, ControllerEndpoint> controllers)
    {
        if (endpoint.NodeId >= 0
            && controllers.TryGetValue(endpoint.NodeId, out ControllerEndpoint? identifiedController)
            && HasSameAddress(endpoint, identifiedController))
        {
            return endpoint;
        }

        foreach (ControllerEndpoint controller in controllers.Values)
        {
            if (HasSameAddress(endpoint, controller))
            {
                return endpoint with
                {
                    NodeId = controller.NodeId
                };
            }
        }

        return endpoint with
        {
            NodeId = -1
        };
    }

    private static bool HasSameAddress(ControllerEndpoint left, ControllerEndpoint right)
    {
        return left.Port == right.Port
        && string.Equals(left.Host, right.Host, StringComparison.OrdinalIgnoreCase);
    }

    private IReadOnlyDictionary<int, ConnectionStatusEndpointAlias[]> BuildDiscoveryConnections(
        ControllerMetadataSnapshot previous,
        ControllerEndpoint endpoint,
        IReadOnlyDictionary<int, ControllerEndpoint> controllers)
    {
        var result = new Dictionary<int, ConnectionStatusEndpointAlias[]>(previous.DiscoveryConnections.Count + 1);
        var statusSource = _connectionPool as IConnectionPoolStatusSource;
        foreach (KeyValuePair<int, ConnectionStatusEndpointAlias[]> pair in previous.DiscoveryConnections)
        {
            if (!controllers.ContainsKey(pair.Key))
            {
                continue;
            }

            ConnectionStatusEndpointAlias[] liveAliases = RetainRepresentedAliases(pair.Value, statusSource);
            if (liveAliases.Length > 0)
            {
                result.Add(pair.Key, liveAliases);
            }
        }

        ControllerEndpoint discovery = IdentifyDiscoveryConnection(endpoint, controllers);
        if (discovery.NodeId >= 0)
        {
            var alias = new ConnectionStatusEndpointAlias(discovery.Host, discovery.Port);
            if (!result.TryGetValue(discovery.NodeId, out ConnectionStatusEndpointAlias[]? aliases))
            {
                result.Add(discovery.NodeId, [alias]);
            }
            else if (!ContainsAlias(aliases, alias))
            {
                var expanded = new ConnectionStatusEndpointAlias[aliases.Length + 1];
                aliases.CopyTo(expanded, 0);
                expanded[^1] = alias;
                result[discovery.NodeId] = expanded;
            }
        }

        return result;
    }

    private static ConnectionStatusEndpointAlias[] RetainRepresentedAliases(
        ConnectionStatusEndpointAlias[] aliases,
        IConnectionPoolStatusSource? statusSource)
    {
        if (statusSource is null)
        {
            return aliases;
        }

        int firstMissing = -1;
        for (int i = 0; i < aliases.Length; i++)
        {
            ConnectionStatusEndpointAlias alias = aliases[i];
            if (!statusSource.ContainsEndpointConnection(alias.Host, alias.Port))
            {
                firstMissing = i;
                break;
            }
        }

        if (firstMissing < 0)
        {
            return aliases;
        }

        var retained = new ConnectionStatusEndpointAlias[aliases.Length - 1];
        Array.Copy(aliases, retained, firstMissing);
        int destination = firstMissing;
        for (int i = firstMissing + 1; i < aliases.Length; i++)
        {
            ConnectionStatusEndpointAlias alias = aliases[i];
            if (statusSource.ContainsEndpointConnection(alias.Host, alias.Port))
            {
                retained[destination++] = alias;
            }
        }

        if (destination == 0)
        {
            return [];
        }

        if (destination != retained.Length)
        {
            Array.Resize(ref retained, destination);
        }

        return retained;
    }

    private static bool ContainsAlias(
        ConnectionStatusEndpointAlias[] aliases,
        ConnectionStatusEndpointAlias candidate)
    {
        for (int i = 0; i < aliases.Length; i++)
        {
            if (aliases[i] == candidate)
            {
                return true;
            }
        }

        return false;
    }
}

internal sealed record ControllerMetadataSnapshot(
    string? ClusterId,
    int ActiveControllerId,
    IReadOnlyDictionary<int, ControllerEndpoint> Controllers,
    IReadOnlyDictionary<int, ConnectionStatusEndpointAlias[]> DiscoveryConnections,
    DateTimeOffset LastRefreshed)
{
    internal static ControllerMetadataSnapshot Empty
    {
        get;
    } = new(
        null,
        -1,
        new Dictionary<int, ControllerEndpoint>(),
        new Dictionary<int, ConnectionStatusEndpointAlias[]>(),
        default);
}

internal sealed record ControllerEndpoint(int NodeId, string Host, int Port, string? Rack);
