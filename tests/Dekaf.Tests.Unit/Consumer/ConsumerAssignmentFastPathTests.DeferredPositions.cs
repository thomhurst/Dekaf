using System.Collections.Concurrent;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Position initialization on the poll path does not wait out a committed offset it cannot read
/// yet (issue #3796): the partition stays without a position, every other partition is
/// initialized, and a later poll retries the lookup after a backoff.
/// </summary>
public sealed partial class ConsumerAssignmentFastPathTests
{
    private static readonly FieldInfo s_deferredPositionRetryDueField = typeof(KafkaConsumer<string, string>).GetField(
            "_deferredPositionRetryDueMs",
            BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("_deferredPositionRetryDueMs field not found.");

    private static ConcurrentDictionary<TopicPartition, PartitionFetchState> GetPartitionFetchStates(
        KafkaConsumer<string, string> consumer)
    {
        return (ConcurrentDictionary<TopicPartition, PartitionFetchState>)typeof(KafkaConsumer<string, string>)
            .GetField("_partitionFetchStates", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
    }

    [Test]
    public async Task EnsureAssignmentAsync_UnstableOffsetCommit_InitializesStablePartitionsAndRetriesTheUnstableOneLater()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using Dekaf.Metadata.MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));

        // Partition 1's offsets were committed by a transaction that is still open.
        int requests = 0;
        int transactionOpen = 1;
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref requests);
                return ValueTask.FromResult(Volatile.Read(ref transactionOpen) != 0
                    ? CreateOffsetFetchResponseWithUnstablePartition1()
                    : CreateSuccessfulOffsetFetchResponse());
            });

        // A backoff far longer than the test, so only the forced retry below can refetch.
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            retryBackoffMs: 600_000,
            retryBackoffMaxMs: 600_000);
        consumer.Subscribe("test-topic");

        // Waiting the transaction out (until the 30 s request timeout) would cancel this.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await consumer.EnsureAssignmentAsync(timeout.Token);

        var stablePartition = new TopicPartition("test-topic", 0);
        var unstablePartition = new TopicPartition("test-topic", 1);
        await Assert.That(consumer.Assignment).Contains(unstablePartition);
        await Assert.That(GetFetchPositions(consumer)[stablePartition]).IsEqualTo(10L);
        await Assert.That(GetFetchPositions(consumer).ContainsKey(unstablePartition)).IsFalse();
        await Assert.That(Volatile.Read(ref requests)).IsEqualTo(1);

        // Before the retry is due, a poll takes the fast path and does not refetch.
        await consumer.EnsureAssignmentAsync(timeout.Token);
        await Assert.That(Volatile.Read(ref requests)).IsEqualTo(1);

        Volatile.Write(ref transactionOpen, 0);
        s_deferredPositionRetryDueField.SetValue(consumer, 1L);
        await consumer.EnsureAssignmentAsync(timeout.Token);

        await Assert.That(Volatile.Read(ref requests)).IsEqualTo(2);
        await Assert.That(GetFetchPositions(consumer)[unstablePartition]).IsEqualTo(20L);
        await Assert.That(GetFetchPositions(consumer)[stablePartition]).IsEqualTo(10L);
        await Assert.That((long)s_deferredPositionRetryDueField.GetValue(consumer)!).IsEqualTo(0L);
    }

    [Test]
    public async Task StageRebalanceSeek_InitializedPartitionWhileDeferredRetryIsDue_AppliesSeekAtOnce()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using Dekaf.Metadata.MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(CreateOffsetFetchResponseWithUnstablePartition1()));

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            retryBackoffMs: 600_000,
            retryBackoffMaxMs: 600_000);
        consumer.Subscribe("test-topic");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await consumer.EnsureAssignmentAsync(timeout.Token);

        // Partition 1 is still deferred and its retry is due; partition 0 is initialized. A retry
        // pass initializes only partition 1, so a seek left staged for partition 0 would never apply.
        var stablePartition = new TopicPartition("test-topic", 0);
        s_deferredPositionRetryDueField.SetValue(consumer, 1L);
        consumer.StageRebalanceSeek(new TopicPartitionOffset("test-topic", 0, 99));

        await Assert.That(GetFetchPositions(consumer)[stablePartition]).IsEqualTo(99L);
        await Assert.That(consumer.PendingRebalanceSeekCountForTest).IsEqualTo(0);

        await consumer.EnsureAssignmentAsync(timeout.Token);
        await Assert.That(GetFetchPositions(consumer)[stablePartition]).IsEqualTo(99L);
    }

    [Test]
    [Arguments(ErrorCode.CoordinatorLoadInProgress, false)]
    [Arguments(ErrorCode.NotCoordinator, false)]
    [Arguments(ErrorCode.CoordinatorNotAvailable, false)]
    [Arguments(ErrorCode.NetworkException, false)]
    [Arguments(ErrorCode.NetworkException, true)]
    public async Task EnsureAssignmentAsync_RetriableLookup_DefersAfterOneAttemptAndKeepsDelivering(
        ErrorCode errorCode, bool transportFailure)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using Dekaf.Metadata.MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        int requests = 0;
        bool failing = false;
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref requests);
                if (failing && transportFailure)
                {
                    return ValueTask.FromException<OffsetFetchResponse>(new IOException("Connection reset during offset fetch"));
                }

                return ValueTask.FromResult(failing
                    ? new OffsetFetchResponse { ErrorCode = errorCode }
                    : CreateOffsetFetchResponseWithUnstablePartition1());
            });

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            retryBackoffMs: 600_000,
            retryBackoffMaxMs: 600_000);
        consumer.Subscribe("test-topic");
        SetInitialized(consumer);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await consumer.EnsureAssignmentAsync(timeout.Token);
        ConcurrentDictionary<TopicPartition, PartitionFetchState> fetchStates = GetPartitionFetchStates(consumer);
        var deferredPartition = new TopicPartition("test-topic", 1);
        PartitionFetchState deferredState = fetchStates[deferredPartition];
        failing = true;

        // Each due retry must return after one failed request, rather than enter a retry delay
        // or wait for the 30 s request timeout. Already positioned records remain deliverable.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            s_deferredPositionRetryDueField.SetValue(consumer, 1L);
            await consumer.EnsureAssignmentForPollAsync(timeout.Token);
            await Assert.That(Volatile.Read(ref requests)).IsEqualTo(attempt + 2);
            await Assert.That(GetAssignmentLock(consumer).CurrentCount).IsEqualTo(1);
            GetPendingFetches(consumer).Enqueue(CreateFetch(0, 10 + attempt, $"record-{attempt}"));
            ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), timeout.Token);
            await Assert.That(record).IsNotNull();
            await Assert.That(record!.Value.Value).IsEqualTo($"record-{attempt}");
            await Assert.That(Volatile.Read(ref requests)).IsEqualTo(attempt + 2);
        }

        await Assert.That(consumer.Assignment).Count().IsEqualTo(2);
        await Assert.That(GetFetchPositions(consumer).ContainsKey(new TopicPartition("test-topic", 1))).IsFalse();
        await Assert.That((long)s_deferredPositionRetryDueField.GetValue(consumer)!).IsNotEqualTo(0L);
        // A new state would restart the time since the last fetch on every retry.
        await Assert.That(fetchStates[deferredPartition]).IsSameReferenceAs(deferredState);

        SetupOffsetFetch(connection);
        s_deferredPositionRetryDueField.SetValue(consumer, 1L);
        await consumer.EnsureAssignmentForPollAsync(timeout.Token);
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", 1)]).IsEqualTo(20L);
        await Assert.That((long)s_deferredPositionRetryDueField.GetValue(consumer)!).IsEqualTo(0L);
    }

    [Test]
    [Arguments(ErrorCode.UnknownTopicId)]
    [Arguments(ErrorCode.InconsistentTopicId)]
    [Arguments(ErrorCode.UnknownTopicOrPartition)]
    public async Task EnsureAssignmentAsync_DeferredTopicIdentityError_RefreshesWithoutBlockingDelivery(ErrorCode errorCode)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using Dekaf.Metadata.MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(ApiKey.OffsetFetch, 10, 10);
        SetMetadataApiVersion(metadataManager);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        var recreatedTopicId = Guid.NewGuid();
        bool failing = false;
        Guid requestedTopicId = Guid.Empty;
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requestedTopicId = call.ArgAt<OffsetFetchRequest>(0).Groups![0].Topics![0].TopicId;
                OffsetFetchResponseTopic topic = CreateOffsetFetchResponseWithUnstablePartition1().Topics![0];
                return ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups = [new OffsetFetchResponseGroup
                    {
                        GroupId = "group-a",
                        ErrorCode = ErrorCode.None,
                        Topics = [new OffsetFetchResponseTopic
                        {
                            TopicId = requestedTopicId,
                            Partitions = failing
                                ? [new OffsetFetchResponsePartition { PartitionIndex = 1, CommittedOffset = -1, ErrorCode = errorCode }]
                                : topic.Partitions
                        }]
                    }]
                });
            });
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int refreshes = 0;
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<MetadataResponse>(RefreshAsync(call.ArgAt<CancellationToken>(2))));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager,
            retryBackoffMs: 600_000, retryBackoffMaxMs: 600_000);
        consumer.Subscribe("test-topic");
        SetInitialized(consumer);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await consumer.EnsureAssignmentForPollAsync(timeout.Token);
            failing = true;
            s_deferredPositionRetryDueField.SetValue(consumer, 1L);
            await consumer.EnsureAssignmentForPollAsync(timeout.Token);
            await refreshStarted.Task.WaitAsync(timeout.Token);

            // A blocked refresh never holds the assignment lock or delays positioned records.
            await Assert.That(GetAssignmentLock(consumer).CurrentCount).IsEqualTo(1);
            s_deferredPositionRetryDueField.SetValue(consumer, 1L);
            await consumer.EnsureAssignmentForPollAsync(timeout.Token);
            await Assert.That(Volatile.Read(ref refreshes)).IsEqualTo(1);
            GetPendingFetches(consumer).Enqueue(CreateFetch(0, 10, "during-refresh"));
            ConsumeResult<string, string>? record = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), timeout.Token);
            await Assert.That(record!.Value.Value).IsEqualTo("during-refresh");

            releaseRefresh.TrySetResult();
            await GetCoordinator(consumer).UnresolvedAssignmentRefreshTask.WaitAsync(timeout.Token);
            connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                    Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    requestedTopicId = call.ArgAt<OffsetFetchRequest>(0).Groups![0].Topics![0].TopicId;
                    return ValueTask.FromResult(new OffsetFetchResponse
                    {
                        Groups = [new OffsetFetchResponseGroup
                        {
                            GroupId = "group-a",
                            ErrorCode = ErrorCode.None,
                            Topics = [new OffsetFetchResponseTopic
                            {
                                TopicId = requestedTopicId,
                                Partitions = [new OffsetFetchResponsePartition { PartitionIndex = 1, CommittedOffset = 20, ErrorCode = ErrorCode.None }]
                            }]
                        }]
                    });
                });
            s_deferredPositionRetryDueField.SetValue(consumer, 1L);
            await consumer.EnsureAssignmentForPollAsync(timeout.Token);
            await Assert.That(requestedTopicId).IsEqualTo(recreatedTopicId);
            await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", 1)]).IsEqualTo(20L);
            await Assert.That((long)s_deferredPositionRetryDueField.GetValue(consumer)!).IsEqualTo(0L);
        }
        finally
        {
            releaseRefresh.TrySetResult();
        }

        async Task<MetadataResponse> RefreshAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref refreshes);
            refreshStarted.TrySetResult();
            await releaseRefresh.Task.WaitAsync(cancellationToken);
            return CreateMetadataResponse(recreatedTopicId, partitionCount: 2);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EnsureAssignmentAsync_CancellationDuringOffsetLookup_PropagatesAndReleasesAssignmentLock(bool transportFailure)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using Dekaf.Metadata.MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        using var cancellation = new CancellationTokenSource();
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                cancellation.Cancel();
                return transportFailure
                    ? ValueTask.FromException<OffsetFetchResponse>(new IOException("Connection closed during cancellation"))
                    : ValueTask.FromCanceled<OffsetFetchResponse>(call.Arg<CancellationToken>());
            });
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");

        await Assert.That(async () => await consumer.EnsureAssignmentForPollAsync(cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(GetAssignmentLock(consumer).CurrentCount).IsEqualTo(1);
        await Assert.That((long)s_deferredPositionRetryDueField.GetValue(consumer)!).IsEqualTo(0L);
    }

    [Test]
    public async Task EnsureAssignmentAsync_DeferredLookupDiscoveryFailure_MakesOneDiscoveryAttempt()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using Dekaf.Metadata.MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateOffsetFetchResponseWithUnstablePartition1()));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager,
            retryBackoffMs: 600_000, retryBackoffMaxMs: 600_000);
        consumer.Subscribe("test-topic");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await consumer.EnsureAssignmentAsync(timeout.Token);

        int discoveries = 0;
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref discoveries);
                return ValueTask.FromResult(new FindCoordinatorResponse
                {
                    Coordinators = [new Coordinator
                    {
                        Key = "group-a",
                        NodeId = 0,
                        Host = "localhost",
                        Port = 9092,
                        ErrorCode = ErrorCode.CoordinatorLoadInProgress
                    }]
                });
            });
        typeof(ConsumerCoordinator).GetField("_coordinatorId", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(GetCoordinator(consumer), -1);
        s_deferredPositionRetryDueField.SetValue(consumer, 1L);
        await consumer.EnsureAssignmentForPollAsync(timeout.Token);
        await Assert.That(Volatile.Read(ref discoveries)).IsEqualTo(1);
        await Assert.That(GetAssignmentLock(consumer).CurrentCount).IsEqualTo(1);
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", 0)]).IsEqualTo(10L);
    }

    [Test]
    public async Task EnsureAssignmentAsync_NonRetriableLookupError_StillThrows()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using Dekaf.Metadata.MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        SetupOffsetFetchError(connection, ErrorCode.GroupAuthorizationFailed);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await consumer.EnsureAssignmentAsync(CancellationToken.None));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupAuthorizationFailed);
        await Assert.That((long)s_deferredPositionRetryDueField.GetValue(consumer)!).IsEqualTo(0L);
    }

    private static void SetupOffsetFetchError(IKafkaConnection connection, ErrorCode errorCode)
    {
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new OffsetFetchResponse { ErrorCode = errorCode }));
    }

    private static OffsetFetchResponse CreateOffsetFetchResponseWithUnstablePartition1()
    {
        return new()
        {
            ErrorCode = ErrorCode.None,
            Topics =
            [
                new OffsetFetchResponseTopic
                {
                    Name = "test-topic",
                    Partitions =
                    [
                        new OffsetFetchResponsePartition
                        {
                            PartitionIndex = 0,
                            CommittedOffset = 10,
                            CommittedLeaderEpoch = 4,
                            ErrorCode = ErrorCode.None
                        },
                        new OffsetFetchResponsePartition
                        {
                            PartitionIndex = 1,
                            CommittedOffset = -1,
                            ErrorCode = ErrorCode.UnstableOffsetCommit
                        }
                    ]
                }
            ]
        };
    }
}
