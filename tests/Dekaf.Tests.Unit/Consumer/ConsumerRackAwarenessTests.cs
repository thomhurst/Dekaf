using System.Diagnostics;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

public sealed partial class ConsumerRackAwarenessTests
{
    private const string Topic = "rack-aware-topic";
    private static readonly TopicPartition s_partition = new(Topic, 0);

    [Test]
    public async Task FetchRequest_WithClientRack_SendsRackId()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        string? capturedRackId = null;

        connection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedRackId = callInfo.Arg<FetchRequest>()!.RackId;
                return ValueTask.FromResult(CreateFetchResponse(preferredReadReplica: -1));
            });

        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager, clientRack: "rack-a");

        await InvokeFetchFromBrokerAsync(consumer, brokerId: 1, [s_partition]);

        await Assert.That(capturedRackId).IsEqualTo("rack-a");
    }

    [Test]
    public async Task PreferredReadReplica_RoutesNextFetchToPreferredBroker()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();

        connection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateFetchResponse(preferredReadReplica: 2)));

        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager, clientRack: "rack-a");
        consumer.Assign(s_partition);

        Dictionary<int, List<TopicPartition>> initialGroups = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(initialGroups).ContainsKey(1);

        await InvokeFetchFromBrokerAsync(consumer, brokerId: 1, [s_partition]);

        Dictionary<int, List<TopicPartition>> preferredGroups = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(preferredGroups).ContainsKey(2);
        await Assert.That(preferredGroups).DoesNotContainKey(1);

        Dictionary<int, List<TopicPartition>> cachedPreferredGroups = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(cachedPreferredGroups).IsSameReferenceAs(preferredGroups);
    }

    [Test]
    public async Task PreferredReadReplica_ExpiredCachedGroupingFallsBackToLeader()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();

        connection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateFetchResponse(preferredReadReplica: 2)));

        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager, clientRack: "rack-a");
        consumer.Assign(s_partition);

        await InvokeFetchFromBrokerAsync(consumer, brokerId: 1, [s_partition]);
        Dictionary<int, List<TopicPartition>> preferredGroups = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(preferredGroups).ContainsKey(2);

        ExpirePreferredReadReplicaAndCache(consumer, metadataManager);

        Dictionary<int, List<TopicPartition>> fallbackGroups = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(fallbackGroups).ContainsKey(1);
        await Assert.That(fallbackGroups).DoesNotContainKey(2);
        await Assert.That(fallbackGroups).IsNotSameReferenceAs(preferredGroups);
    }

    [Test]
    public async Task PreferredReadReplica_FetchErrorFallsBackToLeader()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection leaderConnection = Substitute.For<IKafkaConnection>();
        IKafkaConnection preferredConnection = Substitute.For<IKafkaConnection>();

        leaderConnection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateFetchResponse(preferredReadReplica: 2)));

        preferredConnection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateFetchResponse(
                preferredReadReplica: -1,
                errorCode: ErrorCode.UnknownServerError)));

        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(leaderConnection));
        pool.GetConnectionByIndexAsync(2, 0, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(preferredConnection));

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager, clientRack: "rack-a");
        consumer.Assign(s_partition);

        await InvokeFetchFromBrokerAsync(consumer, brokerId: 1, [s_partition]);
        Dictionary<int, List<TopicPartition>> preferredGroups = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(preferredGroups).ContainsKey(2);

        await InvokeFetchFromBrokerAsync(consumer, brokerId: 2, [s_partition]);

        Dictionary<int, List<TopicPartition>> fallbackGroups = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(fallbackGroups).ContainsKey(1);
        await Assert.That(fallbackGroups).DoesNotContainKey(2);
    }

    [Test]
    public async Task PreferredReadReplica_BrokerFailureFallsBackToLeader()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection leaderConnection = Substitute.For<IKafkaConnection>();
        IKafkaConnection preferredConnection = Substitute.For<IKafkaConnection>();

        leaderConnection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateFetchResponse(preferredReadReplica: 2)));

        preferredConnection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<FetchResponse>(new InvalidOperationException("preferred broker unavailable")));

        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(leaderConnection));
        pool.GetConnectionByIndexAsync(2, 0, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(preferredConnection));

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager, clientRack: "rack-a");
        consumer.Assign(s_partition);

        await InvokeFetchFromBrokerAsync(consumer, brokerId: 1, [s_partition]);
        Dictionary<int, List<TopicPartition>> preferredGroups = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(preferredGroups).ContainsKey(2);

        await InvokeFetchFromBrokerWithErrorHandlingAsync(consumer, brokerId: 2, [s_partition]);

        Dictionary<int, List<TopicPartition>> fallbackGroups = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(fallbackGroups).ContainsKey(1);
        await Assert.That(fallbackGroups).DoesNotContainKey(2);
    }

    [Test]
    public async Task PreferredReadReplica_TopLevelFetchErrorFallsBackToLeader()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection leaderConnection = Substitute.For<IKafkaConnection>();
        IKafkaConnection preferredConnection = Substitute.For<IKafkaConnection>();

        leaderConnection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateFetchResponse(preferredReadReplica: 2)));

        preferredConnection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateFetchResponse(
                preferredReadReplica: -1,
                responseErrorCode: ErrorCode.UnknownServerError)));

        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(leaderConnection));
        pool.GetConnectionByIndexAsync(2, 0, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(preferredConnection));

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager, clientRack: "rack-a");
        consumer.Assign(s_partition);

        await InvokeFetchFromBrokerAsync(consumer, brokerId: 1, [s_partition]);
        Dictionary<int, List<TopicPartition>> preferredGroups = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(preferredGroups).ContainsKey(2);

        await InvokeFetchFromBrokerAsync(consumer, brokerId: 2, [s_partition]);

        Dictionary<int, List<TopicPartition>> fallbackGroups = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(fallbackGroups).ContainsKey(1);
        await Assert.That(fallbackGroups).DoesNotContainKey(2);
    }

    [Test]
    public async Task PreferredReadReplica_WithoutClientRack_UsesLeader()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();

        connection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateFetchResponse(preferredReadReplica: 2)));

        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager, clientRack: null);
        consumer.Assign(s_partition);

        await InvokeFetchFromBrokerAsync(consumer, brokerId: 1, [s_partition]);

        Dictionary<int, List<TopicPartition>> groups = await InvokeGroupPartitionsByBrokerAsync(consumer);
        await Assert.That(groups).ContainsKey(1);
        await Assert.That(groups).DoesNotContainKey(2);
    }

    private static MetadataManager CreateMetadataManager(IConnectionPool pool)
    {
        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        metadataManager.SetApiVersion(ApiKey.Fetch, FetchRequest.LowestSupportedVersion, FetchRequest.HighestSupportedVersion);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            ClusterId = "test-cluster",
            ControllerId = 1,
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9093, Rack = "rack-b" },
                new BrokerMetadata { NodeId = 2, Host = "broker-2", Port = 9094, Rack = "rack-a" }
            ],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = Topic,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = 0,
                            LeaderId = 1,
                            LeaderEpoch = 5,
                            ReplicaNodes = [1, 2],
                            IsrNodes = [1, 2]
                        }
                    ]
                }
            ]
        });
        return metadataManager;
    }

    private static KafkaConsumer<string, string> CreateConsumer(
        IConnectionPool pool,
        MetadataManager metadataManager,
        string? clientRack,
        AutoOffsetReset autoOffsetReset = AutoOffsetReset.Latest)
    {
        return new(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "test-consumer",
                ClientRack = clientRack,
                AutoOffsetReset = autoOffsetReset,
                AutoOffsetResetDuration = autoOffsetReset == AutoOffsetReset.ByDuration ? TimeSpan.FromHours(1) : null,
                EnableFetchSessions = false
            },
            Serializers.String,
            Serializers.String,
            pool,
            metadataManager);
    }

    private static FetchResponse CreateFetchResponse(
        int preferredReadReplica,
        ErrorCode errorCode = ErrorCode.None,
        ErrorCode responseErrorCode = ErrorCode.None)
    {
        return new()
        {
            ErrorCode = responseErrorCode,
            Responses =
            [
                new FetchResponseTopic
                {
                    Topic = Topic,
                    Partitions =
                    [
                        new FetchResponsePartition
                        {
                            PartitionIndex = 0,
                            ErrorCode = errorCode,
                            HighWatermark = 0,
                            PreferredReadReplica = preferredReadReplica
                        }
                    ]
                }
            ]
        };
    }

    private static async ValueTask InvokeFetchFromBrokerAsync(
        KafkaConsumer<string, string> consumer,
        int brokerId,
        List<TopicPartition> partitions)
    {
        DisposeAndReturn(await InvokeFetchFromBrokerForItemsAsync(consumer, brokerId, partitions).ConfigureAwait(false));
    }

    private static async ValueTask<List<PendingFetchData>?> InvokeFetchFromBrokerForItemsAsync(
        KafkaConsumer<string, string> consumer,
        int brokerId,
        List<TopicPartition> partitions)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("FetchFromBrokerAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("FetchFromBrokerAsync method not found");

        object? result = method.Invoke(
            consumer,
            [
                brokerId,
                partitions,
                GetFetchBufferEpoch(consumer),
                CancellationToken.None
            ]);
        if (result is not ValueTask<List<PendingFetchData>?> valueTask)
        {
            throw new InvalidOperationException("FetchFromBrokerAsync returned unexpected type");
        }

        return await valueTask.ConfigureAwait(false);
    }

    private static async ValueTask InvokeFetchFromBrokerWithErrorHandlingAsync(
        KafkaConsumer<string, string> consumer,
        int brokerId,
        List<TopicPartition> partitions)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("FetchFromBrokerWithErrorHandlingAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("FetchFromBrokerWithErrorHandlingAsync method not found");

        object? result = method.Invoke(
            consumer,
            [
                brokerId,
                partitions,
                GetFetchBufferEpoch(consumer),
                CancellationToken.None,
                CancellationToken.None
            ]);
        if (result is not Task<List<PendingFetchData>?> task)
        {
            throw new InvalidOperationException("FetchFromBrokerWithErrorHandlingAsync returned unexpected type");
        }

        List<PendingFetchData>? pendingItems = await task.ConfigureAwait(false);
        DisposeAndReturn(pendingItems);
    }

    private static void DisposeAndReturn(List<PendingFetchData>? pendingItems)
    {
        if (pendingItems is null)
        {
            return;
        }

        try
        {
            foreach (PendingFetchData pending in pendingItems)
            {
                pending.Dispose();
            }
        }
        finally
        {
            ConsumerFetchPools.ReturnPendingFetchDataList(pendingItems);
        }
    }

    private static async ValueTask<Dictionary<int, List<TopicPartition>>> InvokeGroupPartitionsByBrokerAsync(
        KafkaConsumer<string, string> consumer)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("GroupPartitionsByBrokerAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("GroupPartitionsByBrokerAsync method not found");

        object? result = method.Invoke(consumer, [CancellationToken.None]);
        if (result is not ValueTask<Dictionary<int, List<TopicPartition>>> valueTask)
        {
            throw new InvalidOperationException("GroupPartitionsByBrokerAsync returned unexpected type");
        }

        return await valueTask.ConfigureAwait(false);
    }

    private static void ExpirePreferredReadReplicaAndCache(
        KafkaConsumer<string, string> consumer,
        MetadataManager metadataManager)
    {
        long expiresAtTimestamp = Stopwatch.GetTimestamp() - 1;
        Type consumerType = typeof(KafkaConsumer<string, string>);
        ExpirePreferredReadReplica(consumer, metadataManager, consumerType, expiresAtTimestamp);
        ExpirePartitionBrokerCache(consumer, metadataManager, consumerType, expiresAtTimestamp);
    }

    private static void ExpirePreferredReadReplica(
        KafkaConsumer<string, string> consumer,
        MetadataManager metadataManager,
        Type consumerType,
        long expiresAtTimestamp)
    {
        FieldInfo preferredReadReplicasField = consumerType.GetField(
                "_preferredReadReplicas",
                BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_preferredReadReplicas field not found");

        object preferredReadReplicas = preferredReadReplicasField.GetValue(consumer)
            ?? throw new InvalidOperationException("_preferredReadReplicas field was null");
        Type stateType = preferredReadReplicas.GetType().GetGenericArguments()[1];
        object expiredState = Activator.CreateInstance(
                stateType,
                [2, metadataManager.Metadata.LastRefreshed, expiresAtTimestamp])
            ?? throw new InvalidOperationException("PreferredReadReplicaState could not be created");

        PropertyInfo indexer = preferredReadReplicas.GetType().GetProperty("Item")
            ?? throw new InvalidOperationException("_preferredReadReplicas indexer not found");
        indexer.SetValue(preferredReadReplicas, expiredState, [s_partition]);
    }

    private static void ExpirePartitionBrokerCache(
        KafkaConsumer<string, string> consumer,
        MetadataManager metadataManager,
        Type consumerType,
        long expiresAtTimestamp)
    {
        FieldInfo cacheField = consumerType.GetField(
                "_cachedPartitionsByBroker",
                BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_cachedPartitionsByBroker field not found");

        object cache = cacheField.GetValue(consumer)
            ?? throw new InvalidOperationException("_cachedPartitionsByBroker field was null");
        Type cacheType = cache.GetType();
        object partitionsByBroker = cacheType.GetProperty("PartitionsByBroker")?.GetValue(cache)
            ?? throw new InvalidOperationException("PartitionsByBroker property not found");
        object expiredCache = Activator.CreateInstance(
                cacheType,
                [partitionsByBroker, expiresAtTimestamp, metadataManager.Metadata.LastRefreshed])
            ?? throw new InvalidOperationException("PartitionBrokerCacheEntry could not be created");

        cacheField.SetValue(consumer, expiredCache);
    }

    private static int GetFetchBufferEpoch(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_fetchBufferEpoch",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_fetchBufferEpoch field not found.");

        return (int)field.GetValue(consumer)!;
    }
}
