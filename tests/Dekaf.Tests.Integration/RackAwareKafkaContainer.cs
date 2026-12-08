using System.Net;
using System.Net.Sockets;
using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Docker.DotNet;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using TUnit.Core.Interfaces;

namespace Dekaf.Tests.Integration;

public class RackAwareKafkaContainer : IAsyncInitializer, IAsyncDisposable
{
    private static readonly int[] s_allBrokerNodeIds = [1, 2, 3];
    private static readonly string s_image = $"apache/kafka:{KafkaContainerDefault.ImageTag}";
    private const int InternalBrokerPort = 9092;
    private const int ControllerPort = 9093;
    private const int ExternalBrokerPort = 19092;

    /// <summary>The cluster's <c>offsets.topic.num.partitions</c>.</summary>
    public const int OffsetsTopicPartitionCount = 3;

    private string _resourceSuffix = string.Empty;
    private int[] _hostPorts = [];
    private IContainer[] _brokers = [];
    private INetwork? _network;

    protected virtual IReadOnlyList<int> InitiallyStartedBrokerIds => s_allBrokerNodeIds;

    public string BootstrapServers => string.Join(",", _hostPorts.Select(port => $"127.0.0.1:{port}"));

    public async Task InitializeAsync()
    {
        await ContainerStartupRetry.RunAsync(
            StartClusterAttemptAsync,
            DisposeClusterAttemptAsync,
            ContainerStartupRetry.IsKnownTransient).ConfigureAwait(false);
    }

