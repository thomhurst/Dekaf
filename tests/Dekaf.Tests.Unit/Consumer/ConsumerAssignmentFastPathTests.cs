using System.Collections.Concurrent;
using System.Diagnostics;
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

public sealed partial class ConsumerAssignmentFastPathTests
{
    private static readonly Guid s_testTopicId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly FieldInfo s_pollVersionField = typeof(ConsumerCoordinator).GetField(
        "_pollVersion",
        BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("_pollVersion field not found.");
    private static readonly FieldInfo s_lastPollTimestampField = typeof(ConsumerCoordinator).GetField(
        "_lastPollTimestamp",
        BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("_lastPollTimestamp field not found.");

    [Test]
    [Timeout(120_000)]
    public async Task ConsumeAsync_IdleLoop_RecordsForegroundPollProgress(CancellationToken testTimeout)
    {
        await AssertIdleLoopRecordsPollProgressAsync(
            static (consumer, token) => consumer.ConsumeAsync(token),
            testTimeout);
    }

    [Test]
    [Timeout(120_000)]
    public async Task ConsumeBatchAsync_IdleLoop_RecordsForegroundPollProgress(CancellationToken testTimeout)
    {
        await AssertIdleLoopRecordsPollProgressAsync(
            static (consumer, token) => consumer.ConsumeBatchAsync(token),
            testTimeout);
    }

    [Test]
    [Timeout(120_000)]
    public async Task ConsumeRawBatchAsync_IdleLoop_RecordsForegroundPollProgress(CancellationToken testTimeout)
    {
        await AssertIdleLoopRecordsPollProgressAsync(
            static (consumer, token) => consumer.ConsumeRawBatchAsync(token),
            testTimeout);
    }

    [Test]
    public async Task ConsumeAsync_LargePendingBatch_RefreshesPollProgress()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        SetInitialized(consumer);
        consumer.IncrementalAssign([new TopicPartitionOffset("test-topic", 0, 0)]);
        GetPendingFetches(consumer).Enqueue(CreateFetchWithRecords(recordCount: 33));
        long initialPollVersion = GetPollVersion(consumer);
        int consumed = 0;

        await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync())
        {
            if (++consumed == 33)
            {
                break;
            }
        }

        await Assert.That(GetPollVersion(consumer)).IsGreaterThanOrEqualTo(initialPollVersion + 2);
    }

    private static async Task AssertIdleLoopRecordsPollProgressAsync<T>(
        Func<KafkaConsumer<string, string>, CancellationToken, IAsyncEnumerable<T>> consume,
        CancellationToken testTimeout)
    {
        await using KafkaConsumer<string, string> consumer = CreatePausedGroupConsumer();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(testTimeout);
        await using IAsyncEnumerator<T> enumerator = consume(consumer, cts.Token).GetAsyncEnumerator(testTimeout);
        Task<bool> moveNext = enumerator.MoveNextAsync().AsTask();

        try
        {
            // Poll progress is driven by the consume loop, but its continuation can be delayed
            // by full-suite ThreadPool contention. Wait for the state transition directly, or for
            // the loop to end early; TUnit's test timeout remains the backstop for a stalled loop.
            await TestWait.UntilAsync(
                () => GetPollVersion(consumer) >= 3 || moveNext.IsCompleted,
                testTimeout);
            await Assert.That(GetPollVersion(consumer)).IsGreaterThanOrEqualTo(3);
        }
        finally
        {
            cts.Cancel();
            await IgnoreCancellationAsync(moveNext);
        }
    }

