using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class ConsumerLeaderDiscoveryTests
{
    private const string Topic = "test-topic";

    [Test]
    public async Task HandleLeaderEpochRefresh_WithInlineLeader_UpdatesMetadataWithoutRefresh()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);

        SeedMetadata(metadataManager);

        var partitionResponse = new FetchResponsePartition
        {
            PartitionIndex = 0,
            ErrorCode = ErrorCode.NotLeaderOrFollower,
            CurrentLeader = new LeaderIdAndEpoch
            {
                LeaderId = 2,
                LeaderEpoch = 6
            }
        };

        await InvokeHandleLeaderEpochRefreshAsync(
            consumer,
            partitionResponse,
            [new NodeEndpoint { NodeId = 2, Host = "broker-2", Port = 9094 }]);

        BrokerNode? leader = metadataManager.Metadata.GetPartitionLeader(Topic, 0);

        await Assert.That(leader).IsNotNull();
        await Assert.That(leader!.NodeId).IsEqualTo(2);
        await Assert.That(leader.Host).IsEqualTo("broker-2");
        pool.Received(1).RegisterBroker(2, "broker-2", 9094);
        _ = pool.DidNotReceive().GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task HandleLeaderEpochRefresh_WithoutInlineLeader_DeduplicatesRefreshPerTopic()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        var connectionRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnection = new TaskCompletionSource<IKafkaConnection>(TaskCreationOptions.RunContinuationsAsynchronously);

        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                connectionRequested.TrySetResult();
                return new ValueTask<IKafkaConnection>(releaseConnection.Task);
            });

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);

        var partitionResponse = new FetchResponsePartition
        {
            PartitionIndex = 0,
            ErrorCode = ErrorCode.NotLeaderOrFollower
        };

        await InvokeHandleLeaderEpochRefreshAsync(consumer, partitionResponse, []);
        // The background refresh signals connectionRequested when it calls GetConnectionAsync.
        // Await it directly: a 5s cap raced that continuation under CI thread-pool starvation.
        await connectionRequested.Task;

        await InvokeHandleLeaderEpochRefreshAsync(consumer, partitionResponse, []);

        _ = pool.Received(1).GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>());

        releaseConnection.SetException(new InvalidOperationException("stop refresh"));
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    [Test]
    public async Task HandleLeaderEpochRefresh_WithoutInlineLeader_UsesDedicatedRefreshToken()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        var refreshTokenCaptured = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshResponse = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));

        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                refreshTokenCaptured.TrySetResult((CancellationToken)callInfo[2]!);
                return new ValueTask<MetadataResponse>(refreshResponse.Task);
            });

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        SetMetadataApiVersion(metadataManager);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        var partitionResponse = new FetchResponsePartition
        {
            PartitionIndex = 0,
            ErrorCode = ErrorCode.NotLeaderOrFollower
        };

        await InvokeHandleLeaderEpochRefreshAsync(consumer, partitionResponse, []);

        // The background refresh signals refreshTokenCaptured when it calls SendAsync.
        // Await directly: a 5s cap raced that continuation under CI thread-pool starvation.
        CancellationToken refreshToken = await refreshTokenCaptured.Task;
        await Assert.That(refreshToken.IsCancellationRequested).IsFalse();

        refreshResponse.SetResult(CreateMetadataResponse());
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    [Test]
    public async Task HandleLeaderEpochRefresh_WithoutInlineLeader_SchedulesRefreshWithoutFetchCycleToken()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        var refreshTokenCaptured = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshResponse = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);

        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));

        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                refreshTokenCaptured.TrySetResult((CancellationToken)callInfo[2]!);
                return new ValueTask<MetadataResponse>(refreshResponse.Task);
            });

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        SetMetadataApiVersion(metadataManager);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        var partitionResponse = new FetchResponsePartition
        {
            PartitionIndex = 0,
            ErrorCode = ErrorCode.NotLeaderOrFollower
        };

        await InvokeHandleLeaderEpochRefreshAsync(consumer, partitionResponse, []);

        // The background refresh signals refreshTokenCaptured when it calls SendAsync.
        // Await directly: a 5s cap raced that continuation under CI thread-pool starvation.
        CancellationToken refreshToken = await refreshTokenCaptured.Task;

        await Assert.That(refreshToken.IsCancellationRequested).IsFalse();

        refreshResponse.SetResult(CreateMetadataResponse());
        await WaitForLeaderRefreshToDrainAsync(consumer);
    }

    [Test]
    public async Task ResetToDivergingEpoch_RefetchesFromCurrentPosition()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);

        FetchResponsePartition partitionResponse = CreateDivergingEpochResponse();

        InvokeResetToDivergingEpoch(consumer, partitionResponse);

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(0);
        await Assert.That(GetLastConsumedLeaderEpoch(consumer)).IsEqualTo(-1);
    }

    [Test]
    public async Task QueueDivergingEpochResets_StagesEveryPartitionBeforePublishingClear()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.IncrementalAssign(
        [
            new TopicPartitionOffset(Topic, 0, 10, leaderEpoch: 3),
            new TopicPartitionOffset(Topic, 1, 20, leaderEpoch: 4)
        ]);
        int fetchBufferEpoch = GetFetchBufferEpoch(consumer);

        InvokeResetToDivergingEpoch(
            consumer,
            CreateDivergingEpochResponse(partition: 0, epoch: 7, endOffset: 8),
            fetchBufferEpoch);
        InvokeResetToDivergingEpoch(
            consumer,
            CreateDivergingEpochResponse(partition: 1, epoch: 8, endOffset: 18),
            fetchBufferEpoch,
            startsBatch: false);

        await Assert.That(GetFetchBufferEpoch(consumer)).IsEqualTo(fetchBufferEpoch);
        InvokeCompleteDivergingEpochResets(consumer);

        await Assert.That(GetFetchBufferEpoch(consumer)).IsEqualTo(fetchBufferEpoch);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(GetFetchBufferEpoch(consumer)).IsEqualTo(fetchBufferEpoch + 1);
        await Assert.That(GetLastConsumedLeaderEpoch(consumer, partition: 0)).IsEqualTo(-1);
        await Assert.That(GetLastConsumedLeaderEpoch(consumer, partition: 1)).IsEqualTo(-1);
    }

    [Test]
    public async Task FetchResponse_WithDivergence_StillReturnsNormalPartitions()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FetchResponse
            {
                Responses =
                [
                    new FetchResponseTopic
                    {
                        Topic = Topic,
                        Partitions =
                        [
                            CreateDivergingEpochResponse(partition: 0),
                            new FetchResponsePartition
                            {
                                PartitionIndex = 1,
                                Records =
                                [
                                    new RecordBatch
                                    {
                                        BaseOffset = 10,
                                        Records = [new Record { OffsetDelta = 0, Value = "normal"u8.ToArray() }]
                                    }
                                ]
                            }
                        ]
                    }
                ]
            }));
        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));

        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        metadataManager.SetApiVersion(ApiKey.Fetch, FetchRequest.LowestSupportedVersion, FetchRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.IncrementalAssign(
        [
            new TopicPartitionOffset(Topic, 0, 0),
            new TopicPartitionOffset(Topic, 1, 10)
        ]);

        List<PendingFetchData>? pendingItems = await InvokeFetchFromBrokerAsync(
            consumer,
            brokerId: 1,
            [new TopicPartition(Topic, 0), new TopicPartition(Topic, 1)],
            GetFetchBufferEpoch(consumer));

        try
        {
            await Assert.That(pendingItems).IsNotNull();
            await Assert.That(pendingItems!).Count().IsEqualTo(1);
            await Assert.That(pendingItems![0].TopicPartition).IsEqualTo(new TopicPartition(Topic, 1));
        }
        finally
        {
            DisposeAndReturn(pendingItems);
        }

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
    }

    [Test]
    public async Task DivergingEpochReset_InvalidatesOnlyCorrectedPartition()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.IncrementalAssign(
        [
            new TopicPartitionOffset(Topic, 0, 0, leaderEpoch: 3),
            new TopicPartitionOffset(Topic, 1, 0, leaderEpoch: 4)
        ]);
        int fetchBufferEpoch = GetFetchBufferEpoch(consumer);

        await Assert.That(InvokeResetToDivergingEpoch(
            consumer,
            CreateDivergingEpochResponse(partition: 0),
            fetchBufferEpoch)).IsTrue();
        InvokeCompleteDivergingEpochResets(consumer);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();

        await Assert.That(InvokeResetToDivergingEpoch(
            consumer,
            CreateDivergingEpochResponse(partition: 0),
            fetchBufferEpoch)).IsFalse();
        await Assert.That(InvokeResetToDivergingEpoch(
            consumer,
            CreateDivergingEpochResponse(partition: 1),
            fetchBufferEpoch)).IsTrue();
        InvokeCompleteDivergingEpochResets(consumer);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(GetLastConsumedLeaderEpoch(consumer, partition: 1)).IsEqualTo(-1);
    }

    [Test]
    public async Task ResetToDivergingEpoch_ResumesAfterLastYieldedBufferedRecord()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);

        var pending = PendingFetchData.Create(Topic, 0, []);
        pending.TrackConsumed(9, messageBytes: 0);
        GetPendingFetches(consumer).Enqueue(pending);

        InvokeResetToDivergingEpoch(consumer, CreateDivergingEpochResponse());

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(10);
    }

    [Test]
    public async Task ResetToDivergingEpoch_DoesNotPreserveFilteredNewEpochProgress()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        var partition = new TopicPartition(Topic, 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);

        PendingFetchData pending = CreatePendingFetchData(leaderEpoch: 9, baseOffset: 43);
        while (pending.MoveNext())
        {
            // Exhaust the stale fetch without delivering any records.
        }

        GetPendingFetches(consumer).Enqueue(pending);

        InvokeResetToDivergingEpoch(
            consumer,
            CreateDivergingEpochResponse(epoch: 7, endOffset: 42));

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(partition)).IsEqualTo(0);
    }

    [Test]
    public async Task ResetToDivergingEpoch_ClearsActiveAutoCommitSnapshot()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            pool,
            metadataManager,
            offsetCommitMode: OffsetCommitMode.Auto);
        var partition = new TopicPartition(Topic, 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);
        SetInitialized(consumer);
        GetPendingFetches(consumer).Enqueue(CreatePendingFetchData(leaderEpoch: 9));

        await using IAsyncEnumerator<ConsumeResult<string, string>> enumerator = consumer
            .ConsumeAsync(CancellationToken.None)
            .GetAsyncEnumerator();

        await Assert.That(await enumerator.MoveNextAsync()).IsTrue();
        (long Position, int LeaderEpoch)? activePosition = GetActiveConsumedPosition(consumer, partition);
        await Assert.That(activePosition.HasValue).IsTrue();
        (long Position, int LeaderEpoch) activePositionValue = activePosition.GetValueOrDefault();
        await Assert.That(activePositionValue.Position).IsEqualTo(1);
        await Assert.That(activePositionValue.LeaderEpoch).IsEqualTo(9);

        InvokeResetToDivergingEpoch(consumer, CreateDivergingEpochResponse());

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(GetActiveConsumedPosition(consumer, partition).HasValue).IsFalse();
        await Assert.That(consumer.GetPosition(partition)).IsEqualTo(1);
        await Assert.That(GetLastConsumedLeaderEpoch(consumer)).IsEqualTo(-1);
    }

    [Test]
    public async Task ResetToDivergingEpoch_StopsDecodedBatchAtLastDeliveredRecord()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);

        PendingFetchData pending = CreatePendingFetchData();
        GetPendingFetches(consumer).Enqueue(pending);
        var batch = new ConsumeBatch<string, string>(
            pending,
            Serializers.String,
            Serializers.String,
            GetBatchIterationGuard(consumer));
        using ConsumeBatch<string, string>.Enumerator enumerator = batch.GetEnumerator();

        await Assert.That(enumerator.MoveNext()).IsTrue();
        InvokeResetToDivergingEpoch(consumer, CreateDivergingEpochResponse());

        await Assert.That(enumerator.MoveNext()).IsFalse();
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(1);
    }

    [Test]
    public async Task ResetToDivergingEpoch_StopsDecodedBatchBeforeUndeliveredRecord()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IDeserializer<string> keyDeserializer = Substitute.For<IDeserializer<string>>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager, keyDeserializer);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);

        keyDeserializer.Deserialize(
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<SerializationContext>())
            .Returns(callInfo =>
            {
                InvokeResetToDivergingEpoch(consumer, CreateDivergingEpochResponse());
                return Encoding.UTF8.GetString(callInfo.ArgAt<ReadOnlyMemory<byte>>(0).Span);
            });

        PendingFetchData pending = CreatePendingFetchData();
        GetPendingFetches(consumer).Enqueue(pending);
        var batch = new ConsumeBatch<string, string>(
            pending,
            keyDeserializer,
            Serializers.String,
            GetBatchIterationGuard(consumer));
        using ConsumeBatch<string, string>.Enumerator enumerator = batch.GetEnumerator();

        await Assert.That(enumerator.MoveNext()).IsFalse();
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(0);
    }

    [Test]
    public async Task ResetToDivergingEpoch_StopsConsumeAsyncBeforeUndeliveredRecord()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IDeserializer<string> keyDeserializer = Substitute.For<IDeserializer<string>>();
        using var cancellationSource = new CancellationTokenSource();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager, keyDeserializer);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);
        SetInitialized(consumer);

        keyDeserializer.Deserialize(
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<SerializationContext>())
            .Returns(callInfo =>
            {
                InvokeResetToDivergingEpoch(
                    consumer,
                    CreateDivergingEpochResponse(),
                    GetFetchBufferEpoch(consumer));
                cancellationSource.Cancel();
                return Encoding.UTF8.GetString(callInfo.ArgAt<ReadOnlyMemory<byte>>(0).Span);
            });

        GetPendingFetches(consumer).Enqueue(CreatePendingFetchData());
        await using IAsyncEnumerator<ConsumeResult<string, string>> enumerator = consumer
            .ConsumeAsync(cancellationSource.Token)
            .GetAsyncEnumerator();

        await Assert.That(await enumerator.MoveNextAsync()).IsFalse();
        InvokeCompleteDivergingEpochResets(consumer);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(0);
    }

    [Test]
    public async Task ResetToDivergingEpoch_StopsConsumeOneAsyncBeforeUndeliveredRecord()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IDeserializer<string> keyDeserializer = Substitute.For<IDeserializer<string>>();
        using var cancellationSource = new CancellationTokenSource();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager, keyDeserializer);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);
        SetInitialized(consumer);

        keyDeserializer.Deserialize(
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<SerializationContext>())
            .Returns(callInfo =>
            {
                InvokeResetToDivergingEpoch(
                    consumer,
                    CreateDivergingEpochResponse(),
                    GetFetchBufferEpoch(consumer));
                cancellationSource.Cancel();
                return Encoding.UTF8.GetString(callInfo.ArgAt<ReadOnlyMemory<byte>>(0).Span);
            });

        GetPendingFetches(consumer).Enqueue(CreatePendingFetchData());

        await Assert.That(async () => await consumer.ConsumeOneAsync(
                TimeSpan.FromSeconds(1),
                cancellationSource.Token))
            .Throws<OperationCanceledException>();

        InvokeCompleteDivergingEpochResets(consumer);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(0);
    }

    [Test]
    public async Task ResetToDivergingEpoch_StopsConsumeAsyncWhenInterceptorPublishesReset()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        var interceptor = new CallbackConsumerInterceptor();
        using var cancellationSource = new CancellationTokenSource();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager, interceptor: interceptor);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);
        SetInitialized(consumer);

        interceptor.Callback = () =>
        {
            InvokeResetToDivergingEpoch(
                consumer,
                CreateDivergingEpochResponse(),
                GetFetchBufferEpoch(consumer));
            cancellationSource.Cancel();
        };

        GetPendingFetches(consumer).Enqueue(CreatePendingFetchData());
        await using IAsyncEnumerator<ConsumeResult<string, string>> enumerator = consumer
            .ConsumeAsync(cancellationSource.Token)
            .GetAsyncEnumerator();

        await Assert.That(await enumerator.MoveNextAsync()).IsFalse();
        InvokeCompleteDivergingEpochResets(consumer);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(0);
    }

    [Test]
    public async Task ResetToDivergingEpoch_StopsConsumeOneAsyncWhenInterceptorPublishesReset()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        var interceptor = new CallbackConsumerInterceptor();
        var interceptorInvoked = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationSource = new CancellationTokenSource();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager, interceptor: interceptor);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);
        SetInitialized(consumer);

        interceptor.Callback = () =>
        {
            try
            {
                InvokeResetToDivergingEpoch(
                    consumer,
                    CreateDivergingEpochResponse(),
                    GetFetchBufferEpoch(consumer));
                interceptorInvoked.TrySetResult();
            }
            catch (Exception exception)
            {
                interceptorInvoked.TrySetException(exception);
                throw;
            }
            finally
            {
                cancellationSource.Cancel();
            }
        };

        GetPendingFetches(consumer).Enqueue(CreatePendingFetchData());

        Task<ConsumeResult<string, string>?> consumeTask = consumer
            .ConsumeOneAsync(Timeout.InfiniteTimeSpan, cancellationSource.Token)
            .AsTask();
        Task interceptorWait = interceptorInvoked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        try
        {
            await interceptorWait;
        }
        finally
        {
            cancellationSource.Cancel();
            if (!interceptorWait.IsCompletedSuccessfully)
            {
                Task completedTask = await Task.WhenAny(
                    consumeTask,
                    Task.Delay(TimeSpan.FromSeconds(30)));
                if (ReferenceEquals(completedTask, consumeTask))
                {
                    _ = consumeTask.Exception;
                }
            }
        }

        await Assert.That(async () => await consumeTask.WaitAsync(TimeSpan.FromSeconds(30)))
            .Throws<OperationCanceledException>();

        InvokeCompleteDivergingEpochResets(consumer);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(0);
    }

    [Test]
    public async Task ResetToDivergingEpoch_StopsRawBatchAtLastDeliveredRecord()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);

        PendingFetchData pending = CreatePendingFetchData();
        GetPendingFetches(consumer).Enqueue(pending);
        var batch = new ConsumeRawBatch(pending, GetBatchIterationGuard(consumer));
        using ConsumeRawBatch.Enumerator enumerator = batch.GetEnumerator();

        await Assert.That(enumerator.MoveNext()).IsTrue();
        InvokeResetToDivergingEpoch(consumer, CreateDivergingEpochResponse());

        await Assert.That(enumerator.MoveNext()).IsFalse();
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(1);
    }

    [Test]
    public async Task ResetToDivergingEpoch_CapsDeliveredPositionAtDivergence()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 43)]);

        FetchResponsePartition partitionResponse = CreateDivergingEpochResponse();

        InvokeResetToDivergingEpoch(consumer, partitionResponse);

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(42);
        await Assert.That(GetLastConsumedLeaderEpoch(consumer)).IsEqualTo(-1);
    }

    [Test]
    public async Task ResetToDivergingEpoch_PreservesActiveNewEpochPositionBeyondBoundary()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        var partition = new TopicPartition(Topic, 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);
        PublishActiveConsumedPosition(consumer, partition, position: 26, leaderEpoch: 10);

        InvokeResetToDivergingEpoch(
            consumer,
            CreateDivergingEpochResponse(epoch: 9, endOffset: 25));

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(partition)).IsEqualTo(26);
        await Assert.That(GetActiveConsumedPosition(consumer, partition).HasValue).IsFalse();
    }

    [Test]
    public async Task ResetToDivergingEpoch_WithNoAutoReset_ThrowsLogTruncationException()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            pool,
            metadataManager,
            autoOffsetReset: AutoOffsetReset.None);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 43, leaderEpoch: 6)]);

        InvokeResetToDivergingEpoch(consumer, CreateDivergingEpochResponse());

        LogTruncationException? exception = await Assert.That(() => ClearFetchBufferForPendingCoordinatorRevocations(consumer))
            .Throws<LogTruncationException>();
        await Assert.That(exception!.TruncationOffsets).Contains(
            new TopicPartitionOffset(Topic, 0, 42, leaderEpoch: 7));
        await Assert.That(exception.ErrorCode).IsEqualTo(ErrorCode.OffsetOutOfRange);
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, 0))).IsEqualTo(43);
        await Assert.That(GetLastConsumedLeaderEpoch(consumer)).IsEqualTo(6);
    }

    [Test]
    public async Task ResetToDivergingEpoch_ExplicitSeekSupersedesPendingReset()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        var partition = new TopicPartition(Topic, 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);

        FetchResponsePartition partitionResponse = CreateDivergingEpochResponse();

        InvokeResetToDivergingEpoch(consumer, partitionResponse);
        consumer.Seek(new TopicPartitionOffset(Topic, 0, 5));

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(partition)).IsEqualTo(5);
    }

    [Test]
    public async Task ResetToDivergingEpoch_ReassignmentSupersedesPendingReset()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        var partition = new TopicPartition(Topic, 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);

        FetchResponsePartition partitionResponse = CreateDivergingEpochResponse();

        InvokeResetToDivergingEpoch(consumer, partitionResponse);
        consumer.IncrementalUnassign([partition]);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 5)]);

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(partition)).IsEqualTo(5);
    }

    [Test]
    public async Task ResetToDivergingEpoch_ManualAssignSupersedesPendingReset()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(pool);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        var partition = new TopicPartition(Topic, 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);

        FetchResponsePartition partitionResponse = CreateDivergingEpochResponse();

        InvokeResetToDivergingEpoch(consumer, partitionResponse);
        consumer.Assign(partition);

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.GetPosition(partition)).IsEqualTo(0);
    }

    [Test]
    public async Task DisposeAsync_WithInFlightLeaderRefresh_WaitsBeforeDisposingDependencies()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshResponse = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var poolDisposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));

        pool.DisposeAsync()
            .Returns(_ =>
            {
                poolDisposeStarted.TrySetResult();
                return ValueTask.CompletedTask;
            });

        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var cancellationToken = (CancellationToken)callInfo[2]!;
                cancellationToken.Register(static state =>
                    ((TaskCompletionSource)state!).TrySetResult(), refreshCancellationObserved);

                refreshStarted.TrySetResult();
                return new ValueTask<MetadataResponse>(refreshResponse.Task);
            });

        MetadataManager metadataManager = CreateMetadataManager(pool);
        SetMetadataApiVersion(metadataManager);
        KafkaConsumer<string, string> consumer = CreateConsumer(pool, metadataManager);
        Task? disposeTask = null;

        try
        {
            var partitionResponse = new FetchResponsePartition
            {
                PartitionIndex = 0,
                ErrorCode = ErrorCode.NotLeaderOrFollower
            };

            await InvokeHandleLeaderEpochRefreshAsync(consumer, partitionResponse, []);
            // Each step below is gated by a deterministic signal (the mock's SendAsync, the
            // refresh cancellation callback, and the dispose completing after the refresh
            // response is set). The previous 5s caps raced those continuations under CI
            // thread-pool starvation; TUnit's test-level timeout is the backstop for a real hang.
            await refreshStarted.Task;

            disposeTask = consumer.DisposeAsync().AsTask();
            await refreshCancellationObserved.Task;

            await Assert.That(poolDisposeStarted.Task.IsCompleted).IsFalse();

            refreshResponse.SetResult(CreateMetadataResponse());
            await disposeTask;

            await Assert.That(poolDisposeStarted.Task.IsCompleted).IsTrue();
        }
        finally
        {
            refreshResponse.TrySetCanceled();

            if (disposeTask is not null)
            {
                await disposeTask;
            }
            else
            {
                await consumer.DisposeAsync();
            }
        }
    }

    private static MetadataManager CreateMetadataManager(IConnectionPool pool)
    {
        return new(pool, ["localhost:9092"]);
    }

    private static KafkaConsumer<string, string> CreateConsumer(
        IConnectionPool pool,
        MetadataManager metadataManager,
        IDeserializer<string>? keyDeserializer = null,
        IConsumerInterceptor<string, string>? interceptor = null,
        OffsetCommitMode offsetCommitMode = OffsetCommitMode.Auto,
        AutoOffsetReset autoOffsetReset = AutoOffsetReset.Latest)
    {
        return new(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                ClientId = "test-consumer",
                Interceptors = interceptor is null ? null : [interceptor],
                OffsetCommitMode = offsetCommitMode,
                AutoOffsetReset = autoOffsetReset
            },
            keyDeserializer ?? Serializers.String,
            Serializers.String,
            pool,
            metadataManager);
    }

    private static void SeedMetadata(MetadataManager metadataManager)
    {
        metadataManager.Metadata.Update(CreateMetadataResponse());
    }

    private static MetadataResponse CreateMetadataResponse()
    {
        return new()
        {
            ClusterId = "test-cluster",
            ControllerId = 1,
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9093 }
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
                            ReplicaNodes = [1],
                            IsrNodes = [1]
                        }
                    ]
                }
            ]
        };
    }

    private static void SetMetadataApiVersion(MetadataManager metadataManager)
    {
        FieldInfo field = typeof(MetadataManager)
            .GetField("_metadataApiVersion", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_metadataApiVersion field not found");

        field.SetValue(metadataManager, MetadataRequest.HighestSupportedVersion);
    }

    private static async Task WaitForLeaderRefreshToDrainAsync(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>)
            .GetField("_pendingLeaderRefreshTasks", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_pendingLeaderRefreshTasks field not found");

        var pending = (ConcurrentDictionary<string, Task>)field.GetValue(consumer)!;
        if (pending.TryGetValue(Topic, out Task? task))
        {
            // Await the pending refresh directly. Every caller signals the mocked metadata
            // response (SetResult/SetException) before draining, so the task always completes.
            // A wall-clock cap here previously flaked when CI thread-pool starvation delayed the
            // completion continuation; TUnit's test-level timeout is the backstop for a real hang.
            await task.ConfigureAwait(false);
        }
    }

    private static FetchResponsePartition CreateDivergingEpochResponse(
        int partition = 0,
        int epoch = 7,
        long endOffset = 42)
    {
        return new()
        {
            PartitionIndex = partition,
            DivergingEpoch = new EpochEndOffset
            {
                Epoch = epoch,
                EndOffset = endOffset
            }
        };
    }

    private static PendingFetchData CreatePendingFetchData(int leaderEpoch = -1, long baseOffset = 0)
    {
        var records = new Record[3];
        for (int i = 0; i < records.Length; i++)
        {
            records[i] = new Record
            {
                OffsetDelta = i,
                Key = Encoding.UTF8.GetBytes($"key-{i}"),
                Value = Encoding.UTF8.GetBytes($"value-{i}")
            };
        }

        var pending = PendingFetchData.Create(
            Topic,
            partitionIndex: 0,
            [new RecordBatch { BaseOffset = baseOffset, PartitionLeaderEpoch = leaderEpoch, Records = records }]);
        pending.EagerParseAll();
        return pending;
    }

    private static BatchIterationGuard GetBatchIterationGuard(
        KafkaConsumer<string, string> consumer)
    {
        Type consumerType = typeof(KafkaConsumer<string, string>);
        MethodInfo assignmentMethod = consumerType.GetMethod(
            "GetBatchIterationStatus",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("GetBatchIterationStatus method not found");
        FieldInfo epochField = consumerType.GetField(
            "_batchIterationEpoch",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_batchIterationEpoch field not found");

        BatchIterationContinuation getStatus = assignmentMethod.CreateDelegate<BatchIterationContinuation>(consumer);
        var epoch = (BatchIterationEpoch)epochField.GetValue(consumer)!;
        return new BatchIterationGuard(
            epoch,
            Volatile.Read(ref epoch.Version),
            getStatus);
    }

    private static async ValueTask InvokeHandleLeaderEpochRefreshAsync(
        KafkaConsumer<string, string> consumer,
        FetchResponsePartition partitionResponse,
        IReadOnlyList<NodeEndpoint> nodeEndpoints)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("HandleLeaderEpochRefreshAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("HandleLeaderEpochRefreshAsync method not found");

        object? result = method.Invoke(consumer, [Topic, partitionResponse, nodeEndpoints, null]);
        if (result is not ValueTask valueTask)
        {
            throw new InvalidOperationException("HandleLeaderEpochRefreshAsync did not return ValueTask");
        }

        await valueTask.ConfigureAwait(false);
    }

    private static bool InvokeResetToDivergingEpoch(
        KafkaConsumer<string, string> consumer,
        FetchResponsePartition partitionResponse,
        int? fetchBufferEpoch = null,
        bool startsBatch = true)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("ResetToDivergingEpoch", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ResetToDivergingEpoch method not found");

        int epoch = fetchBufferEpoch ?? GetFetchBufferEpoch(consumer);
        bool staged = (bool)method.Invoke(consumer, [Topic, partitionResponse, epoch, startsBatch])!;

        if (fetchBufferEpoch is null && staged)
        {
            InvokeCompleteDivergingEpochResets(consumer);
        }

        return staged;
    }

    private static async ValueTask<List<PendingFetchData>?> InvokeFetchFromBrokerAsync(
        KafkaConsumer<string, string> consumer,
        int brokerId,
        List<TopicPartition> partitions,
        int fetchBufferEpoch)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("FetchFromBrokerAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("FetchFromBrokerAsync method not found");

        object? result = method.Invoke(
            consumer,
            [brokerId, partitions, fetchBufferEpoch, CancellationToken.None]);
        if (result is not ValueTask<List<PendingFetchData>?> valueTask)
        {
            throw new InvalidOperationException("FetchFromBrokerAsync returned unexpected type");
        }

        return await valueTask.ConfigureAwait(false);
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

    private static void InvokeCompleteDivergingEpochResets(KafkaConsumer<string, string> consumer)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("CompleteDivergingEpochResets", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("CompleteDivergingEpochResets method not found");

        method.Invoke(consumer, []);
    }

    private static int GetFetchBufferEpoch(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_fetchBufferEpoch",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_fetchBufferEpoch field not found.");

        return (int)field.GetValue(consumer)!;
    }

    private static void SetInitialized(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_initialized",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_initialized field not found.");

        field.SetValue(consumer, true);
    }

    private static Queue<PendingFetchData> GetPendingFetches(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_pendingFetches",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_pendingFetches field not found.");

        return (Queue<PendingFetchData>)field.GetValue(consumer)!;
    }

    private static int GetLastConsumedLeaderEpoch(
        KafkaConsumer<string, string> consumer,
        int partition = 0)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "GetLastConsumedLeaderEpoch",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("GetLastConsumedLeaderEpoch method not found");

        return (int)method.Invoke(consumer, [new TopicPartition(Topic, partition)])!;
    }

    private static (long Position, int LeaderEpoch)? GetActiveConsumedPosition(
        KafkaConsumer<string, string> consumer,
        TopicPartition partition)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>)
            .GetMethod("TryGetActiveConsumedPosition", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("TryGetActiveConsumedPosition method not found");

        object?[] arguments = [partition, 0L, -1, true];
        if (!(bool)method.Invoke(consumer, arguments)!)
        {
            return null;
        }

        return ((long)arguments[1]!, (int)arguments[2]!);
    }

    private static void PublishActiveConsumedPosition(
        KafkaConsumer<string, string> consumer,
        TopicPartition partition,
        long position,
        int leaderEpoch)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "PublishActiveConsumedPosition",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("PublishActiveConsumedPosition method not found");

        method.CreateDelegate<Action<TopicPartition, long, int>>(consumer)(partition, position, leaderEpoch);
    }

    private static bool ClearFetchBufferForPendingCoordinatorRevocations(
        KafkaConsumer<string, string> consumer)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "ClearFetchBufferForPendingCoordinatorRevocations",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException(
                "ClearFetchBufferForPendingCoordinatorRevocations method not found");

        return method.CreateDelegate<Func<bool>>(consumer)();
    }

    private sealed class CallbackConsumerInterceptor : IConsumerInterceptor<string, string>
    {
        public Action? Callback
        {
            get; set;
        }

        public ConsumeResult<string, string> OnConsume(ConsumeResult<string, string> result)
        {
            Callback?.Invoke();
            return result;
        }

        public void OnCommit(IReadOnlyList<TopicPartitionOffset> offsets)
        {
        }
    }
}