    private async Task StartClusterAttemptAsync()
    {
        _resourceSuffix = Guid.NewGuid().ToString("N")[..12];
        _hostPorts = GetFreeTcpPorts(3);
        _brokers = new IContainer[3];
        _network = new NetworkBuilder()
            .WithName($"dekaf-rack-{_resourceSuffix}")
            .Build();

        await _network.CreateAsync().ConfigureAwait(false);

        _brokers[0] = CreateBroker(nodeId: 1, rack: GetRack(1), externalPort: _hostPorts[0]);
        _brokers[1] = CreateBroker(nodeId: 2, rack: GetRack(2), externalPort: _hostPorts[1]);
        _brokers[2] = CreateBroker(nodeId: 3, rack: GetRack(3), externalPort: _hostPorts[2]);

        IReadOnlyList<int> initiallyStartedBrokerIds = InitiallyStartedBrokerIds;
        await Task.WhenAll(initiallyStartedBrokerIds.Select(nodeId => GetBroker(nodeId).StartAsync()))
            .ConfigureAwait(false);
        await WaitForClusterAsync(initiallyStartedBrokerIds.Count).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeClusterAttemptAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private async ValueTask DisposeClusterAttemptAsync()
    {
        IContainer[] brokers = _brokers;
        INetwork? network = _network;
        _brokers = [];
        _network = null;
        _hostPorts = [];

        Exception? firstError = null;
        foreach (IContainer broker in brokers.AsEnumerable().Reverse())
        {
            try
            {
                if (broker is not null)
                {
                    await broker.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                firstError ??= exception;
            }
        }

        try
        {
            if (network is not null)
            {
                await network.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            firstError ??= exception;
        }

        if (firstError is not null)
        {
            throw firstError;
        }
    }

    public IAdminClient CreateAdminClient()
    {
        return Kafka.CreateAdminClient()
            .WithBootstrapServers(BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
    }

    private static async Task CreateUniqueTopicAsync(IAdminClient admin, NewTopic topic)
    {
        try
        {
            await admin.CreateTopicsAsync([topic]).ConfigureAwait(false);
        }
        catch (KafkaException exception) when (exception.ErrorCode == ErrorCode.TopicAlreadyExists)
        {
            // Every helper topic has a fresh GUID. TopicAlreadyExists therefore means an
            // ambiguous create was applied before the first observable response.
        }
    }

    public async Task<string> CreateTopicWithRemoteLeaderAndLocalFollowerAsync(int partitionCount = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(partitionCount, 1);
        string topic = $"rack-aware-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdminClient();
        var assignments = Enumerable.Range(0, partitionCount)
            .ToDictionary(static partition => partition, static _ => (IReadOnlyList<int>)[1, 2]);

        await CreateUniqueTopicAsync(
            admin,
            new NewTopic
            {
                Name = topic,
                NumPartitions = -1,
                ReplicationFactor = -1,
                ReplicaAssignments = assignments,
                Configs = new Dictionary<string, string>
                {
                    ["min.insync.replicas"] = "1"
                }
            }).ConfigureAwait(false);

        await WaitForTopicAssignmentAsync(admin, topic, assignments, expectedLeaderId: 1).ConfigureAwait(false);
        return topic;
    }

    public async Task<string> CreateReplicatedTopicAsync(int minInSyncReplicas = 2)
    {
        string topic = $"replicated-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdminClient();

        await CreateUniqueTopicAsync(
            admin,
            new NewTopic
            {
                Name = topic,
                NumPartitions = -1,
                ReplicationFactor = -1,
                ReplicaAssignments = new Dictionary<int, IReadOnlyList<int>>
                {
                    [0] = [1, 2, 3]
                },
                Configs = new Dictionary<string, string>
                {
                    ["min.insync.replicas"] = minInSyncReplicas.ToString(),

                    // A slow broker restart can outlast the 30-second broker default, which
                    // deletes records the test still has to read.
                    ["retention.ms"] = "-1"
                }
            }).ConfigureAwait(false);

        await WaitForTopicAssignmentAsync(admin, topic, [1, 2, 3]).ConfigureAwait(false);
        // Producers bootstrap from any broker; one that has not applied the topic yet answers
        // UnknownTopicOrPartition and eats into short delivery timeouts in the tests using this.
        await WaitForTopicMetadataOnAllBrokersAsync(topic, expectedPartitionCount: 1).ConfigureAwait(false);
        return topic;
    }

    public async Task<string> CreateDistributedReplicatedTopicAsync(
        int partitionCount = 6,
        int minInSyncReplicas = 2,
        int? excludedLeaderId = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(partitionCount, 1);
        if (excludedLeaderId is < 1 or > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(excludedLeaderId));
        }

        string topic = $"distributed-{Guid.NewGuid():N}";
        int[] eligibleLeaders = Enumerable.Range(1, 3)
            .Where(nodeId => nodeId != excludedLeaderId)
            .ToArray();
        var assignments = Enumerable.Range(0, partitionCount)
            .ToDictionary(
                static partition => partition,
                partition =>
                {
                    int leader = eligibleLeaders[partition % eligibleLeaders.Length];
                    return (IReadOnlyList<int>)[leader, .. Enumerable.Range(1, 3).Where(id => id != leader)];
                });
        await using IAdminClient admin = CreateAdminClient();

        await CreateUniqueTopicAsync(
            admin,
            new NewTopic
            {
                Name = topic,
                NumPartitions = -1,
                ReplicationFactor = -1,
                ReplicaAssignments = assignments,
                Configs = new Dictionary<string, string>
                {
                    ["min.insync.replicas"] = minInSyncReplicas.ToString(),

                    // A slow broker restart can outlast the 30-second broker default, which
                    // deletes records the test still has to read.
                    ["retention.ms"] = "-1"
                }
            }).ConfigureAwait(false);

        await WaitForTopicAssignmentAsync(admin, topic, assignments).ConfigureAwait(false);
        await WaitForTopicMetadataOnAllBrokersAsync(topic, partitionCount).ConfigureAwait(false);
        return topic;
    }

    /// <summary>
    /// Waits until every running broker answers a Metadata request for <paramref name="topic"/>
    /// with <paramref name="expectedPartitionCount"/> partitions that all have a leader.
    /// </summary>
    /// <remarks>
    /// Topic creation is acknowledged by the controller, and the DescribeTopics wait above only
    /// confirms the metadata served by whichever broker the admin client asked; the other brokers
    /// apply the topic from the metadata log a little later. A classic (librdkafka) group leader
    /// computes the assignment from the metadata served by the group coordinator's broker. When
    /// that broker has not applied the topic yet it answers UnknownTopicOrPartition, the leader
    /// assigns zero partitions, and the group settles in a steady state with an empty assignment.
    /// Nothing triggers a rejoin afterwards because the leader's own subscription metadata, fetched
    /// from a broker that already knew the topic, never changes. Probing each broker directly
    /// closes that window before any consumer subscribes.
    /// </remarks>
    private async Task WaitForTopicMetadataOnAllBrokersAsync(
        string topic,
        int expectedPartitionCount,
        CancellationToken cancellationToken = default)
    {
        await using var pool = new ConnectionPool(
            $"topic-metadata-probe-{Guid.NewGuid():N}",
            new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
            loggerFactory: null);
        var request = new MetadataRequest
        {
            Topics = [new MetadataRequestTopic { Name = topic }],
            AllowAutoTopicCreation = false
        };

        foreach (int nodeId in s_allBrokerNodeIds)
        {
            if (GetBroker(nodeId).State != TestcontainersStates.Running)
            {
                continue;
            }

            int port = _hostPorts[nodeId - 1];
            _ = await PollUntilAsync(
                async token =>
                {
                    IKafkaConnection connection = await pool.GetConnectionAsync("127.0.0.1", port, token)
                        .ConfigureAwait(false);
                    MetadataResponse response = await connection.SendAsync<MetadataRequest, MetadataResponse>(
                        request,
                        MetadataRequest.HighestSupportedVersion,
                        token).ConfigureAwait(false);
                    TopicMetadata? metadata = response.Topics.FirstOrDefault(
                        candidate => string.Equals(candidate.Name, topic, StringComparison.Ordinal));
                    return metadata is { ErrorCode: ErrorCode.None }
                        && metadata.Partitions.Count == expectedPartitionCount
                        && metadata.Partitions.All(
                            static partition => partition.ErrorCode == ErrorCode.None && partition.LeaderId >= 0);
                },
                isComplete: static visible => visible,
                maxAttempts: 60,
                delay: TimeSpan.FromMilliseconds(250),
                timeoutMessage: $"Broker {nodeId} did not serve metadata for topic '{topic}' " +
                    $"with {expectedPartitionCount} led partitions.",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<int> FindGroupCoordinatorIdAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        return FindCoordinatorIdAsync(groupId, CoordinatorType.Group, cancellationToken);
    }

    public Task<int> FindTransactionCoordinatorIdAsync(
        string transactionalId,
        CancellationToken cancellationToken = default)
    {
        return FindCoordinatorIdAsync(transactionalId, CoordinatorType.Transaction, cancellationToken);
    }

    public Task<int> WaitForTransactionCoordinatorChangeAsync(
        string transactionalId,
        int previousCoordinatorId,
        CancellationToken cancellationToken = default)
    {
        return WaitForCoordinatorChangeAsync(
            token => FindTransactionCoordinatorIdAsync(transactionalId, token),
            previousCoordinatorId,
            $"Transactional id '{transactionalId}'",
            cancellationToken);
    }

    private static Task<int> WaitForCoordinatorChangeAsync(
        Func<CancellationToken, Task<int>> lookupCoordinatorId,
        int previousCoordinatorId,
        string subject,
        CancellationToken cancellationToken)
    {
        return PollUntilAsync(
            lookupCoordinatorId,
            coordinatorId => coordinatorId >= 0 && coordinatorId != previousCoordinatorId,
            maxAttempts: 90,
            delay: TimeSpan.FromMilliseconds(500),
            timeoutMessage: $"{subject} did not move from coordinator {previousCoordinatorId}.",
            cancellationToken: cancellationToken);
    }

    private async Task<int> FindCoordinatorIdAsync(
        string key,
        CoordinatorType keyType,
        CancellationToken cancellationToken)
    {
        await using var pool = new ConnectionPool(
            $"coordinator-probe-{Guid.NewGuid():N}",
            new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
            loggerFactory: null);
        Exception? lastFailure = null;

        for (int attempt = 0; attempt < 60; attempt++)
        {
            foreach (int port in _hostPorts)
            {
                try
                {
                    IKafkaConnection connection = await pool.GetConnectionAsync(
                        "127.0.0.1",
                        port,
                        cancellationToken).ConfigureAwait(false);
                    FindCoordinatorResponse response = await connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                        new FindCoordinatorRequest
                        {
                            Key = key,
                            KeyType = keyType
                        },
                        FindCoordinatorRequest.HighestSupportedVersion,
                        cancellationToken).ConfigureAwait(false);
                    Coordinator? coordinator = response.Coordinators.SingleOrDefault();
                    if (coordinator is not null && coordinator.ErrorCode == ErrorCode.None)
                    {
                        return coordinator.NodeId;
                    }

                    lastFailure = new InvalidOperationException(
                        $"FindCoordinator failed for {keyType} key '{key}': " +
                        $"{coordinator?.ErrorCode.ToString() ?? "empty response"}.");
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    lastFailure = exception;
                }
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException(
            $"No broker resolved a coordinator for {keyType} key '{key}'.",
            lastFailure);
    }

    public async Task<int> GetGroupCoordinatorIdAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        await using IAdminClient admin = CreateAdminClient();
        IReadOnlyDictionary<string, GroupDescription> groups = await admin.DescribeConsumerGroupsAsync([groupId], cancellationToken)
            .ConfigureAwait(false);
        if (!groups.TryGetValue(groupId, out GroupDescription? group) || group.CoordinatorId is not { } coordinatorId)
        {
            throw new InvalidOperationException(
                $"DescribeConsumerGroups did not return a coordinator for group '{groupId}'.");
        }

        return coordinatorId;
    }

    public Task<int> WaitForGroupCoordinatorChangeAsync(
        string groupId,
        int previousCoordinatorId,
        CancellationToken cancellationToken = default)
    {
        return WaitForCoordinatorChangeAsync(
            token => GetGroupCoordinatorIdAsync(groupId, token),
            previousCoordinatorId,
            $"Group '{groupId}'",
            cancellationToken);
    }

    public async Task<string> CreateUncleanElectionTopicAsync()
    {
        string topic = $"unclean-election-{Guid.NewGuid():N}";
        await using IAdminClient admin = CreateAdminClient();

        await CreateUniqueTopicAsync(
            admin,
            new NewTopic
            {
                Name = topic,
                NumPartitions = -1,
                ReplicationFactor = -1,
                ReplicaAssignments = new Dictionary<int, IReadOnlyList<int>>
                {
                    [0] = [1, 2]
                },
                Configs = new Dictionary<string, string>
                {
                    ["min.insync.replicas"] = "1",
                    ["unclean.leader.election.enable"] = "true"
                }
            }).ConfigureAwait(false);

        await WaitForTopicAssignmentAsync(admin, topic).ConfigureAwait(false);
        return topic;
    }

    public async Task<int> GetPartitionLeaderIdAsync(
        string topic,
        CancellationToken cancellationToken = default)
    {
        await using IAdminClient admin = CreateAdminClient();
        IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic], cancellationToken).ConfigureAwait(false);
        return descriptions[topic].Partitions.Single().LeaderId;
    }

    public Task StopBrokerAsync(int nodeId, CancellationToken cancellationToken = default)
    {
        return GetBroker(nodeId).StopAsync(cancellationToken);
    }

    /// <summary>
    /// Kills the broker process (SIGKILL) so the container exits without a controlled shutdown.
    /// Unlike <see cref="StopBrokerAsync"/>, no leadership moves before the process dies: the
    /// controller only fences the broker after its session times out, so cluster metadata keeps
    /// naming the dead broker for several seconds while every connection to it is refused.
    /// </summary>
    public async Task KillBrokerAsync(int nodeId, CancellationToken cancellationToken = default)
    {
        IContainer broker = GetBroker(nodeId);
        using DockerClient dockerClient = new DockerClientBuilder().Build();
        await dockerClient.Containers.KillContainerAsync(
            broker.Id,
            new ContainerKillParameters { Signal = "SIGKILL" },
            cancellationToken).ConfigureAwait(false);

        // Testcontainers caches the last inspected state. Stopping the already-exited container
        // refreshes that cache so StartBrokerAsync does not skip the restart as "still running".
        // The kill has already happened, so this reconciliation runs to completion even when the
        // caller's token is cancelled; otherwise the stale "Running" state would skip the restart.
        await broker.StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    public async Task StartBrokerAsync(int nodeId, CancellationToken cancellationToken = default)
    {
        await StartBrokerWithoutClusterWaitAsync(nodeId, cancellationToken).ConfigureAwait(false);

        await WaitForClusterAsync(expectedBrokerCount: 3, cancellationToken).ConfigureAwait(false);
    }

    public async Task StartBrokerWithoutClusterWaitAsync(
        int nodeId,
        CancellationToken cancellationToken = default)
    {
        IContainer broker = GetBroker(nodeId);
        if (broker.State == TestcontainersStates.Running)
        {
            return;
        }

        await ContainerStartupRetry.RunAsync(
            () => GetBroker(nodeId).StartAsync(cancellationToken),
            () => RecreateBrokerAsync(nodeId),
            ContainerStartupRetry.IsKnownTransient).ConfigureAwait(false);
    }

    public async Task StartBrokersAsync(
        IReadOnlyCollection<int> nodeIds,
        CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(nodeIds.Select(nodeId =>
            StartBrokerWithoutClusterWaitAsync(nodeId, cancellationToken))).ConfigureAwait(false);
        await WaitForClusterAsync(expectedBrokerCount: 3, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> WaitForPartitionLeaderChangeAsync(
        string topic,
        int previousLeaderId,
        CancellationToken cancellationToken = default)
    {
        return await PollUntilAsync(
            token => GetPartitionLeaderIdAsync(topic, token),
            leaderId => leaderId >= 0 && leaderId != previousLeaderId,
            maxAttempts: 90,
            delay: TimeSpan.FromMilliseconds(500),
            timeoutMessage: $"Topic '{topic}' did not elect a new leader after broker {previousLeaderId} stopped.",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task WaitForInSyncReplicasAsync(
        string topic,
        int expectedCount,
        CancellationToken cancellationToken = default)
    {
        _ = await PollUntilAsync(
            async token =>
            {
                await using IAdminClient admin = CreateAdminClient();
                IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic], token).ConfigureAwait(false);
                // Every partition must restore its replicas; the smallest ISR decides.
                return descriptions[topic].Partitions.Min(static partition => partition.IsrNodes.Count);
            },
            isComplete: count => count == expectedCount,
            maxAttempts: 120,
            delay: TimeSpan.FromMilliseconds(500),
            timeoutMessage: $"Topic '{topic}' did not restore {expectedCount} in-sync replicas.",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private IContainer CreateBroker(int nodeId, string rack, int externalPort)
    {
        string brokerAlias = BrokerAlias(nodeId);

        return new ContainerBuilder(s_image)
            .WithName($"dekaf-rack-{_resourceSuffix}-{brokerAlias}")
            .WithHostname(brokerAlias)
            .WithNetwork(_network!)
            .WithNetworkAliases(brokerAlias)
            .WithPortBinding(externalPort, ExternalBrokerPort)
            .WithEnvironment(CreateBrokerEnvironment(nodeId, rack, externalPort))
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(ExternalBrokerPort))
            .Build();
    }

    private async ValueTask RecreateBrokerAsync(int nodeId)
    {
        int brokerIndex = nodeId - 1;
        IContainer broker = GetBroker(nodeId);
        try
        {
            await broker.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            int externalPort = GetFreeTcpPorts(1)[0];
            _hostPorts[brokerIndex] = externalPort;
            _brokers[brokerIndex] = CreateBroker(nodeId, GetRack(nodeId), externalPort);
        }
    }

    private static IReadOnlyDictionary<string, string> CreateBrokerEnvironment(int nodeId, string rack, int externalPort)
    {
        Dictionary<string, string> environment = CreateBaseBrokerEnvironment(nodeId, rack, externalPort);
        if (SupportsShareGroups)
        {
            // Share groups (KIP-932), so share-consumer tests can move partition leadership.
            environment["KAFKA_GROUP_SHARE_ENABLE"] = "true";
            environment["KAFKA_GROUP_COORDINATOR_REBALANCE_PROTOCOLS"] = "classic,consumer,share";
            environment["KAFKA_SHARE_COORDINATOR_STATE_TOPIC_REPLICATION_FACTOR"] = "3";
            environment["KAFKA_SHARE_COORDINATOR_STATE_TOPIC_MIN_ISR"] = "2";
            environment["KAFKA_SHARE_COORDINATOR_STATE_TOPIC_NUM_PARTITIONS"] = "3";
        }

        return environment;
    }

    /// <summary>Whether the cluster's image enables share groups, as <see cref="KafkaContainerDefault"/> does.</summary>
    public static bool SupportsShareGroups => KafkaContainerDefault.SupportsVersion(KafkaContainerDefault.ImageTag, 420);

    private static Dictionary<string, string> CreateBaseBrokerEnvironment(int nodeId, string rack, int externalPort)
    {
        return new Dictionary<string, string>
        {
            ["KAFKA_CLUSTER_ID"] = "MkU3OEVBNTcwNTJENDM2Qk",
            ["KAFKA_NODE_ID"] = nodeId.ToString(),
            ["KAFKA_PROCESS_ROLES"] = "broker,controller",
            ["KAFKA_CONTROLLER_QUORUM_VOTERS"] = string.Join(",", Enumerable.Range(1, 3)
                .Select(id => $"{id}@{BrokerAlias(id)}:{ControllerPort}")),
            ["KAFKA_LISTENERS"] =
                $"PLAINTEXT://0.0.0.0:{InternalBrokerPort},CONTROLLER://0.0.0.0:{ControllerPort},EXTERNAL://0.0.0.0:{ExternalBrokerPort}",
            ["KAFKA_ADVERTISED_LISTENERS"] =
                $"PLAINTEXT://{BrokerAlias(nodeId)}:{InternalBrokerPort},EXTERNAL://127.0.0.1:{externalPort}",
            ["KAFKA_LISTENER_SECURITY_PROTOCOL_MAP"] = "PLAINTEXT:PLAINTEXT,CONTROLLER:PLAINTEXT,EXTERNAL:PLAINTEXT",
            ["KAFKA_INTER_BROKER_LISTENER_NAME"] = "PLAINTEXT",
            ["KAFKA_CONTROLLER_LISTENER_NAMES"] = "CONTROLLER",
            ["KAFKA_BROKER_RACK"] = rack,
            ["KAFKA_REPLICA_SELECTOR_CLASS"] = "org.apache.kafka.common.replica.RackAwareReplicaSelector",
            ["KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR"] = "3",
            ["KAFKA_OFFSETS_TOPIC_NUM_PARTITIONS"] = OffsetsTopicPartitionCount.ToString(
                System.Globalization.CultureInfo.InvariantCulture),
            ["KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR"] = "3",
            ["KAFKA_TRANSACTION_STATE_LOG_MIN_ISR"] = "2",
            ["KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS"] = "0",
            ["KAFKA_AUTO_CREATE_TOPICS_ENABLE"] = "false",
            ["KAFKA_LOG_RETENTION_MS"] = "30000",
            ["KAFKA_LOG_RETENTION_CHECK_INTERVAL_MS"] = "10000",
            ["KAFKA_LOG_SEGMENT_BYTES"] = "1048576",
            ["KAFKA_LOG_CLEANUP_POLICY"] = "delete",
            ["KAFKA_HEAP_OPTS"] = "-Xmx384m -Xms384m"
        };
    }

    private async Task WaitForClusterAsync(
        int expectedBrokerCount,
        CancellationToken cancellationToken = default)
    {
        _ = await PollUntilAsync(
            async token =>
            {
                await using IAdminClient admin = CreateAdminClient();
                ClusterDescription cluster = await admin.DescribeClusterAsync(token).ConfigureAwait(false);
                return cluster.Nodes.Count;
            },
            isComplete: nodeCount => nodeCount == expectedBrokerCount,
            maxAttempts: 90,
            delay: TimeSpan.FromSeconds(1),
            timeoutMessage: $"Rack-aware Kafka cluster did not report {expectedBrokerCount} brokers after 90s.",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async Task WaitForTopicAssignmentAsync(
        IAdminClient admin,
        string topic,
        CancellationToken cancellationToken = default)
    {
        await WaitForTopicAssignmentAsync(admin, topic, [1, 2], cancellationToken).ConfigureAwait(false);
    }

    private static async Task WaitForTopicAssignmentAsync(
        IAdminClient admin,
        string topic,
        IReadOnlyDictionary<int, IReadOnlyList<int>> expectedAssignments,
        int? expectedLeaderId = null,
        CancellationToken cancellationToken = default)
    {
        _ = await PollUntilAsync(
            async token =>
            {
                IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic], token).ConfigureAwait(false);
                return descriptions[topic].Partitions;
            },
            partitions => partitions.Count == expectedAssignments.Count
                && partitions.All(partition =>
                    expectedAssignments.TryGetValue(partition.PartitionIndex, out IReadOnlyList<int>? expectedReplicas)
                    && (expectedLeaderId is null || partition.LeaderId == expectedLeaderId)
                    && expectedReplicas.Contains(partition.LeaderId)
                    && partition.ReplicaNodes.SequenceEqual(expectedReplicas)
                    && expectedReplicas.All(partition.IsrNodes.Contains)),
            maxAttempts: 60,
            delay: TimeSpan.FromMilliseconds(500),
            timeoutMessage: $"Topic '{topic}' did not get expected distributed assignment.",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async Task WaitForTopicAssignmentAsync(
        IAdminClient admin,
        string topic,
        IReadOnlyList<int> expectedReplicas,
        CancellationToken cancellationToken = default)
    {
        _ = await PollUntilAsync(
            async token =>
            {
                IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic], token).ConfigureAwait(false);
                Metadata.PartitionInfo partition = descriptions[topic].Partitions.Single();
                return partition.LeaderId == 1
                    && partition.ReplicaNodes.SequenceEqual(expectedReplicas)
                    && expectedReplicas.All(partition.IsrNodes.Contains);
            },
            isComplete: static assigned => assigned,
            maxAttempts: 60,
            delay: TimeSpan.FromMilliseconds(500),
            timeoutMessage: $"Topic '{topic}' did not get expected rack-aware assignment.",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T> PollUntilAsync<T>(
        Func<CancellationToken, Task<T>> probeAsync,
        Func<T, bool> isComplete,
        int maxAttempts,
        TimeSpan delay,
        string timeoutMessage,
        CancellationToken cancellationToken = default)
    {
        Exception? lastError = null;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                T? result = await probeAsync(cancellationToken).ConfigureAwait(false);
                if (isComplete(result))
                {
                    return result;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
            }

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        if (lastError is null)
        {
            throw new InvalidOperationException(timeoutMessage);
        }

        throw new InvalidOperationException($"{timeoutMessage} Last error: {lastError.Message}", lastError);
    }

    private IContainer GetBroker(int nodeId)
    {
        if (nodeId < 1 || nodeId > _brokers.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "Broker node ID must be between 1 and 3.");
        }

        return _brokers[nodeId - 1]
            ?? throw new InvalidOperationException($"Broker {nodeId} has not been initialized.");
    }

    private static int[] GetFreeTcpPorts(int count)
    {
        var listeners = new TcpListener[count];
        try
        {
            for (int i = 0; i < count; i++)
            {
                listeners[i] = new TcpListener(IPAddress.Loopback, 0);
                listeners[i].Start();
            }

            return listeners
                .Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port)
                .ToArray();
        }
        finally
        {
            foreach (TcpListener listener in listeners)
            {
                listener?.Stop();
            }
        }
    }

    private static string BrokerAlias(int nodeId)
    {
        return $"broker-{nodeId}";
    }

    private static string GetRack(int nodeId)
    {
        return nodeId == 1 ? "rack-b" : "rack-a";
    }
}
