using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

public sealed partial class ConsumerDirtyCommitTests
{
    [Test]
    public async Task CommitAsync_WithoutConsumerGroup_ThrowsWithGroupIdGuidance()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer([], ErrorCode.None, groupId: null);

        await Assert.That(async () => await consumer.CommitAsync(CancellationToken.None))
            .Throws<InvalidOperationException>()
            .And.HasMessageContaining("WithGroupId");
    }

    [Test]
    public async Task CommitAsync_WithOffsetsWithoutConsumerGroup_ThrowsWithGroupIdGuidance()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer([], ErrorCode.None, groupId: null);

        await Assert.That(async () => await consumer.CommitAsync(
                [new TopicPartitionOffset("topic-a", 0, 10)],
                CancellationToken.None))
            .Throws<InvalidOperationException>()
            .And.HasMessageContaining("WithGroupId");
    }

    [Test]
    public async Task CommitAsync_AfterSuccessfulCommit_CommitsOnlyOffsetsChangedSinceLastCommit()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);

        consumer.Seek(new TopicPartitionOffset("topic-a", 0, 10));
        consumer.Seek(new TopicPartitionOffset("topic-a", 1, 20));

        await consumer.CommitAsync(CancellationToken.None);

        consumer.Seek(new TopicPartitionOffset("topic-a", 1, 21));

        await consumer.CommitAsync(CancellationToken.None);

        await Assert.That(requests.Count).IsEqualTo(2);
        await Assert.That(GetCommittedOffsets(requests[0])).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 10),
            new TopicPartitionOffset("topic-a", 1, 20)
        ]);
        await Assert.That(GetCommittedOffsets(requests[1])).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 1, 21)
        ]);
    }

    [Test]
    public async Task CommitAsync_WhenNoOffsetsChangedAfterSuccessfulCommit_DoesNotSendCommitRequest()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);

        consumer.Seek(new TopicPartitionOffset("topic-a", 0, 10));

        await consumer.CommitAsync(CancellationToken.None);
        await consumer.CommitAsync(CancellationToken.None);

        await Assert.That(requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CommitAsync_WhenCommitFails_PreservesDirtyOffsetsForRetry()
    {
        var requests = new List<OffsetCommitRequest>();
        var responseErrors = new Queue<ErrorCode>([ErrorCode.InvalidCommitOffsetSize, ErrorCode.None]);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, responseErrors);

        consumer.Seek(new TopicPartitionOffset("topic-a", 0, 10));

        await Assert.That(async () => await consumer.CommitAsync(CancellationToken.None))
            .Throws<GroupException>();

        await consumer.CommitAsync(CancellationToken.None);

        await Assert.That(requests.Count).IsEqualTo(2);
        await Assert.That(GetCommittedOffsets(requests[0])).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 10)
        ]);
        await Assert.That(GetCommittedOffsets(requests[1])).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 10)
        ]);
    }

    [Test]
    public async Task CommitAsync_Parameterless_UsesDefaultApiTimeout()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            onOffsetCommitAsync: static async token => await Task.Delay(Timeout.InfiniteTimeSpan, token),
            defaultApiTimeoutMs: 100);
        consumer.StoreOffset(new TopicPartitionOffset("topic-a", 0, 10));

        KafkaTimeoutException? exception = await Assert.That(async () => await consumer.CommitAsync())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Api);
        await Assert.That(exception.Configured).IsEqualTo(TimeSpan.FromMilliseconds(100));
    }

    [Test]
    public async Task CommitAsync_WhenOperationFailsAfterDeadline_PreservesOriginalException()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            onOffsetCommitAsync: static async token =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    throw new KafkaException(ErrorCode.InvalidCommitOffsetSize, "commit failed");
                }
            },
            defaultApiTimeoutMs: 100);
        consumer.StoreOffset(new TopicPartitionOffset("topic-a", 0, 10));

        KafkaException? exception = await Assert.That(async () => await consumer.CommitAsync())
            .Throws<KafkaException>()
            .WithMessage("commit failed");

        await Assert.That(exception).IsTypeOf<KafkaException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.InvalidCommitOffsetSize);
        await Assert.That(exception.IsRetriable).IsFalse();
    }

    [Test]
    public async Task CommitAsync_AfterNonDirtyPositionReset_DoesNotCommitStaleDirtyOffset()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);
        var partition = new TopicPartition("topic-a", 0);

        consumer.Seek(new TopicPartitionOffset("topic-a", 0, 10));
        SetPosition(consumer, partition, 2, dirty: false);

        await Assert.That(consumer.GetPosition(partition)).IsEqualTo(2);

        await consumer.CommitAsync(CancellationToken.None);

        await Assert.That(requests).IsEmpty();
    }

    [Test]
    public async Task CommitAsync_ExplicitOffsetsEnumeratedAcrossAMembershipChange_AreNotSent()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);
        var coordinator = (ConsumerCoordinator)typeof(KafkaConsumer<string, string>)
            .GetField("_coordinator", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;

        // The membership changes (a fence, rejoin and assignment sync) while the application's
        // offsets are being enumerated, after the commit started.
        GroupException? exception = await Assert.That(async () => await consumer.CommitAsync(
                OffsetsTakenAcrossAMembershipChange(coordinator),
                CancellationToken.None))
            .Throws<GroupException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.FencedMemberEpoch);
        await Assert.That(requests).IsEmpty();

        static IEnumerable<TopicPartitionOffset> OffsetsTakenAcrossAMembershipChange(ConsumerCoordinator coordinator)
        {
            yield return new TopicPartitionOffset("topic-a", 0, 42);
            FieldInfo version = typeof(ConsumerCoordinator)
                .GetField("_membershipVersion", BindingFlags.NonPublic | BindingFlags.Instance)!;
            // A completed membership change (a fence and rejoin) moves the even version on by 2.
            version.SetValue(coordinator, (int)version.GetValue(coordinator)! + 2);
            yield return new TopicPartitionOffset("topic-a", 1, 43);
        }
    }

    [Test]
    public async Task AssignmentSync_WaitsForOnPartitionsAssigned_SoItsSeekIsWhereFetchingStarts()
    {
        var topicId = Guid.Parse("00000000-0000-0000-0000-00000000000a");
        var p0 = new TopicPartition("topic-a", 0);
        var p1 = new TopicPartition("topic-a", 1);
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connectionPool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator { Key = "group-a", NodeId = 0, Host = "localhost", Port = 9092, ErrorCode = ErrorCode.None }
                ]
            }));

        // The join assigns p0; the next (steady) heartbeat adds p1.
        int heartbeats = 0;
        connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
            {
                ErrorCode = ErrorCode.None,
                MemberId = "member-1",
                MemberEpoch = 1 + Interlocked.Increment(ref heartbeats),
                HeartbeatIntervalMs = 60_000,
                Assignment = new ConsumerGroupHeartbeatAssignment
                {
                    AssignedTopicPartitions =
                    [
                        new ConsumerGroupHeartbeatTopicPartitions
                        {
                            TopicId = topicId,
                            Partitions = Volatile.Read(ref heartbeats) == 1 ? [0] : [0, 1]
                        }
                    ],
                    PendingTopicPartitions = []
                }
            }));

        // Committed offset 5 everywhere.
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => ValueTask.FromResult(new OffsetFetchResponse
            {
                Topics = callInfo.Arg<OffsetFetchRequest>()!.Topics!
                    .Select(static topic => new OffsetFetchResponseTopic
                    {
                        Name = topic.Name,
                        Partitions = topic.PartitionIndexes!
                            .Select(static index => new OffsetFetchResponsePartition
                            {
                                PartitionIndex = index,
                                CommittedOffset = 5,
                                ErrorCode = ErrorCode.None
                            })
                            .ToList()
                    })
                    .ToList()
            }));

        var metadataManager = new MetadataManager(connectionPool, ["localhost:9092"]);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    Name = "topic-a",
                    TopicId = topicId,
                    ErrorCode = ErrorCode.None,
                    Partitions =
                    [
                        new PartitionMetadata { PartitionIndex = 0, LeaderId = 0, ErrorCode = ErrorCode.None, ReplicaNodes = [0], IsrNodes = [0] },
                        new PartitionMetadata { PartitionIndex = 1, LeaderId = 0, ErrorCode = ErrorCode.None, ReplicaNodes = [0], IsrNodes = [0] }
                    ]
                }
            ]
        });
        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
        metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 0);
        metadataManager.SetApiVersion(ApiKey.OffsetFetch, 7, 7);

        // OnPartitionsAssigned for p1 seeks it to 42, but only once the test lets it.
        var assignedP1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAssignedP1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        KafkaConsumer<string, string>? consumer = null;
        bool syncedBeforeCallbackReturned = false;
        IConsumerAwareRebalanceListener listener = Substitute.For<IConsumerAwareRebalanceListener>();
        listener.OnPartitionsAssignedAsync(
                Arg.Any<IRebalanceConsumer>(),
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => callInfo.Arg<IEnumerable<TopicPartition>>()!.Contains(p1)
                ? SeekAfterReleaseAsync(callInfo.Arg<IRebalanceConsumer>()!)
                : ValueTask.CompletedTask);
        consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "group-a",
                OffsetCommitMode = OffsetCommitMode.Manual,
                ConsumerAwareRebalanceListener = listener
            },
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager);
        await using KafkaConsumer<string, string> consumerLifetime = consumer;
        consumer.Subscribe("topic-a");
        var coordinator = (ConsumerCoordinator)typeof(KafkaConsumer<string, string>)
            .GetField("_coordinator", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
        MethodInfo ensureAssignment = typeof(KafkaConsumer<string, string>)
            .GetMethod("EnsureAssignmentAsync", BindingFlags.NonPublic | BindingFlags.Instance, [typeof(CancellationToken)])!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await (ValueTask)ensureAssignment.Invoke(consumer, [timeout.Token])!;
        await coordinator.StopHeartbeatAsync();

        // The steady heartbeat publishes [p0, p1] and runs OnPartitionsAssigned for p1 on the
        // background callback task, while the prefetch loop synchronizes the assignment.
        MethodInfo sendHeartbeat = typeof(ConsumerCoordinator)
            .GetMethod("SendConsumerGroupHeartbeatAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        int coordinatorId = (int)typeof(ConsumerCoordinator)
            .GetField("_coordinatorId", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(coordinator)!;
        var heartbeat = Task.Run(async () =>
        {
            object pending = sendHeartbeat.Invoke(
                coordinator,
                [coordinatorId, false, true, new System.Runtime.CompilerServices.StrongBox<int>(), CancellationToken.None])!;
            await (Task)pending.GetType().GetMethod("AsTask")!.Invoke(pending, null)!;
            await WaitForHeartbeatCallbacksAsync(coordinator);
        });
        await assignedP1Entered.Task.WaitAsync(timeout.Token);
        var prefetchSync = Task.Run(async () =>
            await (ValueTask)ensureAssignment.Invoke(consumer, [timeout.Token])!);

        // Without the fix the sync completes at once, before the callback has run.
        await Task.WhenAny(prefetchSync, Task.Delay(TimeSpan.FromMilliseconds(500)));
        releaseAssignedP1.SetResult();
        await heartbeat.WaitAsync(timeout.Token);
        await prefetchSync.WaitAsync(timeout.Token);

        // The sync waited for the callback, and fetching for p1 starts at the listener's seek.
        await Assert.That(syncedBeforeCallbackReturned).IsFalse();
        object fetchPositions = typeof(KafkaConsumer<string, string>)
            .GetField("_fetchPositions", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
        long position = (long)fetchPositions.GetType().GetProperty("Item")!.GetValue(fetchPositions, [p1])!;
        await Assert.That(position).IsEqualTo(42);

        async ValueTask SeekAfterReleaseAsync(IRebalanceConsumer rebalanceConsumer)
        {
            assignedP1Entered.TrySetResult();
            await releaseAssignedP1.Task;
            syncedBeforeCallbackReturned = consumer!.Assignment.Contains(p1);
            rebalanceConsumer.Seek(new TopicPartitionOffset("topic-a", 1, 42));
        }
    }

    [Test]
    public async Task AssignmentSync_OffsetFetchFenced_RejoinCallbackSeeksWithoutDeadlock()
    {
        var p0 = new TopicPartition("topic-a", 0);

        // The rejoin's OnPartitionsAssigned seeks p0, which takes the consumer's assignment lock.
        int assignedCalls = 0;
        IConsumerAwareRebalanceListener listener = Substitute.For<IConsumerAwareRebalanceListener>();
        listener.OnPartitionsAssignedAsync(
                Arg.Any<IRebalanceConsumer>(),
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                if (Interlocked.Increment(ref assignedCalls) == 2)
                {
                    callInfo.Arg<IRebalanceConsumer>()!.Seek(new TopicPartitionOffset("topic-a", 0, 42));
                }

                return ValueTask.CompletedTask;
            });
        KafkaConsumer<string, string> consumer = CreateSingleTopicGroupConsumer(listener, fenceFirstOffsetFetch: true);
        MethodInfo ensureAssignment = typeof(KafkaConsumer<string, string>)
            .GetMethod("EnsureAssignmentAsync", BindingFlags.NonPublic | BindingFlags.Instance, [typeof(CancellationToken)])!;

        // Without the fix, the fetch's recovery rejoins while the sync holds the assignment lock,
        // and the callback's seek waits on that lock for good.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var sync = Task.Run(async () => await (ValueTask)ensureAssignment.Invoke(consumer, [timeout.Token])!);
        try
        {
            await sync.WaitAsync(TimeSpan.FromSeconds(10));

            // The loss is reported, and fetching starts at the rejoin callback's seek.
            await Assert.That(Volatile.Read(ref assignedCalls)).IsEqualTo(2);
            await listener.Received(1).OnPartitionsLostAsync(
                Arg.Any<IRebalanceConsumer>(),
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>());
            object fetchPositions = typeof(KafkaConsumer<string, string>)
                .GetField("_fetchPositions", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(consumer)!;
            long position = (long)fetchPositions.GetType().GetProperty("Item")!.GetValue(fetchPositions, [p0])!;
            await Assert.That(position).IsEqualTo(42);
        }
        finally
        {
            // A deadlocked consumer never releases the lock its disposal takes.
            if (sync.IsCompleted)
            {
                await consumer.DisposeAsync();
            }
        }
    }

    [Test]
    public async Task AssignmentSync_SeekFromCallbackDeferredPastFence_IsNotAppliedToRejoinAssignment()
    {
        var p0 = new TopicPartition("topic-a", 0);
        KafkaConsumer<string, string>? consumer = null;
        using var firstSync = new CancellationTokenSource();
        int revocationsTrackedDuringStaleCallback = -1;

        // The first OnPartitionsAssigned is cancelled after the member is fenced, so it stays
        // queued and is delivered again, after the loss was published, when the consumer rejoins.
        // That stale delivery seeks p0. The rejoin assigns p0 again and its callback does not seek.
        int assignedCalls = 0;
        IConsumerAwareRebalanceListener listener = Substitute.For<IConsumerAwareRebalanceListener>();
        listener.OnPartitionsAssignedAsync(
                Arg.Any<IRebalanceConsumer>(),
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                switch (Interlocked.Increment(ref assignedCalls))
                {
                    case 1:
                        object coordinator = typeof(KafkaConsumer<string, string>)
                            .GetField("_coordinator", BindingFlags.NonPublic | BindingFlags.Instance)!
                            .GetValue(consumer)!;
                        typeof(ConsumerCoordinator)
                            .GetMethod("FenceMembership", BindingFlags.NonPublic | BindingFlags.Instance)!
                            .Invoke(coordinator, [true]);
                        firstSync.Cancel();
                        firstSync.Token.ThrowIfCancellationRequested();
                        break;
                    case 2:
                        revocationsTrackedDuringStaleCallback = GetCoordinator(consumer!).RevocationSequenceCountForTest;
                        callInfo.Arg<IRebalanceConsumer>()!.Seek(new TopicPartitionOffset("topic-a", 0, 99));
                        break;
                }

                return ValueTask.CompletedTask;
            });
        consumer = CreateSingleTopicGroupConsumer(listener, fenceFirstOffsetFetch: false);
        await using KafkaConsumer<string, string> _ = consumer;
        MethodInfo ensureAssignment = typeof(KafkaConsumer<string, string>)
            .GetMethod("EnsureAssignmentAsync", BindingFlags.NonPublic | BindingFlags.Instance, [typeof(CancellationToken)])!;

        await Assert.That(async () => await (ValueTask)ensureAssignment.Invoke(consumer, [firstSync.Token])!)
            .Throws<OperationCanceledException>();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await (ValueTask)ensureAssignment.Invoke(consumer, [timeout.Token])!;

        // The deferred callback, the loss and the rejoin's callback are all delivered, and
        // fetching starts at the committed offset: the seek belonged to the ownership the fence
        // ended.
        await Assert.That(Volatile.Read(ref assignedCalls)).IsEqualTo(3);
        // The revocation is remembered while the callback that predates it is queued, and
        // forgotten once nothing queued can reference it, so the history stays bounded.
        await Assert.That(revocationsTrackedDuringStaleCallback).IsEqualTo(1);
        await Assert.That(GetCoordinator(consumer).RevocationSequenceCountForTest).IsEqualTo(0);
        await listener.Received(1).OnPartitionsLostAsync(
            Arg.Any<IRebalanceConsumer>(),
            Arg.Any<IEnumerable<TopicPartition>>(),
            Arg.Any<CancellationToken>());
        object fetchPositions = typeof(KafkaConsumer<string, string>)
            .GetField("_fetchPositions", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
        long position = (long)fetchPositions.GetType().GetProperty("Item")!.GetValue(fetchPositions, [p0])!;
        await Assert.That(position).IsEqualTo(5);
    }

    [Test]
    [NotInParallel("RevokedPartitionCleanupSeam")]
    public async Task AssignmentSync_ReassignedSeekRevokedDuringCleanup_IsNotRestored()
    {
        var p0 = new TopicPartition("topic-a", 0);

        // The fenced committed-offset fetch makes the member rejoin, and the rejoin's
        // OnPartitionsAssigned seeks p0 again, so the next pass sees p0 revoked and reassigned
        // with a pending seek.
        int assignedCalls = 0;
        IConsumerAwareRebalanceListener listener = Substitute.For<IConsumerAwareRebalanceListener>();
        listener.OnPartitionsAssignedAsync(
                Arg.Any<IRebalanceConsumer>(),
                Arg.Any<IEnumerable<TopicPartition>>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                if (Interlocked.Increment(ref assignedCalls) == 2)
                {
                    callInfo.Arg<IRebalanceConsumer>()!.Seek(new TopicPartitionOffset("topic-a", 0, 42));
                }

                return ValueTask.CompletedTask;
            });
        KafkaConsumer<string, string> consumer = CreateSingleTopicGroupConsumer(listener, fenceFirstOffsetFetch: true);
        await using KafkaConsumer<string, string> _ = consumer;
        MethodInfo ensureAssignment = typeof(KafkaConsumer<string, string>)
            .GetMethod("EnsureAssignmentAsync", BindingFlags.NonPublic | BindingFlags.Instance, [typeof(CancellationToken)])!;
        MethodInfo notifyRevoking = typeof(ConsumerCoordinator)
            .GetMethod("NotifyRevoking", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // While that pass cleans up the revoked partition, a heartbeat publishes another
        // revocation of p0, whose hook drops the pending seek: that ownership has ended too.
        var pendingSeeks = (System.Collections.ICollection)typeof(KafkaConsumer<string, string>)
            .GetField("_pendingRebalanceSeeks", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
        int revoked = 0;
        Action<object> revokeDuringCleanup = instance =>
        {
            if (ReferenceEquals(instance, consumer)
                && pendingSeeks.Count != 0
                && Interlocked.Exchange(ref revoked, 1) == 0)
            {
                notifyRevoking.Invoke(GetCoordinator(consumer), [new List<TopicPartition> { p0 }]);
            }
        };
        KafkaConsumer<string, string>.BeforeRevokedPartitionStateCleanupForTest += revokeDuringCleanup;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await (ValueTask)ensureAssignment.Invoke(consumer, [timeout.Token])!;
        }
        finally
        {
            KafkaConsumer<string, string>.BeforeRevokedPartitionStateCleanupForTest -= revokeDuringCleanup;
        }

        // The cleanup must not put the dropped seek back: fetching starts at the committed offset.
        await Assert.That(Volatile.Read(ref revoked)).IsEqualTo(1);
        object fetchPositions = typeof(KafkaConsumer<string, string>)
            .GetField("_fetchPositions", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
        long position = (long)fetchPositions.GetType().GetProperty("Item")!.GetValue(fetchPositions, [p0])!;
        await Assert.That(position).IsEqualTo(5);
    }

    private static ConsumerCoordinator GetCoordinator(KafkaConsumer<string, string> consumer)
    {
        return (ConsumerCoordinator)typeof(KafkaConsumer<string, string>)
            .GetField("_coordinator", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
    }

    private static KafkaConsumer<string, string> CreateSingleTopicGroupConsumer(
        IConsumerAwareRebalanceListener listener,
        bool fenceFirstOffsetFetch)
    {
        var topicId = Guid.Parse("00000000-0000-0000-0000-00000000000b");
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connectionPool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator { Key = "group-a", NodeId = 0, Host = "localhost", Port = 9092, ErrorCode = ErrorCode.None }
                ]
            }));

        // Every join assigns p0.
        int heartbeats = 0;
        connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
            {
                ErrorCode = ErrorCode.None,
                MemberId = "member-1",
                MemberEpoch = 1 + Interlocked.Increment(ref heartbeats),
                HeartbeatIntervalMs = 60_000,
                Assignment = new ConsumerGroupHeartbeatAssignment
                {
                    AssignedTopicPartitions =
                    [
                        new ConsumerGroupHeartbeatTopicPartitions { TopicId = topicId, Partitions = [0] }
                    ],
                    PendingTopicPartitions = []
                }
            }));

        // With fenceFirstOffsetFetch, the first committed-offset fetch finds the member unknown,
        // which fences it; every other fetch returns committed offset 5.
        int offsetFetches = 0;
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                OffsetFetchRequestGroup group = callInfo.Arg<OffsetFetchRequest>()!.Groups![0];
                bool fenced = Interlocked.Increment(ref offsetFetches) == 1 && fenceFirstOffsetFetch;
                return ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = group.GroupId,
                            ErrorCode = fenced ? ErrorCode.UnknownMemberId : ErrorCode.None,
                            Topics = fenced
                                ? []
                                : group.Topics!
                                    .Select(static topic => new OffsetFetchResponseTopic
                                    {
                                        Name = topic.Name,
                                        Partitions = topic.PartitionIndexes!
                                            .Select(static index => new OffsetFetchResponsePartition
                                            {
                                                PartitionIndex = index,
                                                CommittedOffset = 5,
                                                ErrorCode = ErrorCode.None
                                            })
                                            .ToList()
                                    })
                                    .ToList()
                        }
                    ]
                });
            });

        var metadataManager = new MetadataManager(connectionPool, ["localhost:9092"]);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    Name = "topic-a",
                    TopicId = topicId,
                    ErrorCode = ErrorCode.None,
                    Partitions =
                    [
                        new PartitionMetadata { PartitionIndex = 0, LeaderId = 0, ErrorCode = ErrorCode.None, ReplicaNodes = [0], IsrNodes = [0] }
                    ]
                }
            ]
        });
        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
        metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 0);
        metadataManager.SetApiVersion(ApiKey.OffsetFetch, 9, 9);

        var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "group-a",
                OffsetCommitMode = OffsetCommitMode.Manual,
                ConsumerAwareRebalanceListener = listener
            },
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager);
        consumer.Subscribe("topic-a");
        return consumer;
    }

    [Test]
    public async Task CloseAsync_FencedMember_IsNotRejoinedByAnAssignmentSyncDuringOrAfterClose()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connectionPool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator { Key = "group-a", NodeId = 0, Host = "localhost", Port = 9092, ErrorCode = ErrorCode.None }
                ]
            }));
        int joins = 0;
        connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref joins);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = 1,
                    HeartbeatIntervalMs = 60_000
                });
            });
        var metadataManager = new MetadataManager(connectionPool, ["localhost:9092"]);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 }],
            Topics = []
        });
        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
        metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 0);
        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "group-a",
                OffsetCommitMode = OffsetCommitMode.Manual
            },
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager);
        consumer.Subscribe("topic-a");

        // The heartbeat fenced the member; the consumer then closes without leaving.
        var coordinator = (ConsumerCoordinator)typeof(KafkaConsumer<string, string>)
            .GetField("_coordinator", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
        typeof(ConsumerCoordinator)
            .GetMethod("FenceMembership", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(coordinator, [false]);
        await consumer.CloseAsync(
            new ConsumerCloseOptions { GroupMembershipOperation = ConsumerGroupMembershipOperation.RemainInGroup },
            CancellationToken.None);

        // An assignment sync that runs once close has begun, as a prefetch iteration still in
        // flight would, cannot rejoin the group or start a heartbeat.
        MethodInfo ensureAssignment = typeof(KafkaConsumer<string, string>)
            .GetMethod("EnsureAssignmentAsync", BindingFlags.NonPublic | BindingFlags.Instance, [typeof(CancellationToken)])!;
        try
        {
            await (ValueTask)ensureAssignment.Invoke(consumer, [CancellationToken.None])!;
        }
        catch (ObjectDisposedException)
        {
        }

        await Assert.That(Volatile.Read(ref joins)).IsEqualTo(0);
        await Assert.That(coordinator.State).IsNotEqualTo(CoordinatorState.Stable);
        object? heartbeatTask = typeof(ConsumerCoordinator)
            .GetField("_heartbeatTask", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(coordinator);
        await Assert.That(heartbeatTask).IsNull();
    }

    [Test]
    public async Task CommitAsync_ExplicitLeaderEpoch_SendsCommittedLeaderEpoch()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);

        await consumer.CommitAsync(
            [new TopicPartitionOffset("topic-a", 0, 42, leaderEpoch: 7)],
            CancellationToken.None);

        OffsetCommitRequestPartition partition = requests.Single().Topics.Single().Partitions.Single();
        await Assert.That(partition.CommittedLeaderEpoch).IsEqualTo(7);
    }

    [Test]
    public async Task StoreOffset_AutoCommit_CommitsNextOffset()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false);

        consumer.StoreOffset(CreateConsumeResult(offset: 41, leaderEpoch: 7));

        await CommitStoredOffsetsAsync(consumer);

        await Assert.That(GetCommittedOffsets(requests.Single())).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 42, leaderEpoch: 7)
        ]);
    }

    [Test]
    public async Task StoreOffsets_EmptyBatch_DoesNotStageOffsets()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);

        consumer.StoreOffsets(ReadOnlySpan<TopicPartitionOffset>.Empty);

        await CommitStoredOffsetsAsync(consumer);

        await Assert.That(requests).IsEmpty();
    }

    [Test]
    public async Task StoreOffsets_Array_StagesOneAndManyPartitions()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);
        TopicPartitionOffset[] singleOffset =
        [
            new("topic-a", 0, 10, leaderEpoch: 3)
        ];
        TopicPartitionOffset[] offsets =
        [
            new("topic-a", 1, 20, leaderEpoch: 4),
            new("topic-b", 0, 30)
        ];

        consumer.StoreOffsets(singleOffset);
        await CommitStoredOffsetsAsync(consumer);
        consumer.StoreOffsets(offsets);
        await CommitStoredOffsetsAsync(consumer);

        await Assert.That(requests).Count().IsEqualTo(2);
        await Assert.That(GetCommittedOffsets(requests[0])).IsEquivalentTo(singleOffset);
        await Assert.That(GetCommittedOffsets(requests[1])).IsEquivalentTo(offsets);
    }

    [Test]
    public async Task StoreOffsets_DuplicatePartition_LastEntryWinsAndNegativeEpochClearsPriorEpoch()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);
        consumer.StoreOffset(new TopicPartitionOffset("topic-a", 0, 5, leaderEpoch: 2));
        consumer.StoreOffsets(
        [
            new TopicPartitionOffset("topic-a", 0, 9, leaderEpoch: 7)
        ]);

        await CommitStoredOffsetsAsync(consumer);

        await Assert.That(GetCommittedOffsets(requests[0])).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 9, leaderEpoch: 7)
        ]);

        TopicPartitionOffset[] offsets =
        [
            new TopicPartitionOffset("topic-a", 0, 10, leaderEpoch: 8),
            new TopicPartitionOffset("topic-a", 0, 11)
        ];

        consumer.StoreOffsets(offsets);

        await CommitStoredOffsetsAsync(consumer);

        await Assert.That(GetCommittedOffsets(requests[1])).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 11)
        ]);
    }

    [Test]
    public async Task StoreOffsets_InvalidEntry_StagesNothing()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);
        TopicPartitionOffset[] offsets =
        [
            new("topic-a", 0, 10),
            new("", 1, 20),
            new("topic-a", 2, 30)
        ];

        await Assert.That(() => consumer.StoreOffsets(offsets))
            .Throws<ArgumentException>();

        await CommitStoredOffsetsAsync(consumer);

        await Assert.That(requests).IsEmpty();
    }

    [Test]
    public async Task StoreOffsets_NullCollection_ThrowsWithoutStaging()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);

        await Assert.That(() => consumer.StoreOffsets((TopicPartitionOffset[])null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => consumer.StoreOffsets((IReadOnlyList<TopicPartitionOffset>)null!))
            .Throws<ArgumentNullException>();

        await CommitStoredOffsetsAsync(consumer);

        await Assert.That(requests).IsEmpty();
    }

    [Test]
    [Arguments(null, 0, 0, typeof(ArgumentException))]
    [Arguments("", 0, 0, typeof(ArgumentException))]
    [Arguments("topic-a", -1, 0, typeof(ArgumentOutOfRangeException))]
    [Arguments("topic-a", 0, -1, typeof(ArgumentOutOfRangeException))]
    public async Task StoreOffset_InvalidValue_ThrowsWithoutStaging(
        string? topic,
        int partition,
        long offset,
        Type exceptionType)
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);

        Exception exception = Assert.Throws(
            exceptionType,
            () => consumer.StoreOffset(new TopicPartitionOffset(topic!, partition, offset)));

        await Assert.That(exception).IsNotNull();
        await CommitStoredOffsetsAsync(consumer);
        await Assert.That(requests).IsEmpty();
    }

    [Test]
    public async Task StoreOffsets_ArrayListAndSpan_StageIdenticalOffsets()
    {
        TopicPartitionOffset[] offsets =
        [
            new("topic-a", 0, 10, leaderEpoch: 3),
            new("topic-a", 1, 20, leaderEpoch: 4)
        ];
        var requests = new List<OffsetCommitRequest>();

        await using (KafkaConsumer<string, string> arrayConsumer = CreateConsumer(requests, ErrorCode.None))
        {
            arrayConsumer.StoreOffsets(offsets);
            await CommitStoredOffsetsAsync(arrayConsumer);
        }

        await using (KafkaConsumer<string, string> listConsumer = CreateConsumer(requests, ErrorCode.None))
        {
            IReadOnlyList<TopicPartitionOffset> list = offsets.ToList();
            listConsumer.StoreOffsets(list);
            await CommitStoredOffsetsAsync(listConsumer);
        }

        await using (KafkaConsumer<string, string> spanConsumer = CreateConsumer(requests, ErrorCode.None))
        {
            ReadOnlySpan<TopicPartitionOffset> span = offsets;
            spanConsumer.StoreOffsets(span);
            await CommitStoredOffsetsAsync(spanConsumer);
        }

        await Assert.That(requests).Count().IsEqualTo(3);
        foreach (OffsetCommitRequest request in requests)
        {
            await Assert.That(GetCommittedOffsets(request)).IsEquivalentTo(offsets);
        }
    }

    [Test]
    public async Task StoreOffsets_StructBackedList_StagesOffsetsWithoutInterfaceConversion()
    {
        TopicPartitionOffset[] expected =
        [
            new("topic-a", 0, 10, leaderEpoch: 3),
            new("topic-a", 1, 20, leaderEpoch: 4)
        ];
        var offsets = new StructOffsetList(expected);
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);

        consumer.StoreOffsets(offsets);
        await CommitStoredOffsetsAsync(consumer);

        await Assert.That(GetCommittedOffsets(requests.Single())).IsEquivalentTo(expected);
    }

    [Test]
    public async Task StoreOffsets_ConcurrentCalls_DoNotCorruptStoredState()
    {
        const int PartitionCount = 64;
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);

        Parallel.For(0, PartitionCount, partition =>
        {
            TopicPartitionOffset[] offsets = [new("topic-a", partition, partition + 1)];
            consumer.StoreOffsets(offsets);
        });

        await CommitStoredOffsetsAsync(consumer);

        TopicPartitionOffset[] committed = GetCommittedOffsets(requests.Single());
        await Assert.That(committed).Count().IsEqualTo(PartitionCount);
        for (int partition = 0; partition < PartitionCount; partition++)
        {
            await Assert.That(committed).Contains(
                new TopicPartitionOffset("topic-a", partition, partition + 1));
        }
    }

    [Test]
    public async Task StoreOffsets_ParameterlessCommit_CommitsStagedBatch()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Manual,
            enableAutoOffsetStore: false);
        TopicPartitionOffset[] offsets =
        [
            new("topic-a", 0, 10),
            new("topic-a", 1, 20)
        ];

        consumer.StoreOffsets(offsets);
        await consumer.CommitAsync(CancellationToken.None);

        await Assert.That(GetCommittedOffsets(requests.Single())).IsEquivalentTo(offsets);
    }

    [Test]
    public async Task StoreOffsets_AutoCommitCycle_CommitsStagedBatch()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false);
        TopicPartitionOffset[] offsets =
        [
            new("topic-a", 0, 10),
            new("topic-a", 1, 20)
        ];
        SetCoordinatorState(consumer, CoordinatorState.Stable);

        consumer.StoreOffsets(offsets);
        await RunAutoCommitCycleAsync(consumer);

        await Assert.That(GetCommittedOffsets(requests.Single())).IsEquivalentTo(offsets);
    }

    [Test]
    public async Task CloseAsync_UnknownCoordinator_RediscoversAndCommitsPendingOffset()
    {
        var requests = new List<OffsetCommitRequest>();
        KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false);

        try
        {
            consumer.StoreOffset(CreateConsumeResult(offset: 41, leaderEpoch: 7));

            await consumer.CloseAsync(CancellationToken.None);

            await Assert.That(GetCommittedOffsets(requests.Single())).IsEquivalentTo(
            [
                new TopicPartitionOffset("topic-a", 0, 42, leaderEpoch: 7)
            ]);
        }
        finally
        {
            await consumer.DisposeAsync();
        }
    }

    [Test]
    public async Task AutoCommitCycle_WhenCommitFails_RetriesOnce()
    {
        var requests = new List<OffsetCommitRequest>();
        var responseErrors = new Queue<ErrorCode>([ErrorCode.InvalidCommitOffsetSize, ErrorCode.None]);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            responseErrors,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false);
        consumer.StoreOffset(CreateConsumeResult(offset: 41, leaderEpoch: 7));
        SetCoordinatorState(consumer, CoordinatorState.Stable);

        await RunAutoCommitCycleAsync(consumer);

        await Assert.That(requests).Count().IsEqualTo(2);
        await Assert.That(requests.SelectMany(GetCommittedOffsets).ToArray()).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 42, leaderEpoch: 7),
            new TopicPartitionOffset("topic-a", 0, 42, leaderEpoch: 7)
        ]);
    }

    [Test]
    public async Task AutoCommitCycle_WhenBothAttemptsFail_NextCycleRetries()
    {
        var requests = new List<OffsetCommitRequest>();
        var responseErrors = new Queue<ErrorCode>(
            [ErrorCode.InvalidCommitOffsetSize, ErrorCode.InvalidCommitOffsetSize, ErrorCode.None]);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            responseErrors,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false);
        consumer.StoreOffset(CreateConsumeResult(offset: 41, leaderEpoch: 7));
        SetCoordinatorState(consumer, CoordinatorState.Stable);

        await RunAutoCommitCycleAsync(consumer);
        await RunAutoCommitCycleAsync(consumer);

        await Assert.That(requests).Count().IsEqualTo(3);
        await Assert.That(GetCommittedOffsets(requests[^1])).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 42, leaderEpoch: 7)
        ]);
    }

    [Test]
    [Arguments(CoordinatorState.Unjoined)]
    [Arguments(CoordinatorState.Joining)]
    public async Task AutoCommitCycle_SubscribedAndNotStable_SkipsCommitUntilStable(CoordinatorState state)
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false);
        consumer.Subscribe("topic-a");
        PublishInitializedAssignment(consumer, s_ownedP0);
        consumer.StoreOffset(new TopicPartitionOffset("topic-a", 0, 42));
        SetCoordinatorState(consumer, state);

        await RunAutoCommitCycleAsync(consumer);

        await Assert.That(requests).IsEmpty();

        // The offset was committable: only the state held it back.
        SetCoordinatorState(consumer, CoordinatorState.Stable);
        await RunAutoCommitCycleAsync(consumer);

        await Assert.That(GetCommittedOffsets(requests.Single())).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 42)
        ]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AutoCommitCycle_ManuallyAssigned_CommitsWithoutJoining(bool incremental)
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false);
        if (incremental)
        {
            consumer.IncrementalAssign([new TopicPartitionOffset("topic-a", 0, 0)]);
        }
        else
        {
            consumer.Assign(s_ownedP0);
        }

        consumer.StoreOffset(new TopicPartitionOffset("topic-a", 0, 42));

        await RunAutoCommitCycleAsync(consumer);
        await RunAutoCommitCycleAsync(consumer);

        await Assert.That(GetCoordinator(consumer).State).IsEqualTo(CoordinatorState.Unjoined);
        await Assert.That(GetCommittedOffsets(requests.Single())).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 42)
        ]);
    }

    [Test]
    public async Task AutoCommitCycle_ManuallyAssignedAndGroupHasMembers_KeepsOffsetForNextCycle()
    {
        var requests = new List<OffsetCommitRequest>();
        var responseErrors = new Queue<ErrorCode>(
            [ErrorCode.UnknownMemberId, ErrorCode.UnknownMemberId, ErrorCode.None]);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            responseErrors,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false);
        consumer.Assign(s_ownedP0);
        consumer.StoreOffset(new TopicPartitionOffset("topic-a", 0, 42));

        await RunAutoCommitCycleAsync(consumer);

        await Assert.That(requests).Count().IsEqualTo(2);
        await Assert.That(consumer.Assignment.Contains(s_ownedP0)).IsTrue();

        await RunAutoCommitCycleAsync(consumer);

        await Assert.That(requests).Count().IsEqualTo(3);
        await Assert.That(GetCommittedOffsets(requests[^1])).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 42)
        ]);
    }

    [Test]
    public async Task AutoCommitCycle_WhenCommitIsCancelled_PropagatesWithoutRetry()
    {
        var requests = new List<OffsetCommitRequest>();
        using var cancellation = new CancellationTokenSource();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false,
            onOffsetCommit: token =>
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            });
        consumer.StoreOffset(CreateConsumeResult(offset: 41, leaderEpoch: 7));
        SetCoordinatorState(consumer, CoordinatorState.Stable);

        await Assert.That(async () => await RunAutoCommitCycleAsync(consumer, cancellation.Token))
            .ThrowsExactly<OperationCanceledException>();

        await Assert.That(requests).Count().IsEqualTo(1);
    }

    [Test]
    public async Task CloseAsync_WhenCommitFailsTwice_RetriesThirdTime()
    {
        var requests = new List<OffsetCommitRequest>();
        var responseErrors = new Queue<ErrorCode>(
            [ErrorCode.InvalidCommitOffsetSize, ErrorCode.InvalidCommitOffsetSize, ErrorCode.None]);
        KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            responseErrors,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false);

        try
        {
            consumer.StoreOffset(CreateConsumeResult(offset: 41, leaderEpoch: 7));

            await consumer.CloseAsync(CancellationToken.None);

            await Assert.That(requests).Count().IsEqualTo(3);
            await Assert.That(GetCommittedOffsets(requests[^1])).IsEquivalentTo(
            [
                new TopicPartitionOffset("topic-a", 0, 42, leaderEpoch: 7)
            ]);
        }
        finally
        {
            await consumer.DisposeAsync();
        }
    }

    [Test]
    public async Task AutoCommit_WhenAutoOffsetStoreDisabled_DoesNotCommitConsumedPosition()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false);

        RecordConsumedPosition(consumer, new TopicPartition("topic-a", 0), 10, leaderEpoch: 3);

        await CommitStoredOffsetsAsync(consumer);

        await Assert.That(requests).IsEmpty();
    }

    [Test]
    public async Task AutoCommit_WhenAutoOffsetStoreEnabled_CommitsConsumedPosition()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: true);

        RecordConsumedPosition(consumer, new TopicPartition("topic-a", 0), 10, leaderEpoch: 3);

        await CommitStoredOffsetsAsync(consumer);

        await Assert.That(GetCommittedOffsets(requests.Single())).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 10, leaderEpoch: 3)
        ]);
    }

    [Test]
    public async Task Revoke_AutoCommit_CommitsOnlyRevokedDirtyOffsets()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false);
        var revoked = new TopicPartition("topic-a", 0);
        var retained = new TopicPartition("topic-a", 1);
        consumer.StoreOffset(new TopicPartitionOffset(revoked.Topic, revoked.Partition, 10));
        consumer.StoreOffset(new TopicPartitionOffset(retained.Topic, retained.Partition, 20));

        await CommitRevokedOffsetsAsync(consumer, [revoked]);
        await CommitStoredOffsetsAsync(consumer);

        await Assert.That(requests).Count().IsEqualTo(2);
        await Assert.That(GetCommittedOffsets(requests[0])).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 10)
        ]);
        await Assert.That(GetCommittedOffsets(requests[1])).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 1, 20)
        ]);
    }

    [Test]
    public async Task Revoke_ManualCommit_DoesNotCommitStoredOffsets()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Manual,
            enableAutoOffsetStore: false);
        var revoked = new TopicPartition("topic-a", 0);
        consumer.StoreOffset(new TopicPartitionOffset(revoked.Topic, revoked.Partition, 10));

        await CommitRevokedOffsetsAsync(consumer, [revoked]);

        await Assert.That(requests).IsEmpty();
    }

    [Test]
    public async Task Revoke_WhenCommitFails_PreservesOffsetAndContinues()
    {
        var requests = new List<OffsetCommitRequest>();
        var responseErrors = new Queue<ErrorCode>([ErrorCode.InvalidCommitOffsetSize, ErrorCode.None]);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            responseErrors,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false);
        var revoked = new TopicPartition("topic-a", 0);
        consumer.StoreOffset(new TopicPartitionOffset(revoked.Topic, revoked.Partition, 10));

        await CommitRevokedOffsetsAsync(consumer, [revoked]);
        await CommitStoredOffsetsAsync(consumer);

        await Assert.That(requests).Count().IsEqualTo(2);
        await Assert.That(GetCommittedOffsets(requests[1])).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 10)
        ]);
    }

    [Test]
    public async Task Revoke_WhenCommitExceedsRebalanceTimeout_Continues()
    {
        var requests = new List<OffsetCommitRequest>();
        int commitAttempt = 0;
        var commitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Auto,
            enableAutoOffsetStore: false,
            onOffsetCommitAsync: async token =>
            {
                if (Interlocked.Increment(ref commitAttempt) != 1)
                {
                    return;
                }

                commitStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
        var revoked = new TopicPartition("topic-a", 0);
        consumer.StoreOffset(new TopicPartitionOffset(revoked.Topic, revoked.Partition, 10));
        using var rebalanceTimeout = new CancellationTokenSource();

        Task commit = CommitRevokedOffsetsWithTimeoutAsync(consumer, [revoked], rebalanceTimeout.Token);
        await commitStarted.Task;
        await rebalanceTimeout.CancelAsync();
        await commit;

        await Assert.That(requests).Count().IsEqualTo(1);
    }

    [Test]
    public async Task CommitAsync_WhenAutoOffsetStoreDisabled_CommitsOnlyStoredOffset()
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Manual,
            enableAutoOffsetStore: false);
        var partition = new TopicPartition("topic-a", 0);

        RecordConsumedPosition(consumer, partition, 10, leaderEpoch: 3);

        await consumer.CommitAsync(CancellationToken.None);

        await Assert.That(requests).IsEmpty();

        consumer.StoreOffset(new TopicPartitionOffset("topic-a", 0, 10, leaderEpoch: 3));

        await consumer.CommitAsync(CancellationToken.None);

        await Assert.That(GetCommittedOffsets(requests.Single())).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 10, leaderEpoch: 3)
        ]);
    }

    [Test]
    [Arguments("Seek")]
    [Arguments("SeekToBeginning")]
    [Arguments("SeekToEnd")]
    public async Task CommitAsync_WhenAutoOffsetStoreDisabled_DoesNotCommitSeekedPositionUntilStored(string seekOperation)
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            requests,
            ErrorCode.None,
            OffsetCommitMode.Manual,
            enableAutoOffsetStore: false);
        var partition = new TopicPartition("topic-a", 0);

        ApplySeek(consumer, seekOperation, partition);

        await consumer.CommitAsync(CancellationToken.None);

        await Assert.That(requests).IsEmpty();

        consumer.StoreOffset(new TopicPartitionOffset("topic-a", 0, 10, leaderEpoch: 3));

        await consumer.CommitAsync(CancellationToken.None);

        await Assert.That(GetCommittedOffsets(requests.Single())).IsEquivalentTo(
        [
            new TopicPartitionOffset("topic-a", 0, 10, leaderEpoch: 3)
        ]);
    }

    [Test]
    [Arguments("SeekToBeginning")]
    [Arguments("SeekToEnd")]
    public async Task CommitAsync_AfterSeekToBeginningOrEndBeforeFetch_CommitsNoSentinelOffset(string seekOperation)
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);
        var partition = new TopicPartition("topic-a", 0);

        // The seek replaces this stored offset with a sentinel the next fetch resolves. Neither the
        // sentinel nor the replaced offset may be committed: a negative committed offset reads as
        // "no committed offset", so a restart would apply AutoOffsetReset.
        consumer.Seek(new TopicPartitionOffset(partition.Topic, partition.Partition, 10));
        ApplySeek(consumer, seekOperation, partition);

        await consumer.CommitAsync(CancellationToken.None);

        await Assert.That(requests).IsEmpty();
    }

    [Test]
    [Arguments("SeekToBeginning")]
    [Arguments("SeekToEnd")]
    public async Task GetPosition_AfterSeekToBeginningOrEndBeforeFetch_ReturnsNullInsteadOfSentinel(string seekOperation)
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);
        var partition = new TopicPartition("topic-a", 0);

        consumer.Seek(new TopicPartitionOffset(partition.Topic, partition.Partition, 10));
        ApplySeek(consumer, seekOperation, partition);

        // The sentinel stays internal until the next fetch resolves it; an application that
        // checkpoints GetPosition must not be handed -1 or -2 to commit.
        await Assert.That(consumer.GetRawPosition(partition)).IsEqualTo(
            seekOperation == "SeekToEnd" ? TopicPartitionTimestamp.Latest : TopicPartitionTimestamp.Earliest);
        await Assert.That(consumer.GetPosition(partition)).IsNull();
    }

    [Test]
    [Arguments("topic-a", 0, -1L)]
    [Arguments("topic-a", 0, -2L)]
    [Arguments("topic-a", -1, 5L)]
    [Arguments("", 0, 5L)]
    public async Task CommitAsync_ExplicitOffsets_RejectsInvalidEntryBeforeSendingAny(
        string topic,
        int partition,
        long offset)
    {
        var requests = new List<OffsetCommitRequest>();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(requests, ErrorCode.None);

        await Assert.ThrowsAsync<ArgumentException>(() => consumer.CommitAsync(
            [new TopicPartitionOffset("topic-a", 1, 3), new TopicPartitionOffset(topic, partition, offset)],
            CancellationToken.None).AsTask());

        await Assert.That(requests).IsEmpty();
    }

    private static KafkaConsumer<string, string> CreateConsumer(
        List<OffsetCommitRequest> requests,
        ErrorCode responseError,
        OffsetCommitMode offsetCommitMode = OffsetCommitMode.Manual,
        bool enableAutoOffsetStore = true,
        Action<CancellationToken>? onOffsetCommit = null,
        int rebalanceTimeoutMs = 60_000,
        Func<CancellationToken, ValueTask>? onOffsetCommitAsync = null,
        int defaultApiTimeoutMs = 60_000,
        string? groupId = "group-a",
        Func<OffsetCommitRequest, ErrorCode>? respond = null,
        IOffsetCommitObserver? commitObserver = null)
    {
        return CreateConsumer(
            requests,
            new Queue<ErrorCode>([responseError]),
            offsetCommitMode,
            enableAutoOffsetStore,
            onOffsetCommit,
            rebalanceTimeoutMs,
            onOffsetCommitAsync,
            defaultApiTimeoutMs,
            groupId,
            respond,
            commitObserver);
    }

    private static KafkaConsumer<string, string> CreateConsumer(
        List<OffsetCommitRequest> requests,
        Queue<ErrorCode> responseErrors,
        OffsetCommitMode offsetCommitMode = OffsetCommitMode.Manual,
        bool enableAutoOffsetStore = true,
        Action<CancellationToken>? onOffsetCommit = null,
        int rebalanceTimeoutMs = 60_000,
        Func<CancellationToken, ValueTask>? onOffsetCommitAsync = null,
        int defaultApiTimeoutMs = 60_000,
        string? groupId = "group-a",
        Func<OffsetCommitRequest, ErrorCode>? respond = null,
        IOffsetCommitObserver? commitObserver = null)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();

        connectionPool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));

        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator
                    {
                        Key = "group-a",
                        NodeId = 0,
                        Host = "localhost",
                        Port = 9092,
                        ErrorCode = ErrorCode.None
                    }
                ]
            }));

        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                OffsetCommitRequest request = call.Arg<OffsetCommitRequest>()!;
                requests.Add(CloneRequest(request));
                CancellationToken token = call.Arg<CancellationToken>();
                onOffsetCommit?.Invoke(token);

                ErrorCode error = respond?.Invoke(request)
                            ?? (responseErrors.Count == 0 ? ErrorCode.None : responseErrors.Dequeue());
                return onOffsetCommitAsync is null
                    ? ValueTask.FromResult(CreateResponse(request, error))
                    : CompleteOffsetCommitAsync(request, error, onOffsetCommitAsync(token));
            });

        var metadataManager = new MetadataManager(connectionPool, ["localhost:9092"]);
        metadataManager.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 }],
            Topics = []
        });
        metadataManager.SetApiVersion(
            ApiKey.FindCoordinator,
            FindCoordinatorRequest.LowestSupportedVersion,
            FindCoordinatorRequest.HighestSupportedVersion);
        metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            9);

        return new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = groupId,
                OffsetCommitMode = offsetCommitMode,
                EnableAutoOffsetStore = enableAutoOffsetStore,
                RebalanceTimeoutMs = rebalanceTimeoutMs,
                DefaultApiTimeoutMs = defaultApiTimeoutMs,
                CommitObserver = commitObserver
            },
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager);
    }

    private static void SetPosition(
        KafkaConsumer<string, string> consumer,
        TopicPartition partition,
        long position,
        bool dirty)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "SetPosition",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        method.Invoke(consumer, [partition, position, dirty]);
    }

    private static void SetCoordinatorState(
        KafkaConsumer<string, string> consumer,
        CoordinatorState state)
    {
        FieldInfo coordinatorField = typeof(KafkaConsumer<string, string>).GetField(
            "_coordinator",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var coordinator = (ConsumerCoordinator)coordinatorField.GetValue(consumer)!;
        FieldInfo stateField = typeof(ConsumerCoordinator).GetField(
            "_state",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        stateField.SetValue(coordinator, state);
    }

    private static async Task RunAutoCommitCycleAsync(
        KafkaConsumer<string, string> consumer,
        CancellationToken cancellationToken = default)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "TryAutoCommitAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (Task)method.Invoke(consumer, [cancellationToken])!;
    }

    private static void ApplySeek(
        KafkaConsumer<string, string> consumer,
        string seekOperation,
        TopicPartition partition)
    {
        switch (seekOperation)
        {
            case "Seek":
                consumer.Seek(new TopicPartitionOffset(partition.Topic, partition.Partition, 10, leaderEpoch: 3));
                break;
            case "SeekToBeginning":
                consumer.SeekToBeginning(partition);
                break;
            case "SeekToEnd":
                consumer.SeekToEnd(partition);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(seekOperation), seekOperation, null);
        }
    }

    private static void RecordConsumedPosition(
        KafkaConsumer<string, string> consumer,
        TopicPartition partition,
        long position,
        int leaderEpoch)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "ApplyConsumedPosition",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        long ownership = (long)typeof(KafkaConsumer<string, string>)
            .GetMethod("GetCurrentStoreOwnership", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, [partition])!;
        method.Invoke(consumer, [partition, ownership, position, leaderEpoch]);
    }

    private static async Task CommitStoredOffsetsAsync(KafkaConsumer<string, string> consumer)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "CommitStoredOffsetsAsync",
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            types: [typeof(OffsetCommitReason), typeof(CancellationToken)],
            modifiers: null)!;

        object commit = method.Invoke(consumer, [OffsetCommitReason.Periodic, CancellationToken.None])!;
        if (commit is ValueTask valueTask)
        {
            await valueTask.ConfigureAwait(false);
            return;
        }

        if (commit is ValueTask<bool> valueTaskWithResult)
        {
            _ = await valueTaskWithResult.ConfigureAwait(false);
            return;
        }

        throw new InvalidOperationException($"Unexpected CommitStoredOffsetsAsync return type: {commit.GetType()}.");
    }

    private static async Task CommitRevokedOffsetsAsync(
        KafkaConsumer<string, string> consumer,
        IReadOnlyList<TopicPartition> partitions)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "CommitRevokedOffsetsAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (ValueTask)method.Invoke(consumer, [partitions, CancellationToken.None])!;
    }

    private static async Task CommitRevokedOffsetsWithTimeoutAsync(
        KafkaConsumer<string, string> consumer,
        IReadOnlyList<TopicPartition> partitions,
        CancellationToken commitCancellationToken)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "CommitRevokedOffsetsWithTimeoutAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        await (ValueTask)method.Invoke(
            consumer,
            [partitions, CancellationToken.None, commitCancellationToken])!;
    }

    private static ConsumeResult<string, string> CreateConsumeResult(long offset, int leaderEpoch)
    {
        return new ConsumeResult<string, string>(
            topic: "topic-a",
            partition: 0,
            offset: offset,
            keyData: ReadOnlyMemory<byte>.Empty,
            isKeyNull: true,
            valueData: ReadOnlyMemory<byte>.Empty,
            isValueNull: true,
            headers: null,
            timestampMs: 0,
            timestampType: TimestampType.NotAvailable,
            leaderEpoch: leaderEpoch,
            keyDeserializer: null,
            valueDeserializer: null);
    }

    private static OffsetCommitRequest CloneRequest(OffsetCommitRequest request)
    {
        return new OffsetCommitRequest
        {
            GroupId = request.GroupId,
            GenerationIdOrMemberEpoch = request.GenerationIdOrMemberEpoch,
            MemberId = request.MemberId,
            GroupInstanceId = request.GroupInstanceId,
            Topics = request.Topics
                .Select(static topic => new OffsetCommitRequestTopic
                {
                    Name = topic.Name,
                    Partitions = topic.Partitions
                        .Select(static partition => new OffsetCommitRequestPartition
                        {
                            PartitionIndex = partition.PartitionIndex,
                            CommittedOffset = partition.CommittedOffset,
                            CommittedLeaderEpoch = partition.CommittedLeaderEpoch
                        })
                        .ToArray()
                })
                .ToArray()
        };
    }

    private static OffsetCommitResponse CreateResponse(OffsetCommitRequest request, ErrorCode error)
    {
        return new OffsetCommitResponse
        {
            Topics = request.Topics
                .Select(topic => new OffsetCommitResponseTopic
                {
                    Name = topic.Name,
                    Partitions = topic.Partitions
                        .Select(partition => new OffsetCommitResponsePartition
                        {
                            PartitionIndex = partition.PartitionIndex,
                            ErrorCode = error
                        })
                        .ToArray()
                })
                .ToArray()
        };
    }

    private static async ValueTask<OffsetCommitResponse> CompleteOffsetCommitAsync(
        OffsetCommitRequest request,
        ErrorCode error,
        ValueTask beforeCommit)
    {
        await beforeCommit;
        return CreateResponse(request, error);
    }

    private static TopicPartitionOffset[] GetCommittedOffsets(OffsetCommitRequest request)
    {
        return request.Topics
            .SelectMany(static topic => topic.Partitions.Select(partition =>
                new TopicPartitionOffset(
                    topic.Name,
                    partition.PartitionIndex,
                    partition.CommittedOffset,
                    partition.CommittedLeaderEpoch)))
            .OrderBy(static offset => offset.Topic, StringComparer.Ordinal)
            .ThenBy(static offset => offset.Partition)
            .ThenBy(static offset => offset.Offset)
            .ToArray();
    }

    private readonly struct StructOffsetList(TopicPartitionOffset[] offsets) : IReadOnlyList<TopicPartitionOffset>
    {
        public int Count => offsets.Length;

        public TopicPartitionOffset this[int index]
        {
            get
            {
                return offsets[index];
            }
        }

        public IEnumerator<TopicPartitionOffset> GetEnumerator()
        {
            return ((IEnumerable<TopicPartitionOffset>)offsets).GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return offsets.GetEnumerator();
        }
    }

    /// <summary>Delivers the callbacks a heartbeat queued, as the owner's next read does.</summary>
    private static Task WaitForHeartbeatCallbacksAsync(ConsumerCoordinator coordinator)
    {
        return coordinator.DeliverQueuedCallbacksForTestAsync().AsTask();
    }
}