    [Test]
    public async Task EnsureAssignmentAsync_UnchangedManualAssignment_SkipsAssignmentLock()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        consumer.IncrementalAssign([new TopicPartitionOffset("topic-a", 0, 10)]);
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        SemaphoreSlim assignmentLock = GetAssignmentLock(consumer);
        await assignmentLock.WaitAsync(CancellationToken.None);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            await consumer.EnsureAssignmentAsync(cts.Token);
        }
        finally
        {
            assignmentLock.Release();
        }
    }

    [Test]
    public async Task EnsureAssignmentAsync_ChangedManualAssignment_RequiresAssignmentLock()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        consumer.IncrementalAssign([new TopicPartitionOffset("topic-a", 0, 10)]);
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        consumer.IncrementalAssign([new TopicPartitionOffset("topic-a", 1, 20)]);

        SemaphoreSlim assignmentLock = GetAssignmentLock(consumer);
        await assignmentLock.WaitAsync(CancellationToken.None);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            await Assert.That(async () => await consumer.EnsureAssignmentAsync(cts.Token))
                .Throws<OperationCanceledException>();
        }
        finally
        {
            assignmentLock.Release();
        }
    }

    [Test]
    public async Task EnsureAssignmentAsync_UnchangedCoordinatorAssignment_SkipsAssignmentLock()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetch(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        SemaphoreSlim assignmentLock = GetAssignmentLock(consumer);
        await assignmentLock.WaitAsync(CancellationToken.None);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            await consumer.EnsureAssignmentAsync(cts.Token);
        }
        finally
        {
            assignmentLock.Release();
        }
    }

    [Test]
    public async Task StageRebalanceSeek_SyncedAssignment_DiscardsStalePendingFetch()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetch(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        var partition = new TopicPartition("test-topic", 0);
        GetPendingFetches(consumer).Enqueue(
            CreateFetch(partition: 0, baseOffset: 10, value: "stale"));

        consumer.StageRebalanceSeek(new TopicPartitionOffset(partition.Topic, partition.Partition, 42));

        // The read owns the queue, so it discards the stale fetch before it delivers a record.
        InvokePrivate(consumer, "RecoverAndClearFetchBufferForPendingCoordinatorRevocations");

        await Assert.That(GetPendingFetches(consumer)).IsEmpty();
        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(42L);
        await Assert.That(consumer.GetPosition(partition)).IsEqualTo(42L);
    }

    [Test]
    public async Task StageRebalanceSeek_RevokedBeforeSync_DiscardsPendingSeek()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        var partition = new TopicPartition("test-topic", 0);

        consumer.StageRebalanceSeek(new TopicPartitionOffset(partition.Topic, partition.Partition, 42));
        QueueCoordinatorRevokedPartitionsForFetchClear(consumer, [partition]);

        await Assert.That(consumer.GetRebalancePosition(partition)).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StageRebalanceSeek_FromCallbackPredatingUnsubscribe_IsDiscarded(bool stagedBeforeUnsubscribe)
    {
        // An OnPartitionsAssigned callback queued or running when the application unsubscribes (or
        // switches to manual assignment) seeks a partition its notification announced. The
        // membership has ended, so the seek must not survive for a later subscription that is
        // assigned the same partition, whether it was staged before or after the unsubscribe.
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetch(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        // The revocation sequence a callback's notification captures when it is published. The
        // notification announced partition 1, which the consumer has not synchronized yet, so a
        // seek before the unsubscribe stays staged rather than being applied.
        long notificationSequence = GetCoordinatorRevocationSequence(GetCoordinator(consumer));
        var partition = new TopicPartition("test-topic", 1);
        var seek = new TopicPartitionOffset(partition.Topic, partition.Partition, 42);

        if (stagedBeforeUnsubscribe)
        {
            consumer.StageRebalanceSeek(seek, notificationSequence);
            consumer.Unsubscribe();
        }
        else
        {
            consumer.Unsubscribe();
            consumer.StageRebalanceSeek(seek, notificationSequence);
        }

        await Assert.That(consumer.GetRebalancePosition(partition)).IsNull();
    }

    [Test]
    public async Task LeaveCommitSnapshot_VouchesForInDoubtRecordWithoutStagingIt()
    {
        // Unsubscribe while the last yielded record is still being processed: the leave's
        // CommitAsync() snapshot vouches for it, but the shared stored-offset map must not, or an
        // auto-commit already past its stable check would commit past the unprocessed record.
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetch(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool, metadataManager, offsetCommitMode: OffsetCommitMode.Auto);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        var partition = new TopicPartition("test-topic", 0);
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Type type = typeof(KafkaConsumer<string, string>);
        // Record 4 was yielded and is still being processed.
        type.GetMethod("PublishActiveConsumedPosition", Flags)!.Invoke(consumer, [partition, 5L, -1]);

        object? snapshot = type.GetMethod("CaptureLeaveCommitSnapshot", Flags)!
            .Invoke(consumer, [GetCoordinator(consumer).Assignment, 0]);

        await Assert.That(consumer.DirtyStoredOffsetsForTest.ContainsKey(partition)).IsFalse();
        TopicPartitionOffset[] vouched = ((ConcurrentDictionary<TopicPartition, TopicPartitionOffset>)snapshot!.GetType().GetProperty("Explicit")!.GetValue(snapshot)!).Values.ToArray();
        await Assert.That(vouched.Single().Offset).IsEqualTo(5L);
        TopicPartitionOffset[] proven = ((ConcurrentDictionary<TopicPartition, TopicPartitionOffset>)snapshot.GetType().GetProperty("Proven")!.GetValue(snapshot)!).Values.ToArray();
        await Assert.That(proven).IsEmpty();
    }

    [Test]
    public async Task LeaveCommitSnapshot_IncludesProcessedRecordsOfUnflushedFetch()
    {
        // Unsubscribe from inside a consume loop: records the application processed in the head
        // fetch are not staged yet (stored offsets advance at fetch boundaries), and Unsubscribe
        // discards that fetch, so the leave's processed snapshot must read them from it.
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetch(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool, metadataManager, offsetCommitMode: OffsetCommitMode.Auto);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        // Record 10 was processed (the loop asked for the next one), record 11 is in doubt.
        PendingFetchData pending = CreateFetch(partition: 0, baseOffset: 10, value: "v");
        pending.TrackConsumed(10, 1);
        pending.MarkYieldedProcessed();
        pending.TrackConsumed(11, 1);
        GetPendingFetches(consumer).Enqueue(pending);

        // The clear Unsubscribe performs reads the fetch as it discards it.
        consumer.Unsubscribe();

        TopicPartitionOffset[] proven = GetDepartingOffsets(consumer, "Proven").Values.ToArray();
        await Assert.That(proven.Single().Offset).IsEqualTo(11L);
        TopicPartitionOffset[] vouched = GetDepartingOffsets(consumer, "Explicit").Values.ToArray();
        await Assert.That(vouched.Single().Offset).IsEqualTo(12L);
    }

    [Test]
    [Timeout(60_000)]
    public async Task LeaveCommitSnapshot_ConcurrentWithConsumeLoop_DoesNotThrow(CancellationToken testTimeout)
    {
        // Unsubscribe or Assign from another thread while ConsumeAsync runs: the capture must not
        // read the fetch queues the consume loop owns (a Peek racing a dequeue, or an enumeration
        // racing a change, throws before the member has left the group).
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetch(connection);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool, metadataManager, offsetCommitMode: OffsetCommitMode.Auto);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);

        PendingFetchData fetch = CreateFetch(partition: 0, baseOffset: 10, value: "v");
        fetch.TrackConsumed(10, 1);
        fetch.MarkYieldedProcessed();
        Queue<PendingFetchData> pendingFetches = GetPendingFetches(consumer);
        var pausedFetches = (Queue<PendingFetchData>)typeof(KafkaConsumer<string, string>)
            .GetField("_pausedPendingFetches", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        using var stop = new CancellationTokenSource();
        var consumeLoop = Task.Run(() =>
        {
            // The consume loop's queue traffic: fetches arrive, are delivered and dequeued.
            while (!stop.IsCancellationRequested)
            {
                pendingFetches.Enqueue(fetch);
                pausedFetches.Enqueue(fetch);
                pendingFetches.TryDequeue(out _);
                pausedFetches.TryDequeue(out _);
            }
        }, CancellationToken.None);

        MethodInfo capture = typeof(KafkaConsumer<string, string>)
            .GetMethod("CaptureLeaveCommitSnapshot", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var held = new HashSet<TopicPartition> { new("test-topic", 0) };
        try
        {
            for (int i = 0; i < 1000; i++)
            {
                capture.Invoke(consumer, [held, 0]);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await consumeLoop.WaitAsync(testTimeout);
            pendingFetches.Clear();
            pausedFetches.Clear();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task DepartingOffsets_ExplicitAndRevokedCommitsInterleaved_NeverMoveBackwards(
        CancellationToken testTimeout)
    {
        // Auto commit: a CommitAsync() right after Unsubscribe (vouched 10) races the leave's
        // revoked-offset commit (processed 8). Whatever the interleaving, the group must not end at 8.
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        SetupFindCoordinator(connection);
        SetupOffsetFetch(connection);
        var commits = new List<OffsetCommitRequest>();
        var firstCommitSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call => RespondToCommitAsync(call.ArgAt<OffsetCommitRequest>(0)));
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool, metadataManager, offsetCommitMode: OffsetCommitMode.Auto);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        var partition = new TopicPartition("test-topic", 0);
        consumer.StoreOffset(new TopicPartitionOffset(partition.Topic, partition.Partition, 8));
        // Record 9 yielded and being processed.
        typeof(KafkaConsumer<string, string>)
            .GetMethod("PublishActiveConsumedPosition", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(consumer, [partition, 10L, -1]);

        SemaphoreSlim stateLock = GetCoordinatorField<SemaphoreSlim>(coordinator, "_lock");
        await stateLock.WaitAsync(testTimeout);
        Task explicitCommit;
        try
        {
            consumer.Unsubscribe();
            explicitCommit = consumer.CommitAsync(testTimeout).AsTask();
            await firstCommitSent.Task.WaitAsync(testTimeout);

            // The leave's revoked-offset commit runs while the explicit one is in flight.
            Task revokedCommit = InvokeCommitRevokedOffsetsAsync(consumer, [partition], testTimeout).AsTask();
            await Task.Delay(200, testTimeout);
            releaseFirstCommit.SetResult();
            await revokedCommit.WaitAsync(testTimeout);
        }
        finally
        {
            releaseFirstCommit.TrySetResult();
            stateLock.Release();
        }

        await explicitCommit.WaitAsync(testTimeout);

        var committed = commits
            .SelectMany(request => request.Topics.SelectMany(topic => topic.Partitions))
            .Select(entry => entry.CommittedOffset)
            .ToList();
        await Assert.That(committed[^1]).IsEqualTo(10L);
        await Assert.That(committed.Contains(8L)).IsFalse();

        async ValueTask<OffsetCommitResponse> RespondToCommitAsync(OffsetCommitRequest request)
        {
            int count;
            lock (commits)
            {
                commits.Add(request);
                count = commits.Count;
            }

            if (count == 1)
            {
                firstCommitSent.TrySetResult();
                await releaseFirstCommit.Task;
            }

            return new OffsetCommitResponse { Topics = [] };
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task Unsubscribe_RevocationQueuedBeforeLeave_CommitsHeldOffsets(CancellationToken testTimeout)
    {
        // A heartbeat already revoked partition 1 (the coordinator no longer lists it) but its
        // callback, with the automatic revoked-offset commit, has not run when the application
        // unsubscribes. The consumer still held the partition's stored offset; that commit must
        // still send it, although Unsubscribe cleared the consumer's state.
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> commits) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool, metadataManager, offsetCommitMode: OffsetCommitMode.Auto);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        var revoked = new TopicPartition("test-topic", 1);
        consumer.StoreOffset(new TopicPartitionOffset(revoked.Topic, revoked.Partition, 7));
        SetCoordinatorField(coordinator, "_assignedPartitions", new HashSet<TopicPartition> { new("test-topic", 0) });

        // Hold the leave before it resets the membership, as a revocation queued ahead of it does.
        SemaphoreSlim stateLock = GetCoordinatorField<SemaphoreSlim>(coordinator, "_lock");
        await stateLock.WaitAsync(testTimeout);
        try
        {
            consumer.Unsubscribe();
            await InvokeCommitRevokedOffsetsAsync(consumer, [revoked], testTimeout);
        }
        finally
        {
            stateLock.Release();
        }

        OffsetCommitRequest commit = commits.Single();
        await Assert.That(commit.MemberId).IsEqualTo("member-1");
        await Assert.That(commit.Topics.Single().Partitions.Single().PartitionIndex).IsEqualTo(1);
        await Assert.That(commit.Topics.Single().Partitions.Single().CommittedOffset).IsEqualTo(7L);
    }

    [Test]
    [Timeout(30_000)]
    public async Task Assign_SecondSwitchCoveredByLeave_KeepsFirstCapture(CancellationToken testTimeout)
    {
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> _) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool, metadataManager, offsetCommitMode: OffsetCommitMode.Auto);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        var partition = new TopicPartition("test-topic", 0);
        consumer.StoreOffset(new TopicPartitionOffset(partition.Topic, partition.Partition, 5));

        SemaphoreSlim stateLock = GetCoordinatorField<SemaphoreSlim>(coordinator, "_lock");
        await stateLock.WaitAsync(testTimeout);
        try
        {
            consumer.Assign(partition);
            // Offsets of the manual assignment, then a second switch before the leave ran.
            consumer.StoreOffset(new TopicPartitionOffset(partition.Topic, partition.Partition, 9));
            consumer.Assign(partition);

            ConcurrentDictionary<TopicPartition, TopicPartitionOffset> proven = GetDepartingOffsets(consumer, "Proven");
            await Assert.That(proven[partition].Offset).IsEqualTo(5L);
        }
        finally
        {
            stateLock.Release();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task DepartingOffsets_AfterLeaveCompleted_AreNotCommitted(CancellationToken testTimeout)
    {
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> commits) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool, metadataManager, offsetCommitMode: OffsetCommitMode.Auto);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        var partition = new TopicPartition("test-topic", 0);
        consumer.StoreOffset(new TopicPartitionOffset(partition.Topic, partition.Partition, 5));

        // The membership's own revocation is held off; the leave resets the membership first.
        SemaphoreSlim stateLock = GetCoordinatorField<SemaphoreSlim>(coordinator, "_lock");
        await stateLock.WaitAsync(testTimeout);
        consumer.Unsubscribe();
        SetCoordinatorField(coordinator, "_assignedPartitions", new HashSet<TopicPartition>());
        stateLock.Release();
        await GetCoordinatorField<Task>(coordinator, "_pendingLeave").WaitAsync(testTimeout);
        commits.Clear();

        // A revocation of a later membership must not send the old membership's offsets.
        await InvokeCommitRevokedOffsetsAsync(consumer, [partition], testTimeout);

        await Assert.That(commits).IsEmpty();
        await Assert.That(typeof(KafkaConsumer<string, string>)
            .GetField("_departingOffsets", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer) is null).IsTrue();
    }

    [Test]
    [Timeout(30_000)]
    public async Task Assign_ThenCommitAsync_WaitsForLeaveAndCommitsWithoutMemberIdentity(
        CancellationToken testTimeout)
    {
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> commits) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        var partition = new TopicPartition("test-topic", 0);

        SemaphoreSlim stateLock = GetCoordinatorField<SemaphoreSlim>(coordinator, "_lock");
        await stateLock.WaitAsync(testTimeout);
        ValueTask commit;
        try
        {
            consumer.Assign(partition);
            commit = consumer.CommitAsync([new TopicPartitionOffset(partition.Topic, partition.Partition, 3)], testTimeout);

            // Not sent under the departing member while its leave is still running.
            await Assert.That(commit.IsCompleted).IsFalse();
            await Assert.That(commits).IsEmpty();
        }
        finally
        {
            stateLock.Release();
        }

        await commit;

        OffsetCommitRequest request = commits.Single();
        await Assert.That(string.IsNullOrEmpty(request.MemberId)).IsTrue();
        await Assert.That(request.GenerationIdOrMemberEpoch).IsEqualTo(-1);
        await Assert.That(request.Topics.Single().Partitions.Single().CommittedOffset).IsEqualTo(3L);
    }

    [Test]
    [Timeout(30_000)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ManualAssignment_AfterMaxPollExpiry_CommitsItsOwnOffsetsAfterLeave(
        bool incremental,
        bool explicitOffsets,
        CancellationToken testTimeout)
    {
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> commits) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        await JoinStoreAndExpireAsync(consumer, testTimeout);

        // The commit starts while the leave is still running, before it resets the membership.
        SemaphoreSlim stateLock = GetCoordinatorField<SemaphoreSlim>(GetCoordinator(consumer), "_lock");
        await stateLock.WaitAsync(testTimeout);
        ValueTask commit;
        try
        {
            SwitchToManualAssignment(consumer, incremental);
            var manualOffset = new TopicPartitionOffset("test-topic", 0, 9);
            if (explicitOffsets)
            {
                commit = consumer.CommitAsync([manualOffset], testTimeout);
            }
            else
            {
                consumer.StoreOffset(manualOffset);
                commit = consumer.CommitAsync(testTimeout);
            }

            await Assert.That(commit.IsCompleted).IsFalse();
        }
        finally
        {
            stateLock.Release();
        }

        await commit;

        await AssertOnlyManualOffsetCommittedAsync(commits);
    }

    [Test]
    [Timeout(30_000)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManualAssignment_AfterMaxPollExpiry_DoesNotCommitLostOffsets(
        bool incremental,
        CancellationToken testTimeout)
    {
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> commits) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool, metadataManager, offsetCommitMode: OffsetCommitMode.Auto);
        await JoinStoreAndExpireAsync(consumer, testTimeout);

        SwitchToManualAssignment(consumer, incremental);
        await consumer.CommitAsync(testTimeout);
        await consumer.CloseAsync(testTimeout);

        await Assert.That(commits).IsEmpty();
    }

    [Test]
    [Timeout(30_000)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManualAssignment_AfterMaxPollExpiry_CloseCommitsStoredOffset(
        bool incremental,
        CancellationToken testTimeout)
    {
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> commits) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool, metadataManager, offsetCommitMode: OffsetCommitMode.Auto);
        await JoinStoreAndExpireAsync(consumer, testTimeout);

        SwitchToManualAssignment(consumer, incremental);
        consumer.StoreOffset(new TopicPartitionOffset("test-topic", 0, 9));
        await consumer.CloseAsync(testTimeout);

        await AssertOnlyManualOffsetCommittedAsync(commits);
    }

    [Test]
    [Timeout(30_000)]
    public async Task Subscribed_AfterMaxPollExpiry_RejectsCommitUntilAssignmentIsSynchronized(CancellationToken testTimeout)
    {
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> commits) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        await JoinStoreAndExpireAsync(consumer, testTimeout);
        TopicPartitionOffset[] offsets = [new("test-topic", 0, 9)];

        await Assert.That(async () => await consumer.CommitAsync(offsets, testTimeout)).Throws<GroupException>();

        // Rejoined, but the consumer has not synchronized the new assignment.
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, testTimeout);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(async () => await consumer.CommitAsync(offsets, testTimeout)).Throws<GroupException>();
        await Assert.That(commits).IsEmpty();

        await consumer.EnsureAssignmentAsync(testTimeout);
        await consumer.CommitAsync(offsets, testTimeout);

        await Assert.That(commits.Single().MemberId).IsEqualTo("member-1");
    }

    [Test]
    [Timeout(30_000)]
    public async Task Resubscribe_AfterMaxPollExpiry_StartsWithFullPollInterval(CancellationToken testTimeout)
    {
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> _) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        await JoinStoreAndExpireAsync(consumer, testTimeout);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        RewindLastPoll(coordinator);

        consumer.Unsubscribe();
        await GetCoordinatorField<Task>(coordinator, "_pendingLeave").WaitAsync(testTimeout);
        consumer.Subscribe("test-topic");

        // As the prefetch loop does, without a poll from the application.
        await consumer.EnsureAssignmentAsync(testTimeout);
        await coordinator.RecordPollAsync(testTimeout);

        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(consumer.Assignment).Count().IsEqualTo(2);
    }

    /// <summary>Joins, stores offsets for both partitions, then exceeds the poll interval.</summary>
    private static async Task JoinStoreAndExpireAsync(
        KafkaConsumer<string, string> consumer,
        CancellationToken cancellationToken)
    {
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(cancellationToken);
        consumer.StoreOffset(new TopicPartitionOffset("test-topic", 0, 5));
        consumer.StoreOffset(new TopicPartitionOffset("test-topic", 1, 6));

        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        await coordinator.StopHeartbeatAsync();
        RewindLastPoll(coordinator);
        await coordinator.RecordPollAsync(cancellationToken);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
    }

    private static void RewindLastPoll(ConsumerCoordinator coordinator)
    {
        s_lastPollTimestampField.SetValue(coordinator, Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));
    }

    private static void SwitchToManualAssignment(KafkaConsumer<string, string> consumer, bool incremental)
    {
        if (incremental)
        {
            consumer.IncrementalAssign([new TopicPartitionOffset("test-topic", 0, -1)]);
        }
        else
        {
            consumer.Assign(new TopicPartition("test-topic", 0));
        }
    }

    private static async Task AssertOnlyManualOffsetCommittedAsync(List<OffsetCommitRequest> commits)
    {
        OffsetCommitRequest request = commits.Single();
        await Assert.That(string.IsNullOrEmpty(request.MemberId)).IsTrue();
        await Assert.That(request.GenerationIdOrMemberEpoch).IsEqualTo(-1);
        OffsetCommitRequestPartition partition = request.Topics.Single().Partitions.Single();
        await Assert.That(partition.PartitionIndex).IsEqualTo(0);
        await Assert.That(partition.CommittedOffset).IsEqualTo(9L);
    }

    [Test]
    [Timeout(30_000)]
    public async Task DepartingOffsets_CancelledRevocationCommit_RetryCommitsThem(CancellationToken testTimeout)
    {
        // Unsubscribe overlapping a heartbeat revocation: its revoked-offset commit is cancelled
        // (the leave stops the heartbeat) and the coordinator delivers it again. The retry must
        // still send the departing offsets; the consumer's own state for them is already gone.
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> commits) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool, metadataManager, offsetCommitMode: OffsetCommitMode.Auto);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        var revoked = new TopicPartition("test-topic", 1);
        consumer.StoreOffset(new TopicPartitionOffset(revoked.Topic, revoked.Partition, 7));
        SetCoordinatorField(coordinator, "_assignedPartitions", new HashSet<TopicPartition> { new("test-topic", 0) });

        SemaphoreSlim stateLock = GetCoordinatorField<SemaphoreSlim>(coordinator, "_lock");
        await stateLock.WaitAsync(testTimeout);
        try
        {
            consumer.Unsubscribe();
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await Assert.That(async () => await InvokeCommitRevokedOffsetsAsync(consumer, [revoked], cancelled.Token))
                .Throws<OperationCanceledException>();
            await Assert.That(commits).IsEmpty();

            await InvokeCommitRevokedOffsetsAsync(consumer, [revoked], testTimeout);
        }
        finally
        {
            stateLock.Release();
        }

        await Assert.That(commits.Single().Topics.Single().Partitions.Single().CommittedOffset).IsEqualTo(7L);
    }

    [Test]
    [Timeout(30_000)]
    public async Task DepartingOffsets_FailedCommitAsync_UserRetryResendsThem(CancellationToken testTimeout)
    {
        // A CommitAsync() from the leave's revoke callback fails; the application retries it. The
        // retry must send the departing offsets again rather than report success with nothing.
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        SetupFindCoordinator(connection);
        SetupOffsetFetch(connection);
        var commits = new List<OffsetCommitRequest>();
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                OffsetCommitRequest request = call.ArgAt<OffsetCommitRequest>(0);
                int count;
                lock (commits)
                {
                    commits.Add(request);
                    count = commits.Count;
                }

                ErrorCode error = count == 1 ? ErrorCode.OffsetMetadataTooLarge : ErrorCode.None;
                return ValueTask.FromResult(new OffsetCommitResponse
                {
                    Topics = request.Topics.Select(topic => new OffsetCommitResponseTopic
                    {
                        Name = topic.Name,
                        TopicId = topic.TopicId,
                        Partitions = topic.Partitions.Select(partition => new OffsetCommitResponsePartition
                        {
                            PartitionIndex = partition.PartitionIndex,
                            ErrorCode = error
                        }).ToList()
                    }).ToList()
                });
            });
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        var partition = new TopicPartition("test-topic", 0);
        consumer.StoreOffset(new TopicPartitionOffset(partition.Topic, partition.Partition, 5));

        // The leave is held before it resets the membership, as while its callbacks run.
        SemaphoreSlim stateLock = GetCoordinatorField<SemaphoreSlim>(coordinator, "_lock");
        await stateLock.WaitAsync(testTimeout);
        Task retry;
        try
        {
            consumer.Unsubscribe();
            await Assert.That(async () => await consumer.CommitAsync(testTimeout)).Throws<KafkaException>();

            // The retry sends the departing offsets under the departing member, then waits for
            // the leave before committing the consumer's own offsets.
            retry = consumer.CommitAsync(testTimeout).AsTask();
            await Assert.That(() => Volatile.Read(ref commits).Count)
                .Eventually(count => count.IsEqualTo(2), TimeSpan.FromSeconds(10));
        }
        finally
        {
            stateLock.Release();
        }

        await retry;
        await Assert.That(commits.Count).IsEqualTo(2);
        await Assert.That(commits[1].Topics.Single().Partitions.Single().CommittedOffset).IsEqualTo(5L);
    }

    [Test]
    [Timeout(30_000)]
    [Arguments(ErrorCode.UnknownMemberId)]
    [Arguments(ErrorCode.StaleMemberEpoch)]
    [Arguments(ErrorCode.FencedMemberEpoch)]
    public async Task Assign_LeaveOvertakesTheDepartingCommit_CommitsTheManualOffset(
        ErrorCode departingError,
        CancellationToken testTimeout)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        SetupFindCoordinator(connection);
        SetupOffsetFetch(connection);
        var commits = new ConcurrentQueue<OffsetCommitRequest>();
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                // The broker processed the leave first: it no longer knows the member.
                OffsetCommitRequest request = call.ArgAt<OffsetCommitRequest>(0);
                commits.Enqueue(request);
                ErrorCode error = string.IsNullOrEmpty(request.MemberId) ? ErrorCode.None : departingError;
                return ValueTask.FromResult(new OffsetCommitResponse
                {
                    Topics = request.Topics.Select(topic => new OffsetCommitResponseTopic
                    {
                        Name = topic.Name,
                        TopicId = topic.TopicId,
                        Partitions = topic.Partitions.Select(partition => new OffsetCommitResponsePartition
                        {
                            PartitionIndex = partition.PartitionIndex,
                            ErrorCode = error
                        }).ToList()
                    }).ToList()
                });
            });
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);
        var partition = new TopicPartition("test-topic", 0);
        consumer.StoreOffset(new TopicPartitionOffset(partition.Topic, partition.Partition, 5));

        // Held so that the departing commit is sent before the leave resets the membership.
        SemaphoreSlim stateLock = GetCoordinatorField<SemaphoreSlim>(GetCoordinator(consumer), "_lock");
        await stateLock.WaitAsync(testTimeout);
        Task commit;
        try
        {
            consumer.Assign(partition);
            consumer.StoreOffset(new TopicPartitionOffset(partition.Topic, partition.Partition, 9));
            commit = consumer.CommitAsync(testTimeout).AsTask();
            await Assert.That(() => commits.Count)
                .Eventually(count => count.IsEqualTo(1), TimeSpan.FromSeconds(10));
        }
        finally
        {
            stateLock.Release();
        }

        await commit;

        await Assert.That(commits.First().MemberId).IsEqualTo("member-1");
        OffsetCommitRequest manual = commits.Last();
        await Assert.That(string.IsNullOrEmpty(manual.MemberId)).IsTrue();
        await Assert.That(manual.Topics.Single().Partitions.Single().CommittedOffset).IsEqualTo(9L);
    }

    [Test]
    [Timeout(30_000)]
    public async Task Assign_RetainingGroupPartition_LeaveCommitsOnlyDepartingOffset(CancellationToken testTimeout)
    {
        // Subscribe -> Assign keeping a group-owned partition. The group membership stored 5; the
        // manual assignment then stores 9 before the leave's revoked-offset commit runs. The leave
        // must commit 5 (the group's) and never 9 (the manual assignment's) under the old member.
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> commits) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool, metadataManager, offsetCommitMode: OffsetCommitMode.Auto);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        var partition = new TopicPartition("test-topic", 0);
        consumer.StoreOffset(new TopicPartitionOffset(partition.Topic, partition.Partition, 5));

        SemaphoreSlim stateLock = GetCoordinatorField<SemaphoreSlim>(coordinator, "_lock");
        await stateLock.WaitAsync(testTimeout);
        try
        {
            consumer.Assign(partition);
            consumer.StoreOffset(new TopicPartitionOffset(partition.Topic, partition.Partition, 9));

            // The leave's revocation of the group partition.
            await InvokeCommitRevokedOffsetsAsync(consumer, [partition], testTimeout);
        }
        finally
        {
            stateLock.Release();
        }

        OffsetCommitRequest commit = commits.Single();
        await Assert.That(commit.MemberId).IsEqualTo("member-1");
        await Assert.That(commit.Topics.Single().Partitions.Single().CommittedOffset).IsEqualTo(5L);
        await Assert.That(consumer.ObservePartitionFetchStates().Single().CommittedOffset).IsEqualTo(5L);
    }

    [Test]
    [Timeout(30_000)]
    public async Task Assign_CommitAsyncInLeaveRevokeCallback_CommitsOnlyDepartingOffset(CancellationToken testTimeout)
    {
        // The leave's OnPartitionsRevokedAsync runs after the manual assignment stored a newer
        // offset; its parameterless CommitAsync() commits the group's offset only.
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> commits) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        KafkaConsumer<string, string>? consumer = null;
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        listener.OnPartitionsRevokedAsync(Arg.Any<IEnumerable<TopicPartition>>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask(CommitAfterGateAsync(call.ArgAt<CancellationToken>(1))));
        consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "group-a",
                OffsetCommitMode = OffsetCommitMode.Manual,
                QueuedMinMessages = 1,
                RebalanceListener = listener
            },
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager);
        await using KafkaConsumer<string, string> disposeConsumer = consumer;
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);
        var partition = new TopicPartition("test-topic", 0);
        consumer.StoreOffset(new TopicPartitionOffset(partition.Topic, partition.Partition, 5));

        consumer.Assign(partition);
        consumer.StoreOffset(new TopicPartitionOffset(partition.Topic, partition.Partition, 9));
        gate.SetResult();
        await callbackCommitted.Task.WaitAsync(testTimeout);
        await GetCoordinatorField<Task>(GetCoordinator(consumer), "_pendingLeave").WaitAsync(testTimeout);

        OffsetCommitRequest commit = commits.Single();
        await Assert.That(commit.MemberId).IsEqualTo("member-1");
        await Assert.That(commit.Topics.Single().Partitions.Single().CommittedOffset).IsEqualTo(5L);

        async Task CommitAfterGateAsync(CancellationToken cancellationToken)
        {
            await gate.Task;
            try
            {
                await consumer!.CommitAsync(cancellationToken);
                callbackCommitted.TrySetResult();
            }
            catch (Exception ex)
            {
                callbackCommitted.TrySetException(ex);
            }
        }
    }

    [Test]
    [Timeout(30_000)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Assign_LeaveCallbackOverrunsRebalanceTimeout_CommitAsyncCommitsNothing(
        bool explicitOffsets,
        CancellationToken testTimeout)
    {
        // A slow OnPartitionsRevokedAsync of the leave ignores cancellation and outlives the
        // rebalance timeout; the leave stops waiting for it and completes. Its later
        // CommitAsync() must commit nothing (not the manual assignment's offsets under the old
        // member), and warn. The same holds for the explicit-offsets overload: the partitions it
        // names belonged to the membership that ended and may have moved to another member.
        (IConnectionPool connectionPool, IKafkaConnection connection, List<OffsetCommitRequest> commits) = CreateCommitCapturingConnection();
        await using MetadataManager metadataManager = CreateCommitMetadataManager(connectionPool);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new CapturingLogger();
        KafkaConsumer<string, string>? consumer = null;
        IRebalanceListener listener = Substitute.For<IRebalanceListener>();
        listener.OnPartitionsRevokedAsync(Arg.Any<IEnumerable<TopicPartition>>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask(CommitAfterGateAsync()));
        consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "group-a",
                OffsetCommitMode = OffsetCommitMode.Manual,
                QueuedMinMessages = 1,
                RebalanceTimeoutMs = 200,
                RebalanceListener = listener
            },
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager,
            new SingleLoggerFactory(logger));
        await using KafkaConsumer<string, string> disposeConsumer = consumer;
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);
        var partition = new TopicPartition("test-topic", 0);

        consumer.Assign(partition);
        consumer.StoreOffset(new TopicPartitionOffset(partition.Topic, partition.Partition, 9));
        await GetCoordinatorField<Task>(GetCoordinator(consumer), "_pendingLeave").WaitAsync(testTimeout);

        gate.SetResult();
        await callbackCommitted.Task.WaitAsync(testTimeout);

        await Assert.That(commits).IsEmpty();
        await Assert.That(logger.Messages.Any(entry =>
                entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                && entry.Message.Contains("overran", StringComparison.Ordinal)))
            .IsTrue();

        async Task CommitAfterGateAsync()
        {
            // Ignores the callback's cancellation, as a handler blocked on I/O does.
            await gate.Task;
            try
            {
                if (explicitOffsets)
                {
                    await consumer!.CommitAsync([new TopicPartitionOffset("test-topic", 0, 5)], CancellationToken.None);
                }
                else
                {
                    await consumer!.CommitAsync(CancellationToken.None);
                }

                callbackCommitted.TrySetResult();
            }
            catch (Exception ex)
            {
                callbackCommitted.TrySetException(ex);
            }
        }
    }

    private sealed class SingleLoggerFactory(Microsoft.Extensions.Logging.ILogger logger)
        : Microsoft.Extensions.Logging.ILoggerFactory
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName)
        {
            return logger;
        }

        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }

    private static (IConnectionPool Pool, IKafkaConnection Connection, List<OffsetCommitRequest> Commits)
        CreateCommitCapturingConnection()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        SetupFindCoordinator(connection);
        SetupOffsetFetch(connection);
        var commits = new List<OffsetCommitRequest>();
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (commits)
                {
                    commits.Add(call.ArgAt<OffsetCommitRequest>(0));
                }

                return ValueTask.FromResult(new OffsetCommitResponse { Topics = [] });
            });
        return (connectionPool, connection, commits);
    }

    private static MetadataManager CreateCommitMetadataManager(IConnectionPool connectionPool)
    {
        MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(ApiKey.OffsetCommit, OffsetCommitRequest.LowestSupportedVersion, 9);
        return metadataManager;
    }

    private static ValueTask InvokeCommitRevokedOffsetsAsync(
        KafkaConsumer<string, string> consumer,
        IReadOnlyList<TopicPartition> partitions,
        CancellationToken cancellationToken)
    {
        return (ValueTask)typeof(KafkaConsumer<string, string>)
            .GetMethod("CommitRevokedOffsetsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(consumer, [partitions, cancellationToken])!;
    }

    private static ConcurrentDictionary<TopicPartition, TopicPartitionOffset> GetDepartingOffsets(
        KafkaConsumer<string, string> consumer,
        string kind)
    {
        object state = typeof(KafkaConsumer<string, string>)
            .GetField("_departingOffsets", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(consumer)!;
        return (ConcurrentDictionary<TopicPartition, TopicPartitionOffset>)state.GetType()
            .GetProperty(kind)!
            .GetValue(state)!;
    }

    private static T GetCoordinatorField<T>(ConsumerCoordinator coordinator, string name)
    {
        return (T)typeof(ConsumerCoordinator)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(coordinator)!;
    }

    private static void SetCoordinatorField<T>(ConsumerCoordinator coordinator, string name, T value)
    {
        typeof(ConsumerCoordinator)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(coordinator, value);
    }

    private static long GetCoordinatorRevocationSequence(ConsumerCoordinator coordinator)
    {
        return (long)typeof(ConsumerCoordinator)
            .GetField("_revocationSequence", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(coordinator)!;
    }

    [Test]
    public async Task EnsureAssignmentAsync_ChangedCoordinatorAssignment_RequiresAssignmentLock()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupChangingConsumerGroupHeartbeat(connection);
        SetupOffsetFetch(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        GetCoordinator(consumer).RequestRejoin();

        SemaphoreSlim assignmentLock = GetAssignmentLock(consumer);
        await assignmentLock.WaitAsync(CancellationToken.None);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            await Assert.That(async () => await consumer.EnsureAssignmentAsync(cts.Token))
                .Throws<OperationCanceledException>();
        }
        finally
        {
            assignmentLock.Release();
        }

        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(consumer.Assignment).Contains(new TopicPartition("test-topic", 0));
        await Assert.That(consumer.Assignment).Contains(new TopicPartition("test-topic", 1));
    }

    [Test]
    [Timeout(120_000)]
    public async Task EnsureAssignmentForPollAsync_SlowPositionInitialization_DoesNotExpireMember(
        CancellationToken testTimeout)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetch(connection);

        // Only the rewound timestamp below may exceed the interval. With a short interval, a delay between
        // the end of the poll and the final assertions expires the member for real.
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            maxPollIntervalMs: 60_000);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        var offsetFetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOffsetFetch = new TaskCompletionSource<OffsetFetchResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1));
        SetupBlockingOffsetFetch(connection, offsetFetchStarted, releaseOffsetFetch);

        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        coordinator.RequestRejoin();
        Task assignment = consumer.EnsureAssignmentForPollAsync(CancellationToken.None).AsTask();
        CoordinatorState stateDuringInitialization;
        try
        {
            // The mock is the deterministic synchronization point. A wall-clock cap here races
            // the assignment continuation under full-suite ThreadPool contention; TUnit's test
            // timeout remains the backstop for a genuine failure to start position initialization.
            await TestWait.ForSignalAsync(offsetFetchStarted.Task, assignment, testTimeout);
            s_lastPollTimestampField.SetValue(
                coordinator,
                Stopwatch.GetTimestamp() - (61 * Stopwatch.Frequency));
            await coordinator.RecordPollAsync(CancellationToken.None);
            stateDuringInitialization = coordinator.State;
        }
        finally
        {
            releaseOffsetFetch.TrySetResult(CreateSuccessfulOffsetFetchResponse());
            await assignment;
        }

        await Assert.That(stateDuringInitialization).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        await Assert.That(consumer.Assignment).Contains(new TopicPartition("test-topic", 1));
    }

    [Test]
    public async Task DelayForForegroundPollAsync_EmptyAssignment_DoesNotExpireMember()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment());

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        await coordinator.StopHeartbeatAsync();
        using var delayCancellation = new CancellationTokenSource();
        Task delay = consumer.DelayForForegroundPollAsync(
            Timeout.Infinite,
            delayCancellation.Token).AsTask();
        try
        {
            s_lastPollTimestampField.SetValue(
                coordinator,
                Stopwatch.GetTimestamp() - (Stopwatch.Frequency * 600L));
            await coordinator.RecordPollAsync(CancellationToken.None);

            await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
        }
        finally
        {
            delayCancellation.Cancel();
            await IgnoreCancellationAsync(delay);
        }
    }

    [Test]
    public async Task ConsumeOneAsync_CoordinatorRevocation_ClearsPendingAndPrefetchedRecordsForRemovedPartitions()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupRevokingConsumerGroupHeartbeat(connection);
        SetupOffsetFetch(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager, queuedMinMessages: 2);
        SetInitialized(consumer);
        SetPrefetchStarted(consumer);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        var revokedPartition = new TopicPartition("test-topic", 0);
        var retainedPartition = new TopicPartition("test-topic", 1);
        PendingFetchData revokedPending = CreateFetch(partition: 0, baseOffset: 10, value: "revoked-pending");
        PendingFetchData retainedPending = CreateFetch(partition: 1, baseOffset: 20, value: "retained-pending");
        PendingFetchData revokedPrefetched = CreateFetch(partition: 0, baseOffset: 30, value: "revoked-prefetched");
        PendingFetchData retainedPrefetched = CreateFetch(partition: 1, baseOffset: 40, value: "retained-prefetched");

        GetPendingFetches(consumer).Enqueue(revokedPending);
        GetPendingFetches(consumer).Enqueue(retainedPending);
        await Assert.That(GetPrefetchBuffer(consumer).TryWrite(revokedPrefetched)).IsTrue();
        await Assert.That(GetPrefetchBuffer(consumer).TryWrite(retainedPrefetched)).IsTrue();
        SetPrefetchedBytes(
            consumer,
            KafkaConsumer<string, string>.EstimatePendingFetchBytes(revokedPrefetched)
            + KafkaConsumer<string, string>.EstimatePendingFetchBytes(retainedPrefetched));

        GetCoordinator(consumer).RequestRejoin();

        ConsumeResult<string, string>? result = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1), CancellationToken.None);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Partition).IsEqualTo(1);
        await Assert.That(result.Value.Offset).IsEqualTo(20L);
        await Assert.That(result.Value.Value).IsEqualTo("retained-pending");
        await Assert.That(consumer.Assignment).DoesNotContain(revokedPartition);
        await Assert.That(consumer.Assignment).Contains(retainedPartition);
        await Assert.That(GetPrefetchedBytes(consumer)).IsEqualTo(0L);
        await Assert.That(GetPendingFetches(consumer).Any(p => p.TopicPartition == revokedPartition)).IsFalse();
    }

    [Test]
    public async Task EnsureAssignmentAsync_RevokeAndReassignBetweenPolls_InvalidatesPrefetchAndReinitializesPosition()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupAssignmentAbaConsumerGroupHeartbeat(connection);
        SetupOffsetFetch(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        var reassignedPartition = new TopicPartition("test-topic", 1);
        PartitionFetchState previousFetchState = GetPartitionFetchStates(consumer)[reassignedPartition];
        PendingFetchData stalePendingFetch = CreateFetch(partition: 1, baseOffset: 0, value: "stale-pending");
        PendingFetchData stalePrefetch = CreateFetch(partition: 1, baseOffset: 1_999_999, value: "stale-prefetch");
        int staleFetchBufferEpoch = GetFetchBufferEpoch(consumer);
        GetPendingFetches(consumer).Enqueue(stalePendingFetch);
        GetFetchPositions(consumer)[reassignedPartition] = 0;
        StageDivergingEpochReset(
            consumer,
            reassignedPartition,
            endOffset: 42,
            epoch: 7,
            staleFetchBufferEpoch);
        CompleteDivergingEpochResets(consumer);

        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        coordinator.RequestRejoin();
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClear(consumer))
            .ContainsKey(reassignedPartition);

        coordinator.RequestRejoin();
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await consumer.EnsureAssignmentAsync(CancellationToken.None);
        await WritePrefetchedItemsAsync(consumer, [stalePrefetch], staleFetchBufferEpoch);

        await Assert.That(consumer.Assignment).Contains(reassignedPartition);
        await Assert.That(GetPartitionFetchStates(consumer)[reassignedPartition]).IsNotSameReferenceAs(previousFetchState);
        await Assert.That(GetFetchPositions(consumer)[reassignedPartition]).IsEqualTo(20L);
        await Assert.That(GetPrefetchBuffer(consumer).TryRead(out _)).IsFalse();
        await Assert.That(GetPrefetchedBytes(consumer)).IsEqualTo(0L);
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClear(consumer))
            .ContainsKey(reassignedPartition);

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(GetPendingFetches(consumer)).IsEmpty();
        await Assert.That(GetLastConsumedLeaderEpoch(consumer, reassignedPartition)).IsEqualTo(5);
    }

    [Test]
    public async Task EnsureAssignmentAsync_RevocationDiscardsPendingDivergenceReset()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupRevokingConsumerGroupHeartbeat(connection);
        SetupOffsetFetch(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        var revokedPartition = new TopicPartition("test-topic", 0);
        StageDivergingEpochReset(
            consumer,
            revokedPartition,
            endOffset: 42,
            epoch: 7,
            GetFetchBufferEpoch(consumer));
        CompleteDivergingEpochResets(consumer);

        GetCoordinator(consumer).RequestRejoin();
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(consumer.Assignment).DoesNotContain(revokedPartition);
        await Assert.That(GetFetchPositions(consumer).ContainsKey(revokedPartition)).IsFalse();
    }

    [Test]
    public async Task EnsureAssignmentAsync_AbaStaleMemberEpoch_RetriesRevocationRecovery()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupAssignmentAbaConsumerGroupHeartbeat(connection);
        SetupOffsetFetchFailureAfterInitialAssignment(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        var reassignedPartition = new TopicPartition("test-topic", 1);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        coordinator.RequestRejoin();
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);
        coordinator.RequestRejoin();
        await coordinator.EnsureActiveGroupAsync(new HashSet<string> { "test-topic" }, CancellationToken.None);

        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(GetFetchPositions(consumer)[reassignedPartition]).IsEqualTo(20L);
    }

    [Test]
    public async Task EnsureAssignmentAsync_InitialPositionStaleMemberEpoch_RetriesUnchangedAssignment()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetchFailureThenSuccess(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");

        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        var partition = new TopicPartition("test-topic", 0);
        await Assert.That(consumer.Assignment).Contains(partition);
        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(10L);
    }

    [Test]
    public async Task EnsureAssignmentAsync_InitialPositionRejoinRestartsChangedAssignment()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupChangingConsumerGroupHeartbeat(connection);
        SetupOffsetFetchFailureThenSuccess(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");

        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        var initialPartition = new TopicPartition("test-topic", 0);
        var addedPartition = new TopicPartition("test-topic", 1);
        await Assert.That(consumer.Assignment).Contains(initialPartition);
        await Assert.That(consumer.Assignment).Contains(addedPartition);
        await Assert.That(GetFetchPositions(consumer)[initialPartition]).IsEqualTo(10L);
        await Assert.That(GetFetchPositions(consumer)[addedPartition]).IsEqualTo(20L);
    }

    [Test]
    public async Task GetCommittedOffsetAsync_StaleMemberEpoch_RejoinsAndRetriesWithUpdatedEpoch()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupIncrementingConsumerGroupHeartbeat(connection, CreateAssignment(0));
        var requestedEpochs = new ConcurrentQueue<int>();
        SetupOffsetFetchStaleAfterInitialSuccess(connection, requestedEpochs);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        long? committed = await consumer.GetCommittedOffsetAsync(
            new TopicPartition("test-topic", 1),
            CancellationToken.None);

        await Assert.That(committed).IsEqualTo(20L);
        await Assert.That(requestedEpochs).IsEquivalentTo([1, 1, 2]);
    }

    [Test]
    public async Task GetCommittedOffsetsAsync_FetchesAllPartitionsInOneRequest_WithLeaderEpochs()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        OffsetFetchRequest? capturedRequest = null;
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedRequest = call.ArgAt<OffsetFetchRequest>(0);
                return ValueTask.FromResult(CreateSuccessfulOffsetFetchResponse());
            });

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        TopicPartition[] partitions =
        [
            new("test-topic", 0),
            new("test-topic", 1),
            new("test-topic", 2)
        ];

        IReadOnlyDictionary<TopicPartition, TopicPartitionOffset> committed = await consumer.GetCommittedOffsetsAsync(partitions, CancellationToken.None);

        await Assert.That(committed).Count().IsEqualTo(2);
        await Assert.That(committed[partitions[0]])
            .IsEqualTo(new TopicPartitionOffset("test-topic", 0, 10, leaderEpoch: 4)
            {
                Metadata = "checkpoint-a"
            });
        await Assert.That(committed[partitions[1]])
            .IsEqualTo(new TopicPartitionOffset("test-topic", 1, 20, leaderEpoch: 5));
        await Assert.That(committed).DoesNotContainKey(partitions[2]);
        await Assert.That(capturedRequest).IsNotNull();
        await Assert.That(capturedRequest!.Topics!.Single().PartitionIndexes)
            .IsEquivalentTo([0, 1, 2]);
        _ = connection.Received(1).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Any<OffsetFetchRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(false, -1)]
    [Arguments(false, 9)]
    [Arguments(true, -1)]
    [Arguments(true, 9)]
    public async Task GetCommittedOffsetQueries_DoNotChangeConsumedLeaderEpoch(bool bulk, int consumedEpoch)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateSuccessfulOffsetFetchResponse()));

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        var partition = new TopicPartition("test-topic", 0);
        SetLastConsumedLeaderEpoch(consumer, partition, consumedEpoch);

        await (bulk
            ? (Task)consumer.GetCommittedOffsetsAsync([partition], CancellationToken.None).AsTask()
            : consumer.GetCommittedOffsetAsync(partition, CancellationToken.None).AsTask());

        await Assert.That(GetLastConsumedLeaderEpoch(consumer, partition)).IsEqualTo(consumedEpoch);
    }

    [Test]
    public async Task GetCommittedOffsetAsync_OffsetChangedBetweenCalls_ReturnsBrokerOffset()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            9);
        SetupFindCoordinator(connection);
        long brokerOffset = 3;
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(CreateOffsetFetchResponse((0, brokerOffset))));
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetCommitResponse { Topics = [] }));

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        var partition = new TopicPartition("test-topic", 0);

        await Assert.That(await consumer.GetCommittedOffsetAsync(partition)).IsEqualTo(3);

        brokerOffset = 7;
        await Assert.That(await consumer.GetCommittedOffsetAsync(partition)).IsEqualTo(7);

        // The consumer's own commit does not hide a later change either.
        await consumer.CommitAsync([new TopicPartitionOffset(partition.Topic, partition.Partition, 20)]);
        brokerOffset = 1;
        await Assert.That(await consumer.GetCommittedOffsetAsync(partition)).IsEqualTo(1);

        brokerOffset = -1;
        await Assert.That(await consumer.GetCommittedOffsetAsync(partition)).IsNull();
    }

    [Test]
    public async Task GetCommittedOffsetAsync_StaleMemberEpoch_UsesAggregateRequestTimeout()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        TaskCompletionSource rejoinStarted = SetupBlockingRejoinConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetchStaleAfterInitialSuccess(connection, new ConcurrentQueue<int>());

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            requestTimeoutMs: 100);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        _ = await Assert.That(async () => await consumer.GetCommittedOffsetAsync(
                new TopicPartition("test-topic", 1),
                CancellationToken.None))
            .Throws<KafkaTimeoutException>();
        await Assert.That(rejoinStarted.Task.IsCompleted).IsTrue();
    }

    [Test]
    public async Task GetCommittedOffsetAsync_StaleMemberEpoch_UsesDefaultApiTimeout()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        TaskCompletionSource rejoinStarted = SetupBlockingRejoinConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetchStaleAfterInitialSuccess(connection, new ConcurrentQueue<int>());

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            requestTimeoutMs: 5000,
            defaultApiTimeoutMs: 100);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        KafkaTimeoutException? exception = await Assert.That(async () => await consumer.GetCommittedOffsetAsync(
                new TopicPartition("test-topic", 1),
                CancellationToken.None))
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Api);
        await Assert.That(exception.Configured).IsEqualTo(TimeSpan.FromMilliseconds(100));
        await Assert.That(rejoinStarted.Task.IsCompleted).IsTrue();
    }

    [Test]
    public async Task GetCommittedOffsetAsync_StaleMemberEpoch_PreservesCallerCancellation()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        TaskCompletionSource rejoinStarted = SetupBlockingRejoinConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetchStaleAfterInitialSuccess(connection, new ConcurrentQueue<int>());

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        Task<long?> committed = consumer.GetCommittedOffsetAsync(
            new TopicPartition("test-topic", 1),
            cancellation.Token).AsTask();
        await rejoinStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        _ = await Assert.That(async () => await committed)
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task EnsureAssignmentAsync_AssignmentChangesBeforeRevocationDrain_UsesMatchingSnapshot()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetch(connection);

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        var revokedPartition = new TopicPartition("test-topic", 0);
        var assignedPartition = new TopicPartition("test-topic", 1);
        InvalidateCoordinatorAssignmentSnapshot(consumer);
        consumer.BeforeCoordinatorAssignmentSnapshotForTest = () =>
        {
            consumer.BeforeCoordinatorAssignmentSnapshotForTest = null;
            ProcessCoordinatorAssignment(coordinator, CreateAssignment(1));
        };

        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(consumer.Assignment).DoesNotContain(revokedPartition);
        await Assert.That(consumer.Assignment).Contains(assignedPartition);
        await Assert.That(GetFetchPositions(consumer)[assignedPartition]).IsEqualTo(20L);
    }

    [Test]
    public async Task EnsureAssignmentAsync_LateNewPartitionClassification_ReinitializesPosition()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetchWithoutCommits(connection);
        var requestedTimestamps = new ConcurrentQueue<long>();
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ListOffsetsRequest request = call.ArgAt<ListOffsetsRequest>(0);
                ListOffsetsRequestPartition partition = request.Topics[0].Partitions[0];
                requestedTimestamps.Enqueue(partition.Timestamp);
                int offset = partition.Timestamp == TopicPartitionTimestamp.Earliest ? 0 : 100;
                return ValueTask.FromResult(CreateListOffsetsResponse(partition.PartitionIndex, offset));
            });

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetResetNewPartitions: AutoOffsetReset.Earliest);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        var partition = new TopicPartition("test-topic", 0);
        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(100L);
        int staleFetchBufferEpoch = GetFetchBufferEpoch(consumer);
        PendingFetchData stalePendingFetch = CreateFetch(partition: 0, baseOffset: 100, value: "stale-pending");
        PendingFetchData stalePrefetchedFetch = CreateFetch(partition: 0, baseOffset: 101, value: "stale-prefetched");
        GetPendingFetches(consumer).Enqueue(stalePendingFetch);
        await Assert.That(GetPrefetchBuffer(consumer).TryWrite(stalePrefetchedFetch)).IsTrue();
        SetPrefetchedBytes(
            consumer,
            KafkaConsumer<string, string>.EstimatePendingFetchBytes(stalePrefetchedFetch));

        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        ProcessCoordinatorAssignment(
            coordinator,
            CreateAssignmentWithNewPartitions([0], [0]));
        await consumer.EnsureAssignmentAsync(CancellationToken.None);
        PendingFetchData staleInFlightFetch = CreateFetch(partition: 0, baseOffset: 102, value: "stale-in-flight");
        await WritePrefetchedItemsAsync(consumer, [staleInFlightFetch], staleFetchBufferEpoch);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        (IReadOnlySet<TopicPartition> _, int _, HashSet<TopicPartition>? _, HashSet<TopicPartition> pendingClassifications, Dictionary<TopicPartition, long>? _) =
            await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(CancellationToken.None);

        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(0L);
        await Assert.That(GetPendingFetches(consumer)).IsEmpty();
        await Assert.That(GetPrefetchBuffer(consumer).TryRead(out _)).IsFalse();
        await Assert.That(GetPrefetchedBytes(consumer)).IsEqualTo(0L);
        await Assert.That(requestedTimestamps).IsEquivalentTo(
            [TopicPartitionTimestamp.Latest, TopicPartitionTimestamp.Earliest]);
        await Assert.That(pendingClassifications).IsEmpty();
    }

    [Test]
    public async Task EnsureAssignmentAsync_LateClassificationWithoutPolicy_PreservesPositionAndBuffers()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetchWithoutCommits(connection);
        var requestedTimestamps = new ConcurrentQueue<long>();
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ListOffsetsRequest request = call.ArgAt<ListOffsetsRequest>(0);
                ListOffsetsRequestPartition partition = request.Topics[0].Partitions[0];
                requestedTimestamps.Enqueue(partition.Timestamp);
                return ValueTask.FromResult(CreateListOffsetsResponse(partition.PartitionIndex, 100));
            });

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        var partition = new TopicPartition("test-topic", 0);
        PendingFetchData pendingFetch = CreateFetch(partition: 0, baseOffset: 100, value: "pending");
        PendingFetchData prefetchedFetch = CreateFetch(partition: 0, baseOffset: 101, value: "prefetched");
        GetPendingFetches(consumer).Enqueue(pendingFetch);
        await Assert.That(GetPrefetchBuffer(consumer).TryWrite(prefetchedFetch)).IsTrue();
        SetPrefetchedBytes(
            consumer,
            KafkaConsumer<string, string>.EstimatePendingFetchBytes(prefetchedFetch));

        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        ProcessCoordinatorAssignment(coordinator, CreateAssignmentWithNewPartitions([0], [0]));
        await consumer.EnsureAssignmentAsync(CancellationToken.None);
        (IReadOnlySet<TopicPartition> _, int _, HashSet<TopicPartition>? _, HashSet<TopicPartition> pendingClassifications, Dictionary<TopicPartition, long>? _) =
            await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(CancellationToken.None);

        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(100L);
        await Assert.That(GetPendingFetches(consumer)).Contains(pendingFetch);
        await Assert.That(GetPrefetchBuffer(consumer).TryRead(out PendingFetchData? retainedPrefetch)).IsTrue();
        await Assert.That(retainedPrefetch).IsSameReferenceAs(prefetchedFetch);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsFalse();
        await Assert.That(requestedTimestamps).IsEquivalentTo([TopicPartitionTimestamp.Latest]);
        await Assert.That(pendingClassifications).IsEmpty();

        retainedPrefetch!.Dispose();
        SetPrefetchedBytes(consumer, 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(30_000)]
    public async Task EnsureAssignmentAsync_ResetOffsets_BatchesByBrokerAndSendsConcurrently(
        bool manualAssignment,
        CancellationToken testTimeout)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection firstConnection = Substitute.For<IKafkaConnection>();
        IKafkaConnection secondConnection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, firstConnection);
        connectionPool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(secondConnection));
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.Metadata.Update(CreateOffsetResetMetadata(0, 0, 1, 1));
        metadataManager.SetApiVersion(ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion, ListOffsetsRequest.HighestSupportedVersion);
        SetupFindCoordinator(firstConnection);
        SetupConsumerGroupHeartbeat(firstConnection, CreateAssignment(0, 1, 2, 3));
        firstConnection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateOffsetFetchResponse((0, -1), (1, -1), (2, -1), (3, -1))));

        var requests = new ConcurrentQueue<ListOffsetsRequest>();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        firstConnection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ListOffsetsRequest request = call.ArgAt<ListOffsetsRequest>(0);
                requests.Enqueue(request);
                firstStarted.TrySetResult();
                return CompleteFirstAsync(request, call.ArgAt<CancellationToken>(2));
            });
        secondConnection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ListOffsetsRequest request = call.ArgAt<ListOffsetsRequest>(0);
                requests.Enqueue(request);
                secondStarted.TrySetResult();
                return ValueTask.FromResult(CreateOffsetResetResponse(request,
                    static partition => (100 + partition.PartitionIndex, ErrorCode.None)));
            });
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager,
            autoOffsetReset: AutoOffsetReset.Earliest);
        if (manualAssignment)
        {
            consumer.Assign(new TopicPartition("test-topic", 0), new TopicPartition("test-topic", 1),
                new TopicPartition("test-topic", 2), new TopicPartition("test-topic", 3));
        }
        else
        {
            consumer.Subscribe("test-topic");
        }

        Task initialization = consumer.EnsureAssignmentAsync(testTimeout).AsTask();
        try
        {
            await firstStarted.Task.WaitAsync(testTimeout);
            // This completes only if the second broker is contacted before the first responds.
            await secondStarted.Task.WaitAsync(testTimeout);
            await Assert.That(initialization.IsCompleted).IsFalse();
            await Assert.That(requests.Count).IsEqualTo(2);
            foreach (ListOffsetsRequest request in requests)
            {
                await Assert.That(request.Topics.Count).IsEqualTo(1);
                await Assert.That(request.Topics[0].Partitions.Count).IsEqualTo(2);
                foreach (ListOffsetsRequestPartition partition in request.Topics[0].Partitions)
                {
                    await Assert.That(partition.Timestamp).IsEqualTo(TopicPartitionTimestamp.Earliest);
                }
            }
        }
        finally
        {
            releaseFirst.TrySetResult();
            await initialization;
        }

        for (int partition = 0; partition < 4; partition++)
        {
            await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", partition)])
                .IsEqualTo(100L + partition);
        }

        async ValueTask<ListOffsetsResponse> CompleteFirstAsync(
            ListOffsetsRequest request, CancellationToken cancellationToken)
        {
            await releaseFirst.Task.WaitAsync(cancellationToken);
            return CreateOffsetResetResponse(request,
                static partition => (100 + partition.PartitionIndex, ErrorCode.None));
        }
    }

    [Test]
    public async Task EnsureAssignmentAsync_ByDuration_BatchesLatestFallbackOnlyForUnmatchedPartitions()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.Metadata.Update(CreateOffsetResetMetadata(0, 0, 0));
        metadataManager.SetApiVersion(ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion, ListOffsetsRequest.HighestSupportedVersion);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0, 1, 2));
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateOffsetFetchResponse((0, -1), (1, -1), (2, -1))));
        var requests = new List<ListOffsetsRequest>();
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ListOffsetsRequest request = call.ArgAt<ListOffsetsRequest>(0);
                requests.Add(request);
                return ValueTask.FromResult(CreateOffsetResetResponse(request,
                    static partition => (partition.Timestamp == TopicPartitionTimestamp.Latest
                        ? 200 + partition.PartitionIndex
                        : partition.PartitionIndex == 0 ? 50 : -1, ErrorCode.None)));
            });
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager,
            autoOffsetReset: AutoOffsetReset.ByDuration, autoOffsetResetDuration: TimeSpan.FromMinutes(1));
        consumer.Subscribe("test-topic");

        await consumer.EnsureAssignmentAsync(CancellationToken.None);

        await Assert.That(requests.Count).IsEqualTo(2);
        await Assert.That(requests[0].Topics[0].Partitions.Select(static partition => partition.PartitionIndex))
            .IsEquivalentTo([0, 1, 2]);
        await Assert.That(requests[0].Topics[0].Partitions.All(static partition => partition.Timestamp >= 0)).IsTrue();
        await Assert.That(requests[1].Topics[0].Partitions.Select(static partition => partition.PartitionIndex))
            .IsEquivalentTo([1, 2]);
        await Assert.That(requests[1].Topics[0].Partitions.All(
            static partition => partition.Timestamp == TopicPartitionTimestamp.Latest)).IsTrue();
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", 0)]).IsEqualTo(50L);
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", 1)]).IsEqualTo(201L);
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", 2)]).IsEqualTo(202L);
    }

    [Test]
    public async Task ResolveSpecialOffsetsAsync_RetriesOnlyFailedPartitionAtNewLeader()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection firstConnection = Substitute.For<IKafkaConnection>();
        IKafkaConnection secondConnection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, firstConnection);
        connectionPool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(secondConnection));
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion, ListOffsetsRequest.HighestSupportedVersion);
        SetMetadataApiVersion(metadataManager);
        firstConnection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateOffsetResetMetadata(0, 1)));
        var requests = new List<(int Broker, ListOffsetsRequest Request)>();
        firstConnection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ListOffsetsRequest request = call.ArgAt<ListOffsetsRequest>(0);
                requests.Add((0, request));
                return ValueTask.FromResult(CreateOffsetResetResponse(request,
                    static partition => partition.PartitionIndex == 0
                        ? (100, ErrorCode.None) : (-1, ErrorCode.NotLeaderOrFollower)));
            });
        secondConnection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ListOffsetsRequest request = call.ArgAt<ListOffsetsRequest>(0);
                requests.Add((1, request));
                return ValueTask.FromResult(CreateOffsetResetResponse(request,
                    static _ => (200, ErrorCode.None)));
            });
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager,
            retryBackoffMs: 0, retryBackoffMaxMs: 0);
        var partitions = new List<TopicPartition> { new("test-topic", 0), new("test-topic", 1) };
        consumer.IncrementalAssign(partitions.Select(static partition =>
            new TopicPartitionOffset(partition.Topic, partition.Partition, 10)));
        consumer.SeekToBeginning(partitions.ToArray());

        await InvokeResolveSpecialOffsetsAsync(consumer, partitions);

        await Assert.That(requests.Count).IsEqualTo(2);
        await Assert.That(requests[0].Broker).IsEqualTo(0);
        await Assert.That(requests[0].Request.Topics[0].Partitions.Count).IsEqualTo(2);
        await Assert.That(requests[1].Broker).IsEqualTo(1);
        await Assert.That(requests[1].Request.Topics[0].Partitions.Select(static partition => partition.PartitionIndex))
            .IsEquivalentTo([1]);
        await Assert.That(GetFetchPositions(consumer)[partitions[0]]).IsEqualTo(100L);
        await Assert.That(GetFetchPositions(consumer)[partitions[1]]).IsEqualTo(200L);
    }

    [Test]
    public async Task ResolveSpecialOffsetsAsync_BatchesMixedSentinelsAndPreservesConcurrentSeek()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.Metadata.Update(CreateOffsetResetMetadata(0, 0, 0));
        metadataManager.SetApiVersion(ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion, ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        var partitions = Enumerable.Range(0, 3).Select(static partition => new TopicPartition("test-topic", partition)).ToList();
        consumer.IncrementalAssign(partitions.Select(static partition =>
            new TopicPartitionOffset(partition.Topic, partition.Partition, 10)));
        consumer.SeekToBeginning(partitions[0], partitions[2]);
        consumer.SeekToEnd(partitions[1]);
        var requests = new List<ListOffsetsRequest>();
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ListOffsetsRequest request = call.ArgAt<ListOffsetsRequest>(0);
                requests.Add(request);
                consumer.Seek(new TopicPartitionOffset("test-topic", 2, 42));
                return ValueTask.FromResult(CreateOffsetResetResponse(request,
                    static partition => (100 + partition.PartitionIndex, ErrorCode.None)));
            });

        await InvokeResolveSpecialOffsetsAsync(consumer, partitions);

        await Assert.That(requests.Count).IsEqualTo(1);
        await Assert.That(requests[0].Topics[0].Partitions.Select(static partition => partition.Timestamp))
            .IsEquivalentTo([TopicPartitionTimestamp.Earliest, TopicPartitionTimestamp.Latest, TopicPartitionTimestamp.Earliest]);
        await Assert.That(GetFetchPositions(consumer)[partitions[0]]).IsEqualTo(100L);
        await Assert.That(GetFetchPositions(consumer)[partitions[1]]).IsEqualTo(101L);
        await Assert.That(GetFetchPositions(consumer)[partitions[2]]).IsEqualTo(42L);
    }

    [Test]
    public async Task EnsureAssignmentAsync_ResetPartitionError_PublishesOtherSuccessfulPartitions()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion, ListOffsetsRequest.HighestSupportedVersion);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignmentWithNewPartitions([0, 1], [0, 1]));
        SetupOffsetFetchWithoutCommits(connection);
        var requests = new List<ListOffsetsRequest>();
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ListOffsetsRequest request = call.ArgAt<ListOffsetsRequest>(0);
                requests.Add(request);
                return ValueTask.FromResult(CreateOffsetResetResponse(request,
                    static partition => partition.PartitionIndex == 0
                        ? (-1, ErrorCode.TopicAuthorizationFailed) : (200, ErrorCode.None)));
            });
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager,
            autoOffsetReset: AutoOffsetReset.Earliest,
            autoOffsetResetNewPartitions: AutoOffsetReset.Earliest);
        consumer.Subscribe("test-topic");

        KafkaException? exception = await Assert.That(async () => await consumer.EnsureAssignmentAsync(CancellationToken.None))
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
        await Assert.That(requests.Count).IsEqualTo(1);
        await Assert.That(GetFetchPositions(consumer)).DoesNotContainKey(new TopicPartition("test-topic", 0));
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", 1)]).IsEqualTo(200L);
        (IReadOnlySet<TopicPartition> _, int _, HashSet<TopicPartition>? _, HashSet<TopicPartition> pendingClassifications, Dictionary<TopicPartition, long>? _) =
            await GetCoordinator(consumer).GetAssignmentSnapshotAndDrainRevocationsAsync(CancellationToken.None);
        await Assert.That(pendingClassifications).IsEquivalentTo([new TopicPartition("test-topic", 0)]);
    }

    [Test]
    [Timeout(30_000)]
    public async Task ResolveSpecialOffsetsAsync_CancellationReachesAllBrokers(CancellationToken testTimeout)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.Metadata.Update(CreateOffsetResetMetadata(0, 1));
        metadataManager.SetApiVersion(ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion, ListOffsetsRequest.HighestSupportedVersion);
        var requestsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int startedCount = 0;
        int canceledCount = 0;
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call => WaitForCancellationAsync(call.ArgAt<CancellationToken>(2)));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        var partitions = new List<TopicPartition> { new("test-topic", 0), new("test-topic", 1) };
        consumer.IncrementalAssign(partitions.Select(static partition =>
            new TopicPartitionOffset(partition.Topic, partition.Partition, 10)));
        consumer.SeekToBeginning(partitions.ToArray());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(testTimeout);
        Task resolution = InvokeResolveSpecialOffsetsAsync(consumer, partitions, cancellation.Token).AsTask();
        await requestsStarted.Task.WaitAsync(testTimeout);

        cancellation.Cancel();
        _ = await Assert.That(async () => await resolution).Throws<OperationCanceledException>();

        await Assert.That(canceledCount).IsEqualTo(2);
        foreach (TopicPartition partition in partitions)
        {
            await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(TopicPartitionTimestamp.Earliest);
        }

        async ValueTask<ListOffsetsResponse> WaitForCancellationAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref startedCount) == 2)
            {
                requestsStarted.TrySetResult();
            }

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Cancellation wait completed without cancellation");
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref canceledCount);
                throw;
            }
        }
    }

    [Test]
    public async Task EnsureAssignmentAsync_PartialInitializationFailure_AcknowledgesSuccessfulPartitions()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);

        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(
            connection,
            CreateAssignmentWithNewPartitions([0, 1], [0, 1]));
        SetupOffsetFetchWithSingleCommit(connection, committedPartition: 0, committedOffset: 10);
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<ListOffsetsResponse>>(_ => throw new KafkaException(
                ErrorCode.InvalidRequest,
                "Injected ListOffsets failure"));

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetResetNewPartitions: AutoOffsetReset.Earliest);
        consumer.Subscribe("test-topic");

        _ = await Assert.That(async () => await consumer.EnsureAssignmentAsync(CancellationToken.None))
            .Throws<KafkaException>();

        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        (IReadOnlySet<TopicPartition> _, int _, HashSet<TopicPartition>? _, HashSet<TopicPartition> pendingClassifications, Dictionary<TopicPartition, long>? _) =
            await coordinator.GetAssignmentSnapshotAndDrainRevocationsAsync(CancellationToken.None);

        await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", 0)]).IsEqualTo(10L);
        await Assert.That(pendingClassifications).IsEquivalentTo(
            [new TopicPartition("test-topic", 1)]);
    }

    [Test]
    [Timeout(30_000)]
    public async Task EnsureAssignmentAsync_RevocationCommitPending_WaitsForCommit(
        CancellationToken testTimeout)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.OffsetCommit,
            OffsetCommitRequest.LowestSupportedVersion,
            9);
        SetupFindCoordinator(connection);
        SetupConsumerGroupHeartbeat(connection, CreateAssignment(0));
        SetupOffsetFetch(connection);
        var commitStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCommit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        OffsetCommitRequest? commitRequest = null;
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call => BlockOffsetCommitAsync(
                call.ArgAt<OffsetCommitRequest>(0),
                call.ArgAt<CancellationToken>(2)));

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            offsetCommitMode: OffsetCommitMode.Auto);
        consumer.Subscribe("test-topic");
        await consumer.EnsureAssignmentAsync(testTimeout);
        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        var revokedPartition = new TopicPartition("test-topic", 0);
        var assignedPartition = new TopicPartition("test-topic", 1);
        consumer.StoreOffset(new TopicPartitionOffset(revokedPartition.Topic, revokedPartition.Partition, 10));

        object revokedResult = ProcessCoordinatorAssignment(coordinator, CreateAssignment(1));
        Task listenerTask = FireConsumerProtocolRebalanceListenersAsync(
            coordinator,
            revokedResult,
            testTimeout).AsTask();
        await commitStarted.Task.WaitAsync(testTimeout);
        Task assignmentTask = consumer.EnsureAssignmentAsync(testTimeout).AsTask();

        await Assert.That(assignmentTask.IsCompleted).IsFalse();
        await Assert.That(consumer.Assignment).Contains(revokedPartition);

        releaseCommit.TrySetResult(true);
        await listenerTask;
        await assignmentTask;

        await Assert.That(commitRequest).IsNotNull();
        await Assert.That(consumer.Assignment).DoesNotContain(revokedPartition);
        await Assert.That(consumer.Assignment).Contains(assignedPartition);

        async ValueTask<OffsetCommitResponse> BlockOffsetCommitAsync(
            OffsetCommitRequest request,
            CancellationToken cancellationToken)
        {
            commitRequest = request;
            commitStarted.TrySetResult(true);
            await releaseCommit.Task.WaitAsync(cancellationToken);
            return new OffsetCommitResponse { Topics = [] };
        }
    }

    [Test]
    public async Task CoordinatorRevocationFetchClear_ConcurrentQueueAndDrain_KeepsPendingFlagConsistent()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var tasks = new List<Task>();

        for (int i = 0; i < 500; i++)
        {
            var partition = new TopicPartition("test-topic", i);
            tasks.Add(Task.Run(() => QueueCoordinatorRevokedPartitionsForFetchClear(consumer, [partition])));
            tasks.Add(Task.Run(() => ClearFetchBufferForPendingCoordinatorRevocations(consumer)));
        }

        await Task.WhenAll(tasks);

        ConcurrentDictionary<TopicPartition, long> pendingRevocations = GetCoordinatorRevokedPartitionsPendingFetchClear(consumer);
        int pendingFlag = GetCoordinatorRevokedPartitionsPendingFetchClearPending(consumer);

        await Assert.That(pendingFlag == 1 || pendingRevocations.IsEmpty).IsTrue();

        while (ClearFetchBufferForPendingCoordinatorRevocations(consumer))
        {
        }

        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClear(consumer)).IsEmpty();
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClearPending(consumer)).IsEqualTo(0);
    }

    [Test]
    public async Task IncrementalAssign_InvalidatesInFlightFetchOnlyForRepositionedPartition()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var repositioned = new TopicPartition("test-topic", 0);
        var retained = new TopicPartition("test-topic", 1);
        consumer.Assign(repositioned, retained);
        int fetchEpoch = GetFetchBufferEpoch(consumer);

        consumer.IncrementalAssign([new("test-topic", 0, 42), new("test-topic", 1, -1)]);

        await Assert.That(ShouldDropStaleFetchPartition(consumer, repositioned, fetchEpoch)).IsTrue();
        await Assert.That(ShouldDropStaleFetchPartition(consumer, retained, fetchEpoch)).IsFalse();
    }

    [Test]
    public async Task PendingFetchClear_MissingMarkers_RepairsAndDrains()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 0)]);

        GetCoordinatorRevokedPartitionsPendingFetchClear(consumer)[partition] = 0;

        Dictionary<int, List<TopicPartition>> filtered = ExcludePartitionsPendingFetchClear(
            consumer,
            new Dictionary<int, List<TopicPartition>> { [0] = [partition] });

        await Assert.That(filtered).IsEmpty();
        await Assert.That(ShouldDropStaleFetchPartition(consumer, partition, GetFetchBufferEpoch(consumer))).IsTrue();
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClearMarkerPresent(consumer)).IsEqualTo(1);
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClearPending(consumer)).IsEqualTo(1);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClear(consumer)).IsEmpty();
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClearMarkerPresent(consumer)).IsEqualTo(0);
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClearPending(consumer)).IsEqualTo(0);
    }

    [Test]
    public async Task PendingFetchClear_MissingPendingFlag_RepairsAndDrains()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 0)]);

        GetCoordinatorRevokedPartitionsPendingFetchClear(consumer)[partition] = 0;
        SetCoordinatorRevokedPartitionsPendingFetchClearMarkerPresent(consumer, 1);

        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClearPending(consumer)).IsEqualTo(0);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClear(consumer)).IsEmpty();
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClearMarkerPresent(consumer)).IsEqualTo(0);
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClearPending(consumer)).IsEqualTo(0);
    }

    [Test]
    public async Task PendingFetchClear_StagedDivergence_WaitsForCompletion()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 0)]);

        StageDivergingEpochReset(
            consumer,
            partition,
            endOffset: 42,
            epoch: 7,
            GetFetchBufferEpoch(consumer));

        // Recovery must restore a missing marker without making a staged reset drainable
        // before the fetch response is complete.
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClearMarkerPresent(consumer)).IsEqualTo(1);
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClearPending(consumer)).IsEqualTo(0);
        int batchIterationVersion = GetBatchIterationVersion(consumer);
        SetCoordinatorRevokedPartitionsPendingFetchClearMarkerPresent(consumer, 0);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsFalse();
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClearMarkerPresent(consumer)).IsEqualTo(1);
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClearPending(consumer)).IsEqualTo(0);
        await Assert.That(GetBatchIterationVersion(consumer)).IsEqualTo(batchIterationVersion + 2);
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClear(consumer)).ContainsKey(partition);

        CompleteDivergingEpochResets(consumer);

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClear(consumer)).IsEmpty();
    }

    [Test]
    public async Task PendingFetchClear_CompletedDivergence_RepairsLostPendingFlag()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 0)]);

        StageDivergingEpochReset(
            consumer,
            partition,
            endOffset: 42,
            epoch: 7,
            GetFetchBufferEpoch(consumer));
        CompleteDivergingEpochResets(consumer);
        SetCoordinatorRevokedPartitionsPendingFetchClearPending(consumer, 0);

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClear(consumer)).IsEmpty();
    }

    [Test]
    public async Task PendingFetchClear_MultipleStagedBatches_WaitsForAllCompletions()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var first = new TopicPartition("test-topic", 0);
        var second = new TopicPartition("test-topic", 1);
        consumer.IncrementalAssign(
        [
            new TopicPartitionOffset(first.Topic, first.Partition, 0),
            new TopicPartitionOffset(second.Topic, second.Partition, 0)
        ]);

        StageDivergingEpochReset(consumer, first, 42, 7, GetFetchBufferEpoch(consumer));
        StageDivergingEpochReset(consumer, second, 84, 8, GetFetchBufferEpoch(consumer));

        CompleteDivergingEpochResets(consumer);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsFalse();

        CompleteDivergingEpochResets(consumer);
        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
        await Assert.That(GetCoordinatorRevokedPartitionsPendingFetchClear(consumer)).IsEmpty();
    }

    [Test]
    public async Task IncrementalUnassign_InvalidatesOnlyRemovedPartitionFetches()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var removedPartition = new TopicPartition("test-topic", 0);
        var retainedPartition = new TopicPartition("test-topic", 1);
        consumer.IncrementalAssign(
        [
            new TopicPartitionOffset(removedPartition.Topic, removedPartition.Partition, 0),
            new TopicPartitionOffset(retainedPartition.Topic, retainedPartition.Partition, 0)
        ]);
        int globalMinimumEpoch = GetMinimumFetchBufferEpoch(consumer);
        ConcurrentDictionary<TopicPartition, int> partitionMinimumEpochs = GetMinimumFetchBufferEpochsByPartition(consumer);
        int? removedEpoch = GetPartitionMinimumEpoch(partitionMinimumEpochs, removedPartition);
        int? retainedEpoch = GetPartitionMinimumEpoch(partitionMinimumEpochs, retainedPartition);

        consumer.IncrementalUnassign([removedPartition]);

        await Assert.That(GetMinimumFetchBufferEpoch(consumer)).IsEqualTo(globalMinimumEpoch);
        await Assert.That(GetPartitionMinimumEpoch(partitionMinimumEpochs, removedPartition)).IsNotEqualTo(removedEpoch);
        await Assert.That(GetPartitionMinimumEpoch(partitionMinimumEpochs, retainedPartition)).IsEqualTo(retainedEpoch);
    }

    [Test]
    public async Task PendingRevocationDrain_InvalidatesOnlyAffectedPartitionFetches()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var divergingPartition = new TopicPartition("test-topic", 0);
        var revokedPartition = new TopicPartition("test-topic", 1);
        var retainedPartition = new TopicPartition("test-topic", 2);
        consumer.IncrementalAssign(
        [
            new TopicPartitionOffset(divergingPartition.Topic, divergingPartition.Partition, 0),
            new TopicPartitionOffset(revokedPartition.Topic, revokedPartition.Partition, 0),
            new TopicPartitionOffset(retainedPartition.Topic, retainedPartition.Partition, 0)
        ]);
        StageDivergingEpochReset(
            consumer,
            divergingPartition,
            endOffset: 42,
            epoch: 7,
            GetFetchBufferEpoch(consumer));
        CompleteDivergingEpochResets(consumer);
        QueueCoordinatorRevokedPartitionsForFetchClear(consumer, [revokedPartition]);
        int globalMinimumEpoch = GetMinimumFetchBufferEpoch(consumer);
        ConcurrentDictionary<TopicPartition, int> partitionMinimumEpochs = GetMinimumFetchBufferEpochsByPartition(consumer);
        int? divergingEpoch = GetPartitionMinimumEpoch(partitionMinimumEpochs, divergingPartition);
        int? revokedEpoch = GetPartitionMinimumEpoch(partitionMinimumEpochs, revokedPartition);
        int? retainedEpoch = GetPartitionMinimumEpoch(partitionMinimumEpochs, retainedPartition);

        await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();

        await Assert.That(GetMinimumFetchBufferEpoch(consumer)).IsEqualTo(globalMinimumEpoch);
        await Assert.That(GetPartitionMinimumEpoch(partitionMinimumEpochs, divergingPartition)).IsNotEqualTo(divergingEpoch);
        await Assert.That(GetPartitionMinimumEpoch(partitionMinimumEpochs, revokedPartition)).IsNotEqualTo(revokedEpoch);
        await Assert.That(GetPartitionMinimumEpoch(partitionMinimumEpochs, retainedPartition)).IsEqualTo(retainedEpoch);
    }

    private static int? GetPartitionMinimumEpoch(
        ConcurrentDictionary<TopicPartition, int> partitionMinimumEpochs,
        TopicPartition partition)
    {
        return partitionMinimumEpochs.TryGetValue(partition, out int epoch) ? epoch : null;
    }

    [Test]
    public async Task RemovePartitionState_RemovesPartitionFetchEpochMinimum()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var removedPartition = new TopicPartition("test-topic", 0);
        var retainedPartition = new TopicPartition("test-topic", 1);
        ConcurrentDictionary<TopicPartition, int> minimumEpochs = GetMinimumFetchBufferEpochsByPartition(consumer);
        minimumEpochs[removedPartition] = 2;
        minimumEpochs[retainedPartition] = 3;

        RemovePartitionState(consumer, [removedPartition]);

        await Assert.That(minimumEpochs.ContainsKey(removedPartition)).IsFalse();
        await Assert.That(minimumEpochs[retainedPartition]).IsEqualTo(3);
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(5)]
    public async Task WritePrefetchedItemsAsync_OverlappingResponsesPublishEachOffsetOnce(int secondRecordCount)
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        consumer.IncrementalAssign([new TopicPartitionOffset("test-topic", 0, 0)]);
        // Both responses finish parsing before either is published, as can happen
        // when a partition changes its fetch destination from leader to follower.
        PendingFetchData first = CreateFetchWithRecords(3);
        PendingFetchData overlapping = CreateFetchWithRecords(secondRecordCount);
        await WritePrefetchedItemsAsync(consumer, [first]);
        await WritePrefetchedItemsAsync(consumer, [overlapping]);

        Func<PendingFetchData, bool> flushPositions = consumer.GetType().GetMethod("FlushConsumedPositions", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<PendingFetchData, bool>>(consumer);
        var offsets = new List<long>();
        while (GetPrefetchBuffer(consumer).TryRead(out PendingFetchData? pending))
        {
            using (pending)
            {
                while (pending.MoveNext())
                {
                    offsets.Add(pending.CurrentBaseOffset + pending.CurrentRecord.OffsetDelta);
                }

                flushPositions(pending);
            }
        }

        SetPrefetchedBytes(consumer, 0);
        int expectedCount = Math.Max(3, secondRecordCount);
        await Assert.That(offsets.SequenceEqual(Enumerable.Range(0, expectedCount).Select(static value => (long)value))).IsTrue();
        await Assert.That(offsets.Count).IsEqualTo(expectedCount);
        await Assert.That(consumer.GetPosition(new TopicPartition("test-topic", 0))).IsEqualTo((long)expectedCount);
    }

    [Test]
    public async Task WritePrefetchedItemsAsync_DropsUnassignedPartitionsBeforeAdvancingFetchPosition()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var revokedPartition = new TopicPartition("test-topic", 0);
        var retainedPartition = new TopicPartition("test-topic", 1);
        PendingFetchData revokedFetch = CreateFetch(partition: 0, baseOffset: 10, value: "revoked-prefetch");
        PendingFetchData retainedFetch = CreateFetch(partition: 1, baseOffset: 20, value: "retained-prefetch");

        consumer.IncrementalAssign([new TopicPartitionOffset("test-topic", 1, 20)]);

        await WritePrefetchedItemsAsync(consumer, [revokedFetch, retainedFetch]);

        ConcurrentDictionary<TopicPartition, long> fetchPositions = GetFetchPositions(consumer);
        await Assert.That(fetchPositions.ContainsKey(revokedPartition)).IsFalse();
        await Assert.That(fetchPositions[retainedPartition]).IsEqualTo(21L);
        await Assert.That(GetPrefetchBuffer(consumer).TryRead(out PendingFetchData? prefetched)).IsTrue();
        await Assert.That(prefetched!.TopicPartition).IsEqualTo(retainedPartition);
        await Assert.That(GetPrefetchBuffer(consumer).TryRead(out _)).IsFalse();

        prefetched.Dispose();
        SetPrefetchedBytes(consumer, 0);
    }

    [Test]
    public async Task WritePrefetchedItemsAsync_StaleEpochAfterSeek_DropsWithoutAdvancingFetchPosition()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var partition = new TopicPartition("test-topic", 0);

        consumer.IncrementalAssign([new TopicPartitionOffset("test-topic", 0, 0)]);
        int staleEpoch = GetFetchBufferEpoch(consumer);
        PendingFetchData staleFetch = CreateFetch(partition: 0, baseOffset: 1_999_999, value: "stale-prefetch");
        consumer.SeekToBeginning(partition);

        await WritePrefetchedItemsAsync(consumer, [staleFetch], staleEpoch);

        ConcurrentDictionary<TopicPartition, long> fetchPositions = GetFetchPositions(consumer);
        await Assert.That(fetchPositions[partition]).IsEqualTo(TopicPartitionTimestamp.Earliest);
        await Assert.That(GetPrefetchBuffer(consumer).TryRead(out _)).IsFalse();
        await Assert.That(GetPrefetchedBytes(consumer)).IsEqualTo(0L);
    }

    [Test]
    public async Task WritePrefetchedItemsAsync_SeekWhileWaitingToWrite_DropsStaleFetch()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 0)]);

        MpscFetchBuffer prefetchBuffer = GetPrefetchBuffer(consumer);
        while (true)
        {
            PendingFetchData filler = CreateFetch(partition: 0, baseOffset: 0, value: "filler");
            if (prefetchBuffer.TryWrite(filler))
            {
                continue;
            }

            filler.Dispose();
            break;
        }

        int staleEpoch = GetFetchBufferEpoch(consumer);
        PendingFetchData staleFetch = CreateFetch(partition: 0, baseOffset: 1_999_999, value: "stale-prefetch");
        Task writeTask = StartWritePrefetchedItemsAsync(consumer, [staleFetch], staleEpoch).AsTask();

        await Assert.That(writeTask.IsCompleted).IsFalse();

        consumer.SeekToBeginning(partition);
        await writeTask.WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(TopicPartitionTimestamp.Earliest);
        await Assert.That(prefetchBuffer.TryRead(out _)).IsFalse();
        SetPrefetchedBytes(consumer, 0);
    }

    [Test]
    public async Task WritePrefetchedItemsAsync_CancellationDisposesUnpublishedSharedMemory()
    {
        await using KafkaConsumer<string, string> consumer = CreateConsumer();
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 0)]);

        MpscFetchBuffer prefetchBuffer = GetPrefetchBuffer(consumer);
        while (true)
        {
            PendingFetchData filler = CreateFetch(partition: 0, baseOffset: 0, value: "filler");
            if (prefetchBuffer.TryWrite(filler))
            {
                continue;
            }

            filler.Dispose();
            break;
        }

        var memory = new TrackingPooledMemory();
        var shared = RefCountedMemoryOwner.Create(memory, initialRefCount: 2);
        PendingFetchData first = CreateFetch(partition: 0, baseOffset: 10, value: "first");
        PendingFetchData second = CreateFetch(partition: 0, baseOffset: 11, value: "second");
        first.SetMemoryOwner(shared);
        second.SetMemoryOwner(shared);
        using var cts = new CancellationTokenSource();

        Task writeTask = StartWritePrefetchedItemsAsync(
            consumer,
            [first, second],
            GetFetchBufferEpoch(consumer),
            cts.Token).AsTask();
        await Assert.That(writeTask.IsCompleted).IsFalse();

        long positionWhileBlocked = GetFetchPositions(consumer)[partition];
        cts.Cancel();
        await Assert.That(async () => await writeTask).Throws<OperationCanceledException>();

        await Assert.That(memory.DisposeCount).IsEqualTo(1);
        await Assert.That(GetPrefetchedBytes(consumer)).IsEqualTo(0L);
        await Assert.That(positionWhileBlocked).IsEqualTo(0L);
    }

    [Test]
    public async Task TopicIdentityChange_ResetsPartitionsConcurrently()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetReset: AutoOffsetReset.ByDuration,
            autoOffsetResetDuration: TimeSpan.FromMinutes(1));
        consumer.IncrementalAssign(
        [
            new TopicPartitionOffset("test-topic", 0, 10),
            new TopicPartitionOffset("test-topic", 1, 20)
        ]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource<ListOffsetsResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int requestCount = 0;
        int firstPartition = -1;
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                int partition = call.ArgAt<ListOffsetsRequest>(0).Topics[0].Partitions[0].PartitionIndex;
                if (Interlocked.Increment(ref requestCount) != 1)
                {
                    return ValueTask.FromResult(CreateListOffsetsResponse(partition, 100 + partition));
                }

                firstPartition = partition;
                firstRequestStarted.TrySetResult();
                return new ValueTask<ListOffsetsResponse>(releaseFirstRequest.Task);
            });

        var recreatedTopicId = Guid.NewGuid();
        metadataManager.Metadata.Update(CreateMetadataResponse(recreatedTopicId, partitionCount: 2));
        Task recovery = InvokeHandleTopicIdentityChangesAsync(consumer).AsTask();

        await firstRequestStarted.Task;
        try
        {
            await Assert.That(Volatile.Read(ref requestCount)).IsEqualTo(2);
        }
        finally
        {
            releaseFirstRequest.TrySetResult(CreateListOffsetsResponse(firstPartition, 100 + firstPartition));
            await recovery;
        }

        await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", 0)]).IsEqualTo(100L);
        await Assert.That(GetFetchPositions(consumer)[new TopicPartition("test-topic", 1)]).IsEqualTo(101L);
        await Assert.That(GetObservedTopicIds(consumer)["test-topic"]).IsEqualTo(recreatedTopicId);
    }

    [Test]
    public async Task TopicIdentityChange_FailedResetKeepsWatermarkGenerationInvalid()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetReset: AutoOffsetReset.ByDuration,
            autoOffsetResetDuration: TimeSpan.FromMinutes(1));
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([
            new TopicPartitionOffset(partition.Topic, partition.Partition, 10)
        ]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<ListOffsetsResponse>>(_ => throw new KafkaException(
                ErrorCode.InvalidRequest,
                "Injected topic-identity reset failure"));

        metadataManager.Metadata.Update(CreateMetadataResponse(Guid.NewGuid(), partitionCount: 1));
        _ = await Assert.That(async () => await InvokeHandleTopicIdentityChangesAsync(consumer))
            .Throws<KafkaException>();

        await Assert.That(GetWatermarkAssignmentVersions(consumer)).DoesNotContainKey(partition);
    }

    [Test]
    public async Task TopicIdentityChange_ResetsBeforeRequestingRejoin()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetReset: AutoOffsetReset.ByDuration,
            autoOffsetResetDuration: TimeSpan.FromMinutes(1));
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([
            new TopicPartitionOffset(partition.Topic, partition.Partition, 10)
        ]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        ConsumerCoordinator coordinator = GetCoordinator(consumer);
        SetCoordinatorState(coordinator, CoordinatorState.Stable);
        var resetStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReset = new TaskCompletionSource<ListOffsetsResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                resetStarted.TrySetResult();
                return new ValueTask<ListOffsetsResponse>(releaseReset.Task);
            });

        metadataManager.Metadata.Update(CreateMetadataResponse(Guid.NewGuid(), partitionCount: 2));
        Task recovery = InvokeHandleTopicIdentityChangesAsync(consumer).AsTask();
        await resetStarted.Task;

        try
        {
            await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Stable);
            await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(10L);
        }
        finally
        {
            releaseReset.TrySetResult(CreateListOffsetsResponse(partition.Partition, 100));
            await recovery;
        }

        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(100L);
        await Assert.That(coordinator.State).IsEqualTo(CoordinatorState.Unjoined);
    }

    [Test]
    public async Task TopicIdentityChange_PreexistingRevocation_DoesNotSuppressReset()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetReset: AutoOffsetReset.Earliest);
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([
            new TopicPartitionOffset(partition.Topic, partition.Partition, 10)
        ]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        QueueCoordinatorRevokedPartitionsForFetchClear(consumer, [partition]);
        metadataManager.Metadata.Update(CreateMetadataResponse(Guid.NewGuid(), partitionCount: 2));

        await InvokeHandleTopicIdentityChangesAsync(consumer);

        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(-2L);
    }

    [Test]
    public async Task TopicIdentityChange_ExplicitSeekMarker_DoesNotGetClaimed()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([
            new TopicPartitionOffset(partition.Topic, partition.Partition, 10)
        ]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        GetPendingFetches(consumer).Enqueue(
            CreateFetch(partition: partition.Partition, baseOffset: 10, value: "stale"));
        consumer.SeekToBeginning(partition);
        metadataManager.Metadata.Update(CreateMetadataResponse(Guid.NewGuid(), partitionCount: 2));

        await InvokeHandleTopicIdentityChangesAsync(consumer);

        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(TopicPartitionTimestamp.Earliest);
    }

    [Test]
    [Arguments(true, TopicPartitionTimestamp.Earliest, 40L)]
    [Arguments(false, TopicPartitionTimestamp.Latest, 90L)]
    public async Task SeekToBeginningOrEnd_ResolvesThroughListOffsetsBeforeFetch(
        bool seekToBeginning,
        long expectedTimestamp,
        long resolvedOffset)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 60)]);

        var requestedTimestamps = new List<long>();
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requestedTimestamps.Add(call.ArgAt<ListOffsetsRequest>(0).Topics[0].Partitions[0].Timestamp);
                return ValueTask.FromResult(CreateListOffsetsResponse(partition.Partition, resolvedOffset));
            });

        // The log start offset (40 here) is not 0 once retention or DeleteRecords removed the
        // first records: the seek must not land on offset 0.
        if (seekToBeginning)
        {
            consumer.SeekToBeginning(partition);
        }
        else
        {
            consumer.SeekToEnd(partition);
        }

        await InvokeResolveSpecialOffsetsAsync(consumer, [partition]);

        await Assert.That(requestedTimestamps).IsEquivalentTo([expectedTimestamp]);
        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(resolvedOffset);
        await Assert.That(consumer.GetPosition(partition)).IsEqualTo(resolvedOffset);
    }

    [Test]
    public async Task SeekToBeginning_SeekWhileResolving_KeepsLaterSeek()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 60)]);

        // The application seeks again while the earliest offset is being resolved.
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                consumer.Seek(new TopicPartitionOffset(partition.Topic, partition.Partition, 42));
                return ValueTask.FromResult(CreateListOffsetsResponse(partition.Partition, 40));
            });

        consumer.SeekToBeginning(partition);
        await InvokeResolveSpecialOffsetsAsync(consumer, [partition]);

        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(42L);
        await Assert.That(consumer.GetPosition(partition)).IsEqualTo(42L);
    }

    [Test]
    public async Task TopicIdentityChange_PendingRevocationDrainDuringReset_DoesNotSuppressReset()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetReset: AutoOffsetReset.ByDuration,
            autoOffsetResetDuration: TimeSpan.FromMinutes(1));
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([
            new TopicPartitionOffset(partition.Topic, partition.Partition, 10)
        ]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        var resetStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReset = new TaskCompletionSource<ListOffsetsResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                resetStarted.TrySetResult();
                return new ValueTask<ListOffsetsResponse>(releaseReset.Task);
            });

        QueueCoordinatorRevokedPartitionsForFetchClear(consumer, [partition]);
        metadataManager.Metadata.Update(CreateMetadataResponse(Guid.NewGuid(), partitionCount: 2));
        Task recovery = InvokeHandleTopicIdentityChangesAsync(consumer).AsTask();
        await resetStarted.Task;

        try
        {
            await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsFalse();
        }
        finally
        {
            releaseReset.TrySetResult(CreateListOffsetsResponse(partition.Partition, 100));
            await recovery;
        }

        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(100L);
    }

    [Test]
    public async Task TopicIdentityChange_DivergingEpochStagedDuringReset_DoesNotGetOverwritten()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetReset: AutoOffsetReset.ByDuration,
            autoOffsetResetDuration: TimeSpan.FromMinutes(1));
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([
            new TopicPartitionOffset(partition.Topic, partition.Partition, 10)
        ]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        var resetStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReset = new TaskCompletionSource<ListOffsetsResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                resetStarted.TrySetResult();
                return new ValueTask<ListOffsetsResponse>(releaseReset.Task);
            });

        metadataManager.Metadata.Update(CreateMetadataResponse(Guid.NewGuid(), partitionCount: 2));
        Task recovery = InvokeHandleTopicIdentityChangesAsync(consumer).AsTask();
        await resetStarted.Task;

        try
        {
            bool staged = StageDivergingEpochReset(
                consumer,
                partition,
                endOffset: 5,
                epoch: 7,
                GetFetchBufferEpoch(consumer));
            CompleteDivergingEpochResets(consumer);

            await Assert.That(staged).IsTrue();
        }
        finally
        {
            releaseReset.TrySetResult(CreateListOffsetsResponse(partition.Partition, 100));
            await recovery;
        }

        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(10L);
    }

    [Test]
    public async Task TopicIdentityChange_CoordinatorAbaDuringReset_DoesNotOverwriteReinitializedPosition()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetReset: AutoOffsetReset.ByDuration,
            autoOffsetResetDuration: TimeSpan.FromMinutes(1));
        var partition = new TopicPartition("test-topic", 1);
        consumer.IncrementalAssign([
            new TopicPartitionOffset(partition.Topic, partition.Partition, 10)
        ]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        var resetStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReset = new TaskCompletionSource<ListOffsetsResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                int requestedPartition = call.ArgAt<ListOffsetsRequest>(0).Topics[0].Partitions[0].PartitionIndex;
                if (requestedPartition != partition.Partition)
                {
                    return ValueTask.FromResult(CreateListOffsetsResponse(requestedPartition, 100));
                }

                resetStarted.TrySetResult();
                return new ValueTask<ListOffsetsResponse>(releaseReset.Task);
            });

        metadataManager.Metadata.Update(CreateMetadataResponse(Guid.NewGuid(), partitionCount: 2));
        Task recovery = InvokeHandleTopicIdentityChangesAsync(consumer).AsTask();
        await resetStarted.Task;

        try
        {
            GetPendingFetches(consumer).Enqueue(
                CreateFetch(partition: partition.Partition, baseOffset: 10, value: "stale"));
            QueueCoordinatorRevokedPartitionsForFetchClear(consumer, [partition]);
            await Assert.That(ClearFetchBufferForPendingCoordinatorRevocations(consumer)).IsTrue();
            await Assert.That(GetPendingFetches(consumer)).IsEmpty();
            PublishAssignmentSnapshot(consumer);
            RemovePartitionState(consumer, [partition]);
            SetPosition(consumer, partition, 20);
            GetFetchPositions(consumer)[partition] = 20;

            await Assert.That(consumer.Assignment).Contains(partition);
            await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(20L);
        }
        finally
        {
            releaseReset.TrySetResult(CreateListOffsetsResponse(partition.Partition, 100));
            await recovery;
        }

        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(20L);
    }

    [Test]
    public async Task TopicIdentityChange_UnrelatedAssignmentUpdateDuringReset_DoesNotSuppressReset()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetReset: AutoOffsetReset.ByDuration,
            autoOffsetResetDuration: TimeSpan.FromMinutes(1));
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([
            new TopicPartitionOffset(partition.Topic, partition.Partition, 10)
        ]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        var resetStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReset = new TaskCompletionSource<ListOffsetsResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                resetStarted.TrySetResult();
                return new ValueTask<ListOffsetsResponse>(releaseReset.Task);
            });

        metadataManager.Metadata.Update(CreateMetadataResponse(Guid.NewGuid(), partitionCount: 2));
        Task recovery = InvokeHandleTopicIdentityChangesAsync(consumer).AsTask();
        await resetStarted.Task;

        try
        {
            consumer.IncrementalAssign([
                new TopicPartitionOffset("other-topic", 0, 0)
            ]);
        }
        finally
        {
            releaseReset.TrySetResult(CreateListOffsetsResponse(partition.Partition, 100));
            await recovery;
        }

        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(100L);
    }

    [Test]
    public async Task TopicIdentityChange_AssignmentMutationDuringReset_IsReobserved()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetReset: AutoOffsetReset.ByDuration,
            autoOffsetResetDuration: TimeSpan.FromMinutes(1));
        TopicPartition[] partitions = new[]
        {
            new TopicPartition("test-topic", 0),
            new TopicPartition("test-topic", 1)
        };
        consumer.IncrementalAssign(
        [
            new TopicPartitionOffset(partitions[0].Topic, partitions[0].Partition, 10),
            new TopicPartitionOffset(partitions[1].Topic, partitions[1].Partition, 20)
        ]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        var resetStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReset = new TaskCompletionSource<ListOffsetsResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                int partition = call.ArgAt<ListOffsetsRequest>(0).Topics[0].Partitions[0].PartitionIndex;
                if (partition != 0)
                {
                    return ValueTask.FromResult(CreateListOffsetsResponse(partition, 100 + partition));
                }

                resetStarted.TrySetResult();
                return new ValueTask<ListOffsetsResponse>(releaseReset.Task);
            });

        metadataManager.Metadata.Update(CreateMetadataResponse(Guid.NewGuid(), partitionCount: 2));
        Task recovery = InvokeHandleTopicIdentityChangesAsync(consumer).AsTask();
        await resetStarted.Task;

        try
        {
            consumer.IncrementalUnassign(partitions);
        }
        finally
        {
            releaseReset.TrySetResult(CreateListOffsetsResponse(0, 100));
            await recovery;
        }

        await InvokeHandleTopicIdentityChangesAsync(consumer);

        await Assert.That(GetObservedTopicIds(consumer)).DoesNotContainKey("test-topic");
    }

    [Test]
    public async Task TopicIdentityChange_DropsVanishedPartition()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                int partition = call.ArgAt<ListOffsetsRequest>(0).Topics[0].Partitions[0].PartitionIndex;
                return ValueTask.FromResult(CreateListOffsetsResponse(partition, 100));
            });
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetReset: AutoOffsetReset.ByDuration,
            autoOffsetResetDuration: TimeSpan.FromMinutes(1));
        var retained = new TopicPartition("test-topic", 0);
        var vanished = new TopicPartition("test-topic", 1);
        consumer.IncrementalAssign(
        [
            new TopicPartitionOffset(retained.Topic, retained.Partition, 10),
            new TopicPartitionOffset(vanished.Topic, vanished.Partition, 20)
        ]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        var recreatedTopicId = Guid.NewGuid();
        metadataManager.Metadata.Update(CreateMetadataResponse(recreatedTopicId, partitionCount: 1));
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        await Assert.That(GetFetchPositions(consumer)[retained]).IsEqualTo(100L);
        await Assert.That(GetFetchPositions(consumer).ContainsKey(vanished)).IsFalse();
        await Assert.That(GetObservedTopicIds(consumer)["test-topic"]).IsEqualTo(recreatedTopicId);
    }

    [Test]
    public async Task TopicIdentityRefresh_SeedsRejectedTopicIdBeforeReset()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateListOffsetsResponse(0, 100)));
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(
            connectionPool,
            metadataManager,
            autoOffsetReset: AutoOffsetReset.ByDuration,
            autoOffsetResetDuration: TimeSpan.FromMinutes(1));
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 20)]);

        var rejectedTopicId = Guid.NewGuid();
        await InvokeHandleTopicIdentityChangesAsync(consumer, "test-topic", rejectedTopicId);

        await Assert.That(GetFetchPositions(consumer)[partition]).IsEqualTo(100L);
        await Assert.That(GetObservedTopicIds(consumer)["test-topic"]).IsEqualTo(s_testTopicId);
    }

    [Test]
    public async Task FetchV13_TopicIdentityErrors_UseRequestIdentityAndRefreshOnce()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        SetupConnectionPool(connectionPool, connection);
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        metadataManager.SetApiVersion(ApiKey.Fetch, 13, 13);
        metadataManager.SetApiVersion(
            ApiKey.ListOffsets,
            ListOffsetsRequest.LowestSupportedVersion,
            ListOffsetsRequest.HighestSupportedVersion);
        SetMetadataApiVersion(metadataManager);
        var recreatedTopicId = Guid.NewGuid();
        Guid requestedTopicId = default;

        connection.SendAsync<FetchRequest, FetchResponse>(
                Arg.Any<FetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requestedTopicId = call.ArgAt<FetchRequest>(0).Topics[0].TopicId;
                metadataManager.Metadata.Update(CreateMetadataResponse(recreatedTopicId, partitionCount: 2));
                return ValueTask.FromResult(new FetchResponse
                {
                    Responses =
                    [
                        new FetchResponseTopic
                        {
                            TopicId = s_testTopicId,
                            Partitions =
                            [
                                new FetchResponsePartition
                                {
                                    PartitionIndex = 0,
                                    ErrorCode = ErrorCode.UnknownTopicId
                                },
                                new FetchResponsePartition
                                {
                                    PartitionIndex = 1,
                                    ErrorCode = ErrorCode.UnknownTopicId
                                }
                            ]
                        }
                    ]
                });
            });
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateMetadataResponse(recreatedTopicId, partitionCount: 2)));
        connection.SendAsync<ListOffsetsRequest, ListOffsetsResponse>(
                Arg.Any<ListOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                int partition = call.ArgAt<ListOffsetsRequest>(0).Topics[0].Partitions[0].PartitionIndex;
                return ValueTask.FromResult(CreateListOffsetsResponse(partition, 100 + partition));
            });

        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        var partitions = new List<TopicPartition>
        {
            new("test-topic", 0),
            new("test-topic", 1)
        };
        consumer.IncrementalAssign(
        [
            new TopicPartitionOffset(partitions[0].Topic, partitions[0].Partition, 10),
            new TopicPartitionOffset(partitions[1].Topic, partitions[1].Partition, 20)
        ]);

        List<PendingFetchData>? pending = await InvokeFetchFromBrokerAsync(
            consumer,
            brokerId: 0,
            partitions,
            GetFetchBufferEpoch(consumer));

        await Assert.That(pending).IsNull();
        await Assert.That(requestedTopicId).IsEqualTo(s_testTopicId);
        await Assert.That(GetObservedTopicIds(consumer)["test-topic"]).IsEqualTo(recreatedTopicId);
        _ = connection.Received(1).SendAsync<MetadataRequest, MetadataResponse>(
            Arg.Any<MetadataRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task TopicIdentityObservation_UnassignedTopic_IsPruned()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        await using MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 0)]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);
        await Assert.That(GetObservedTopicIds(consumer)).ContainsKey(partition.Topic);

        consumer.IncrementalUnassign([partition]);
        await InvokeHandleTopicIdentityChangesAsync(consumer);

        await Assert.That(GetObservedTopicIds(consumer)).DoesNotContainKey(partition.Topic);
    }

    private static KafkaConsumer<string, string> CreateConsumer()
    {
        return new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                OffsetCommitMode = OffsetCommitMode.Manual,
                QueuedMinMessages = 1
            },
            Serializers.String,
            Serializers.String);
    }

    private static KafkaConsumer<string, string> CreatePausedGroupConsumer()
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        MetadataManager metadataManager = CreateMetadataManager(connectionPool);
        KafkaConsumer<string, string> consumer = CreateGroupConsumer(connectionPool, metadataManager);
        SetInitialized(consumer);

        var partition = new TopicPartition("test-topic", 0);
        consumer.IncrementalAssign([new TopicPartitionOffset(partition.Topic, partition.Partition, 0)]);
        consumer.Pause(partition);
        return consumer;
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static KafkaConsumer<string, string> CreateGroupConsumer(
        IConnectionPool connectionPool,
        MetadataManager metadataManager,
        int queuedMinMessages = 1,
        int maxPollIntervalMs = 300_000,
        OffsetCommitMode offsetCommitMode = OffsetCommitMode.Manual,
        int requestTimeoutMs = 30_000,
        int defaultApiTimeoutMs = 60_000,
        int retryBackoffMs = 100,
        int retryBackoffMaxMs = 1000,
        AutoOffsetReset? autoOffsetResetNewPartitions = null,
        AutoOffsetReset autoOffsetReset = AutoOffsetReset.Latest,
        TimeSpan? autoOffsetResetDuration = null,
        IRebalanceListener? rebalanceListener = null,
        IConsumerAwareRebalanceListener? consumerAwareRebalanceListener = null,
        IRebalanceListener[]? additionalRebalanceListeners = null,
        bool enableAutoOffsetStore = true,
        Microsoft.Extensions.Logging.ILoggerFactory? loggerFactory = null)
    {
        return new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = "group-a",
                OffsetCommitMode = offsetCommitMode,
                EnableAutoOffsetStore = enableAutoOffsetStore,
                QueuedMinMessages = queuedMinMessages,
                MaxPollIntervalMs = maxPollIntervalMs,
                RequestTimeoutMs = requestTimeoutMs,
                DefaultApiTimeoutMs = defaultApiTimeoutMs,
                RetryBackoffMs = retryBackoffMs,
                RetryBackoffMaxMs = retryBackoffMaxMs,
                AutoOffsetResetNewPartitions = autoOffsetResetNewPartitions,
                AutoOffsetReset = autoOffsetReset,
                AutoOffsetResetDuration = autoOffsetResetDuration,
                RebalanceListener = rebalanceListener,
                ConsumerAwareRebalanceListener = consumerAwareRebalanceListener,
                AdditionalRebalanceListeners = additionalRebalanceListeners
            },
            Serializers.String,
            Serializers.String,
            connectionPool,
            metadataManager,
            loggerFactory: loggerFactory);
    }

    private static MetadataManager CreateMetadataManager(IConnectionPool connectionPool)
    {
        var metadataManager = new MetadataManager(connectionPool, ["localhost:9092"]);
        metadataManager.SetApiVersion(ApiKey.ConsumerGroupHeartbeat, 0, 0);
        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);
        metadataManager.SetApiVersion(ApiKey.OffsetFetch, OffsetFetchRequest.LowestSupportedVersion, 9);
        metadataManager.Metadata.Update(CreateMetadataResponse(s_testTopicId, partitionCount: 2));

        return metadataManager;
    }

    private static void SetMetadataApiVersion(MetadataManager metadataManager)
    {
        FieldInfo field = typeof(MetadataManager).GetField(
            "_metadataApiVersion",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_metadataApiVersion field not found.");
        field.SetValue(metadataManager, MetadataRequest.HighestSupportedVersion);
    }

    private static MetadataResponse CreateMetadataResponse(Guid topicId, int partitionCount)
    {
        return new()
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 }
            ],
            Topics =
            [
                new TopicMetadata
                {
                    Name = "test-topic",
                    TopicId = topicId,
                    ErrorCode = ErrorCode.None,
                    Partitions = Enumerable.Range(0, partitionCount)
                        .Select(static partition => new PartitionMetadata
                        {
                            PartitionIndex = partition,
                            LeaderId = 0,
                            ErrorCode = ErrorCode.None,
                            ReplicaNodes = [0],
                            IsrNodes = [0]
                        })
                        .ToArray()
                }
            ]
        };
    }

    private static void SetupConnectionPool(IConnectionPool connectionPool, IKafkaConnection connection)
    {
        connectionPool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
        connectionPool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
    }

    private static void SetupFindCoordinator(IKafkaConnection connection)
    {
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
    }

    private static void SetupConsumerGroupHeartbeat(
        IKafkaConnection connection,
        ConsumerGroupHeartbeatAssignment assignment)
    {
        connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
            {
                ErrorCode = ErrorCode.None,
                MemberId = "member-1",
                MemberEpoch = 1,
                HeartbeatIntervalMs = 60000,
                Assignment = assignment
            }));
    }

    private static void SetupChangingConsumerGroupHeartbeat(IKafkaConnection connection)
    {
        int callCount = 0;
        connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref callCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60000,
                    Assignment = count == 1 ? CreateAssignment(0) : CreateAssignment(0, 1)
                });
            });
    }

    private static void SetupIncrementingConsumerGroupHeartbeat(
        IKafkaConnection connection,
        ConsumerGroupHeartbeatAssignment assignment)
    {
        int callCount = 0;
        connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(CreateHeartbeatResponse(
                assignment,
                Interlocked.Increment(ref callCount))));
    }

    private static TaskCompletionSource SetupBlockingRejoinConsumerGroupHeartbeat(
        IKafkaConnection connection,
        ConsumerGroupHeartbeatAssignment assignment)
    {
        int callCount = 0;
        var rejoinStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                int count = Interlocked.Increment(ref callCount);
                return count == 2
                    ? WaitForRejoinCancellationAsync(
                        rejoinStarted,
                        call.ArgAt<CancellationToken>(2))
                    : ValueTask.FromResult(CreateHeartbeatResponse(assignment, count));
            });
        return rejoinStarted;
    }

    private static ConsumerGroupHeartbeatResponse CreateHeartbeatResponse(
        ConsumerGroupHeartbeatAssignment assignment,
        int memberEpoch)
    {
        return new()
        {
            ErrorCode = ErrorCode.None,
            MemberId = "member-1",
            MemberEpoch = memberEpoch,
            HeartbeatIntervalMs = 60000,
            Assignment = assignment
        };
    }

    private static async ValueTask<ConsumerGroupHeartbeatResponse> WaitForRejoinCancellationAsync(
        TaskCompletionSource rejoinStarted,
        CancellationToken cancellationToken)
    {
        rejoinStarted.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("Cancellation wait completed without cancellation");
    }

    private static void SetupRevokingConsumerGroupHeartbeat(IKafkaConnection connection)
    {
        int callCount = 0;
        connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref callCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60000,
                    Assignment = count == 1 ? CreateAssignment(0, 1) : CreateAssignment(1)
                });
            });
    }

    private static void SetupAssignmentAbaConsumerGroupHeartbeat(IKafkaConnection connection)
    {
        int callCount = 0;
        connection.SendAsync<ConsumerGroupHeartbeatRequest, ConsumerGroupHeartbeatResponse>(
                Arg.Any<ConsumerGroupHeartbeatRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int count = Interlocked.Increment(ref callCount);
                return ValueTask.FromResult(new ConsumerGroupHeartbeatResponse
                {
                    ErrorCode = ErrorCode.None,
                    MemberId = "member-1",
                    MemberEpoch = count,
                    HeartbeatIntervalMs = 60000,
                    Assignment = count == 2 ? CreateAssignment(0) : CreateAssignment(0, 1)
                });
            });
    }

    private static void SetupOffsetFetch(IKafkaConnection connection)
    {
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateSuccessfulOffsetFetchResponse()));
    }

    private static void SetupOffsetFetchWithoutCommits(IKafkaConnection connection)
    {
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateOffsetFetchResponse(
                (0, -1L),
                (1, -1L))));
    }

    private static void SetupOffsetFetchWithSingleCommit(
        IKafkaConnection connection,
        int committedPartition,
        long committedOffset)
    {
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateOffsetFetchResponse(
                (committedPartition, committedOffset),
                (committedPartition == 0 ? 1 : 0, -1L))));
    }

    private static void SetupBlockingOffsetFetch(
        IKafkaConnection connection,
        TaskCompletionSource offsetFetchStarted,
        TaskCompletionSource<OffsetFetchResponse> releaseOffsetFetch)
    {
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                offsetFetchStarted.TrySetResult();
                return new ValueTask<OffsetFetchResponse>(releaseOffsetFetch.Task);
            });
    }

    private static void SetupOffsetFetchFailureAfterInitialAssignment(IKafkaConnection connection)
    {
        int callCount = 0;
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref callCount) == 2
                ? ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = "group-a",
                            Topics = [],
                            ErrorCode = ErrorCode.StaleMemberEpoch
                        }
                    ]
                })
                : ValueTask.FromResult(CreateSuccessfulOffsetFetchResponse()));
    }

    private static void SetupOffsetFetchFailureThenSuccess(IKafkaConnection connection)
    {
        int callCount = 0;
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref callCount) == 1
                ? ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = "group-a",
                            Topics = [],
                            ErrorCode = ErrorCode.StaleMemberEpoch
                        }
                    ]
                })
                : ValueTask.FromResult(CreateSuccessfulOffsetFetchResponse()));
    }

    private static void SetupOffsetFetchStaleAfterInitialSuccess(
        IKafkaConnection connection,
        ConcurrentQueue<int> requestedEpochs)
    {
        int callCount = 0;
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                OffsetFetchRequest request = call.ArgAt<OffsetFetchRequest>(0);
                requestedEpochs.Enqueue(request.Groups![0].MemberEpoch);
                return Interlocked.Increment(ref callCount) == 2
                    ? ValueTask.FromResult(new OffsetFetchResponse
                    {
                        Groups =
                        [
                            new OffsetFetchResponseGroup
                            {
                                GroupId = "group-a",
                                Topics = [],
                                ErrorCode = ErrorCode.StaleMemberEpoch
                            }
                        ]
                    })
                    : ValueTask.FromResult(CreateSuccessfulOffsetFetchResponse());
            });
    }

    private static OffsetFetchResponse CreateSuccessfulOffsetFetchResponse()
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
                            Metadata = "checkpoint-a",
                            ErrorCode = ErrorCode.None
                        },
                        new OffsetFetchResponsePartition
                        {
                            PartitionIndex = 1,
                            CommittedOffset = 20,
                            CommittedLeaderEpoch = 5,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                }
            ]
        };
    }

    private static OffsetFetchResponse CreateOffsetFetchResponse(
        params (int Partition, long Offset)[] partitions)
    {
        return new()
        {
            ErrorCode = ErrorCode.None,
            Topics =
            [
                new OffsetFetchResponseTopic
                {
                    Name = "test-topic",
                    Partitions = partitions.Select(static partition => new OffsetFetchResponsePartition
                    {
                        PartitionIndex = partition.Partition,
                        CommittedOffset = partition.Offset,
                        CommittedLeaderEpoch = -1,
                        ErrorCode = ErrorCode.None
                    }).ToArray()
                }
            ]
        };
    }

    private static MetadataResponse CreateOffsetResetMetadata(params int[] leaders)
    {
        return new()
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 0, Host = "localhost", Port = 9092 },
                new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9093 }
            ],
            Topics =
            [
                new TopicMetadata
                {
                    Name = "test-topic",
                    TopicId = s_testTopicId,
                    ErrorCode = ErrorCode.None,
                    Partitions = leaders.Select(static (leader, partition) => new PartitionMetadata
                    {
                        PartitionIndex = partition,
                        LeaderId = leader,
                        ErrorCode = ErrorCode.None,
                        ReplicaNodes = [leader],
                        IsrNodes = [leader]
                    }).ToArray()
                }
            ]
        };
    }

    private static ListOffsetsResponse CreateOffsetResetResponse(
        ListOffsetsRequest request,
        Func<ListOffsetsRequestPartition, (long Offset, ErrorCode Error)> resolve)
    {
        return new()
        {
            Topics = request.Topics.Select(topic => new ListOffsetsResponseTopic
            {
                Name = topic.Name,
                Partitions = topic.Partitions.Select(partition =>
                {
                    (long Offset, ErrorCode Error) result = resolve(partition);
                    return new ListOffsetsResponsePartition
                    {
                        PartitionIndex = partition.PartitionIndex,
                        Offset = result.Offset,
                        ErrorCode = result.Error
                    };
                }).ToArray()
            }).ToArray()
        };
    }

    private static ListOffsetsResponse CreateListOffsetsResponse(int partition, long offset)
    {
        return new()
        {
            Topics =
            [
                new ListOffsetsResponseTopic
                {
                    Name = "test-topic",
                    Partitions =
                    [
                        new ListOffsetsResponsePartition
                        {
                            PartitionIndex = partition,
                            ErrorCode = ErrorCode.None,
                            Offset = offset
                        }
                    ]
                }
            ]
        };
    }

    private static ConsumerGroupHeartbeatAssignment CreateAssignment(params int[] partitions)
    {
        return new ConsumerGroupHeartbeatAssignment
        {
            AssignedTopicPartitions =
            [
                new ConsumerGroupHeartbeatTopicPartitions
                {
                    TopicId = s_testTopicId,
                    Partitions = partitions
                }
            ],
            PendingTopicPartitions = []
        };
    }

    private static ConsumerGroupHeartbeatAssignment CreateAssignmentWithNewPartitions(
        int[] partitions,
        int[] newPartitions)
    {
        return new()
        {
            AssignedTopicPartitions =
            [
                new ConsumerGroupHeartbeatTopicPartitions
                {
                    TopicId = s_testTopicId,
                    Partitions = partitions,
                    NewPartitions = newPartitions
                }
            ],
            PendingTopicPartitions = []
        };
    }

    private static SemaphoreSlim GetAssignmentLock(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_assignmentLock",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_assignmentLock field not found.");

        return (SemaphoreSlim)field.GetValue(consumer)!;
    }

    private static Queue<PendingFetchData> GetPendingFetches(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_pendingFetches",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_pendingFetches field not found.");

        return (Queue<PendingFetchData>)field.GetValue(consumer)!;
    }

    private static MpscFetchBuffer GetPrefetchBuffer(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_prefetchBuffer",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_prefetchBuffer field not found.");

        return (MpscFetchBuffer)field.GetValue(consumer)!;
    }

    private static long GetPrefetchedBytes(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_prefetchedBytes",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_prefetchedBytes field not found.");

        return (long)field.GetValue(consumer)!;
    }

    private static int GetFetchBufferEpoch(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_fetchBufferEpoch",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_fetchBufferEpoch field not found.");

        return (int)field.GetValue(consumer)!;
    }

    private static int GetBatchIterationVersion(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_batchIterationEpoch",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_batchIterationEpoch field not found.");

        return ((BatchIterationEpoch)field.GetValue(consumer)!).Version;
    }

    private static int GetMinimumFetchBufferEpoch(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_minimumFetchBufferEpoch",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_minimumFetchBufferEpoch field not found.");

        return (int)field.GetValue(consumer)!;
    }

    private static ConcurrentDictionary<TopicPartition, int> GetMinimumFetchBufferEpochsByPartition(
        KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_minimumFetchBufferEpochsByPartition",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_minimumFetchBufferEpochsByPartition field not found.");

        return (ConcurrentDictionary<TopicPartition, int>)field.GetValue(consumer)!;
    }

    private static ConcurrentDictionary<TopicPartition, long> GetCoordinatorRevokedPartitionsPendingFetchClear(
        KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_coordinatorRevokedPartitionsPendingFetchClear",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_coordinatorRevokedPartitionsPendingFetchClear field not found.");

        return (ConcurrentDictionary<TopicPartition, long>)field.GetValue(consumer)!;
    }

    private static int GetCoordinatorRevokedPartitionsPendingFetchClearPending(
        KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_coordinatorRevokedPartitionsPendingFetchClearPending",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_coordinatorRevokedPartitionsPendingFetchClearPending field not found.");

        return (int)field.GetValue(consumer)!;
    }

    private static int GetCoordinatorRevokedPartitionsPendingFetchClearMarkerPresent(
        KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_coordinatorRevokedPartitionsPendingFetchClearMarkerPresent",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_coordinatorRevokedPartitionsPendingFetchClearMarkerPresent field not found.");

        return (int)field.GetValue(consumer)!;
    }

    private static void SetCoordinatorRevokedPartitionsPendingFetchClearMarkerPresent(
        KafkaConsumer<string, string> consumer,
        int value)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_coordinatorRevokedPartitionsPendingFetchClearMarkerPresent",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_coordinatorRevokedPartitionsPendingFetchClearMarkerPresent field not found.");

        field.SetValue(consumer, value);
    }

    private static void SetCoordinatorRevokedPartitionsPendingFetchClearPending(
        KafkaConsumer<string, string> consumer,
        int value)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_coordinatorRevokedPartitionsPendingFetchClearPending",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_coordinatorRevokedPartitionsPendingFetchClearPending field not found.");

        field.SetValue(consumer, value);
    }

    private static Dictionary<int, List<TopicPartition>> ExcludePartitionsPendingFetchClear(
        KafkaConsumer<string, string> consumer,
        Dictionary<int, List<TopicPartition>> partitionsByBroker)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "ExcludePartitionsPendingFetchClear",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ExcludePartitionsPendingFetchClear method not found.");

        return (Dictionary<int, List<TopicPartition>>)method.Invoke(consumer, [partitionsByBroker])!;
    }

    private static bool ShouldDropStaleFetchPartition(
        KafkaConsumer<string, string> consumer,
        TopicPartition partition,
        int fetchBufferEpoch)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "ShouldDropStaleFetchPartition",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ShouldDropStaleFetchPartition method not found.");

        return (bool)method.Invoke(consumer, [partition, fetchBufferEpoch])!;
    }

    private static ConcurrentDictionary<TopicPartition, long> GetFetchPositions(
        KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_fetchPositions",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_fetchPositions field not found.");

        return (ConcurrentDictionary<TopicPartition, long>)field.GetValue(consumer)!;
    }

    private static Dictionary<string, Guid> GetObservedTopicIds(
        KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_observedTopicIds",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_observedTopicIds field not found.");

        return (Dictionary<string, Guid>)field.GetValue(consumer)!;
    }

    private static ConcurrentDictionary<TopicPartition, int> GetWatermarkAssignmentVersions(
        KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_watermarkAssignmentVersions",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_watermarkAssignmentVersions field not found.");

        return (ConcurrentDictionary<TopicPartition, int>)field.GetValue(consumer)!;
    }

    private static async ValueTask InvokeResolveSpecialOffsetsAsync(
        KafkaConsumer<string, string> consumer,
        List<TopicPartition> partitions,
        CancellationToken cancellationToken = default)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "ResolveSpecialOffsetsAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ResolveSpecialOffsetsAsync method not found.");

        object? result = method.Invoke(consumer, [partitions, 0, partitions.Count, cancellationToken]);
        if (result is not ValueTask valueTask)
        {
            throw new InvalidOperationException("ResolveSpecialOffsetsAsync returned unexpected type.");
        }

        await valueTask;
    }

    private static async ValueTask InvokeHandleTopicIdentityChangesAsync(
        KafkaConsumer<string, string> consumer,
        string? rejectedTopic = null,
        Guid rejectedTopicId = default)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "HandleTopicIdentityChangesAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("HandleTopicIdentityChangesAsync method not found.");

        object? result = method.Invoke(
            consumer,
            [CancellationToken.None, rejectedTopic, rejectedTopicId]);
        if (result is not ValueTask valueTask)
        {
            throw new InvalidOperationException("HandleTopicIdentityChangesAsync returned unexpected type.");
        }

        await valueTask.ConfigureAwait(false);
    }

    private static async ValueTask<List<PendingFetchData>?> InvokeFetchFromBrokerAsync(
        KafkaConsumer<string, string> consumer,
        int brokerId,
        List<TopicPartition> partitions,
        int fetchBufferEpoch)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "FetchFromBrokerAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("FetchFromBrokerAsync method not found.");
        object? result = method.Invoke(
            consumer,
            [brokerId, partitions, fetchBufferEpoch, CancellationToken.None]);
        if (result is not ValueTask<List<PendingFetchData>?> valueTask)
        {
            throw new InvalidOperationException("FetchFromBrokerAsync returned unexpected type.");
        }

        return await valueTask.ConfigureAwait(false);
    }

    private static int GetLastConsumedLeaderEpoch(
        KafkaConsumer<string, string> consumer,
        TopicPartition partition)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "GetLastConsumedLeaderEpoch",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("GetLastConsumedLeaderEpoch method not found.");

        return (int)method.Invoke(consumer, [partition])!;
    }

    private static void SetLastConsumedLeaderEpoch(
        KafkaConsumer<string, string> consumer,
        TopicPartition partition,
        int leaderEpoch)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "SetLastConsumedLeaderEpoch",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("SetLastConsumedLeaderEpoch method not found.");

        method.Invoke(consumer, [partition, leaderEpoch]);
    }

    private static void QueueCoordinatorRevokedPartitionsForFetchClear(
        KafkaConsumer<string, string> consumer,
        TopicPartition[] partitions)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "QueueCoordinatorRevokedPartitionsForFetchClear",
            BindingFlags.NonPublic | BindingFlags.Instance,
            [typeof(IReadOnlyList<TopicPartition>)])
            ?? throw new InvalidOperationException("QueueCoordinatorRevokedPartitionsForFetchClear method not found.");

        method.Invoke(consumer, [partitions]);
    }

    private static void RemovePartitionState(
        KafkaConsumer<string, string> consumer,
        TopicPartition[] partitions)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "RemovePartitionState",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("RemovePartitionState method not found.");

        method.Invoke(consumer, [partitions, null]);
    }

    private static void PublishAssignmentSnapshot(KafkaConsumer<string, string> consumer)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "PublishAssignmentSnapshot",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("PublishAssignmentSnapshot method not found.");

        method.Invoke(consumer, []);
    }

    private static void SetPosition(
        KafkaConsumer<string, string> consumer,
        TopicPartition partition,
        long position)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "SetPosition",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("SetPosition method not found.");

        method.Invoke(consumer, [partition, position, false]);
    }

    private static bool StageDivergingEpochReset(
        KafkaConsumer<string, string> consumer,
        TopicPartition partition,
        long endOffset,
        int epoch,
        int fetchBufferEpoch)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "StageDivergingEpochReset",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("StageDivergingEpochReset method not found.");

        return (bool)method.Invoke(consumer, [partition, endOffset, epoch, fetchBufferEpoch, true])!;
    }

    private static void CompleteDivergingEpochResets(KafkaConsumer<string, string> consumer)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "CompleteDivergingEpochResets",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("CompleteDivergingEpochResets method not found.");

        method.Invoke(consumer, []);
    }

    private static bool ClearFetchBufferForPendingCoordinatorRevocations(KafkaConsumer<string, string> consumer)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "RecoverAndClearFetchBufferForPendingCoordinatorRevocations",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("RecoverAndClearFetchBufferForPendingCoordinatorRevocations method not found.");

        return (bool)method.Invoke(consumer, [])!;
    }

    private static async ValueTask WritePrefetchedItemsAsync(
        KafkaConsumer<string, string> consumer,
        IReadOnlyList<PendingFetchData> pendingItems,
        int? fetchBufferEpoch = null)
    {
        await StartWritePrefetchedItemsAsync(
            consumer,
            pendingItems,
            fetchBufferEpoch ?? GetFetchBufferEpoch(consumer));
    }

    private static ValueTask StartWritePrefetchedItemsAsync(
        KafkaConsumer<string, string> consumer,
        IReadOnlyList<PendingFetchData> pendingItems,
        int fetchBufferEpoch,
        CancellationToken cancellationToken = default)
    {
        MethodInfo method = typeof(KafkaConsumer<string, string>).GetMethod(
            "WritePrefetchedItemsAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("WritePrefetchedItemsAsync method not found.");

        return (ValueTask)method.Invoke(
            consumer,
            [pendingItems, fetchBufferEpoch, cancellationToken])!;
    }

    private sealed class TrackingPooledMemory : IPooledMemory
    {
        public ReadOnlyMemory<byte> Memory => ReadOnlyMemory<byte>.Empty;
        public int DisposeCount
        {
            get; private set;
        }
        public void Dispose()
        {
            DisposeCount++;
        }
    }

    private static void SetPrefetchedBytes(KafkaConsumer<string, string> consumer, long bytes)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_prefetchedBytes",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_prefetchedBytes field not found.");

        field.SetValue(consumer, bytes);
    }

    private static void SetPrefetchStarted(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_prefetchTask",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_prefetchTask field not found.");

        field.SetValue(consumer, Task.CompletedTask);
    }

    private static void SetInitialized(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_initialized",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_initialized field not found.");

        field.SetValue(consumer, true);
    }

    private static ConsumerCoordinator GetCoordinator(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_coordinator",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_coordinator field not found.");

        return (ConsumerCoordinator)field.GetValue(consumer)!;
    }

    private static void SetCoordinatorState(ConsumerCoordinator coordinator, CoordinatorState state)
    {
        FieldInfo field = typeof(ConsumerCoordinator).GetField(
            "_state",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_state field not found.");

        field.SetValue(coordinator, state);
    }

    private static long GetPollVersion(KafkaConsumer<string, string> consumer)
    {
        return (long)s_pollVersionField.GetValue(GetCoordinator(consumer))!;
    }

    private static void InvalidateCoordinatorAssignmentSnapshot(KafkaConsumer<string, string> consumer)
    {
        FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
            "_lastCoordinatorAssignmentVersion",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_lastCoordinatorAssignmentVersion field not found.");

        field.SetValue(consumer, -1);
    }

    private static object ProcessCoordinatorAssignment(
        ConsumerCoordinator coordinator,
        ConsumerGroupHeartbeatAssignment assignment)
    {
        MethodInfo method = typeof(ConsumerCoordinator).GetMethod(
            "ProcessConsumerGroupAssignment",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ProcessConsumerGroupAssignment method not found.");

        // As a response to a request stamped with the current subscription generation.
        return method.Invoke(coordinator, [assignment, coordinator.SubscriptionGeneration])
            ?? throw new InvalidOperationException("ProcessConsumerGroupAssignment returned null.");
    }

    private static ValueTask FireConsumerProtocolRebalanceListenersAsync(
        ConsumerCoordinator coordinator,
        object result,
        CancellationToken cancellationToken)
    {
        MethodInfo method = typeof(ConsumerCoordinator).GetMethod(
            "FireConsumerProtocolRebalanceListenersAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("FireConsumerProtocolRebalanceListenersAsync method not found.");

        return (ValueTask)(method.Invoke(coordinator, [result, cancellationToken])
            ?? throw new InvalidOperationException("FireConsumerProtocolRebalanceListenersAsync returned null."));
    }

    private static PendingFetchData CreateFetch(int partition, long baseOffset, string value)
    {
        return PendingFetchData.Create("test-topic", partition,
        [
            new RecordBatch
            {
                BaseOffset = baseOffset,
                BaseTimestamp = 1700000000000L,
                Attributes = 0,
                Records =
                [
                    new Record
                    {
                        OffsetDelta = 0,
                        TimestampDelta = 0,
                        Key = Encoding.UTF8.GetBytes($"key-{partition}"),
                        IsKeyNull = false,
                        Value = Encoding.UTF8.GetBytes(value),
                        IsValueNull = false,
                        Headers = null,
                        HeaderCount = 0
                    }
                ]
            }
        ]);
    }

    private static PendingFetchData CreateFetchWithRecords(int recordCount)
    {
        var records = new List<Record>(recordCount);
        for (int i = 0; i < recordCount; i++)
        {
            records.Add(new Record
            {
                OffsetDelta = i,
                TimestampDelta = i,
                Key = Encoding.UTF8.GetBytes($"key-{i}"),
                IsKeyNull = false,
                Value = Encoding.UTF8.GetBytes($"value-{i}"),
                IsValueNull = false,
                Headers = null,
                HeaderCount = 0
            });
        }

        return PendingFetchData.Create("test-topic", 0,
        [
            new RecordBatch
            {
                BaseOffset = 0,
                BaseTimestamp = 1700000000000L,
                LastOffsetDelta = recordCount - 1,
                Attributes = 0,
                Records = records
            }
        ]);
    }
}
